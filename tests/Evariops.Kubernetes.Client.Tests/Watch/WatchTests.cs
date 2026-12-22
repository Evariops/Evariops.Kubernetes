using System.Net;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Watch;

/// <summary>What the fake's watch adds to the contract: what a real server cannot be made to do on demand.</summary>
public sealed class WatchTests : IDisposable
{
    private readonly ManualTimeProvider _clock = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;

    public WatchTests()
    {
        _server = new FakeApiServer(_clock) { BookmarkInterval = TimeSpan.FromMinutes(1) };
        _api = _server.CreateClient(o => o with { RequestTimeout = Timeout.InfiniteTimeSpan });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static V1ConfigMap Map(string name, string value = "v")
        => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = "default" }, Data = new() { ["k"] = value } };

    private string Now => _server.ResourceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<WatchEvent<V1ConfigMap>> Next(IAsyncEnumerator<WatchEvent<V1ConfigMap>> events)
    {
        Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        return events.Current;
    }

    [Fact]
    public async Task Bookmarks_come_every_interval_and_carry_the_version()
    {
        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> events = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now }, Ct).GetAsyncEnumerator(Ct);
        Task<bool> first = events.MoveNextAsync().AsTask();
        await WaitForWatches(1);
        _server.Seed(Map("a"));
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(WatchEventType.Added, events.Current.Type);
        _clock.Advance(TimeSpan.FromMinutes(1));
        WatchEvent<V1ConfigMap> bookmark = await Next(events);
        Assert.Equal(WatchEventType.Bookmark, bookmark.Type);
        Assert.Null(bookmark.Object);
        Assert.Equal(Now, bookmark.ResourceVersion);
        Assert.False(bookmark.IsInitialEventsEnd);
    }

    [Fact]
    public async Task Without_bookmarks_asked_none_comes()
    {
        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> events = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now, AllowBookmarks = false }, Ct).GetAsyncEnumerator(Ct);
        Task<bool> first = events.MoveNextAsync().AsTask();
        await WaitForWatches(1);
        _server.SendBookmarks();
        _clock.Advance(TimeSpan.FromMinutes(5));
        _server.Seed(Map("a"));
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(WatchEventType.Added, events.Current.Type);
    }

    [Fact]
    public async Task A_watch_from_before_a_compaction_ends_with_gone()
    {
        string old = Now;
        _server.Seed(Map("a"));
        _server.Compact();
        var received = new List<WatchEvent<V1ConfigMap>>();
        await foreach (WatchEvent<V1ConfigMap> next in _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = old }, Ct))
        {
            received.Add(next);
        }
        WatchEvent<V1ConfigMap> error = Assert.Single(received);
        Assert.True(error.IsGone);
        Assert.Equal("Expired", error.Status?.Reason);
    }

    [Fact]
    public async Task A_watch_from_after_a_compaction_replays_what_followed()
    {
        _server.Seed(Map("a"));
        _server.Compact();
        string from = Now;
        _server.Seed(Map("b"));
        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> events = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = from }, Ct).GetAsyncEnumerator(Ct);
        WatchEvent<V1ConfigMap> replayed = await Next(events);
        Assert.Equal("b", replayed.Object?.Metadata?.Name);
    }

    [Fact]
    public async Task An_injected_error_and_a_clean_end_end_the_enumeration()
    {
        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> events = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now }, Ct).GetAsyncEnumerator(Ct);
        Task<bool> first = events.MoveNextAsync().AsTask();
        await WaitForWatches(1);
        _server.SendWatchError();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(events.Current.IsGone);
        Assert.False(await events.MoveNextAsync());

        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> again = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now }, Ct).GetAsyncEnumerator(Ct);
        Task<bool> end = again.MoveNextAsync().AsTask();
        await WaitForWatches(1);
        _server.CloseWatches();
        Assert.False(await end.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task A_dropped_connection_surfaces_as_an_io_error()
    {
        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> events = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now }, Ct).GetAsyncEnumerator(Ct);
        Task<bool> first = events.MoveNextAsync().AsTask();
        await WaitForWatches(1);
        _server.BreakWatches();
        await Assert.ThrowsAsync<KubernetesTransportException>(() => first.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task The_server_ends_a_watch_at_its_timeout_and_a_stopped_watch_is_released()
    {
        await using (IAsyncEnumerator<WatchEvent<V1ConfigMap>> events = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now, Timeout = TimeSpan.FromSeconds(30) }, Ct).GetAsyncEnumerator(Ct))
        {
            Task<bool> first = events.MoveNextAsync().AsTask();
            await WaitForWatches(1);
            _clock.Advance(TimeSpan.FromSeconds(30));
            Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }
        await WaitForWatches(0);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        IAsyncEnumerator<WatchEvent<V1ConfigMap>> stopped = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now }, stop.Token).GetAsyncEnumerator(stop.Token);
        Task<bool> pending = stopped.MoveNextAsync().AsTask();
        await WaitForWatches(1);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await stopped.DisposeAsync();
        await WaitForWatches(0);
    }

    [Fact]
    public async Task An_event_larger_than_the_read_buffer_is_read_whole()
    {
        string large = new('x', 300_000);
        await using IAsyncEnumerator<WatchEvent<V1ConfigMap>> events = _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { ResourceVersion = Now }, Ct).GetAsyncEnumerator(Ct);
        Task<bool> first = events.MoveNextAsync().AsTask();
        await WaitForWatches(1);
        _server.Seed(Map("big", large));
        _server.Seed(Map("small"));
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(large, events.Current.Object?.Data?["k"]);
        Assert.Equal("small", (await Next(events)).Object?.Metadata?.Name);
    }

    [Fact]
    public async Task A_streamed_list_needs_bookmarks()
    {
        KubernetesApiException refused = await Assert.ThrowsAsync<KubernetesApiException>(async () =>
        {
            await foreach (WatchEvent<V1ConfigMap> _ in _api.WatchAsync<V1ConfigMap>("default", new WatchOptions { SendInitialEvents = true, AllowBookmarks = false }, Ct))
            {
            }
        });
        Assert.True(refused.IsInvalid);
    }

    private async Task WaitForWatches(int count)
    {
        for (int i = 0; i < 500 && _server.ActiveWatches != count; i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.Equal(count, _server.ActiveWatches);
    }
}
