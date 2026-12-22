using System.Collections.Concurrent;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

/// <summary>A loop that runs only where this process leads (PLAN L5).</summary>
public sealed class LeaderGatedServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Sweeper(ILeadership? leadership, TimeProvider? time = null, bool returnAtOnce = false) : LeaderGatedService("Sweeper", leadership, time)
    {
        public ConcurrentQueue<LeadershipTerm?> Terms { get; } = new();

        public ConcurrentQueue<LeadershipTerm?> Ended { get; } = new();

        protected override async Task RunLeadingAsync(LeaderScope scope, CancellationToken leading)
        {
            Terms.Enqueue(scope.Term);
            scope.Beat();
            try
            {
                if (!returnAtOnce)
                {
                    await Task.Delay(Timeout.Infinite, leading);
                }
            }
            finally
            {
                Ended.Enqueue(scope.Term);
            }
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.True(condition());
    }

    [Fact]
    public async Task The_loop_runs_under_each_leadership_and_stops_when_it_ends()
    {
        var leadership = new FakeLeadership();
        var sweeper = new Sweeper(leadership);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = sweeper.RunAsync(stop.Token);
        await Task.Delay(50, Ct);
        Assert.Empty(sweeper.Terms);

        LeadershipTerm first = leadership.Grant();
        await WaitUntil(() => sweeper.Terms.Count == 1);
        Assert.NotNull(sweeper.Scope);
        leadership.Revoke();
        await WaitUntil(() => sweeper.Ended.Count == 1 && sweeper.Scope is null);
        LeadershipTerm second = leadership.Grant();
        await WaitUntil(() => sweeper.Terms.Count == 2);

        Assert.Equal([first, second], sweeper.Terms);
        await stop.CancelAsync();
        await run;
        Assert.Equal(2, sweeper.Ended.Count);
    }

    [Fact]
    public async Task A_loop_that_returns_while_leading_waits_for_the_next_leadership()
    {
        var leadership = new FakeLeadership();
        var sweeper = new Sweeper(leadership, returnAtOnce: true);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = sweeper.RunAsync(stop.Token);

        leadership.Grant();
        await WaitUntil(() => sweeper.Terms.Count == 1);
        await Task.Delay(50, Ct);
        Assert.Single(sweeper.Terms);
        leadership.Grant();
        await WaitUntil(() => sweeper.Terms.Count == 2);

        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Once_an_elector_has_lost_the_loop_waits_and_does_not_start_again()
    {
        using var server = new FakeApiServer { BookmarkInterval = null };
        using KubernetesApi api = server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        using var elector = new LeaderElector(api, new LeaderElectorOptions
        {
            LeaseName = "sweeper",
            Namespace = "ops",
            Identity = "a",
            LeaseDuration = TimeSpan.FromSeconds(3),
            RetryPeriod = TimeSpan.FromMilliseconds(200),
            ClockSkewMargin = TimeSpan.FromMilliseconds(200),
            ExitDelay = TimeSpan.Zero,
        });
        var sweeper = new Sweeper(elector);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = sweeper.RunAsync(stop.Token);
        Task electing = elector.RunAsync(stop.Token);
        await WaitUntil(() => sweeper.Terms.Count == 1);

        await api.DeleteAsync<Evariops.Kubernetes.Models.V1Lease>("ops", "sweeper", cancellationToken: Ct);
        await Assert.ThrowsAsync<LeadershipLostException>(() => electing);
        await WaitUntil(() => sweeper.Ended.Count == 1);
        await Task.Delay(300, Ct);

        // An elector leads once: the loop ran once, and neither ended nor span.
        Assert.Single(sweeper.Terms);
        Assert.False(run.IsCompleted);
        Assert.False(elector.WaitForLeadershipAsync(Ct).IsCompleted);
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Without_leader_election_it_runs_once_and_its_heartbeat_is_its_liveness()
    {
        var time = new ManualTimeProvider();
        var sweeper = new Sweeper(null, time);
        IProbe probe = sweeper.HeartbeatProbe(TimeSpan.FromSeconds(30));
        Assert.Equal((ProbeStatus.Healthy, "sweeper-heartbeat"), ((await probe.CheckAsync(Ct)).Status, probe.Name));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = sweeper.RunAsync(stop.Token);
        await WaitUntil(() => sweeper.Terms.Count == 1);

        Assert.Null(Assert.Single(sweeper.Terms));
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(ProbeStatus.Unhealthy, (await probe.CheckAsync(Ct)).Status);
        sweeper.Scope!.Beat();
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }
}
