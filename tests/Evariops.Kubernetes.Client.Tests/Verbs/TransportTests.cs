using System.Net;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Verbs;

public sealed class TransportTests : IDisposable
{
    private readonly ManualTimeProvider _clock = new() { AutoAdvance = true };
    private readonly FakeApiServer _server;

    public TransportTests() => _server = new FakeApiServer(_clock);

    public void Dispose() => _server.Dispose();

    // The clock jumps to every timer as it is armed, a request's deadline included: the tests that are not about
    // deadlines give none.
    private KubernetesApi Client(Func<KubernetesApiOptions, KubernetesApiOptions>? configure = null)
        => _server.CreateClient(configure ?? (o => new KubernetesApiOptions { Server = o.Server, RequestTimeout = Timeout.InfiniteTimeSpan, TimeProvider = _clock }));

    private static V1ConfigMap ConfigMap(string name) => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = "default" } };

    [Fact]
    public async Task A_429_is_retried_after_its_retry_after_even_for_a_write()
    {
        using KubernetesApi api = Client();
        DateTimeOffset before = _clock.GetUtcNow();
        _server.Inject(FakeFault.Respond((HttpStatusCode)429, "POST", retryAfter: TimeSpan.FromSeconds(3)));
        await api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(_clock.GetUtcNow() - before >= TimeSpan.FromSeconds(3));
        Assert.Equal(1, _server.Count<V1ConfigMap>());
    }

    [Fact]
    public async Task A_lost_read_is_retried()
    {
        using KubernetesApi api = Client();
        _server.Seed(ConfigMap("a"));
        _server.Inject(FakeFault.LoseRequest("GET"));
        Assert.NotNull(await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_lost_write_is_not_retried()
    {
        using KubernetesApi api = Client();
        _server.Inject(FakeFault.LoseRequest("POST"));
        await Assert.ThrowsAsync<HttpRequestException>(async () => await api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, _server.Count<V1ConfigMap>());
    }

    [Fact]
    public async Task A_write_whose_response_is_lost_has_an_unknown_outcome()
    {
        using KubernetesApi api = Client();
        _server.Inject(FakeFault.LoseResponse("POST"));
        await Assert.ThrowsAsync<HttpRequestException>(async () => await api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, _server.Count<V1ConfigMap>());
    }

    [Fact]
    public async Task A_server_error_is_retried_for_a_read_and_reported_for_a_write()
    {
        using KubernetesApi api = Client();
        _server.Seed(ConfigMap("a"));
        _server.Inject(FakeFault.Respond(HttpStatusCode.InternalServerError, "GET"));
        Assert.NotNull(await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken));

        _server.Inject(FakeFault.Respond(HttpStatusCode.ServiceUnavailable, "PATCH"));
        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () => await api.PatchAsync<V1ConfigMap>("default", "a",
            KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"v"}}"""), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [Fact]
    public async Task A_401_invalidates_the_token_and_tries_once_more()
    {
        var token = new CountingTokenSource();
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, Token = token, RequestTimeout = Timeout.InfiniteTimeSpan, TimeProvider = _clock });
        _server.Seed(ConfigMap("a"));
        _server.Inject(FakeFault.Respond(HttpStatusCode.Unauthorized, "GET"));
        Assert.NotNull(await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken));
        Assert.Equal(1, token.Invalidations);
        Assert.Equal(2, token.Requests);
    }

    [Fact]
    public async Task A_request_that_hangs_ends_at_its_deadline()
    {
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, RequestTimeout = TimeSpan.FromSeconds(5), TimeProvider = _clock });
        DateTimeOffset before = _clock.GetUtcNow();
        _server.Inject(FakeFault.Hang("POST"));
        await Assert.ThrowsAsync<TimeoutException>(async () => await api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(5), _clock.GetUtcNow() - before);
    }

    [Fact]
    public async Task The_rate_limiter_spaces_requests_beyond_the_burst()
    {
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, RateLimit = new ClientRateLimit(2, 2), RequestTimeout = Timeout.InfiniteTimeSpan, TimeProvider = _clock });
        DateTimeOffset before = _clock.GetUtcNow();
        for (int i = 0; i < 6; i++)
        {
            await api.GetAsync<V1ConfigMap>("default", "missing", TestContext.Current.CancellationToken);
        }
        // Two go at once, the four others at 2 per second.
        Assert.Equal(TimeSpan.FromSeconds(2), _clock.GetUtcNow() - before);
    }

    private sealed class CountingTokenSource : IAccessTokenSource
    {
        public int Requests { get; private set; }

        public int Invalidations { get; private set; }

        public ValueTask<AccessToken> GetTokenAsync(CancellationToken cancellationToken)
        {
            Requests++;
            return new(new AccessToken("token-" + Invalidations, null));
        }

        public void Invalidate() => Invalidations++;
    }
}
