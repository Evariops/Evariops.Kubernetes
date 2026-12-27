using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// The Kubernetes API client: typed verbs over HTTP/2, UTF-8 end to end, no reflection (PLAN L1). One instance per
/// API server, shared by everything in the process: it holds the connections, the token and the rate limiter.
/// </summary>
/// <remarks>
/// Every request has a deadline (<see cref="KubernetesApiOptions.RequestTimeout"/>), watches and log streams excepted.
/// A 401 invalidates the token and tries once more. A 429 is retried after its <c>Retry-After</c>, whatever the verb,
/// since the API server refused it before processing it. A network error, a body cut short or a 5xx is retried with
/// backoff for reads only: a write whose response was lost has an unknown outcome, which only its caller can resolve.
/// What fails for good is a <see cref="KubernetesException"/>, whatever failed.
/// </remarks>
public sealed partial class KubernetesApi : IDisposable
{
    private const string Category = "Evariops.Kubernetes.Client";

    private readonly Connections _connections;
    private readonly string _server;
    // The name the API server's certificate is checked against, as a Host header: SocketsHttpHandler takes the name of
    // its handshake (SNI and the check) from there, or from the URI, never from SslOptions.TargetHost.
    private readonly string? _host;
    private readonly TokenBucket? _rateLimit;
    private readonly KubernetesLog _log;
    private readonly Lock _authorizationLock = new();
    private string? _authorizationToken;
    private AuthenticationHeaderValue? _authorization;
    private bool _disposed;
    // A derived client uses the connections of the client it comes from, which closes them.
    private readonly bool _ownsConnections = true;

    /// <summary>A client for the API server the options describe.</summary>
    /// <param name="options">The connection.</param>
    public KubernetesApi(KubernetesApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Impersonate?.Validate();
        if (options.InsecureSkipTlsVerify && options.CertificateAuthorities.Count > 0)
        {
            // Which one was meant is not known: kubectl refuses it as well.
            throw new ArgumentException("InsecureSkipTlsVerify and CertificateAuthorities are both set: keep one.", nameof(options));
        }
        Options = options;
        _server = options.Server.ToString().TrimEnd('/');
        _host = HostOf(options);
        _connections = new Connections(options);
        _rateLimit = BucketOf(options);
        _log = new KubernetesLog(options.Log, Category);
    }

    private KubernetesApi(KubernetesApi parent, KubernetesApiOptions options, TokenBucket? rateLimit)
    {
        Options = options;
        _server = parent._server;
        _host = parent._host;
        _connections = parent._connections;
        _ownsConnections = false;
        _rateLimit = rateLimit;
        _log = parent._log;
    }

    private static string? HostOf(KubernetesApiOptions options)
    {
        if (options.TlsServerName is not { } name)
        {
            return null;
        }
        string host = Uri.CheckHostName(name) switch
        {
            UriHostNameType.Dns or UriHostNameType.IPv4 => name,
            UriHostNameType.IPv6 => "[" + name + "]",
            _ => throw new ArgumentException($"The TLS server name '{name}' is not a host name.", nameof(options)),
        };
        return options.Server.IsDefaultPort ? host : host + ":" + options.Server.Port.ToString(CultureInfo.InvariantCulture);
    }

    private static TokenBucket? BucketOf(KubernetesApiOptions options)
        => options.RateLimit is { } limit ? new TokenBucket(limit.RequestsPerSecond, limit.Burst, options.TimeProvider) : null;

    /// <summary>The options the client was built with.</summary>
    public KubernetesApiOptions Options { get; }

    /// <summary>
    /// A client that acts as <paramref name="impersonation"/> (PLAN L7), over this client's connections, credentials
    /// and rate limit: one per request costs one object, no connection. This client authenticates, the API server
    /// authorizes and admits the impersonated user; this client's identity needs the <c>impersonate</c> verb on it
    /// (<c>RbacRules.Impersonates</c>). Disposing it leaves the connections open; disposing this client closes them
    /// under it.
    /// </summary>
    /// <param name="impersonation">Who to act as: one group at most (<see cref="Impersonation"/>).</param>
    /// <returns>The client.</returns>
    public KubernetesApi Impersonating(Impersonation impersonation)
    {
        ArgumentNullException.ThrowIfNull(impersonation);
        ObjectDisposedException.ThrowIf(_disposed, this);
        impersonation.Validate();
        return new KubernetesApi(this, Options with { Impersonate = impersonation }, _rateLimit);
    }

