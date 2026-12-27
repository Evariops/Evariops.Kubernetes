using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Kubernetes.Certificates;

/// <summary>A certificate and its private key, in PEM, as a Secret of type <c>kubernetes.io/tls</c> holds them.</summary>
/// <param name="CertificatePem">The certificate.</param>
/// <param name="KeyPem">Its private key, PKCS #8.</param>
public sealed record PemPair(string CertificatePem, string KeyPem);

/// <summary>What a leaf certificate is issued for. Every name comes from the application (PLAN §3.1, F2).</summary>
/// <param name="Subject">Its subject: <c>CN=peers.shop.svc</c>.</param>
public sealed record LeafRequest(string Subject)
{
    /// <summary>The DNS names it answers to: <c>*.peers.shop.svc</c>.</summary>
    public IReadOnlyList<string> DnsNames { get; init; } = [];

    /// <summary>The IP addresses it answers to.</summary>
    public IReadOnlyList<IPAddress> IpAddresses { get; init; } = [];

    /// <summary>Whether a server may present it. Default: true.</summary>
    public bool Server { get; init; } = true;

    /// <summary>Whether a client may present it. Default: true.</summary>
    public bool Client { get; init; } = true;

    /// <summary>How long it lives, at most until the authority itself expires. Default: 365 days.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromDays(365);
}

/// <summary>
/// An authority of the application's own (PLAN L8a, from object-line's peer certificates): it issues leaf certificates
/// with ECDSA P-256 keys, and tells when one must be issued again: unreadable, not its own, or two thirds of its life
/// spent.
/// </summary>
public sealed class CertificateAuthority : IDisposable
{
    private CertificateAuthority(X509Certificate2 certificate, PemPair pem)
    {
        Certificate = certificate;
        Pem = pem;
    }

    /// <summary>The authority's certificate, with its key.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>The authority in PEM, as its Secret holds it.</summary>
    public PemPair Pem { get; }

    /// <summary>Creates a new authority.</summary>
    /// <param name="subject">Its subject: <c>CN=shop peers</c>.</param>
    /// <param name="lifetime">How long it lives.</param>
    /// <param name="now">When it starts.</param>
    /// <returns>The authority.</returns>
    public static CertificateAuthority Create(string subject, TimeSpan lifetime, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(subject);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using X509Certificate2 created = request.CreateSelfSigned(now.AddMinutes(-5), now + lifetime);
        return FromPem(new PemPair(created.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem()));
    }

    /// <summary>An authority as its Secret holds it.</summary>
    /// <param name="pem">The certificate and its key.</param>
    /// <returns>The authority.</returns>
    /// <exception cref="CryptographicException">The pair does not read, or the key is not the certificate's.</exception>
    public static CertificateAuthority FromPem(PemPair pem)
    {
        ArgumentNullException.ThrowIfNull(pem);
        return new CertificateAuthority(X509Certificate2.CreateFromPem(pem.CertificatePem, pem.KeyPem), pem);
    }

    /// <summary>Issues a leaf certificate, with a key of its own, valid from five minutes ago.</summary>
    /// <param name="request">What it is for.</param>
    /// <param name="now">When it starts.</param>
    /// <returns>The certificate and its key.</returns>
    public PemPair Issue(LeafRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leaf = new CertificateRequest(request.Subject, key, HashAlgorithmName.SHA256);
        AddNames(leaf, request.DnsNames, request.IpAddresses);
        AddLeafExtensions(leaf, request.Server, request.Client);
        return new PemPair(Create(leaf, request.Lifetime, now), key.ExportPkcs8PrivateKeyPem());
    }

    private static void AddNames(CertificateRequest leaf, IReadOnlyCollection<string> dnsNames, IReadOnlyCollection<IPAddress> addresses)
    {
        if (dnsNames.Count == 0 && addresses.Count == 0)
        {
            return;
        }
        var names = new SubjectAlternativeNameBuilder();
        foreach (string dns in dnsNames)
        {
            names.AddDnsName(dns);
        }
        foreach (IPAddress ip in addresses)
        {
            names.AddIpAddress(ip);
        }
        leaf.CertificateExtensions.Add(names.Build());
    }

