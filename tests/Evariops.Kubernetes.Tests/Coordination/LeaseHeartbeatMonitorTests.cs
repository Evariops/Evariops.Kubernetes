using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

/// <summary>The heartbeat leases and their monitor, under a manual clock (PLAN L3).</summary>
public sealed class LeaseHeartbeatMonitorTests : IAsyncDisposable
{
    private const string Ns = "agents";
    private const string Selector = "tests.evariops.io/heartbeat=node";
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(40);
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _agents;
    private readonly KubernetesApi _api;
    private readonly LeaseHeartbeatMonitor _monitor;
    private readonly LeaseHeartbeat _alive;
    private readonly LeaseHeartbeat _dying;

    public LeaseHeartbeatMonitorTests()
    {
        _server = new FakeApiServer(_time) { BookmarkInterval = null };
        _agents = _server.CreateClient(o => o with { ReadRetries = 0 });
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
        _alive = Beat("alive");
        _dying = Beat("dying");
        _monitor = new LeaseHeartbeatMonitor(_api, Ns, Selector);
    }

    public async ValueTask DisposeAsync()
    {
        await _monitor.DisposeAsync();
        _agents.Dispose();
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LeaseHeartbeat Beat(string node) => new(_agents, new LeaseHeartbeatOptions
    {
        Namespace = Ns,
        LeaseName = node,
        Holder = "agent-of-" + node,
        Labels = new Dictionary<string, string> { ["tests.evariops.io/heartbeat"] = "node" },
    });

    /// <summary>A renewal, seen by the monitor.</summary>
    private async Task BeatAsync(LeaseHeartbeat heartbeat)
    {
        Assert.True(await heartbeat.BeatAsync(Ct));
        DateTimeOffset renewed = _server.Get<V1Lease>(Ns, heartbeat.Options.LeaseName)!.Spec!.RenewTime!.Value.Value;
        await UntilAsync(() => _monitor.RenewalOf(heartbeat.Options.LeaseName) == renewed);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(5, Ct);
        }
        Assert.True(condition());
    }

    private async Task StartAsync()
    {
        await _monitor.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        for (int i = 0; i < 2; i++)
        {
            // The first creates the lease, which vouches for nothing; the second renews it.
            await BeatAsync(_alive);
            await BeatAsync(_dying);
        }
    }

    [Fact]
    public async Task A_node_vouches_while_its_lease_changes()
    {
        await _monitor.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await BeatAsync(_alive);
        Assert.False(_monitor.Vouches("alive", MaxAge));
        Assert.Null(_monitor.SilenceOf("alive"));
        await BeatAsync(_alive);
        await BeatAsync(_dying);
        await BeatAsync(_dying);
        Assert.True(_monitor.IsWatching);

        for (int i = 1; i <= 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await BeatAsync(_alive);
            Assert.True(_monitor.Vouches("alive", MaxAge));
            // The renewal of the one is what tells the silence of the other, to the second.
            Assert.Equal(TimeSpan.FromSeconds(10 * i), _monitor.SilenceOf("dying"));
            Assert.Equal(i <= 4, _monitor.Vouches("dying", MaxAge));
        }
        Assert.Null(_monitor.SilenceOf("unknown"));
        Assert.False(_monitor.Vouches("unknown", MaxAge));
    }

    // Ten minutes without an API server, and every node looked dead: a failover of the whole cluster, for nothing.
    [Fact]
    public async Task The_time_the_monitor_does_not_watch_is_nobodys_silence()
    {
        await StartAsync();
        _time.Advance(TimeSpan.FromSeconds(10));
        await BeatAsync(_alive);
        Assert.Equal(TimeSpan.FromSeconds(10), _monitor.SilenceOf("dying"));

        for (int i = 0; i < 100; i++)
        {
            _server.Inject(FakeFault.LoseRequest("GET", "leases"));
        }
        _server.BreakWatches();
        await UntilAsync(() => !_monitor.IsWatching);
        for (int i = 0; i < 60; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(2, Ct);
        }
        Assert.False(_monitor.IsWatching);
        Assert.Equal(TimeSpan.FromSeconds(10), _monitor.SilenceOf("dying"));
        Assert.True(_monitor.Vouches("alive", MaxAge));
        Assert.True(_monitor.Vouches("dying", MaxAge));

        // Back: the silence goes on from where it was, and the one that died meanwhile is found out.
        _server.ClearFaults();
        for (int i = 0; i < 200 && !_monitor.IsWatching; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5, Ct);
        }
        Assert.True(_monitor.IsWatching);
        for (int i = 0; i < 5; i++)
        {
            await BeatAsync(_alive);
            _time.Advance(TimeSpan.FromSeconds(10));
        }
        await BeatAsync(_alive);
        Assert.True(_monitor.Vouches("alive", MaxAge));
        Assert.False(_monitor.Vouches("dying", MaxAge));
    }

    // A connection dead without a word: nothing is heard, and nothing is known, until the pings find it out.
    [Fact]
    public async Task Nothing_heard_from_the_watch_is_known_for_a_silence_only_after_the_pings()
    {
        await StartAsync();

        _time.Advance(TimeSpan.FromSeconds(44));
        Assert.Equal(TimeSpan.Zero, _monitor.SilenceOf("dying"));
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(TimeSpan.FromSeconds(30), _monitor.SilenceOf("dying"));

        // A bookmark is enough.
        _server.SendBookmarks();
        await UntilAsync(() => _monitor.SilenceOf("dying") == TimeSpan.FromSeconds(75));
        Assert.NotNull(_monitor.LastObservedAt);
    }

    [Fact]
    public async Task A_renewal_refused_is_said_once_and_a_renewal_that_fails_is_tried_again()
    {
        var log = new CapturedLog();
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, ReadRetries = 0, Log = log });
        var heartbeat = new LeaseHeartbeat(api, new LeaseHeartbeatOptions { Namespace = Ns, LeaseName = "refused", Holder = "agent" });
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Forbidden, "PATCH", "leases"));
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Forbidden, "PATCH", "leases"));
        Assert.False(await heartbeat.BeatAsync(Ct));
        Assert.False(await heartbeat.BeatAsync(Ct));
        Assert.Equal(1, log.Count(KubernetesLogLevel.Warning));
        Assert.True(await heartbeat.BeatAsync(Ct));
        Assert.Equal("agent", _server.Get<V1Lease>(Ns, "refused")!.Spec!.HolderIdentity);
    }
}
