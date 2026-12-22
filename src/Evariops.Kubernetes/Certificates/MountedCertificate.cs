using System.Diagnostics;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Pods;

namespace Evariops.Kubernetes.Certificates;

/// <summary>The files of a mounted certificate, and how they are watched.</summary>
public sealed record MountedCertificateOptions
{
    /// <summary>The defaults: <c>tls.crt</c>, <c>tls.key</c> and <c>ca.crt</c>, as a Secret of type <c>kubernetes.io/tls</c> mounts them.</summary>
    public static MountedCertificateOptions Default { get; } = new();

    /// <summary>The certificate, its chain after it; <see langword="null"/> for a bundle of authorities alone.</summary>
    public string? CertificateFile { get; init; } = "tls.crt";

    /// <summary>The certificate's private key.</summary>
    public string KeyFile { get; init; } = "tls.key";

    /// <summary>The authorities trusted, one or more (two during a change of authority); <see langword="null"/> for none.</summary>
    public string? AuthoritiesFile { get; init; } = "ca.crt";

    /// <summary>Whether the authorities' file must be there. When it is, the certificate must chain to one of them.</summary>
    public bool AuthoritiesRequired { get; init; }

    /// <summary>The name the rotations are counted under, in <c>k8s.certificate.rotations</c>: the application's.</summary>
    public string? Name { get; init; }

    /// <summary>How the folder is watched.</summary>
    public MountedSecretOptions Watch { get; init; } = MountedSecretOptions.Default;
}

/// <summary>
/// A certificate, its key and the authorities trusted, as one coherent set: the certificate and its key a pair, the
/// certificate within its validity and chaining to one of the authorities.
/// </summary>
public sealed class CertificateSet
{
    private readonly SslStreamCertificateContext? _context;
    private readonly TimeProvider _time;

    internal CertificateSet(string version, X509Certificate2? certificate, X509Certificate2Collection chain, X509Certificate2Collection authorities, TimeProvider time)
    {
        _time = time;
        Version = version;
        Certificate = certificate;
        Chain = chain;
        Authorities = authorities;
        _context = certificate is null ? null : SslStreamCertificateContext.Create(certificate, chain, offline: true);
    }

    /// <summary>The version of the volume it was read from.</summary>
    public string Version { get; }

    /// <summary>The certificate, with its private key; <see langword="null"/> for a bundle of authorities alone.</summary>
    public X509Certificate2? Certificate { get; }

    /// <summary>The certificates after the first in the certificate's file: its intermediates.</summary>
    public X509Certificate2Collection Chain { get; }

    /// <summary>The authorities trusted.</summary>
    public X509Certificate2Collection Authorities { get; }

    /// <summary>What a TLS server presents: the certificate and its chain, built once.</summary>
    /// <exception cref="InvalidOperationException">The set holds no certificate.</exception>
    public SslStreamCertificateContext ServerContext => _context ?? throw new InvalidOperationException("The mounted set holds no certificate.");

    /// <summary>Whether a peer's certificate chains to one of the authorities: no name is checked, nor revocation.</summary>
    /// <param name="peer">The peer's certificate.</param>
    /// <param name="intermediates">The intermediates the peer sent.</param>
    /// <returns>Whether it is trusted.</returns>
    public bool Trusts(X509Certificate2? peer, X509Certificate2Collection? intermediates = null) => Trusts(peer, intermediates, null);

    internal bool Trusts(X509Certificate2? peer, X509Certificate2Collection? intermediates, OidCollection? usages)
        => Trusts(peer, intermediates, usages, _time.GetUtcNow().UtcDateTime);

