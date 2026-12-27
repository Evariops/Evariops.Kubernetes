using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

/// <summary>Leases on resources against the fake API server, under a manual clock (PLAN L3).</summary>
public sealed class LeaseManagerTests : IDisposable
{
    private const string Ns = "store";
    private const string Name = "app-volume-v1";
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(30);
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly List<KubernetesApi> _clients = [];

    public LeaseManagerTests() => _server = new FakeApiServer(_time);

    public void Dispose()
    {
        foreach (KubernetesApi client in _clients)
        {
            client.Dispose();
        }
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LeaseManager Manager(string identity, Func<LeaseManagerOptions, LeaseManagerOptions>? configure = null)
    {
        // No retry: a retry waits on the manual clock.
        KubernetesApi api = _server.CreateClient(o => o with { ReadRetries = 0 });
        _clients.Add(api);
        var options = new LeaseManagerOptions { Namespace = Ns, Identity = identity };
        return new LeaseManager(api, configure is null ? options : configure(options));
    }

    private V1Lease? Stored() => _server.Get<V1Lease>(Ns, Name);

    [Fact]
    public async Task An_absent_lease_is_created_and_held_until_another_waits_it_out()
    {
        LeaseManager a = Manager("pod-a", o => o with { Labels = new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "app" } });
        LeaseManager b = Manager("pod-b");

        await using ResourceLease? held = await a.TryAcquireAsync(Name, Duration, cancellationToken: Ct);
        Assert.NotNull(held);
        Assert.True(held.IsValid);
        Assert.Equal("pod-a", Stored()!.Spec!.HolderIdentity);
        Assert.Equal(30, Stored()!.Spec!.LeaseDurationSeconds);
        Assert.Equal("app", Stored()!.Metadata!.Labels!["app.kubernetes.io/managed-by"]);

        Assert.Null(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        Assert.True(await b.IsHeldAsync(Name, Ct));
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Null(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await b.IsHeldAsync(Name, Ct));
        Assert.False(held.IsValid);

        ResourceLease? taken = await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct);
        Assert.NotNull(taken);
        Assert.Equal("pod-b", Stored()!.Spec!.HolderIdentity);
        Assert.True(taken.Term > held.Term);
    }

    [Fact]
    public async Task A_lease_is_valid_for_its_duration_less_the_clock_margin()
    {
        LeaseManager a = Manager("pod-a");
        ResourceLease? held = await a.TryAcquireAsync(Name, Duration, cancellationToken: Ct);

        _time.Advance(TimeSpan.FromSeconds(25.999));
        Assert.True(held!.IsValid);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(held.IsValid);

        Assert.True(await held.RenewAsync(Ct));
        Assert.True(held.IsValid);
    }

    [Fact]
    public async Task A_lease_of_a_previous_container_of_this_pod_is_taken_at_once_but_never_this_processs_own()
    {
        LeaseManager before = Manager("pod-a");
        Assert.NotNull(await before.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        Assert.Null(await before.TryAcquireAsync(Name, Duration, cancellationToken: Ct));

        _time.Advance(TimeSpan.FromSeconds(1));
        LeaseManager restarted = Manager("pod-a");
        Assert.False(await restarted.IsHeldAsync(Name, Ct));
        Assert.NotNull(await restarted.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        Assert.Equal(1, Stored()!.Spec!.LeaseTransitions);
    }

    [Fact]
    public async Task A_lease_whose_holder_ended_is_taken_when_the_caller_knows_it()
    {
        Assert.NotNull(await Manager("pod-a").TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        LeaseManager b = Manager("pod-b");

        Assert.Null(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        Assert.NotNull(await b.TryAcquireAsync(Name, Duration, otherHoldersEnded: true, cancellationToken: Ct));
    }

    [Fact]
    public async Task A_lease_whose_holders_pod_is_gone_is_waited_out_all_the_same()
    {
        // A pod deleted by force leaves its container running until its lease runs out: no proof that it stopped.
        _server.Seed(new V1Pod { Metadata = new V1ObjectMeta { Name = "pod-a", Namespace = "apps" } });
        Assert.NotNull(await Manager("pod-a").TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        LeaseManager b = Manager("pod-b");
        using KubernetesApi admin = _server.CreateClient();
        await admin.DeleteAsync<V1Pod>("apps", "pod-a", cancellationToken: Ct);

        Assert.Null(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        _time.Advance(Duration);
        Assert.NotNull(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
    }

    [Fact]
    public async Task A_lease_renewed_under_this_identity_since_this_process_began_is_not_a_previous_container_s()
    {
        LeaseManager first = Manager("operator-0");
        LeaseManager second = Manager("operator-0");
        ResourceLease held = (await first.TryAcquireAsync(Name, Duration, cancellationToken: Ct))!;
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await held.RenewAsync(Ct));

        Assert.True(await second.IsHeldAsync(Name, Ct));
        Assert.Null(await second.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
    }

    [Fact]
    public async Task A_renewal_whose_answer_was_lost_goes_on_at_the_next_and_a_taken_lease_is_lost()
    {
        ResourceLease held = (await Manager("pod-a").TryAcquireAsync(Name, Duration, cancellationToken: Ct))!;

        _server.Inject(FakeFault.LoseResponse("PUT", "leases"));
        Assert.False(await held.RenewAsync(Ct));
        Assert.False(held.IsLost);
        Assert.True(await held.RenewAsync(Ct));

        // A first sighting is waited a full duration.
        LeaseManager b = Manager("pod-b");
        Assert.Null(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        _time.Advance(TimeSpan.FromSeconds(30));
        ResourceLease? taken = await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct);
        Assert.NotNull(taken);

        Assert.False(await held.RenewAsync(Ct));
        Assert.True(held.IsLost);
        Assert.False(held.IsValid);
    }

    [Fact]
    public async Task A_release_deletes_the_lease_under_its_version_and_leaves_a_lease_taken_over()
    {
        ResourceLease held = (await Manager("pod-a").TryAcquireAsync(Name, Duration, cancellationToken: Ct))!;
        Assert.True(await held.RenewAsync(Ct));
        Assert.True(await held.ReleaseAsync(Ct));
        Assert.Null(Stored());
        Assert.False(held.IsValid);

        ResourceLease again = (await Manager("pod-a").TryAcquireAsync(Name, Duration, cancellationToken: Ct))!;
        LeaseManager b = Manager("pod-b");
        Assert.Null(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.NotNull(await b.TryAcquireAsync(Name, Duration, cancellationToken: Ct));
        await again.DisposeAsync();
        Assert.Equal("pod-b", Stored()!.Spec!.HolderIdentity);
    }

    [Fact]
    public async Task A_lease_that_cannot_be_read_reads_as_unknown()
    {
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.InternalServerError, "GET", "leases"));

        Assert.Null(await Manager("pod-a").IsHeldAsync(Name, Ct));
        Assert.False(await Manager("pod-a").IsHeldAsync(Name, Ct));
    }
}
