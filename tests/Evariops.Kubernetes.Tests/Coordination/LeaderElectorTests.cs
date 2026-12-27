using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

/// <summary>The elector, step by step, against the fake API server, under a manual clock (PLAN L3).</summary>
public sealed class LeaderElectorTests : IDisposable
{
    private const string Ns = "ops";
    private const string Lease = "leader";
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly List<KubernetesApi> _clients = [];

    public LeaderElectorTests() => _server = new FakeApiServer(_time);

    public void Dispose()
    {
        foreach (KubernetesApi client in _clients)
        {
            client.Dispose();
        }
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LeaderElector Elector(string identity, Func<LeaderElectorOptions, LeaderElectorOptions>? configure = null, TimeProvider? clock = null)
    {
        KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = clock ?? _time });
        _clients.Add(api);
        var options = new LeaderElectorOptions { LeaseName = Lease, Namespace = Ns, Identity = identity };
        return new LeaderElector(api, configure is null ? options : configure(options));
    }

    private V1Lease Stored() => _server.Get<V1Lease>(Ns, Lease) ?? throw new InvalidOperationException("no lease");

    private V1Lease SeedHeld(string holder, int transitions = 3, int durationSeconds = 15, DateTimeOffset? renewTime = null)
        => _server.Seed(new V1Lease
        {
            Metadata = new V1ObjectMeta { Name = Lease, Namespace = Ns },
            Spec = new V1LeaseSpec
            {
                HolderIdentity = holder,
                LeaseDurationSeconds = durationSeconds,
                LeaseTransitions = transitions,
                AcquireTime = renewTime ?? _time.GetUtcNow(),
                RenewTime = renewTime ?? _time.GetUtcNow(),
            },
        });

    private int Updates() => _server.Writes.Count(w => w.Resource == "leases" && w.Verb == "update");

    [Fact]
    public async Task A_missing_lease_is_created_and_held()
    {
        using LeaderElector elector = Elector("pod-a");

        Assert.True(await elector.TryAcquireAsync(Ct));

        V1Lease lease = Stored();
        Assert.Equal("pod-a", lease.Spec!.HolderIdentity);
        Assert.Equal(15, lease.Spec.LeaseDurationSeconds);
        Assert.Equal(0, lease.Spec.LeaseTransitions);
        Assert.True(elector.IsLeader);
        Assert.Equal(LeadershipTerm.Of(lease), elector.Term);
        Assert.Equal(lease.Metadata!.CreationTimestamp!.Value.Value.ToUnixTimeSeconds(), elector.Term!.Value.LeaseCreated.ToUnixTimeSeconds());
    }

    // 200 reads queued behind the client's limit once delayed a renewal by 9 s: a leadership lost to the operator itself.
    [Fact]
    public async Task The_lease_is_written_without_waiting_behind_the_rate_limit_of_the_client()
    {
        using KubernetesApi api = _server.CreateClient(o => o with { RateLimit = new ClientRateLimit(0.001, 1) });
        await api.ListAsync<V1Pod>(Ns, cancellationToken: Ct);
        Task behind = api.ListAsync<V1Pod>(Ns, cancellationToken: Ct).AsTask();
        Assert.False(behind.IsCompleted, "the limit is reached");

        using var elector = new LeaderElector(api, new LeaderElectorOptions { LeaseName = Lease, Namespace = Ns, Identity = "pod-a" });
        Assert.True(await elector.TryAcquireAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(RenewOutcome.Renewed, await elector.RenewAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(1, await new EpochCounter(api, Ns, "epoch").AdvanceAsync(cancellationToken: Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(await new LeaseHeartbeat(api, new LeaseHeartbeatOptions { Namespace = Ns, LeaseName = "node", Holder = "pod-a" }).BeatAsync(Ct)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.False(behind.IsCompleted);
        _time.Advance(TimeSpan.FromHours(1));
        await behind;
    }

    [Fact]
    public async Task A_held_lease_is_waited_a_full_duration_from_its_first_sighting_whatever_its_renew_time()
    {
        // Renewed an hour ago, by the holder's clock: a candidate does not believe it.
        SeedHeld("pod-a", renewTime: _time.GetUtcNow().AddHours(-1));
        using LeaderElector candidate = Elector("pod-b");

        Assert.False(await candidate.TryAcquireAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(14.9));
        Assert.False(await candidate.TryAcquireAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(0.1));
        Assert.True(await candidate.TryAcquireAsync(Ct));

        V1Lease lease = Stored();
        Assert.Equal("pod-b", lease.Spec!.HolderIdentity);
        Assert.Equal(4, lease.Spec.LeaseTransitions);
        Assert.Equal(4, candidate.Term!.Value.Transitions);
    }

    [Fact]
    public async Task Each_change_of_the_lease_starts_the_wait_again()
    {
        SeedHeld("pod-a");
        using LeaderElector candidate = Elector("pod-b");
        Assert.False(await candidate.TryAcquireAsync(Ct));

        // The holder renews at 10 s: the candidate sees the change, and waits 15 s from there.
        _time.Advance(TimeSpan.FromSeconds(10));
        using KubernetesApi holder = _server.CreateClient();
        V1Lease current = Stored();
        current.Spec!.RenewTime = _time.GetUtcNow();
        await holder.ReplaceAsync(current, cancellationToken: Ct);
        Assert.False(await candidate.TryAcquireAsync(Ct));

        _time.Advance(TimeSpan.FromSeconds(14.9));
        Assert.False(await candidate.TryAcquireAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(0.1));
        Assert.True(await candidate.TryAcquireAsync(Ct));
    }

    [Fact]
    public async Task A_holder_renewing_keeps_the_lease_from_a_candidate()
    {
        using LeaderElector leader = Elector("pod-a");
        using LeaderElector candidate = Elector("pod-b");
        Assert.True(await leader.TryAcquireAsync(Ct));

        for (int i = 0; i < 20; i++)
        {
            Assert.False(await candidate.TryAcquireAsync(Ct));
            _time.Advance(TimeSpan.FromSeconds(2));
            Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));
        }
        Assert.True(leader.IsLeader);
        Assert.Equal("pod-a", Stored().Spec!.HolderIdentity);
    }

    [Fact]
    public async Task The_holders_own_longer_duration_is_waited()
    {
        SeedHeld("pod-a", durationSeconds: 60);
        using LeaderElector candidate = Elector("pod-b");

        Assert.False(await candidate.TryAcquireAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(await candidate.TryAcquireAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(await candidate.TryAcquireAsync(Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task A_released_lease_is_taken_at_once(string? holder)
    {
        SeedHeld(holder!);
        using LeaderElector candidate = Elector("pod-b");

        Assert.True(await candidate.TryAcquireAsync(Ct));
        Assert.Equal(4, Stored().Spec!.LeaseTransitions);
    }

    [Fact]
    public async Task A_lease_left_by_a_previous_container_of_this_pod_is_taken_at_once_as_a_new_term()
    {
        V1Lease before = SeedHeld("pod-a", transitions: 7);
        _time.Advance(TimeSpan.FromSeconds(1));
        using LeaderElector restarted = Elector("pod-a");

        Assert.True(await restarted.TryAcquireAsync(Ct));

        Assert.Equal(8, Stored().Spec!.LeaseTransitions);
        Assert.True(restarted.Term > LeadershipTerm.Of(before));
    }

    [Fact]
    public async Task A_lease_renewed_under_this_identity_since_this_process_began_is_another_process_s_and_waited_out()
    {
        // Two live processes under one identity: a pod's name, shared by a StatefulSet's pod and the one recreated after it.
        using LeaderElector first = Elector("operator-0");
        Assert.True(await first.TryAcquireAsync(Ct));
        using LeaderElector second = Elector("operator-0");

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(RenewOutcome.Renewed, await first.RenewAsync(Ct));
        Assert.False(await second.TryAcquireAsync(Ct));
        Assert.True(first.IsLeader);

        // Once the first is silent for a lease duration, the second takes it as a new term, which the first loses at its next renewal.
        _time.Advance(TimeSpan.FromSeconds(14.9));
        Assert.False(await second.TryAcquireAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(0.1));
        Assert.True(await second.TryAcquireAsync(Ct));
        Assert.Equal(RenewOutcome.Lost, await first.RenewAsync(Ct));
    }

    [Fact]
    public async Task A_renewal_is_one_replace_that_moves_the_renew_time()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        MicroTime? first = Stored().Spec!.RenewTime;
        int before = Updates();
        int reads = 0;
        _server.AfterRead = (_, _) => reads++;

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));

        Assert.Equal(before + 1, Updates());
        Assert.Equal(0, reads);
        Assert.True(Stored().Spec!.RenewTime > first);
    }

    [Fact]
    public async Task Two_renewals_at_the_same_instant_still_change_the_lease()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        string? version = Stored().Metadata!.ResourceVersion;

        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));
        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));

        Assert.NotEqual(version, Stored().Metadata!.ResourceVersion);
        Assert.True(Stored().Spec!.RenewTime!.Value.Value > Stored().Spec!.AcquireTime!.Value.Value);
    }

    [Fact]
    public async Task A_renewal_whose_answer_was_lost_is_recognized_at_the_next_and_the_leader_goes_on()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        LeadershipTerm? term = leader.Term;

        _time.Advance(TimeSpan.FromSeconds(2));
        _server.Inject(FakeFault.LoseResponse("PUT", "leases"));
        Assert.Equal(RenewOutcome.Failed, await leader.RenewAsync(Ct));
        Assert.True(leader.IsLeader);

        // The lease moved on under the leader's hand: its next replace gets a 409, it reads, finds itself, renews.
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));
        Assert.True(leader.IsLeader);
        Assert.Equal(term, leader.Term);
        Assert.False(leader.LeadershipEnded.IsCancellationRequested);
    }

    [Fact]
    public async Task A_409_with_another_holder_loses_the_leadership_at_once()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        // Another candidate took it: an operator's hand, or a candidate that saw the leader silent.
        V1Lease stolen = Stored();
        stolen.Spec!.HolderIdentity = "pod-b";
        stolen.Spec.LeaseTransitions = 1;
        using KubernetesApi other = _server.CreateClient();
        await other.ReplaceAsync(stolen, cancellationToken: Ct);

        Assert.Equal(RenewOutcome.Lost, await leader.RenewAsync(Ct));

        Assert.False(leader.IsLeader);
        Assert.Null(leader.Term);
        Assert.True(leader.LeadershipEnded.IsCancellationRequested);
        Assert.Contains("pod-b", leader.EndReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_409_under_a_new_term_of_the_same_identity_is_a_loss()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        // Another process under the same identity took the lease as a new term: never two leaders.
        V1Lease stolen = Stored();
        stolen.Spec!.LeaseTransitions = 1;
        using KubernetesApi other = _server.CreateClient();
        await other.ReplaceAsync(stolen, cancellationToken: Ct);

        Assert.Equal(RenewOutcome.Lost, await leader.RenewAsync(Ct));
        Assert.False(leader.IsLeader);
    }

    [Fact]
    public async Task A_lease_deleted_under_the_leader_is_a_loss()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        using KubernetesApi other = _server.CreateClient();
        await other.DeleteAsync<V1Lease>(Ns, Lease, cancellationToken: Ct);

        Assert.Equal(RenewOutcome.Lost, await leader.RenewAsync(Ct));
        Assert.True(leader.LeadershipEnded.IsCancellationRequested);
    }

    [Fact]
    public async Task A_failed_renewal_keeps_the_leadership_until_the_renew_deadline_and_not_a_tick_longer()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        Assert.Equal(TimeSpan.FromSeconds(11), leader.Options.RenewDeadline);

        for (int i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.InternalServerError, "PUT", "leases"));
            Assert.Equal(RenewOutcome.Failed, await leader.RenewAsync(Ct));
            Assert.True(leader.IsLeader);
        }
        _time.Advance(TimeSpan.FromSeconds(0.999));
        Assert.True(leader.IsLeader);
        _time.Advance(TimeSpan.FromSeconds(0.001));
        Assert.False(leader.IsLeader);

        leader.CheckDeadline();
        Assert.True(leader.LeadershipEnded.IsCancellationRequested);
        Assert.Contains("renew deadline", leader.EndReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hung_api_is_given_up_after_the_call_timeout()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        _server.Inject(FakeFault.Hang("PUT", "leases"));

        Task<RenewOutcome> renewal = leader.RenewAsync(Ct).AsTask();
        await Task.Yield();
        Assert.False(renewal.IsCompleted);
        _time.Advance(leader.CallTimeout);

        Assert.Equal(RenewOutcome.Failed, await renewal.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(leader.IsLeader);
    }

    [Fact]
    public async Task The_deadline_of_a_renewal_does_not_fire_between_two_renewals()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));
        // Longer than the call timeout, between two renewals: the next renewal is not cancelled before it starts.
        _time.Advance(leader.CallTimeout * 3);
        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));
        _time.Advance(leader.CallTimeout * 3);
        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));
    }

    [Fact]
    public async Task The_leadership_runs_from_the_instant_taken_before_the_renewal_was_sent()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        _server.Inject(FakeFault.Hang("PUT", "leases"));
        _time.Advance(TimeSpan.FromSeconds(5));
        // A slow renewal: it is sent at 5 s, and never answered within its call timeout.
        Task<RenewOutcome> slow = leader.RenewAsync(Ct).AsTask();
        _time.Advance(leader.CallTimeout);
        Assert.Equal(RenewOutcome.Failed, await slow.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // A renewal sent at 7 s that lands: the deadline runs from 7 s, not from its return.
        Assert.Equal(RenewOutcome.Renewed, await leader.RenewAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(10.999));
        Assert.True(leader.IsLeader);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(leader.IsLeader);
    }

    [Fact]
    public void An_unsafe_timing_is_refused()
    {
        // 1 s to exit + 11 s of renew deadline + 5 s between renewals = 17 s, beyond 15 s of lease.
        ArgumentException refused = Assert.Throws<ArgumentException>(() => Elector("pod-a", o => o with { RetryPeriod = TimeSpan.FromSeconds(5) }));
        Assert.Contains("must stay below the lease duration", refused.Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => LeaseTiming.EnsureSafe("l", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
        LeaseTiming.EnsureSafe("l", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(4.9));
    }

    [Fact]
    public void Short_leases_fit_when_their_margins_shrink_with_them()
    {
        using LeaderElector elector = Elector("pod-a", o => o with
        {
            LeaseDuration = TimeSpan.FromSeconds(2),
            ClockSkewMargin = TimeSpan.FromMilliseconds(250),
            RetryPeriod = TimeSpan.FromMilliseconds(200),
            ExitDelay = TimeSpan.FromMilliseconds(200),
        });
        Assert.Equal(TimeSpan.FromSeconds(1.5), elector.Options.RenewDeadline);
        Assert.Equal(TimeSpan.FromSeconds(1), elector.CallTimeout);
    }

    [Fact]
    public async Task A_release_hands_the_lease_over_and_a_candidate_takes_it_at_its_next_try()
    {
        using LeaderElector leader = Elector("pod-a");
        using LeaderElector candidate = Elector("pod-b");
        Assert.True(await leader.TryAcquireAsync(Ct));
        Assert.False(await candidate.TryAcquireAsync(Ct));

        Assert.True(await leader.ReleaseAsync(Ct));

        V1Lease released = Stored();
        Assert.Equal("", released.Spec!.HolderIdentity);
        Assert.Equal(1, released.Spec.LeaseDurationSeconds);
        Assert.Equal(0, released.Spec.LeaseTransitions);
        Assert.False(leader.IsLeader);
        Assert.True(leader.LeadershipEnded.IsCancellationRequested);

        Assert.True(await candidate.TryAcquireAsync(Ct));
        Assert.Equal(1, Stored().Spec!.LeaseTransitions);
    }

    [Fact]
    public async Task A_leader_that_lost_the_lease_releases_nothing()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(11));
        leader.CheckDeadline();
        Assert.False(leader.IsLeader);
        int writes = _server.Writes.Count;

        Assert.False(await leader.ReleaseAsync(Ct));
        Assert.Equal(writes, _server.Writes.Count);
    }

    [Fact]
    public async Task A_release_after_another_took_the_lease_leaves_it_alone()
    {
        using LeaderElector leader = Elector("pod-a");
        Assert.True(await leader.TryAcquireAsync(Ct));
        V1Lease stolen = Stored();
        stolen.Spec!.HolderIdentity = "pod-b";
        stolen.Spec.LeaseTransitions = 1;
        using KubernetesApi other = _server.CreateClient();
        await other.ReplaceAsync(stolen, cancellationToken: Ct);

        Assert.False(await leader.ReleaseAsync(Ct));
        Assert.Equal("pod-b", Stored().Spec!.HolderIdentity);
    }

    [Fact]
    public async Task Run_leads_renews_and_stops_without_releasing()
    {
        using LeaderElector leader = Elector("pod-a");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = leader.RunAsync(stop.Token);
        await leader.WaitForLeadershipAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(leader.IsLeader);
        Assert.NotNull(leader.LeaderSince);

        for (int i = 0; i < 10; i++)
        {
            int before = Updates();
            _time.Advance(TimeSpan.FromSeconds(2));
            await Wait.Until(() => Updates() > before, "a renewal");
        }
        Assert.True(leader.IsLeader);

        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(leader.IsLeader);
        Assert.True(leader.LeadershipEnded.IsCancellationRequested);
        Assert.Equal("pod-a", Stored().Spec!.HolderIdentity);
        await Assert.ThrowsAsync<InvalidOperationException>(() => leader.RunAsync(Ct));
    }

    [Fact]
    public async Task Run_throws_once_the_leadership_is_lost()
    {
        using LeaderElector leader = Elector("pod-a");
        Task run = leader.RunAsync(Ct);
        await leader.WaitForLeadershipAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        using KubernetesApi other = _server.CreateClient();
        await other.DeleteAsync<V1Lease>(Ns, Lease, cancellationToken: Ct);

        _time.Advance(TimeSpan.FromSeconds(2));

        LeadershipLostException lost = await Assert.ThrowsAsync<LeadershipLostException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Contains("deleted", lost.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_ends_the_leadership_at_the_deadline_even_when_no_renewal_comes_back()
    {
        using LeaderElector leader = Elector("pod-a");
        Task run = leader.RunAsync(Ct);
        await leader.WaitForLeadershipAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        for (int i = 0; i < 10; i++)
        {
            _server.Inject(FakeFault.Hang("PUT", "leases"));
        }

        // Each renewal hangs for its call timeout; the deadline watch ends the leadership at 11 s.
        for (int i = 0; i < 24 && !leader.LeadershipEnded.IsCancellationRequested; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(5, Ct);
        }

        Assert.True(leader.LeadershipEnded.IsCancellationRequested);
        await Assert.ThrowsAsync<LeadershipLostException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task A_candidate_stopped_before_it_leads_returns_and_never_leads()
    {
        SeedHeld("pod-a");
        using LeaderElector candidate = Elector("pod-b");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = candidate.RunAsync(stop.Token);
        Task waiting = candidate.WaitForLeadershipAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(4));

        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal("pod-a", Stored().Spec!.HolderIdentity);
    }

    [Fact]
    public async Task The_pod_label_is_taken_off_at_startup_put_on_when_leading_and_taken_off_at_stop()
    {
        _server.Seed(new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "pod-a", Namespace = "apps", Labels = new() { ["example.com/leader"] = "true", ["app"] = "x" } },
        });
        SeedHeld("pod-z");
        using LeaderElector leader = Elector("pod-a", o => o with { PodLabel = new LeaderPodLabel("apps", "pod-a", "example.com/leader") });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Task run = leader.RunAsync(stop.Token);
        // A previous container left the label: off before this process is a candidate.
        await Wait.Until(() => !Labels().ContainsKey("example.com/leader"), "the stale label taken off");
        Assert.Equal("x", Labels()["app"]);

        _time.Advance(TimeSpan.FromSeconds(16));
        await leader.WaitForLeadershipAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Wait.Until(() => Labels().GetValueOrDefault("example.com/leader") == "true", "the label on");

        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(Labels().ContainsKey("example.com/leader"));

        Dictionary<string, string> Labels() => _server.Get<V1Pod>("apps", "pod-a")!.Metadata!.Labels ?? [];
    }

    [Fact]
    public async Task Without_a_pod_label_no_pod_is_written()
    {
        using LeaderElector leader = Elector("pod-a");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = leader.RunAsync(stop.Token);
        await leader.WaitForLeadershipAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.DoesNotContain(_server.Writes, w => w.Resource == "pods");
        Assert.All(_server.Writes, w => Assert.Equal("leases", w.Resource));
    }

    [Fact]
    public async Task Leases_and_labels_carry_the_applications_names_only()
    {
        using LeaderElector leader = Elector("pod-a", o => o with { LeaseLabels = new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "garnet-operator" } });
        Assert.True(await leader.TryAcquireAsync(Ct));

        V1Lease lease = Stored();
        Assert.Equal(new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "garnet-operator" }, lease.Metadata!.Labels);
        Assert.Null(lease.Metadata.Annotations);
    }
}
