using System.Security.Cryptography.X509Certificates;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes;

/// <summary>
/// How a <see cref="KubernetesApi"/> reaches the API server: its address, whom it trusts, who it is, and how fast it
/// may go. <see cref="InCluster"/>, <see cref="FromKubeconfig"/> and <see cref="FromEnvironment"/> fill it, and
/// <c>with</c> adjusts it; a test sets <see cref="Handler"/> to a fake API server.
/// </summary>
public sealed record KubernetesApiOptions
{
    /// <summary>The service account directory the kubelet mounts in every pod.</summary>
    public const string ServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";

    /// <summary>
    /// The connection of a pod to its own cluster: the API server's service address from <c>KUBERNETES_SERVICE_HOST</c>
    /// and <c>KUBERNETES_SERVICE_PORT</c>, the service account's CA, token (re-read as the kubelet rotates it) and
    /// namespace.
    /// </summary>
    /// <returns>The options.</returns>
    /// <exception cref="InvalidOperationException">The process is not in a pod.</exception>
    public static KubernetesApiOptions InCluster() => InClusterOf(Environment.GetEnvironmentVariable, ServiceAccountDirectory);

    internal static KubernetesApiOptions InClusterOf(Func<string, string?> variable, string directory)
    {
        string host = variable("KUBERNETES_SERVICE_HOST") is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException("Not in a pod: KUBERNETES_SERVICE_HOST is not set.");
        string port = variable("KUBERNETES_SERVICE_PORT") is { Length: > 0 } given ? given : "443";
        if (!int.TryParse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number) || number is < 1 or > 65535)
        {
            throw new InvalidOperationException($"KUBERNETES_SERVICE_PORT is not a port: '{port}'.");
        }
        return InPod(directory, host, number);
    }

    /// <summary>The connection of a pod, from a service account directory: <see cref="InCluster"/> with its parts given.</summary>
    /// <param name="directory">The directory that holds <c>ca.crt</c>, <c>token</c> and <c>namespace</c>.</param>
    /// <param name="host">The API server's host or IP address (IPv6 without brackets).</param>
    /// <param name="port">The API server's port.</param>
    /// <returns>The options.</returns>
    public static KubernetesApiOptions InPod(string directory, string host, int port)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(host);
        string tokenFile = Path.Combine(directory, "token");
        if (!File.Exists(tokenFile))
        {
            throw new InvalidOperationException($"No service account token at {tokenFile}: the pod does not mount one (automountServiceAccountToken: false?).");
        }
        var authorities = new X509Certificate2Collection();
        string caFile = Path.Combine(directory, "ca.crt");
        if (!File.Exists(caFile))
        {
            // Without it the machine's store would be trusted instead, and the token sent to whoever it vouches for.
            throw new InvalidOperationException($"No certificate authority at {caFile}: the service account volume mounts one beside its token.");
        }
        authorities.ImportFromPemFile(caFile);
        string namespaceFile = Path.Combine(directory, "namespace");
        string authority = host.Contains(':', StringComparison.Ordinal) ? "[" + host + "]" : host;
        return new KubernetesApiOptions
        {
            Server = new Uri($"https://{authority}:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}"),
            CertificateAuthorities = authorities,
            AuthorityFile = (caFile, authorities),
            Token = new FileTokenSource(tokenFile),
            Namespace = File.Exists(namespaceFile) ? File.ReadAllText(namespaceFile).Trim() : null,
        };
    }

    /// <summary>The connection of a kubeconfig context: <see cref="Kubeconfig.Load()"/>, then <see cref="Kubeconfig.ToOptions"/>.</summary>
    /// <param name="context">The context; the current one when <see langword="null"/>.</param>
    /// <returns>The options.</returns>
    public static KubernetesApiOptions FromKubeconfig(string? context = null) => Kubeconfig.Load().ToOptions(context);

    /// <summary>
    /// The one fallback rule of every project (PLAN L1.1, SP-1), the order of controller-runtime: the files of
    /// <c>KUBECONFIG</c> when it is set; else, in a pod (<c>KUBERNETES_SERVICE_HOST</c> set and a service account token
    /// mounted), the pod's own cluster; else <c>~/.kube/config</c>. When none exists, it throws rather than run without
    /// Kubernetes in silence.
    /// </summary>
    /// <returns>The options.</returns>
    /// <exception cref="InvalidOperationException">Neither a kubeconfig nor a pod.</exception>
    public static KubernetesApiOptions FromEnvironment()
        => FromEnvironmentOf(Environment.GetEnvironmentVariable, ServiceAccountDirectory, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static KubernetesApiOptions FromEnvironmentOf(Func<string, string?> variable, string serviceAccountDirectory, string? home)
    {
        string? kubeconfig = variable("KUBECONFIG");
        if (string.IsNullOrEmpty(kubeconfig)
            && variable("KUBERNETES_SERVICE_HOST") is { Length: > 0 }
            && File.Exists(Path.Combine(serviceAccountDirectory, "token")))
        {
            return InClusterOf(variable, serviceAccountDirectory);
        }
        try
        {
            return Kubeconfig.Load(kubeconfig, home).ToOptions();
        }
        catch (FileNotFoundException exception)
        {
            string pod = variable("KUBERNETES_SERVICE_HOST") is { Length: > 0 }
                ? $"in a pod without a service account token ({serviceAccountDirectory}/token)"
                : "not in a pod (KUBERNETES_SERVICE_HOST is not set)";
            throw new InvalidOperationException($"No Kubernetes to connect to: {pod}, and {char.ToLowerInvariant(exception.Message[0])}{exception.Message[1..]}", exception);
        }
    }

    /// <summary>The API server's address: <c>https://10.96.0.1:443</c>.</summary>
    public required Uri Server { get; init; }

    /// <summary>
    /// The certificate authorities the API server's certificate must chain to. Only they are trusted, not the machine's
    /// store. Empty means the machine's store. In a pod (<see cref="InCluster"/>) they are read again when a connection
    /// is refused for its certificate and the file has changed: a rotation of the cluster's authority needs no restart.
    /// </summary>
    public X509Certificate2Collection CertificateAuthorities { get; init; } = [];

    // Where CertificateAuthorities was read from, to read it again: only while it is that very collection, which a
    // `with` replaces.
    internal (string Path, X509Certificate2Collection Read)? AuthorityFile { get; init; }

    /// <summary>
    /// The name to check the API server's certificate against, when it differs from the server's host: an address, a
    /// tunnel. It is the name of the handshake (SNI) too, and the <c>Host</c> of each request, which the API server
    /// does not read.
    /// </summary>
    public string? TlsServerName { get; init; }

    /// <summary>
    /// Accepts any certificate from the API server. For a test cluster on a workstation, never in a pod. Refused with
    /// <see cref="CertificateAuthorities"/>, as kubectl refuses it.
    /// </summary>
    public bool InsecureSkipTlsVerify { get; init; }

    /// <summary>The client certificate, with its private key, when the client authenticates by certificate.</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>The bearer token, when the client authenticates by token.</summary>
    public IAccessTokenSource? Token { get; init; }

    /// <summary>Who the client acts as, through impersonation; <see langword="null"/> to act as itself.</summary>
    public Impersonation? Impersonate { get; init; }

    /// <summary>An HTTP proxy to go through, its user and password in the address if it asks for them.</summary>
    public Uri? Proxy { get; init; }

    /// <summary>
    /// The namespace of the context or of the pod: the one a caller means when it gives none. The library itself
    /// assumes none (PLAN F4); it is here for the application to read.
    /// </summary>
    public string? Namespace { get; init; }

    /// <summary>
    /// How long each attempt of a request may take, its body included, before it is given up as a <see
    /// cref="KubernetesTransportException"/>; watches and other streams excepted (PLAN invariant 1). It is an upper
    /// bound: a call shortens it through its cancellation token, and cannot lengthen it. 30 seconds by default, above
    /// the 10 seconds an API server waits for an admission webhook.
    /// </summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The client-side rate limit: a token bucket of <see cref="ClientRateLimit.Burst"/> requests refilled at
    /// <see cref="ClientRateLimit.RequestsPerSecond"/>. Watches are not counted. <see langword="null"/> for none. The
    /// whole process shares it, the requests an admission webhook makes included: <see
    /// cref="KubernetesApi.WithRateLimit"/> gives what must not wait its own.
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

    /// <summary>
    /// The <c>User-Agent</c> header, which the API server's audit log shows. The API server names the field manager of a
    /// write that names none after what comes before its first <c>/</c>: by default the process's name, as client-go
    /// does, never the library's (PLAN §3.1, F2).
    /// </summary>
    public string UserAgent { get; init; } = DefaultUserAgent;

    /// <summary>
    /// The field manager of the writes that name none (create, replace, patch, status, an apply patch): the
    /// application's (PLAN F2). <c>ApplyAsync</c> always names its own. <see langword="null"/> by default: the API
    /// server then takes the <see cref="UserAgent"/>'s, and an apply patch is refused.
    /// </summary>
    public string? FieldManager { get; init; }

    private static readonly string DefaultUserAgent = (Environment.GetCommandLineArgs() is [{ Length: > 0 } program, ..]
        ? Path.GetFileNameWithoutExtension(program) : "unknown") + "/Evariops.Kubernetes";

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
