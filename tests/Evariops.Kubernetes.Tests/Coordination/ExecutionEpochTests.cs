using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

/// <summary>Execution epochs and the epoch counter against the fake API server, under a manual clock (PLAN L3).</summary>
public sealed class ExecutionEpochTests : IDisposable
{
    private const string Ns = "ops";
    private const string Label = "example.com/execution-epoch";
    private const string TermKey = "example.com/term";
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly FakeLeadership _leadership;
    private readonly KubernetesApi _api;
    private readonly KubernetesApi _admin;

    public ExecutionEpochTests()
    {
        _server = new FakeApiServer(_time);
        _leadership = new FakeLeadership(_time);
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
        _admin = _server.CreateClient(o => o with { ReadRetries = 0 });
    }

    public void Dispose()
    {
        _api.Dispose();
        _admin.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ExecutionEpoch Epoch(Func<ExecutionEpochOptions, ExecutionEpochOptions>? configure = null)
    {
        var options = new ExecutionEpochOptions { Namespace = Ns, Identity = "pod-a", LeasePrefix = "app-epoch-", LabelKey = Label, TermAnnotation = TermKey };
        return new ExecutionEpoch(_api, _leadership, configure is null ? options : configure(options));
    }

    private void Other(string epoch, string lease, LeadershipTerm? term) => _server.Seed(new V1Lease
    {
        Metadata = new V1ObjectMeta
        {
            Name = lease,
            Namespace = Ns,
            Labels = new() { [Label] = "true" },
            Annotations = term is { } t ? new() { [TermKey] = t.ToString() } : null,
        },
        Spec = new V1LeaseSpec { HolderIdentity = epoch, LeaseDurationSeconds = 15, RenewTime = _time.GetUtcNow() },
    });

    [Fact]
    public void An_epoch_names_its_pod_and_a_mint()
    {
        ExecutionEpoch epoch = Epoch();

        Assert.StartsWith("pod-a.", epoch.Current, StringComparison.Ordinal);
        Assert.Equal("pod-a", ExecutionEpoch.PodOf(epoch.Current));
        Assert.StartsWith("app-epoch-", epoch.LeaseName, StringComparison.Ordinal);
        Assert.Equal(epoch.Current[^12..], epoch.LeaseName[^12..]);
        Assert.Equal("my.pod", ExecutionEpoch.PodOf("my.pod.0123456789ab"));
        Assert.Null(ExecutionEpoch.PodOf("pod-a.0123456789AB"));
        Assert.Null(ExecutionEpoch.PodOf("pod-a.0123"));
        Assert.Null(ExecutionEpoch.PodOf("pod-a"));
        Assert.NotEqual(Epoch().Current, epoch.Current);
    }

    [Fact]
    public async Task An_epoch_does_not_wait_behind_the_requests_of_a_busy_pass()
    {
        // A lease gone silent for want of a token would let a leader judge this process ended.
        using KubernetesApi busy = _server.CreateClient(o => o with { RateLimit = new ClientRateLimit(0.001, 1) });
        await busy.GetAsync<V1Pod>(Ns, "any", Ct); // the one token there is
        var epoch = new ExecutionEpoch(busy, _leadership, new ExecutionEpochOptions { Namespace = Ns, Identity = "pod-a", LeasePrefix = "app-epoch-", LabelKey = Label, TermAnnotation = TermKey });

        Assert.True(await epoch.PassAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(await epoch.PassAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.NotNull(_server.Get<V1Lease>(Ns, epoch.LeaseName));
    }

    [Fact]
    public async Task The_first_pass_creates_the_epochs_lease_and_the_next_stamp_the_term_by_a_patch()
    {
        ExecutionEpoch epoch = Epoch(o => o with { Labels = new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "app" } });
        Assert.False(epoch.IsEstablished);

        Assert.True(await epoch.PassAsync(Ct));

        V1Lease lease = _server.Get<V1Lease>(Ns, epoch.LeaseName)!;
        Assert.True(epoch.IsEstablished);
        Assert.Equal(epoch.Current, lease.Spec!.HolderIdentity);
        Assert.Equal("true", lease.Metadata!.Labels![Label]);
        Assert.Equal("app", lease.Metadata.Labels["app.kubernetes.io/managed-by"]);
        Assert.Null(lease.Metadata.Annotations);

        LeadershipTerm term = _leadership.Grant(new LeadershipTerm(12));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(await epoch.PassAsync(Ct));

        lease = _server.Get<V1Lease>(Ns, epoch.LeaseName)!;
        Assert.Equal(term.ToString(), lease.Metadata!.Annotations![TermKey]);
        Assert.Equal(_time.GetUtcNow(), lease.Spec!.RenewTime!.Value.Value);
        Assert.Contains(_server.Writes, w => w.Resource == "leases" && w.Verb == "patch");
    }

    [Fact]
    public async Task Only_a_leader_judges()
    {
        Other("pod-b.0123456789ab", "app-epoch-0123456789ab", new LeadershipTerm(1));
        ExecutionEpoch epoch = Epoch();
        Assert.True(await epoch.PassAsync(Ct));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await epoch.PassAsync(Ct));

        Assert.False(epoch.HasEnded("pod-b.0123456789ab"));
        Assert.False(epoch.PreviousLeadersEnded);
        Assert.False(epoch.HasEnded(epoch.Current));
    }

    [Fact]
    public async Task An_epoch_of_a_lower_term_silent_for_its_duration_has_ended_and_with_it_the_previous_leaders()
    {
        Other("pod-b.0123456789ab", "app-epoch-0123456789ab", new LeadershipTerm(5));
        Other("pod-c.0123456789ac", "app-epoch-0123456789ac", null);
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch();

        Assert.True(await epoch.PassAsync(Ct));
        Assert.False(epoch.HasEnded("pod-b.0123456789ab"));
        Assert.False(epoch.PreviousLeadersEnded);

        _time.Advance(TimeSpan.FromSeconds(15));
        Assert.True(await epoch.PassAsync(Ct));
        Assert.True(epoch.HasEnded("pod-b.0123456789ab"));
        Assert.True(epoch.PreviousLeadersEnded);
        // An epoch that never led is judged by its silence too.
        Assert.True(epoch.HasEnded("pod-c.0123456789ac"));
    }

    [Fact]
    public async Task An_epoch_of_this_term_or_a_later_one_is_never_judged_ended()
    {
        Other("pod-b.0123456789ab", "app-epoch-0123456789ab", new LeadershipTerm(10));
        Other("pod-c.0123456789ac", "app-epoch-0123456789ac", new LeadershipTerm(11));
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch();
        Assert.True(await epoch.PassAsync(Ct));
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await epoch.PassAsync(Ct));

        Assert.False(epoch.HasEnded("pod-b.0123456789ab"));
        Assert.False(epoch.HasEnded("pod-c.0123456789ac"));
        Assert.True(epoch.PreviousLeadersEnded);
    }