    /// <summary>When a certificate not trusted now will be, once every certificate of its chain is valid; <see langword="null"/> when time changes nothing.</summary>
    internal DateTime? TrustedFrom(X509Certificate2 certificate, X509Certificate2Collection intermediates)
    {
        DateTime now = _time.GetUtcNow().UtcDateTime;
        var starts = new List<DateTime>();
        foreach (X509Certificate2Collection group in new X509Certificate2Collection[] { [certificate], intermediates, Authorities })
        {
            foreach (X509Certificate2 each in group)
            {
                if (each.NotBefore.ToUniversalTime() is var start && start > now)
                {
                    starts.Add(start);
                }
            }
        }
        starts.Sort();
        foreach (DateTime start in starts)
        {
            if (Trusts(certificate, intermediates, null, start))
            {
                return start;
            }
        }
        return null;
    }

    private bool Trusts(X509Certificate2? peer, X509Certificate2Collection? intermediates, OidCollection? usages, DateTime at)
    {
        if (peer is null || Authorities.Count == 0)
        {
            return false;
        }
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = at;
        chain.ChainPolicy.CustomTrustStore.AddRange(Authorities);
        if (intermediates is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(intermediates);
        }
        foreach (Oid usage in usages ?? [])
        {
            chain.ChainPolicy.ApplicationPolicy.Add(usage);
        }
        return chain.Build(peer);
    }
}

/// <summary>
/// A certificate, its key and its authorities, read from a mounted Secret and taken again when the Secret changes (PLAN
/// L8a): it replaces object-line's <c>PeerTls</c>, spdk's <c>CertificateReloader</c> and <c>CaBundleReloader</c>, and
/// mssql-operator's <c>ServingCertificate</c>. A new set is validated before it replaces the current one: a half-written
/// or incoherent folder keeps the last coherent set in place.
/// </summary>
/// <remarks>
/// A server presents <see cref="CertificateSet.ServerContext"/> at each handshake, through
/// <see cref="ServerCertificateSelection"/>: the connections open keep theirs, the next take the new one.
/// </remarks>
public sealed class MountedCertificate : IDisposable
{
    private readonly MountedSecret<CertificateSet> _mount;

    private MountedCertificate(MountedSecret<CertificateSet> mount) => _mount = mount;

    /// <summary>The current coherent set.</summary>
    public CertificateSet Current => _mount.Current;

    /// <summary>The mount's folder.</summary>
    public string Directory => _mount.Directory;

    /// <summary>How many times a new set was taken.</summary>
    public int Rotations => _mount.Rotations;

    /// <summary>Raised after a new set was taken.</summary>
    public event Action<CertificateSet>? Changed
    {
        add => _mount.Changed += value;
        remove => _mount.Changed -= value;
    }

    /// <summary>Opens a mounted certificate and reads it now.</summary>
    /// <param name="directory">The mount's folder.</param>
    /// <param name="options">Its files and how it is watched.</param>
    /// <returns>The certificate.</returns>
    /// <exception cref="IOException">The folder does not read.</exception>
    /// <exception cref="InvalidDataException">The set is not coherent.</exception>
    public static MountedCertificate Open(string directory, MountedCertificateOptions? options = null)
    {
        options ??= MountedCertificateOptions.Default;
        TimeProvider time = options.Watch.TimeProvider;
        MountedSecret<CertificateSet>? mount = null;
        mount = MountedSecret<CertificateSet>.Open(directory, content =>
        {
            try
            {
                CertificateSet set = Read(content, options, time);
                Count(options, "taken", mount is not null);
                return set;
            }
            catch (Exception exception) when (exception is InvalidDataException or CryptographicException or ArgumentException && exception.InnerException is not NotYetValidException)
            {
                Count(options, "refused", mount is not null);
                throw;
            }
        }, options.Watch);
        return new MountedCertificate(mount);
    }

    /// <summary>Reads the folder again, and takes its set if it is new and coherent.</summary>
    /// <returns>Whether the current set is the folder's.</returns>
    public bool Reload() => _mount.Reload();

    /// <summary>For <see cref="SslServerAuthenticationOptions.ServerCertificateContext"/> each handshake: the current set's context.</summary>
    /// <returns>The context.</returns>
    public SslStreamCertificateContext ServerCertificateSelection() => Current.ServerContext;