    private void AddLeafExtensions(CertificateRequest leaf, bool server, bool client)
    {
        leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leaf.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var usages = new OidCollection();
        if (server)
        {
            usages.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        }
        if (client)
        {
            usages.Add(new Oid("1.3.6.1.5.5.7.3.2"));
        }
        if (usages.Count > 0)
        {
            leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
        }
        leaf.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(leaf.PublicKey, false));
        leaf.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Certificate, includeKeyIdentifier: true, includeIssuerAndSerial: false));
    }

    /// <summary>The certificate of a request, signed by this authority, within its validity, PEM.</summary>
    private string Create(CertificateRequest leaf, TimeSpan lifetime, DateTimeOffset now)
    {
        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        DateTimeOffset until = now + lifetime;
        DateTimeOffset authorityEnd = new(Certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (until > authorityEnd)
        {
            until = authorityEnd;
        }
        // Never before the authority itself: a leaf issued just after it was created.
        DateTimeOffset from = now.AddMinutes(-5);
        DateTimeOffset authorityStart = new(Certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        if (from < authorityStart)
        {
            from = authorityStart;
        }
        using X509Certificate2 issued = leaf.Create(Certificate, from, until, serial);
        return issued.ExportCertificatePem();
    }

    /// <summary>
    /// Signs a certificate signing request (PLAN L8b): its subject, its DNS names and its IP addresses as asked, its key
    /// the requester's, which never left it. The request's own signature proves the key is the requester's; this
    /// authority decides the rest: not an authority, digital signature, the usages given. The names are signed as asked:
    /// the caller has checked them (<c>CertificateSigner</c> does), or a requester gets a certificate for any name.
    /// </summary>
    /// <param name="requestPem">The request, PEM (<c>CERTIFICATE REQUEST</c>).</param>
    /// <param name="lifetime">How long the certificate lives, at most until this authority expires.</param>
    /// <param name="now">When it starts.</param>
    /// <param name="server">Whether a server may present it.</param>
    /// <param name="client">Whether a client may present it.</param>
    /// <param name="subject">
    /// The certificate's subject, as the caller decided it: <c>CN=agent-node-1</c>. The request's, byte for byte, when
    /// <see langword="null"/>: what was checked of it is its text, which does not show every byte.
    /// </param>
    /// <returns>The certificate, PEM.</returns>
    /// <exception cref="CryptographicException">
    /// The request does not read, its signature is not its key's, or it asks for a name that is neither a DNS name nor an
    /// IP address (a URI, an e-mail address): those are never signed.
    /// </exception>
    public string Sign(string requestPem, TimeSpan lifetime, DateTimeOffset now, bool server = true, bool client = true, string? subject = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(requestPem);
        CertificateRequest asked = LoadRequest(requestPem);
        var leaf = new CertificateRequest(subject is null ? asked.SubjectName : new X500DistinguishedName(subject), asked.PublicKey, HashAlgorithmName.SHA256);
        // The names are the requester's to ask; the rest is the authority's to decide. They are written anew from what was
        // read, and never copied: the extension could hold what nobody looked at.
        AskedNames names = AskedNames.Of(asked);
        if (names.OtherForm is { } form)
        {
            throw new CryptographicException($"The request asks for {form}: only DNS names and IP addresses are signed.");
        }
        AddNames(leaf, names.DnsNames, names.Addresses);
        AddLeafExtensions(leaf, server, client);
        return Create(leaf, lifetime, now);
    }

    /// <summary>
    /// A signing request, its signature checked, with the extensions it asks for: .NET leaves them out unless asked, since
    /// they are the requester's word, which the signer checks.
    /// </summary>
    internal static CertificateRequest LoadRequest(string requestPem)
        => CertificateRequest.LoadSigningRequestPem(requestPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);

    /// <summary>Whether a certificate chains to this authority, at <paramref name="now"/>.</summary>
    /// <param name="certificate">The certificate.</param>
    /// <param name="now">When.</param>
    /// <returns>Whether it is this authority's and valid then.</returns>
    public bool Issued(X509Certificate2 certificate, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(Certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        return chain.Build(certificate);
    }

    /// <summary>
    /// Whether a leaf must be issued again: absent, unreadable, not this authority's (the authority changed), or two
    /// thirds of its life spent.
    /// </summary>
    /// <param name="certificatePem">The leaf, in PEM; <see langword="null"/> when absent.</param>
    /// <param name="now">When.</param>
    /// <returns>Whether to issue it again.</returns>
    public bool Renews(string? certificatePem, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(certificatePem))
        {
            return true;
        }
        try
        {
            using X509Certificate2 leaf = X509Certificate2.CreateFromPem(certificatePem);
            if (!Issued(leaf, now))
            {
                return true;
            }
            DateTime notBefore = leaf.NotBefore.ToUniversalTime();
            TimeSpan life = leaf.NotAfter.ToUniversalTime() - notBefore;
            return now.UtcDateTime >= notBefore + (life * 2 / 3);
        }
        catch (CryptographicException)
        {
            return true;
        }
    }

    /// <summary>Disposes the authority's certificate and key.</summary>
    public void Dispose() => Certificate.Dispose();
}