    [Fact]
    public async Task A_view_listed_under_another_term_proves_nothing()
    {
        Other("pod-b.0123456789ab", "app-epoch-0123456789ab", new LeadershipTerm(5));
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch();
        Assert.True(await epoch.PassAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(15));
        Assert.True(await epoch.PassAsync(Ct));

        _leadership.Grant(new LeadershipTerm(20));
        Assert.False(epoch.PreviousLeadersEnded);
    }

    [Fact]
    public async Task An_earlier_container_of_this_pod_has_ended_whether_its_lease_is_there_or_not()
    {
        Other("pod-a.0123456789ab", "app-epoch-0123456789ab", new LeadershipTerm(5));
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch();
        Assert.True(await epoch.PassAsync(Ct));

        Assert.True(epoch.HasEnded("pod-a.0123456789ab"));
        Assert.True(epoch.HasEnded("pod-a.ba9876543210"));
    }

    [Fact]
    public async Task An_absent_epoch_of_another_pod_has_ended_once_its_pod_is_gone()
    {
        _server.Seed(new V1Pod { Metadata = new V1ObjectMeta { Name = "pod-live", Namespace = "apps" } });
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch(o => o with { PodNamespace = "apps" });
        Assert.True(await epoch.PassAsync(Ct));

        Assert.False(epoch.HasEnded("pod-gone.0123456789ab"));
        Assert.False(epoch.HasEnded("pod-live.0123456789ac"));
        Assert.True(await epoch.PassAsync(Ct));

        Assert.True(epoch.HasEnded("pod-gone.0123456789ab"));
        Assert.False(epoch.HasEnded("pod-live.0123456789ac"));
    }

    [Fact]
    public async Task An_absent_epoch_of_an_incarnation_has_ended_once_its_pod_is_replaced_under_the_same_name()
    {
        const string Before = "0f8fad5b-d9cb-469f-a165-70867728950e";
        string Now = _server.Seed(new V1Pod { Metadata = new V1ObjectMeta { Name = "web-0", Namespace = "apps" } }).Metadata!.Uid!;
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch(o => o with { PodNamespace = "apps" });
        Assert.True(await epoch.PassAsync(Ct));

        Assert.False(epoch.HasEnded($"web-0_{Before}.0123456789ab"));
        Assert.False(epoch.HasEnded($"web-0_{Now}.0123456789ac"));
        Assert.True(await epoch.PassAsync(Ct));

        Assert.True(epoch.HasEnded($"web-0_{Before}.0123456789ab"));
        Assert.False(epoch.HasEnded($"web-0_{Now}.0123456789ac"));
    }

