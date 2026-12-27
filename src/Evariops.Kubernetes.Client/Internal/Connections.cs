using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// The connections to one API server, shared by a client and the clients derived from it. They are replaced as a whole
/// when the certificate authorities they trust have changed on disk; those already open go on, under their watches, for
/// <see cref="MaxReplaced"/> replacements: a stream that outlived as many rotations of the cluster's authority is cut.
/// </summary>
internal sealed class Connections : IDisposable
{
    internal const int MaxReplaced = 4;

    private readonly Lock _lock = new();
    private readonly List<HttpMessageInvoker> _replaced = [];
    private volatile HttpMessageInvoker _current;
    private byte[]? _authorities;
    private bool _disposed;

    public Connections(KubernetesApiOptions options)
    {
        _current = options.Handler is { } handler
            ? new HttpMessageInvoker(handler, disposeHandler: false)
            : new HttpMessageInvoker(CreateHandler(options, options.CertificateAuthorities), disposeHandler: true);
        _authorities = Fingerprint(options.CertificateAuthorities);
    }

    public HttpMessageInvoker Current => _current;

    /// <summary>
    /// Reads the file of the certificate authorities again, after the API server's certificate was refused: whether it
    /// holds others now, which <see cref="Current"/> then trusts.
    /// </summary>
    public bool ReadAuthoritiesAgain(KubernetesApiOptions options)
    {
        if (options.Handler is not null || options.AuthorityFile is not { } file || !ReferenceEquals(file.Read, options.CertificateAuthorities))
        {
            return false;
        }
        var authorities = new X509Certificate2Collection();
        try
        {
            authorities.ImportFromPemFile(file.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return false; // half-way through its rotation: the next refusal looks again
        }
        byte[]? fingerprint = Fingerprint(authorities);
        lock (_lock)
        {
            if (_disposed || fingerprint is null || fingerprint.AsSpan().SequenceEqual(_authorities))
            {
                return false;
            }
            _replaced.Add(_current);
            if (_replaced.Count > MaxReplaced)
            {
                // An informer's watch resumes; a stream a caller holds (a log, an exec) ends with an error.
                _replaced[0].Dispose();
                _replaced.RemoveAt(0);
            }
            _current = new HttpMessageInvoker(CreateHandler(options, authorities), disposeHandler: true);
            _authorities = fingerprint;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _current.Dispose();
            foreach (HttpMessageInvoker replaced in _replaced)
            {
                replaced.Dispose();
            }
            _replaced.Clear();
        }
    }

    private static byte[]? Fingerprint(X509Certificate2Collection authorities)
    {
        if (authorities.Count == 0)
        {
            return null;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (X509Certificate2 authority in authorities)
        {
            hash.AppendData(authority.RawDataMemory.Span);
        }
        return hash.GetHashAndReset();
    }

    private static SocketsHttpHandler CreateHandler(KubernetesApiOptions options, X509Certificate2Collection authorities)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = options.ConnectionLifetime,
            KeepAlivePingDelay = options.KeepAlivePingDelay,
            KeepAlivePingTimeout = options.KeepAlivePingTimeout,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            EnableMultipleHttp2Connections = true,
            // A page of a list (ListOptions.PageBytes) in one round trip: from the 64 KiB of the protocol, .NET's window grows
            // too late for a response of 1 MiB. A credit given to the server, not a buffer.
            InitialHttp2StreamWindowSize = 1 << 20,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        if (options.Proxy is not null)
        {
            handler.Proxy = new OneProxy(options.Proxy);
            handler.UseProxy = true;
        }
        // No TargetHost: the handler takes it from each request, whose Host header names TlsServerName (KubernetesApi).
        var ssl = new SslClientAuthenticationOptions();
        if (options.ClientCertificate is not null)
        {
            ssl.ClientCertificates = [options.ClientCertificate];
        }
        if (options.InsecureSkipTlsVerify)
        {
            ssl.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }
        else if (authorities.Count > 0)
        {
            // Only the cluster's authorities are trusted, not the machine's store. A policy rather than a callback: the
            // name and the usage of the certificate stay checked by .NET, and a cluster's authority signs clients too,
            // none of which may stand for the API server.
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck,
                DisableCertificateDownloads = true,
            };
            policy.CustomTrustStore.AddRange(authorities);
            ssl.CertificateChainPolicy = policy;
        }
        handler.SslOptions = ssl;
        return handler;
    }
}

/// <summary>
/// One proxy for every host, with the credentials its address holds. <c>WebProxy</c> can leave hosts out by regular
/// expressions, whose engine then comes into a Native AOT binary, 6 to 7 % of it.
/// </summary>
internal sealed class OneProxy : IWebProxy
{
    private readonly Uri _address;

    public OneProxy(Uri address)
    {
        _address = address;
        if (address.UserInfo is { Length: > 0 } user)
        {
            int colon = user.IndexOf(':');
            Credentials = colon < 0
                ? new NetworkCredential(Uri.UnescapeDataString(user), "")
                : new NetworkCredential(Uri.UnescapeDataString(user[..colon]), Uri.UnescapeDataString(user[(colon + 1)..]));
        }
    }

    public ICredentials? Credentials { get; set; }

    public Uri GetProxy(Uri destination) => _address;

    public bool IsBypassed(Uri host) => false;
}