    /// <summary>
    /// A <see cref="RemoteCertificateValidationCallback"/> for mutual TLS: the peer's certificate chains to one of the
    /// current authorities, and is a client's for a server, a server's for a client, when it states its usages. No name
    /// is checked.
    /// </summary>
    /// <param name="sender">The stream.</param>
    /// <param name="certificate">The peer's certificate.</param>
    /// <param name="chain">The chain the platform built.</param>
    /// <param name="errors">The platform's verdict, which the authorities replace.</param>
    /// <returns>Whether the peer is trusted.</returns>
    public bool ValidatePeer(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return false;
        }
        X509Certificate2Collection? intermediates = null;
        if (chain is not null)
        {
            intermediates = [];
            foreach (X509ChainElement element in chain.ChainElements)
            {
                intermediates.Add(element.Certificate);
            }
        }
        return Current.Trusts(certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()), intermediates,
            chain?.ChainPolicy.ApplicationPolicy);
    }

    /// <summary>Stops watching; the current set stays.</summary>
    public void Dispose() => _mount.Dispose();

    internal static CertificateSet Read(MountedSecretContent content, MountedCertificateOptions options, TimeProvider time)
    {
        var authorities = new X509Certificate2Collection();
        if (options.AuthoritiesFile is { } authoritiesFile)
        {
            if (content.TryGet(authoritiesFile, out byte[]? pem))
            {
                authorities.ImportFromPem(System.Text.Encoding.ASCII.GetString(pem));
                if (authorities.Count == 0)
                {
                    throw new InvalidDataException($"{authoritiesFile} holds no certificate.");
                }
            }
            else if (options.AuthoritiesRequired)
            {
                throw new InvalidDataException($"The mounted volume has no {authoritiesFile}.");
            }
        }
        if (options.CertificateFile is not { } certificateFile)
        {
            if (authorities.Count == 0)
            {
                throw new InvalidDataException("A bundle of authorities alone holds no authority.");
            }
            return new CertificateSet(content.Version, null, [], authorities, time);
        }

        string certificatePem = content.GetString(certificateFile);
        string keyPem = content.GetString(options.KeyFile);
        // CreateFromPem checks that the key is the certificate's.
        using X509Certificate2 pair = X509Certificate2.CreateFromPem(certificatePem, keyPem);
        // A key held by the certificate itself, as SslStream takes it on every platform (a PEM's key is ephemeral).
        X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(pair.Export(X509ContentType.Pkcs12), null);
        var all = new X509Certificate2Collection();
        all.ImportFromPem(certificatePem);
        var chain = new X509Certificate2Collection();
        for (int i = 1; i < all.Count; i++)
        {
            chain.Add(all[i]);
        }

        DateTime now = time.GetUtcNow().UtcDateTime;
        if (now > certificate.NotAfter.ToUniversalTime())
        {
            throw new InvalidDataException($"The certificate {certificate.Thumbprint} expired on {certificate.NotAfter.ToUniversalTime():u}.");
        }
        var set = new CertificateSet(content.Version, certificate, chain, authorities, time);
        if (authorities.Count > 0 && !set.Trusts(certificate, chain))
        {
            // A clock ahead of this one issued it: it is taken when its time comes.
            if (set.TrustedFrom(certificate, chain) is { } from)
            {
                throw new InvalidDataException($"The certificate {certificate.Thumbprint}, or its chain, is not valid before {from:u}.", new NotYetValidException(from));
            }
            throw new InvalidDataException($"The certificate {certificate.Thumbprint} chains to none of the {authorities.Count} authorities of {options.AuthoritiesFile}.");
        }
        return set;
    }

    private static void Count(MountedCertificateOptions options, string outcome, bool rotation)
    {
        if (rotation && options.Name is { } name && BaseTelemetry.CertificateRotations.Enabled)
        {
            BaseTelemetry.CertificateRotations.Add(1, new TagList { { "k8s.certificate", name }, { "k8s.certificate.outcome", outcome } });
        }
    }
}
