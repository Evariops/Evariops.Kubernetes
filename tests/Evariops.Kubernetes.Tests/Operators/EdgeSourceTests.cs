using System.Collections.Concurrent;
using System.Diagnostics;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The sources of wakes, the relay of changes, the trace stamp and the fire-and-forget dispatch (PLAN L5).</summary>
public sealed class EdgeSourceTests : IDisposable
{
    private const string Stamp = "tests.evariops.io/traceparent";

    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly KubernetesApi _api;

    public EdgeSourceTests() => _api = _server.CreateClient();

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static V1ConfigMap Map(string name, string owner, Dictionary<string, string>? data = null, string? stamp = null) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = name,
            Namespace = "shop",
            Labels = new Dictionary<string, string> { ["owner"] = owner },
            Annotations = stamp is null ? null : new Dictionary<string, string> { [Stamp] = stamp },
        },
        Data = data,
    };

    /// <summary>A map wakes its owner, named by its label; only a change of its data matters.</summary>
    private static void OwnerOf(V1ConfigMap map, List<string> keys) => keys.Add(map.Metadata!.Labels!["owner"]);

    private static bool DataChanged(in ResourceChange<V1ConfigMap> change)
        => change.Kind != ResourceChangeKind.Updated || !Equals(change.Previous!.Data?.GetValueOrDefault("v"), change.Current.Data?.GetValueOrDefault("v"))
            || change.Previous.Metadata!.Labels!["owner"] != change.Current.Metadata!.Labels!["owner"];

    [Fact]
    public async Task A_cache_wakes_the_keys_of_what_changed_before_and_after_and_not_its_filtered_changes()
    {
        var wakes = new ConcurrentQueue<(string Key, EdgeCause Cause, ActivityContext Context)>();
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "shop" });
        await informer.WaitForSyncAsync(Ct);
        using IDisposable subscription = new CacheEdgeSource<V1ConfigMap, string>(informer, OwnerOf, DataChanged, Stamp)
            .Subscribe((key, cause, context) => wakes.Enqueue((key, cause, context)));

        V1ConfigMap map = await _api.CreateAsync(Map("m", "alpha", new() { ["v"] = "1" }), cancellationToken: Ct);
        await Wait.Until(() => wakes.Count == 1);
        // A change the filter does not read: no wake.
        map.Metadata!.Annotations = new Dictionary<string, string> { ["noise"] = "1" };
        map = await _api.ReplaceAsync(map, cancellationToken: Ct);
        // Moved to another owner: both wake, once each.
        map.Metadata!.Labels!["owner"] = "beta";
        map = await _api.ReplaceAsync(map, cancellationToken: Ct);
        await Wait.Until(() => wakes.Count == 3);
        await _api.DeleteAsync<V1ConfigMap>("shop", "m", cancellationToken: Ct);
        await Wait.Until(() => wakes.Count == 4);

        Assert.Equal(["alpha", "alpha", "beta", "beta"], wakes.Select(w => w.Key));
        Assert.All(wakes, w => Assert.Equal(EdgeCause.Changed, w.Cause));
        Assert.All(wakes, w => Assert.Equal(default, w.Context));
    }

    // The volumes on a node: many keys for one object, most of them named before and after.
    [Theory]
    [InlineData(10)]
    [InlineData(1_000)]
    public async Task A_key_named_before_and_after_wakes_once_wherever_it_is(int count)
    {
        var wakes = new ConcurrentQueue<string>();
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "shop" });
        await informer.WaitForSyncAsync(Ct);
        using IDisposable subscription = new CacheEdgeSource<V1ConfigMap, string>(informer, static (map, keys) => keys.AddRange(map.Data!.Values))
            .Subscribe((key, _, _) => wakes.Enqueue(key));
        static Dictionary<string, string> Named(IEnumerable<int> volumes) => volumes.Select((v, i) => (v, i)).ToDictionary(p => p.i.ToString("D5", null), p => "v" + p.v);
        async Task<string[]> WakesOf(V1ConfigMap map, int expected)
        {
            wakes.Clear();
            await _api.ReplaceAsync(map, cancellationToken: Ct);
            await Wait.Until(() => wakes.Count >= expected);
            return [.. wakes.Order(StringComparer.Ordinal)];
        }

        V1ConfigMap map = await _api.CreateAsync(Map("m", "alpha", Named(Enumerable.Range(0, count))), cancellationToken: Ct);
        await Wait.Until(() => wakes.Count == count);
        string[] all = [.. Enumerable.Range(0, count).Select(i => "v" + i).Order(StringComparer.Ordinal)];
        map.Metadata!.ResourceVersion = null;

        map.Metadata.Labels!["touched"] = "1";
        string[] woken = await WakesOf(map, count);
        Assert.Equal(all, woken);
        // The first gone: every other one place sooner. Then all the other way round, and a new one.
        map.Data = Named(Enumerable.Range(1, count - 1));
        woken = await WakesOf(map, count);
        Assert.Equal(all, woken);
        map.Data = Named(Enumerable.Range(1, count).Reverse());
        woken = await WakesOf(map, count);
        Assert.Equal(all.Where(v => v != "v0").Append("v" + count).Order(StringComparer.Ordinal), woken);
    }

    // A wake that throws is isolated by the informer; what the source keeps between changes must not survive it.
    [Fact]
    public async Task A_wake_that_throws_leaves_nothing_the_next_change_would_read_as_its_own()
    {
        var wakes = new ConcurrentQueue<string>();
        int thrown = 0;
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "shop" });
        await informer.WaitForSyncAsync(Ct);
        using IDisposable subscription = new CacheEdgeSource<V1ConfigMap, string>(informer, static (map, keys) => keys.AddRange(map.Data!.Values))
            .Subscribe((key, _, _) =>
            {
                if (key == "x" && Interlocked.Exchange(ref thrown, 1) == 0)
                {
                    throw new InvalidOperationException("a wake that fails");
                }
                wakes.Enqueue(key);
            });
        static Dictionary<string, string> Named(IEnumerable<string> keys) => keys.Select((k, i) => (k, i)).ToDictionary(p => p.i.ToString("D3", null), p => p.k);
        string[] a = [.. Enumerable.Range(0, 20).Select(i => "a" + i)];
        string[] b = [.. Enumerable.Range(0, 20).Select(i => "b" + i)];
        V1ConfigMap first = await _api.CreateAsync(Map("first", "alpha", Named(a)), cancellationToken: Ct);
        V1ConfigMap second = await _api.CreateAsync(Map("second", "beta", Named(b)), cancellationToken: Ct);
        await Wait.Until(() => wakes.Count == 40);

        // More keys than a scan: the source names those of before in a set, and the wake of x throws on the way.
        first.Data = Named([.. a.Skip(1), "x"]);
        first.Metadata!.ResourceVersion = null;
        await _api.ReplaceAsync(first, cancellationToken: Ct);
        await Wait.Until(() => Volatile.Read(ref thrown) == 1);
        wakes.Clear();

        // Another object: its own keys of before are named, not the first's.
        second.Data = Named([.. b.Skip(1), "a5"]);
        second.Metadata!.ResourceVersion = null;
        await _api.ReplaceAsync(second, cancellationToken: Ct);
        await Wait.Until(() => wakes.Count >= 21);
        Assert.Equal([.. b.Append("a5").Order(StringComparer.Ordinal)], wakes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_new_stamp_wakes_its_keys_in_its_context_once()
    {
        var wakes = new ConcurrentQueue<(string Key, ActivityContext Context)>();
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "shop" });
        await informer.WaitForSyncAsync(Ct);
        using IDisposable subscription = new CacheEdgeSource<V1ConfigMap, string>(informer, OwnerOf, traceAnnotation: Stamp)
            .Subscribe((key, _, context) => wakes.Enqueue((key, context)));
        var operation = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);

        V1ConfigMap map = await _api.CreateAsync(Map("m", "alpha", stamp: TraceStamp.Format(operation)), cancellationToken: Ct);
        map.Data = new Dictionary<string, string> { ["v"] = "2" };
        await _api.ReplaceAsync(map, cancellationToken: Ct);
        await Wait.Until(() => wakes.Count == 2);

        Assert.Equal((operation.TraceId, operation.SpanId, true), (wakes.First().Context.TraceId, wakes.First().Context.SpanId, wakes.First().Context.IsRemote));
        // The same stamp again: not that operation's change.
        Assert.Equal(default, wakes.Last().Context);
    }

    [Fact]
    public void A_resync_wakes_every_key_at_its_period()
    {
        var time = new ManualTimeProvider();
        var wakes = new List<(string Key, EdgeCause Cause)>();
        using IDisposable subscription = new ResyncEdgeSource<string>(keys => keys.AddRange(["a", "b"]), TimeSpan.FromSeconds(30), time)
            .Subscribe((key, cause, _) => wakes.Add((key, cause)));

        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(wakes);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([("a", EdgeCause.Resync), ("b", EdgeCause.Resync)], wakes);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(4, wakes.Count);
    }

    // On a timer's thread, an exception ends the process.
    [Fact]
    public void A_resync_that_fails_is_logged_and_the_next_one_runs()
    {
        var time = new ManualTimeProvider();
        var log = new CapturedLog();
        var wakes = new List<string>();
        int calls = 0;
        using IDisposable subscription = new ResyncEdgeSource<string>(keys =>
        {
            if (++calls == 1)
            {
                throw new InvalidOperationException("the cache is not there yet");
            }
            keys.Add("a");
        }, TimeSpan.FromSeconds(30), time, log).Subscribe((key, _, _) => wakes.Add(key));

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, log.Count(KubernetesLogLevel.Error));
        Assert.Empty(wakes);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(["a"], wakes);
    }

    [Fact]
    public async Task A_resync_slower_than_its_period_does_not_pile_up()
    {
        using var release = new SemaphoreSlim(0);
        int entered = 0;
        using IDisposable subscription = new ResyncEdgeSource<string>(_ =>
        {
            Interlocked.Increment(ref entered);
            release.Wait(Ct);
        }, TimeSpan.FromMilliseconds(5)).Subscribe((_, _, _) => { });

        await Wait.Until(() => Volatile.Read(ref entered) == 1);
        await Task.Delay(100, Ct);
        Assert.Equal(1, Volatile.Read(ref entered));
        release.Release(int.MaxValue / 2);
        // The next period is its own: nothing was queued behind the slow one.
        await Wait.Until(() => Volatile.Read(ref entered) > 1);
    }

    [Fact]
    public async Task A_relay_serves_its_subscribers_in_order_off_the_watch_and_a_thrower_alone_is_lost()
    {
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "shop" });
        await informer.WaitForSyncAsync(Ct);
        var errors = new ConcurrentQueue<Exception>();
        await using var relay = new ChangeRelay<V1ConfigMap>(informer, errors.Enqueue);
        using var slow = new SemaphoreSlim(0);
        var seen = new ConcurrentQueue<string>();
        using IDisposable thrower = relay.Subscribe((in ResourceChange<V1ConfigMap> _) => throw new InvalidOperationException("broken"));
        using IDisposable waiting = relay.Subscribe((in ResourceChange<V1ConfigMap> change) =>
        {
            slow.Wait(Ct);
            seen.Enqueue(change.Key.Name);
        });
        var direct = new ConcurrentQueue<string>();
        using IDisposable fast = informer.Subscribe((in ResourceChange<V1ConfigMap> change) => direct.Enqueue(change.Key.Name));

        for (int i = 0; i < 3; i++)
        {
            await _api.CreateAsync(Map("m" + i, "alpha"), cancellationToken: Ct);
        }
        // The slow subscriber holds the relay, not the watch.
        await Wait.Until(() => direct.Count == 3);
        Assert.Empty(seen);
        slow.Release(3);
        await Wait.Until(() => seen.Count == 3);

        Assert.Equal(["m0", "m1", "m2"], seen);
        Assert.Equal(3, errors.Count);
    }

    // Pending threw: the channel of a single reader does not count.
    [Fact]
    public async Task What_a_slow_subscriber_has_not_had_is_pending()
    {
        await using ResourceInformer<V1ConfigMap> informer = _api.Informer<V1ConfigMap>(new InformerOptions { Namespace = "shop" });
        await informer.WaitForSyncAsync(Ct);
        await using var relay = new ChangeRelay<V1ConfigMap>(informer);
        using var slow = new SemaphoreSlim(0);
        using IDisposable waiting = relay.Subscribe((in ResourceChange<V1ConfigMap> _) => slow.Wait(Ct));
        try
        {
            Assert.Equal(0, relay.Pending);
            for (int i = 0; i < 3; i++)
            {
                await _api.CreateAsync(Map("m" + i, "alpha"), cancellationToken: Ct);
            }
            await Wait.Until(() => relay.Pending == 3);
            slow.Release();
            await Wait.Until(() => relay.Pending == 2);
        }
        finally
        {
            slow.Release(3);
        }
        await Wait.Until(() => relay.Pending == 0);
    }

    [Fact]
    public void A_stamp_is_written_in_a_recorded_operation_cleared_outside_and_read_back()
    {
        using var source = new ActivitySource("stamp-tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "stamp-tests",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var metadata = new V1ObjectMeta { Name = "m" };

        using (Activity operation = source.StartActivity("operation")!)
        {
            TraceStamp.Stamp(metadata, Stamp);
            ActivityContext read = TraceStamp.Read(metadata, Stamp);
            Assert.Equal((operation.TraceId, operation.SpanId, ActivityTraceFlags.Recorded), (read.TraceId, read.SpanId, read.TraceFlags));
        }
        TraceStamp.Stamp(metadata, Stamp);
        Assert.False(metadata.Annotations!.ContainsKey(Stamp));

        Assert.Equal(default, TraceStamp.Parse("not a traceparent"));
        Assert.Equal(default, TraceStamp.Read(null, Stamp));
        // An unsampled stamp is read as recorded: the operation it parents does not vanish with its reader.
        Assert.Equal(ActivityTraceFlags.Recorded, TraceStamp.Parse("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00").TraceFlags);
    }

    [Fact]
    public async Task A_work_dispatched_twice_runs_once_and_its_failure_is_told_its_stop_is_not()
    {
        var errors = new ConcurrentQueue<(string Key, Exception Error)>();
        var dispatch = new FireAndForget<string>((key, error) => errors.Enqueue((key, error)));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int runs = 0;

        Assert.True(dispatch.TryDispatch("drain", async _ =>
        {
            Interlocked.Increment(ref runs);
            await release.Task;
            throw new InvalidOperationException("the node is gone");
        }, Ct));
        Assert.False(dispatch.TryDispatch("drain", _ => Task.CompletedTask, Ct));
        Assert.True(dispatch.IsInFlight("drain"));
        release.SetResult();
        await dispatch.WhenIdleAsync();

        Assert.Equal(1, runs);
        Assert.Equal("drain", Assert.Single(errors).Key);
        Assert.False(dispatch.IsInFlight("drain"));

        using var stop = new CancellationTokenSource();
        Assert.True(dispatch.TryDispatch("restart", ct => Task.Delay(Timeout.Infinite, ct), stop.Token));
        await stop.CancelAsync();
        await dispatch.WhenIdleAsync();
        Assert.Single(errors);
    }
}
