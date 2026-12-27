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
        await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, _server.Count<V1ConfigMap>());
    }

    [Fact]
    public async Task A_write_whose_response_is_lost_has_an_unknown_outcome()
    {
        using KubernetesApi api = Client();
        _server.Inject(FakeFault.LoseResponse("POST"));
        await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken));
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
        KubernetesTransportException exception = await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.CreateAsync(ConfigMap("a"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(exception.IsTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), _clock.GetUtcNow() - before);
    }

    // The API server of a cluster under stress takes the connection and says nothing: the watch asked for would never begin.
    [Fact]
    public async Task A_watch_that_is_not_answered_is_a_timeout_and_one_that_is_lasts()
    {
        // The system's clock on both sides: the test's would pass the end the API server gives a watch.
        using var server = new FakeApiServer(TimeProvider.System);
        using KubernetesApi api = server.CreateClient(o => new KubernetesApiOptions { Server = o.Server, RequestTimeout = TimeSpan.FromMilliseconds(100) });
        server.Inject(FakeFault.Hang("GET"));
        KubernetesTransportException exception = await Assert.ThrowsAsync<KubernetesTransportException>(async () =>
        {
            await foreach (WatchEvent<V1ConfigMap> _ in api.WatchAsync<V1ConfigMap>("default", cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });
        Assert.True(exception.IsTimeout);

        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> watch = api.WatchAsync<V1ConfigMap>("default", cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        ValueTask<bool> next = watch.MoveNextAsync();
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.False(next.IsCompleted);
        server.Seed(ConfigMap("a"));
        Assert.True(await next);
        Assert.Equal("a", watch.Current.Object!.Metadata!.Name);
    }

    [Fact]
    public async Task A_read_whose_body_is_cut_short_is_retried()
    {
        using KubernetesApi api = Client();
        _server.Seed(ConfigMap("a"));
        _server.Inject(FakeFault.CutResponse("GET"));
        Assert.Equal("a", (await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken))!.Metadata!.Name);
        _server.Inject(FakeFault.CutResponse("GET"));
        Assert.Single((await api.ListAllAsync<V1ConfigMap>("default", cancellationToken: TestContext.Current.CancellationToken)).Items);
        _server.Inject(FakeFault.CutResponse("GET"));
        Assert.NotNull(await api.GetMetadataAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_body_that_stalls_is_a_timeout_and_never_a_cancellation()
    {
        // The system's clock: the test's would pass the deadline before the request left.
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, RequestTimeout = TimeSpan.FromMilliseconds(200), ReadRetries = 1, TimeProvider = TimeProvider.System });
        _server.Seed(ConfigMap("a"));
        _server.Inject(FakeFault.StallResponse("GET"));
        _server.Inject(FakeFault.StallResponse("GET"));
        KubernetesTransportException read = await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken));
        Assert.True(read.IsTimeout);
        Assert.Equal(2, _server.Accesses.Count);

        _server.Inject(FakeFault.StallResponse("POST"));
        KubernetesTransportException write = await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.CreateAsync(ConfigMap("b"), cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(write.IsTimeout);
        Assert.Equal(2, _server.Count<V1ConfigMap>()); // it had landed
    }

    [Fact]
    public async Task The_retries_of_a_read_are_counted_once_for_its_status_and_its_body()
    {
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, RequestTimeout = Timeout.InfiniteTimeSpan, ReadRetries = 3, TimeProvider = _clock });
        _server.Seed(ConfigMap("a"));
        for (int i = 0; i < 8; i++)
        {
            _server.Inject(i % 2 == 0 ? FakeFault.CutResponse("GET") : FakeFault.Respond(HttpStatusCode.InternalServerError, "GET"));
        }
        await Assert.ThrowsAnyAsync<KubernetesException>(async () => await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken));
        Assert.Equal(4, _server.Accesses.Count);
    }

    [Fact]
    public async Task What_the_caller_cancels_is_a_cancellation()
    {
        using KubernetesApi api = _server.CreateClient(o => new KubernetesApiOptions { Server = o.Server });
        _server.Seed(ConfigMap("a"));
        foreach (FakeFault fault in new[] { FakeFault.Hang("GET"), FakeFault.StallResponse("GET") })
        {
            _server.Inject(fault);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            Task<V1ConfigMap?> read = api.GetAsync<V1ConfigMap>("default", "a", stop.Token).AsTask();
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
    }

    [Fact]
    public async Task A_credential_that_does_not_come_is_a_kubernetes_exception_that_says_so()
    {
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, Token = new FileTokenSource("/nowhere/token"), RequestTimeout = Timeout.InfiniteTimeSpan, TimeProvider = _clock });
        KubernetesException exception = await Assert.ThrowsAsync<KubernetesException>(async () => await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken));
        Assert.Contains("for want of a credential", exception.Message, StringComparison.Ordinal);
        Assert.Empty(_server.Accesses);
    }

    [Fact]
    public async Task An_eviction_a_budget_blocks_answers_at_once()
    {
        using KubernetesApi api = Client();
        DateTimeOffset before = _clock.GetUtcNow();
        _server.Inject(FakeFault.Respond((HttpStatusCode)429, "POST", retryAfter: TimeSpan.FromSeconds(3)));
        Assert.Equal(EvictionResult.Blocked, await api.EvictAsync("default", "p", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(before, _clock.GetUtcNow());
    }

    [Fact]
    public async Task A_client_with_its_own_rate_limit_does_not_wait_behind_the_other()
    {
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, RateLimit = new ClientRateLimit(1, 1), RequestTimeout = Timeout.InfiniteTimeSpan, TimeProvider = _clock });
        DateTimeOffset before = _clock.GetUtcNow();
        using KubernetesApi unlimited = api.WithRateLimit(null);
        for (int i = 0; i < 20; i++)
        {
            await unlimited.GetAsync<V1ConfigMap>("default", "missing", TestContext.Current.CancellationToken);
        }
        Assert.Equal(before, _clock.GetUtcNow());
        await api.GetAsync<V1ConfigMap>("default", "missing", TestContext.Current.CancellationToken);
        await api.GetAsync<V1ConfigMap>("default", "missing", TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromSeconds(1), _clock.GetUtcNow() - before);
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

    // A cancelled request never leaves: it kept its token, and those after it waited for requests nobody sent.
    [Fact]
    public async Task A_request_cancelled_in_the_rate_limiter_gives_its_token_back()
    {
        var clock = new ManualTimeProvider();
        using KubernetesApi api = Client(o => new KubernetesApiOptions { Server = o.Server, RateLimit = new ClientRateLimit(20, 1), RequestTimeout = Timeout.InfiniteTimeSpan, TimeProvider = clock });
        await api.GetAsync<V1ConfigMap>("default", "missing", TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        Task[] waiting = [.. Enumerable.Range(0, 100).Select(_ => api.GetAsync<V1ConfigMap>("default", "missing", cancelled.Token).AsTask())];
        await cancelled.CancelAsync();
        foreach (Task request in waiting)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }

        Task next = api.GetAsync<V1ConfigMap>("default", "missing", TestContext.Current.CancellationToken).AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(50));

        await next.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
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

        public void Invalidate(AccessToken refused)
        {
            Assert.Equal("token-" + Invalidations, refused.Value);
            Invalidations++;
        }
    }
}