    /// <summary>
    /// A client with a rate limit of its own, or none, over this client's connections and credentials: for the requests
    /// that must not wait behind the others, an admission webhook's, which the API server gives a few seconds. The
    /// library's own leases and readiness checks have one already. Disposing it leaves the connections open; disposing
    /// this client closes them under it.
    /// </summary>
    /// <param name="limit">The limit; <see langword="null"/> for none, the API server's own priority and fairness alone.</param>
    /// <returns>The client.</returns>
    public KubernetesApi WithRateLimit(ClientRateLimit? limit)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        KubernetesApiOptions options = Options with { RateLimit = limit };
        return new KubernetesApi(this, options, BucketOf(options));
    }

    /// <summary>
    /// This client without its rate limit, for what loses more by waiting than the API server gains: a lease renewed late
    /// is a leadership lost. Its requests are few, at a steady pace.
    /// </summary>
    internal KubernetesApi Unthrottled() => _rateLimit is null ? this : With(static options => options with { RateLimit = null });

    /// <summary>A client over the same connections, for the library's own use, with some options changed: a shorter deadline, no retry.</summary>
    internal KubernetesApi With(Func<KubernetesApiOptions, KubernetesApiOptions> configure)
    {
        KubernetesApiOptions options = configure(Options);
        return new KubernetesApi(this, options, options.RateLimit == Options.RateLimit ? _rateLimit : BucketOf(options));
    }

    /// <summary>A client for the API server the options describe.</summary>
    /// <param name="options">The connection.</param>
    /// <returns>The client.</returns>
    public static KubernetesApi Connect(KubernetesApiOptions options) => new(options);

    /// <summary>A client of the pod's own cluster (<see cref="KubernetesApiOptions.InCluster"/>).</summary>
    /// <returns>The client.</returns>
    public static KubernetesApi InCluster() => new(KubernetesApiOptions.InCluster());

    /// <summary>A client of a kubeconfig context (<see cref="KubernetesApiOptions.FromKubeconfig"/>).</summary>
    /// <param name="context">The context; the current one when <see langword="null"/>.</param>
    /// <returns>The client.</returns>
    public static KubernetesApi FromKubeconfig(string? context = null) => new(KubernetesApiOptions.FromKubeconfig(context));

    /// <summary>A client by the one fallback rule: <c>KUBECONFIG</c>, else the pod's cluster, else <c>~/.kube/config</c> (<see cref="KubernetesApiOptions.FromEnvironment"/>).</summary>
    /// <returns>The client.</returns>
    public static KubernetesApi FromEnvironment() => new(KubernetesApiOptions.FromEnvironment());

    /// <inheritdoc/>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            StopInformers();
            if (_ownsConnections)
            {
                _connections.Dispose();
            }
        }
    }

    internal enum RequestKind
    {
        Read,
        Write,
        Stream,
    }

    /// <summary>
    /// The deadline of a request, on the client's clock (a test's manual clock included), cancelled as well when the
    /// caller's token is.
    /// </summary>
    internal sealed class Deadline : IDisposable
    {
        private readonly CancellationTokenSource _source;
        private readonly CancellationTokenRegistration _registration;
        private readonly CancellationToken _caller;

        public Deadline(TimeSpan timeout, TimeProvider time, CancellationToken caller)
        {
            _source = new CancellationTokenSource(timeout, time);
            _caller = caller;
            _registration = caller.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _source);
        }

        public CancellationToken Token => _source.Token;

        /// <summary>Whether the time ran out, rather than the caller gave up.</summary>
        public bool Passed => _source.IsCancellationRequested && !_caller.IsCancellationRequested;

        public void Dispose()
        {
            _registration.Dispose();
            _source.Dispose();
        }
    }

    /// <summary>A response, and the deadline that also bounds the reading of its body.</summary>
    internal readonly struct Response(HttpResponseMessage message, Deadline? deadline, CancellationToken token, int attempt) : IDisposable
    {
        public HttpResponseMessage Message { get; } = message;

        public CancellationToken Token { get; } = token;

        /// <summary>How many times the request had been tried before: what is left of its retries is for its body.</summary>
        public int Attempt { get; } = attempt;

        /// <summary>Whether the deadline passed, rather than the caller gave up.</summary>
        public bool TimedOut => deadline?.Passed == true;

        /// <summary>Ends the deadline; the message is the caller's from now on.</summary>
        public HttpResponseMessage Detach()
        {
            deadline?.Dispose();
            return Message;
        }

        public HttpStatusCode StatusCode => Message.StatusCode;

        public void Dispose()
        {
            Message.Dispose();
            deadline?.Dispose();
        }
    }

    /// <summary>
    /// Sends a request the client did not model: a subresource such as <c>nodes/{name}/proxy</c>, an aggregated API.
    /// The client adds its credentials, rate limit and deadline; the caller reads and disposes the response. The deadline
    /// covers the answer up to its headers: the reading of the body is the caller's to bound.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="path">The path and query, from the root of the API server: <c>/api/v1/nodes/node-1/proxy/stats/summary</c>.</param>
    /// <param name="content">The body, if any.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The response, whatever its status.</returns>
    /// <exception cref="ArgumentException">The path is not one: not from the root, or with a <c>..</c> in it.</exception>
    /// <exception cref="KubernetesTransportException">No answer came.</exception>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path[0] != '/')
        {
            throw new ArgumentException("The path starts at the root of the API server, with '/'.", nameof(path));
        }
        RequestUri.CheckPath(path, nameof(path));
        RequestKind kind = method == HttpMethod.Get || method == HttpMethod.Head ? RequestKind.Read : RequestKind.Write;
        Response response = await SendAsync(method, _server + path, content, kind, method.Method, "raw", cancellationToken).ConfigureAwait(false);
        return response.Detach();
    }

    /// <summary>What the API server answers on its <c>/readyz</c>, which any identity may read: in one try, throttled or not.</summary>
    internal async ValueTask<HttpStatusCode> ReadyzAsync(CancellationToken cancellationToken)
    {
        using Response response = await SendAsync(HttpMethod.Get, _server + "/readyz", null, RequestKind.Read, "GET", "raw", cancellationToken,
            retryThrottled: false).ConfigureAwait(false);
        return response.StatusCode;
    }

    /// <summary>What a list of one object of a resource is answered, everywhere, a 429 told rather than waited for.</summary>
    internal async ValueTask<HttpStatusCode> ListStatusAsync(string group, string version, string plural, CancellationToken cancellationToken)
    {
        using Response response = await SendAsync(HttpMethod.Get, _server + "/apis/" + group + "/" + version + "/" + plural + "?limit=1", null, RequestKind.Read,
            "list", plural, cancellationToken, retryThrottled: false).ConfigureAwait(false);
        return response.StatusCode;
    }

    /// <summary>
    /// Sends a request, with the retries its kind allows. <paramref name="verb"/> and <paramref name="resource"/> name it
    /// in metrics and in its span, <c>k8s patch widgets/status</c> (PLAN §4.6): bounded sets, never a name or a path.
    /// </summary>
    internal async ValueTask<Response> SendAsync(HttpMethod method, string uri, HttpContent? content, RequestKind kind, string verb,
        string resource, CancellationToken cancellationToken, string? accept = null, WebSocketUpgrade? upgrade = null, int attempt = 0,
        bool retryThrottled = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // One span for the call, retries included; HttpClient adds a span of its own under it for each attempt. No
        // listener, no span, and no name built.
        using Activity? activity = KubernetesTelemetry.ActivitySource.HasListeners()
            ? KubernetesTelemetry.ActivitySource.StartActivity("k8s " + verb + " " + resource, ActivityKind.Client)
            : null;
        if (activity is not null)
        {
            activity.SetTag("k8s.verb", verb);
            activity.SetTag("k8s.resource", resource);
            activity.SetTag("http.request.method", method.Method);
            activity.SetTag("server.address", Options.Server.Host);
        }
        try
        {
            Response response = await SendCoreAsync(method, uri, content, kind, resource, accept, upgrade, activity, attempt, retryThrottled, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("http.response.status_code", (int)response.StatusCode);
            if (activity is not null && (int)response.StatusCode >= 400)
            {
                activity.SetStatus(ActivityStatusCode.Error);
                activity.SetTag("error.type", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }
            return response;
        }
        catch (Exception exception) when (activity is not null)
        {
            // The type only: a message can carry what a span must not (invariant 10).
            activity.SetStatus(ActivityStatusCode.Error);
            activity.SetTag("error.type", exception is KubernetesTransportException { IsTimeout: true } ? "timeout" : exception.GetType().FullName);
            throw;
        }
    }

    private async ValueTask<Response> SendCoreAsync(HttpMethod method, string uri, HttpContent? content, RequestKind kind, string resource,
        string? accept, WebSocketUpgrade? upgrade, Activity? activity, int attempt, bool retryThrottled, CancellationToken cancellationToken)
    {
        bool tokenRefreshed = false;
        bool authoritiesRead = false;
        while (true)
        {
            if (attempt > 0)
            {
                activity?.SetTag("k8s.retries", attempt);
            }
            if (_rateLimit is not null && kind != RequestKind.Stream)
            {
                TimeSpan wait = _rateLimit.Reserve();
                if (KubernetesTelemetry.RateLimiterWait.Enabled)
                {
                    KubernetesTelemetry.RateLimiterWait.Record(wait.TotalSeconds, new TagList { { "k8s.resource", resource } });
                }
                if (wait > TimeSpan.Zero)
                {
                    _log.Debug($"{method} {resource} waits {wait.TotalMilliseconds:0} ms in the rate limiter.");
                    await _rateLimit.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
                }
            }

            // Ahead of the deadline: a credential plugin signs in at its own pace, and bounds itself.
            AccessToken bearer = Options.Token is null ? default : await CredentialAsync(method, resource, cancellationToken).ConfigureAwait(false);

            Deadline? deadline = null;
            CancellationToken token = cancellationToken;
            if (Options.RequestTimeout != Timeout.InfiniteTimeSpan)
            {
                deadline = new Deadline(Options.RequestTimeout, Options.TimeProvider, cancellationToken);
                token = deadline.Token;
            }

            // An upgrade to a WebSocket is an HTTP/1.1 request: HTTP/2 has no Upgrade header.
            var request = new HttpRequestMessage(method, uri)
            {
                Version = upgrade is null ? HttpVersion.Version20 : HttpVersion.Version11,
                VersionPolicy = upgrade is null ? HttpVersionPolicy.RequestVersionOrLower : HttpVersionPolicy.RequestVersionExact,
                Content = content,
            };
            long started = Stopwatch.GetTimestamp();
            HttpResponseMessage message;
            try
            {
                Authorize(request, bearer);
                AddHeaders(request, accept);
                upgrade?.AddHeaders(request.Headers);
                message = await _connections.Current.SendAsync(request, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (deadline?.Passed == true)
            {
                deadline.Dispose();
                Record(method, resource, "timeout", started);
                if (kind == RequestKind.Read && attempt < Options.ReadRetries)
                {
                    await RetryDelayAsync(attempt++, null, method, resource, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw new KubernetesTransportException($"{method} {resource} got no answer within {Options.RequestTimeout.TotalSeconds:0.###} s.",
                    exception, timeout: true, whileReading: false);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
            {
                deadline?.Dispose();
                Record(method, resource, "error", started);
                if (!authoritiesRead && exception is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                    && _connections.ReadAuthoritiesAgain(Options))
                {
                    // Refused before anything was sent, so a write goes again as well.
                    authoritiesRead = true;
                    _log.Information($"The API server's certificate was refused and {Options.AuthorityFile?.Path} has changed: connecting again with the authorities it holds now.");
                    continue;
                }
                if (kind == RequestKind.Read && attempt < Options.ReadRetries)
                {
                    _log.Debug($"{method} {resource} failed ({exception.Message}); trying again.");
                    await RetryDelayAsync(attempt++, null, method, resource, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw new KubernetesTransportException($"{method} {resource} got no answer: {exception.Message}", exception, timeout: false, whileReading: false);
            }
            catch
            {
                deadline?.Dispose();
                throw;
            }
            finally
            {
                // The content outlives the request message, which would dispose it: a retry sends it again.
                request.Content = null;
                request.Dispose();
            }

            int status = (int)message.StatusCode;
            Record(method, resource, status, started);
            if (status == 401 && Options.Token is { } source && !tokenRefreshed)
            {
                _log.Debug($"{method} {resource}: 401, the token is fetched again.");
                message.Dispose();
                deadline?.Dispose();
                source.Invalidate(bearer);
                tokenRefreshed = true;
                continue;
            }
            if (status == 429 && retryThrottled && attempt < Options.ReadRetries + 2)
            {
                TimeSpan? retryAfter = message.Headers.RetryAfter?.Delta;
                _log.Debug($"{method} {resource}: 429, trying again after {(retryAfter ?? TimeSpan.Zero).TotalMilliseconds:0} ms.");
                message.Dispose();
                deadline?.Dispose();
                await RetryDelayAsync(attempt++, retryAfter, method, resource, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (status >= 500 && kind == RequestKind.Read && attempt < Options.ReadRetries)
            {
                _log.Debug($"{method} {resource}: {status}, trying again.");
                message.Dispose();
                deadline?.Dispose();
                await RetryDelayAsync(attempt++, null, method, resource, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (kind == RequestKind.Stream)
            {
                // A stream is answered at once, and lasts: only its beginning has a deadline.
                deadline?.Dispose();
                return new Response(message, null, cancellationToken, attempt);
            }
            return new Response(message, deadline, token, attempt);
        }
    }

    private async ValueTask RetryDelayAsync(int attempt, TimeSpan? retryAfter, HttpMethod method, string resource, CancellationToken cancellationToken)
    {
        KubernetesTelemetry.RequestRetries.Add(1, new TagList { { "http.request.method", method.Method }, { "k8s.resource", resource } });
        TimeSpan delay = retryAfter is { } after && after > TimeSpan.Zero
            ? (after > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : after)
            : Backoff.Delay(attempt, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5));
        await Task.Delay(delay, Options.TimeProvider, cancellationToken).ConfigureAwait(false);
    }

    private static void Record(HttpMethod method, string resource, object status, long started)
    {
        if (KubernetesTelemetry.RequestDuration.Enabled)
        {
            KubernetesTelemetry.RequestDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new TagList
            {
                { "http.request.method", method.Method },
                { "k8s.resource", resource },
                { "http.response.status_code", status },
            });
        }
    }

    private async ValueTask<AccessToken> CredentialAsync(HttpMethod method, string resource, CancellationToken cancellationToken)
    {
        try
        {
            return await Options.Token!.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new KubernetesException($"{method} {resource} was not sent, for want of a credential: {exception.Message}", exception);
        }
    }

    private void Authorize(HttpRequestMessage request, AccessToken token)
    {
        if (Options.Token is null)
        {
            return;
        }
        AuthenticationHeaderValue? header;
        lock (_authorizationLock)
        {
            // One header object per token, reused for every request until the token rotates (PLAN ALLOC-10).
            if (!ReferenceEquals(_authorizationToken, token.Value))
            {
                _authorizationToken = token.Value;
                _authorization = new AuthenticationHeaderValue("Bearer", token.Value);
            }
            header = _authorization;
        }
        request.Headers.Authorization = header;
    }

    private void AddHeaders(HttpRequestMessage request, string? accept)
    {
        HttpRequestHeaders headers = request.Headers;
        if (_host is not null)
        {
            headers.Host = _host;
        }
        headers.TryAddWithoutValidation("Accept", accept ?? "application/json");
        headers.TryAddWithoutValidation("User-Agent", Options.UserAgent);
        if (Options.Impersonate is { } impersonation)
        {
            headers.TryAddWithoutValidation("Impersonate-User", impersonation.User);
            // One group and one value per extra field at most, checked when the client was built (SP-18).
            if (impersonation.Uid is { } uid)
            {
                headers.TryAddWithoutValidation("Impersonate-Uid", uid);
            }
            if (impersonation.Groups is [string group])
            {
                headers.TryAddWithoutValidation("Impersonate-Group", group);
            }
            if (impersonation.Extra is { } extra)
            {
                foreach (KeyValuePair<string, IReadOnlyList<string>> field in extra)
                {
                    if (field.Value is [string value])
                    {
                        headers.TryAddWithoutValidation("Impersonate-Extra-" + Uri.EscapeDataString(field.Key), value);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Sends a read and takes its whole body, both under the request's retries: a body cut short, or that stalls past
    /// the deadline, is an answer that did not come. <see langword="null"/> for a named object that does not exist.
    /// </summary>
    private async ValueTask<PooledBody?> FetchAsync(string uri, string verb, ResourceDescriptor descriptor, string? ns, string? name,
        string? subresource, string? accept, CancellationToken cancellationToken)
    {
        string resource = descriptor.Label(subresource);
        for (int attempt = 0; ; attempt++)
        {
            using Response response = await SendAsync(HttpMethod.Get, uri, null, RequestKind.Read, verb, resource, cancellationToken, accept,
                attempt: attempt).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && name is not null)
            {
                return null;
            }
            if (!response.Message.IsSuccessStatusCode)
            {
                throw await ErrorAsync(response, name is null ? "LIST" : "GET", Describe(descriptor, ns, name, subresource)).ConfigureAwait(false);
            }
            attempt = response.Attempt;
            try
            {
                return await ReadBodyAsync(response, response.Token).ConfigureAwait(false);
            }
            catch (KubernetesTransportException exception) when (attempt < Options.ReadRetries)
            {
                _log.Debug($"GET {resource}: {exception.Message} Trying again.");
            }
            await RetryDelayAsync(attempt, null, HttpMethod.Get, resource, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the whole body into a buffer rented from the pool.</summary>
    internal static async ValueTask<PooledBody> ReadBodyAsync(Response response, CancellationToken cancellationToken)
    {
        long? length = response.Message.Content.Headers.ContentLength;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length is > 0 and < int.MaxValue ? (int)length.Value : 16 * 1024);
        int count = 0;
        try
        {
            using Stream stream = await response.Message.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                if (count == buffer.Length)
                {
                    if (buffer.Length >= Array.MaxLength)
                    {
                        throw new KubernetesTransportException($"The answer ({(int)response.StatusCode}) is larger than an array holds, {Array.MaxLength} bytes.",
                            null, timeout: false, whileReading: true);
                    }
                    byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(2L * buffer.Length, Array.MaxLength));
                    buffer.AsSpan(0, count).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                int read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                count += read;
            }
            return new PooledBody(buffer, count);
        }
        catch (Exception exception)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // An answer cut short is a lost answer, and one that stalls past the deadline is late: neither is the
            // cancellation, or the stream error, that it looks like down there.
            if (exception is OperationCanceledException && response.TimedOut)
            {
                throw new KubernetesTransportException($"The answer began ({(int)response.StatusCode}) and did not end in time.", exception, timeout: true, whileReading: true);
            }
            if (exception is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
            {
                throw new KubernetesTransportException($"The answer ({(int)response.StatusCode}) was cut short: {exception.Message}", exception, timeout: false, whileReading: true);
            }
            throw;
        }
    }

    internal static async ValueTask<T> ReadAsync<T>(Response response) where T : ISimdJsonSerializable<T>
    {
        using PooledBody body = await ReadBodyAsync(response, response.Token).ConfigureAwait(false);
        return JsonCodec.Deserialize<T>(body.Span);
    }

    /// <summary>Throws the exception that describes a refused request, with the <c>Status</c> of its body.</summary>
    internal static async ValueTask<KubernetesApiException> ErrorAsync(Response response, string verb, string what)
    {
        V1Status? status = null;
        string detail;
        try
        {
            using PooledBody body = await ReadBodyAsync(response, response.Token).ConfigureAwait(false);
            if (JsonCodec.TryDeserialize(body.Span, out V1Status? decoded) && decoded?.Kind == "Status")
            {
                status = decoded;
                detail = decoded.Message ?? decoded.Reason ?? "";
            }
            else
            {
                detail = Encoding.UTF8.GetString(body.Span[..Math.Min(body.Span.Length, 512)]);
            }
        }
        catch (Exception exception) when (exception is KubernetesTransportException or OperationCanceledException)
        {
            detail = "(the body could not be read)";
        }
        int code = (int)response.StatusCode;
        return new KubernetesApiException($"{verb} {what}: {code} {status?.Reason ?? response.Message.ReasonPhrase}: {detail}", response.StatusCode, status);
    }

    /// <summary>A body read into a buffer rented from the pool.</summary>
    internal readonly struct PooledBody(byte[] buffer, int length) : IDisposable
    {
        public ReadOnlySpan<byte> Span => buffer.AsSpan(0, length);

        public ReadOnlyMemory<byte> Memory => buffer.AsMemory(0, length);

        public void Dispose() => ArrayPool<byte>.Shared.Return(buffer);
    }
}
