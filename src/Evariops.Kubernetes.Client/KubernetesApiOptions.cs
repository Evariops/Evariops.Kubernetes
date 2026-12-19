using System.Security.Cryptography.X509Certificates;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes;

/// <summary>
/// How a <c>KubernetesApi</c> reaches the API server: its address, whom it trusts, who it is, and how fast it may
/// go. <c>KubernetesApi.InCluster()</c> and <c>Kubeconfig</c> fill it; a test sets
/// <see cref="Handler"/> to a fake API server.
/// </summary>
public sealed class KubernetesApiOptions
{
    /// <summary>The API server's address: <c>https://10.96.0.1:443</c>.</summary>
    public required Uri Server { get; init; }

    /// <summary>
    /// The certificate authorities the API server's certificate must chain to. Only they are trusted, not the machine's
    /// store. Empty means the machine's store.
    /// </summary>
    public X509Certificate2Collection CertificateAuthorities { get; init; } = [];

    /// <summary>The name to check the API server's certificate against, when it differs from the server's host.</summary>
    public string? TlsServerName { get; init; }

    /// <summary>Accepts any certificate from the API server. For a test cluster on a workstation, never in a pod.</summary>
    public bool InsecureSkipTlsVerify { get; init; }

    /// <summary>The client certificate, with its private key, when the client authenticates by certificate.</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>The bearer token, when the client authenticates by token.</summary>
    public IAccessTokenSource? Token { get; init; }

    /// <summary>Who the client acts as, through impersonation; <see langword="null"/> to act as itself.</summary>
    public Impersonation? Impersonate { get; init; }

    /// <summary>An HTTP proxy to go through.</summary>
    public Uri? Proxy { get; init; }

    /// <summary>
    /// The namespace of the context or of the pod: the one a caller means when it gives none. The library itself
    /// assumes none (PLAN F4); it is here for the application to read.
    /// </summary>
    public string? Namespace { get; init; }

    /// <summary>
    /// How long a request may take before it is cancelled, watches and other streams excepted (PLAN invariant 1). A
    /// call can give its own deadline through its cancellation token.
    /// </summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The client-side rate limit: a token bucket of <see cref="ClientRateLimit.Burst"/> requests refilled at
    /// <see cref="ClientRateLimit.RequestsPerSecond"/>. Watches are not counted. <see langword="null"/> for none.
    /// </summary>
    public ClientRateLimit? RateLimit { get; init; } = new(20, 30);

    /// <summary>How many times an idempotent read is tried again after a network error or a 5xx, with backoff.</summary>
    public int ReadRetries { get; init; } = 3;

    /// <summary>How long a pooled connection lives, so that a client spreads over the API servers behind a balancer.</summary>
    public TimeSpan ConnectionLifetime { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The interval of HTTP/2 pings, which detect a dead connection under the watches that share it in seconds rather
    /// than minutes (PLAN invariant 7).
    /// </summary>
    public TimeSpan KeepAlivePingDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a ping may go unanswered before the connection is closed.</summary>
    public TimeSpan KeepAlivePingTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The <c>User-Agent</c> header; the API server's audit log shows it.</summary>
    public string UserAgent { get; init; } = "Evariops.Kubernetes";

    /// <summary>The clock of timeouts, backoff and rate limiting; tests give a manual one.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Where the client writes its log.</summary>
    public IKubernetesLog Log { get; init; } = NullKubernetesLog.Instance;

    /// <summary>
    /// The HTTP handler under the client, instead of the <c>SocketsHttpHandler</c> it builds from the options above: a
    /// fake API server in tests. The client does not dispose it.
    /// </summary>
    public HttpMessageHandler? Handler { get; init; }
}

/// <summary>A client-side rate limit.</summary>
/// <param name="RequestsPerSecond">The sustained rate.</param>
/// <param name="Burst">How many requests may go at once after a pause.</param>
public sealed record ClientRateLimit(double RequestsPerSecond, int Burst);