    [Fact]
    public async Task Without_a_pod_namespace_no_pod_is_read()
    {
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch();
        Assert.True(await epoch.PassAsync(Ct));
        Assert.False(epoch.HasEnded("pod-gone.0123456789ab"));
        Assert.True(await epoch.PassAsync(Ct));

        Assert.False(epoch.HasEnded("pod-gone.0123456789ab"));
    }

    [Fact]
    public async Task A_lease_silent_past_its_retention_is_deleted_by_the_leader()
    {
        Other("pod-b.0123456789ab", "app-epoch-0123456789ab", new LeadershipTerm(5));
        _leadership.Grant(new LeadershipTerm(10));
        ExecutionEpoch epoch = Epoch(o => o with { Retention = TimeSpan.FromMinutes(1) });
        Assert.True(await epoch.PassAsync(Ct));
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.True(await epoch.PassAsync(Ct));
        Assert.NotNull(_server.Get<V1Lease>(Ns, "app-epoch-0123456789ab"));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await epoch.PassAsync(Ct));

        Assert.Null(_server.Get<V1Lease>(Ns, "app-epoch-0123456789ab"));
        Assert.True(epoch.HasEnded("pod-b.0123456789ab"));
    }

    [Fact]
    public async Task An_epoch_whose_lease_a_leader_deleted_stops()
    {
        ExecutionEpoch epoch = Epoch();
        Assert.True(await epoch.PassAsync(Ct));
        await _admin.DeleteAsync<V1Lease>(Ns, epoch.LeaseName, cancellationToken: Ct);

        await Assert.ThrowsAsync<ExecutionEpochEndedException>(() => epoch.RunAsync(Ct));
        Assert.True(epoch.Ended.IsCancellationRequested);
        Assert.Null(_server.Get<V1Lease>(Ns, epoch.LeaseName));
    }

    [Fact]
    public async Task A_counter_starts_at_one_and_only_grows()
    {
        var counter = new EpochCounter(_api, Ns, "app-epoch");

        Assert.Equal(0, counter.Current);
        Assert.Equal(1, await counter.AdvanceAsync(cancellationToken: Ct));
        Assert.Equal(2, await counter.AdvanceAsync(cancellationToken: Ct));
        Assert.Equal(11, await counter.AdvanceAsync(seen: 10, cancellationToken: Ct));
        Assert.Equal(12, await counter.AdvanceAsync(seen: 3, cancellationToken: Ct));
        Assert.Equal(12, counter.Current);
        Assert.Equal(12, _server.Get<V1Lease>(Ns, "app-epoch")!.Spec!.LeaseTransitions);
        Assert.Null(_server.Get<V1Lease>(Ns, "app-epoch")!.Spec!.HolderIdentity);
    }

    [Fact]
    public async Task A_counter_whose_write_got_no_answer_reads_again_and_never_gives_a_value_twice()
    {
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        var counter = new EpochCounter(api, Ns, "app-epoch");
        // Created without its answer: 1 is in the counter, and nobody holds it.
        _server.Inject(FakeFault.LoseResponse("POST", "leases"));
        Assert.Equal(2, await counter.AdvanceAsync(cancellationToken: Ct));

        _server.Inject(FakeFault.LoseResponse("PUT", "leases"));
        _server.Inject(FakeFault.LoseRequest("PUT", "leases"));
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.ServiceUnavailable, "PUT", "leases"));
        Assert.Equal(4, await counter.AdvanceAsync(cancellationToken: Ct));
        Assert.Equal(4, _server.Get<V1Lease>(Ns, "app-epoch")!.Spec!.LeaseTransitions);
    }

    [Fact]
    public async Task A_counter_reads_a_lease_written_by_mssql_operator()
    {
        _server.Seed(new V1Lease { Metadata = new V1ObjectMeta { Name = "mssql-operator-epoch", Namespace = Ns }, Spec = new V1LeaseSpec { LeaseTransitions = 41 } });

        Assert.Equal(42, await new EpochCounter(_api, Ns, "mssql-operator-epoch").AdvanceAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task A_counter_that_loses_a_race_reads_again_and_gives_up_after_five()
    {
        var counter = new EpochCounter(_api, Ns, "app-epoch");
        Assert.Equal(1, await counter.AdvanceAsync(cancellationToken: Ct));

        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Conflict, "PUT", "leases"));
        Assert.Equal(2, await counter.AdvanceAsync(cancellationToken: Ct));

        for (int i = 0; i < 5; i++)
        {
            _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Conflict, "PUT", "leases"));
        }
        await Assert.ThrowsAsync<KubernetesConflictException>(async () => await counter.AdvanceAsync(cancellationToken: Ct));
        Assert.Equal(2, counter.Current);
    }
}
