using System.Globalization;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

/// <summary>A value with a revision in a ConfigMap's data: the codec the tests write.</summary>
internal sealed record Entry(long Revision, string Value);

internal sealed class EntryCodec : ICasRegisterCodec<V1ConfigMap, Entry>
{
    public static EntryCodec Instance { get; } = new();

    public Entry Read(V1ConfigMap resource)
        => resource.Data is { } data && data.TryGetValue("revision", out string? raw) && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long revision)
            ? new Entry(revision, data.GetValueOrDefault("value") ?? "")
            : throw new InvalidDataException("no revision");

    public void Write(V1ConfigMap resource, Entry value)
    {
        resource.Data ??= [];
        resource.Data["revision"] = value.Revision.ToString(CultureInfo.InvariantCulture);
        resource.Data["value"] = value.Value;
    }

    public long RevisionOf(Entry value) => value.Revision;

    public static V1ConfigMap Initial(string ns, string name) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Namespace = ns },
        Data = new() { ["revision"] = "0", ["value"] = "" },
    };
}

/// <summary>The compare-and-swap register against the fake API server (PLAN L3, from object-line's anchor).</summary>
public sealed class CasRegisterTests : IDisposable
{
    private const string Ns = "store";
    private const string Name = "root";
    private readonly FakeApiServer _server = new();
    private readonly List<KubernetesApi> _clients = [];

    public void Dispose()
    {
        foreach (KubernetesApi client in _clients)
        {
            client.Dispose();
        }
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private CasRegister<V1ConfigMap, Entry> Register(int maxConflicts = 8)
    {
        KubernetesApi api = _server.CreateClient(o => o with { ReadRetries = 0 });
        _clients.Add(api);
        return new CasRegister<V1ConfigMap, Entry>(api, Ns, Name, EntryCodec.Instance, maxConflicts);
    }

    private Entry Stored() => EntryCodec.Instance.Read(_server.Get<V1ConfigMap>(Ns, Name)!);

    [Fact]
    public async Task A_register_is_created_once_and_read()
    {
        CasRegister<V1ConfigMap, Entry> register = Register();

        Assert.True(await register.CreateAsync(EntryCodec.Initial(Ns, Name), Ct));
        Assert.False(await Register().CreateAsync(EntryCodec.Initial(Ns, Name), Ct));
        Assert.Equal(new Entry(0, ""), await register.ReadAsync(Ct));
    }

    [Fact]
    public async Task A_missing_register_says_so()
    {
        KubernetesApiException missing = await Assert.ThrowsAsync<KubernetesApiException>(async () => await Register().ReadAsync(Ct));
        Assert.True(missing.IsNotFound);
    }

    [Fact]
    public async Task In_the_steady_state_a_replace_is_one_patch_and_no_read()
    {
        CasRegister<V1ConfigMap, Entry> register = Register();
        await register.CreateAsync(EntryCodec.Initial(Ns, Name), Ct);
        int reads = 0;
        _server.AfterRead = (_, _) => reads++;

        for (long revision = 1; revision <= 5; revision++)
        {
            Assert.Equal(new CasResult<Entry>(true, new Entry(revision, "v" + revision)), await register.ReplaceAsync(new Entry(revision, "v" + revision), Ct));
        }

        Assert.Equal(0, reads);
        Assert.Equal(5, _server.Writes.Count(w => w.Verb == "patch"));
        Assert.Equal(new Entry(5, "v5"), Stored());
    }

    [Fact]
    public async Task A_replace_of_any_other_revision_is_refused_with_the_value_held()
    {
        CasRegister<V1ConfigMap, Entry> register = Register();
        await register.CreateAsync(EntryCodec.Initial(Ns, Name), Ct);

        CasResult<Entry> refused = await register.ReplaceAsync(new Entry(2, "skip"), Ct);

        Assert.False(refused.Written);
        Assert.Equal(new Entry(0, ""), refused.Current);
        Assert.Equal(new Entry(0, ""), Stored());
    }

    [Fact]
    public async Task A_register_behind_another_writer_reads_once_and_refuses()
    {
        CasRegister<V1ConfigMap, Entry> mine = Register();
        CasRegister<V1ConfigMap, Entry> theirs = Register();
        await mine.CreateAsync(EntryCodec.Initial(Ns, Name), Ct);
        Assert.True((await theirs.ReplaceAsync(new Entry(1, "theirs"), Ct)).Written);

        // Mine remembers revision 0 and tries revision 1: the 409 makes it read, and revision 1 is taken.
        CasResult<Entry> result = await mine.ReplaceAsync(new Entry(1, "mine"), Ct);

        Assert.False(result.Written);
        Assert.Equal(new Entry(1, "theirs"), result.Current);
        Assert.True((await mine.ReplaceAsync(new Entry(2, "mine"), Ct)).Written);
    }

    [Fact]
    public async Task A_label_that_moved_the_version_alone_is_absorbed()
    {
        CasRegister<V1ConfigMap, Entry> register = Register();
        await register.CreateAsync(EntryCodec.Initial(Ns, Name), Ct);
        using KubernetesApi admin = _server.CreateClient();
        V1ConfigMap labelled = (await admin.GetAsync<V1ConfigMap>(Ns, Name, Ct))!;
        labelled.Metadata!.Labels = new() { ["team"] = "storage" };
        await admin.ReplaceAsync(labelled, cancellationToken: Ct);

        Assert.True((await register.ReplaceAsync(new Entry(1, "v1"), Ct)).Written);

        V1ConfigMap stored = _server.Get<V1ConfigMap>(Ns, Name)!;
        Assert.Equal("storage", stored.Metadata!.Labels!["team"]);
        Assert.Equal(new Entry(1, "v1"), Stored());
    }

    [Fact]
    public async Task A_replace_without_an_answer_throws_forgets_and_the_next_call_reads()
    {
        CasRegister<V1ConfigMap, Entry> register = Register();
        await register.CreateAsync(EntryCodec.Initial(Ns, Name), Ct);
        _server.Inject(FakeFault.LoseResponse("PATCH", "configmaps"));

        await Assert.ThrowsAsync<KubernetesTransportException>(async () => await register.ReplaceAsync(new Entry(1, "v1"), Ct));

        // Applied without its answer: the register reads again, and finds its own value at that revision.
        CasResult<Entry> again = await register.ReplaceAsync(new Entry(1, "v1"), Ct);
        Assert.False(again.Written);
        Assert.Equal(new Entry(1, "v1"), again.Current);
    }

    [Fact]
    public async Task Conflicts_in_a_row_are_bounded()
    {
        CasRegister<V1ConfigMap, Entry> register = Register(maxConflicts: 2);
        await register.CreateAsync(EntryCodec.Initial(Ns, Name), Ct);
        for (int i = 0; i < 3; i++)
        {
            _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Conflict, "PATCH", "configmaps"));
        }

        await Assert.ThrowsAsync<KubernetesConflictException>(async () => await register.ReplaceAsync(new Entry(1, "v1"), Ct));
        Assert.Equal(new Entry(0, ""), Stored());
    }

    [Fact]
    public async Task Sixteen_writers_racing_for_each_revision_make_exactly_one_winner_each()
    {
        var registers = new CasRegister<V1ConfigMap, Entry>[16];
        for (int i = 0; i < registers.Length; i++)
        {
            registers[i] = Register(maxConflicts: 64);
        }
        await registers[0].CreateAsync(EntryCodec.Initial(Ns, Name), Ct);

        for (long revision = 1; revision <= 20; revision++)
        {
            long target = revision;
            CasResult<Entry>[] results = await Task.WhenAll(registers.Select((register, i) =>
                Task.Run(async () => await register.ReplaceAsync(new Entry(target, "writer-" + i.ToString(CultureInfo.InvariantCulture)), Ct), Ct)));

            Assert.Single(results, r => r.Written);
            Entry winner = results.Single(r => r.Written).Current;
            Assert.All(results, r => Assert.Equal(winner, r.Current));
            Assert.Equal(winner, Stored());
        }
    }
}

/// <summary>The operation lock against the fake API server (PLAN L3, GA-9).</summary>
public sealed class OperationLockTests : IDisposable
{
    private const string Ns = "garnet";
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;
    private readonly OperationLock _lock;

    public OperationLockTests()
    {
        _server = new FakeApiServer(_time);
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
        _lock = new OperationLock(_api, new OperationLockOptions { Annotation = "example.com/operation-in-progress" });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private V1ConfigMap Cluster() => _server.Seed(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "cache", Namespace = Ns } });

    [Fact]
    public async Task A_free_lock_is_taken_and_reads_back()
    {
        OperationLockResult<V1ConfigMap> result = await _lock.AcquireAsync(Cluster(), "rolling-update", "controller", cancellationToken: Ct);

        Assert.True(result.Acquired);
        Assert.Equal(new OperationLockHolder("rolling-update", "controller", _time.GetUtcNow()), result.Holder);
        Assert.Equal("rolling-update:controller:2026-01-01T00:00:00Z", result.Resource.Metadata!.Annotations!["example.com/operation-in-progress"]);
        Assert.True(_lock.IsActive(result.Resource, out OperationLockHolder holder));
        Assert.Equal("controller", holder.Owner);
    }

    [Fact]
    public async Task An_active_lock_of_another_operation_or_owner_refuses_and_its_own_refreshes()
    {
        V1ConfigMap locked = (await _lock.AcquireAsync(Cluster(), "rolling-update", "controller", cancellationToken: Ct)).Resource;

        OperationLockResult<V1ConfigMap> other = await _lock.AcquireAsync(locked, "scale-down", "controller", cancellationToken: Ct);
        Assert.False(other.Acquired);
        Assert.Equal("rolling-update", other.Holder!.Value.Operation);
        Assert.False((await _lock.AcquireAsync(locked, "rolling-update", "another", cancellationToken: Ct)).Acquired);

        _time.Advance(TimeSpan.FromMinutes(5));
        OperationLockResult<V1ConfigMap> refreshed = await _lock.AcquireAsync(locked, "rolling-update", "controller", cancellationToken: Ct);
        Assert.True(refreshed.Acquired);
        Assert.Equal(_time.GetUtcNow(), refreshed.Holder!.Value.AcquiredAt);

        Assert.True((await _lock.AcquireAsync(refreshed.Resource, "scale-down", "controller", preempt: true, cancellationToken: Ct)).Acquired);
    }

    [Fact]
    public async Task An_expired_lock_is_taken()
    {
        V1ConfigMap locked = (await _lock.AcquireAsync(Cluster(), "rolling-update", "controller", cancellationToken: Ct)).Resource;
        _time.Advance(TimeSpan.FromMinutes(10));

        Assert.False(_lock.IsActive(locked, out _));
        Assert.True((await _lock.AcquireAsync(locked, "scale-down", "controller", cancellationToken: Ct)).Acquired);
    }

    [Fact]
    public async Task Two_loops_that_both_saw_the_lock_free_do_not_both_take_it()
    {
        V1ConfigMap seenByBoth = Cluster();

        Assert.True((await _lock.AcquireAsync(seenByBoth, "rolling-update", "rollout", cancellationToken: Ct)).Acquired);
        // The second loop decides on its stale copy: free. Its write carries that copy's version, gets a 409, and the
        // decision is made again on the object as it is (GA-9).
        OperationLockResult<V1ConfigMap> second = await _lock.AcquireAsync(seenByBoth, "scale-down", "scaler", cancellationToken: Ct);

        Assert.False(second.Acquired);
        Assert.Equal("rollout", second.Holder!.Value.Owner);
        Assert.Equal("rolling-update:rollout:2026-01-01T00:00:00Z", _server.Get<V1ConfigMap>(Ns, "cache")!.Metadata!.Annotations!["example.com/operation-in-progress"]);
    }

    [Fact]
    public async Task Only_its_owner_releases_a_lock()
    {
        V1ConfigMap locked = (await _lock.AcquireAsync(Cluster(), "rolling-update", "controller", cancellationToken: Ct)).Resource;

        V1ConfigMap kept = await _lock.ReleaseAsync(locked, "someone-else", Ct);
        Assert.NotNull(_lock.Read(kept));

        V1ConfigMap released = await _lock.ReleaseAsync(locked, "controller", Ct);
        Assert.Null(_lock.Read(released));
        Assert.False(_server.Get<V1ConfigMap>(Ns, "cache")!.Metadata!.Annotations?.ContainsKey("example.com/operation-in-progress") ?? false);
    }

    [Fact]
    public async Task A_lock_is_taken_on_an_object_as_read_and_with_plain_names()
    {
        V1ConfigMap cluster = Cluster();
        await Assert.ThrowsAsync<ArgumentException>(async () => await _lock.AcquireAsync(cluster, "rolling:update", "controller", cancellationToken: Ct));
        cluster.Metadata!.ResourceVersion = null;
        await Assert.ThrowsAsync<ArgumentException>(async () => await _lock.AcquireAsync(cluster, "rolling-update", "controller", cancellationToken: Ct));
    }

    [Fact]
    public void A_lock_that_does_not_read_is_no_lock()
    {
        var resource = new V1ConfigMap { Metadata = new V1ObjectMeta { Annotations = new() { ["example.com/operation-in-progress"] = "garbage" } } };
        Assert.Null(_lock.Read(resource));
        resource.Metadata.Annotations["example.com/operation-in-progress"] = "op:owner:not-a-time";
        Assert.Null(_lock.Read(resource));
        // Garnet.Operator's format reads as it is.
        resource.Metadata.Annotations["example.com/operation-in-progress"] = "scale-up:garnet-operator:2026-01-01T00:00:00.0000000Z";
        Assert.Equal(new OperationLockHolder("scale-up", "garnet-operator", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)), _lock.Read(resource));
    }
}

/// <summary>The heartbeat lease and its monitor against the fake API server, on the system clock (an informer watches).</summary>
public sealed class LeaseHeartbeatTests : IDisposable
{
    private const string Ns = "storage";
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly KubernetesApi _api;

    public LeaseHeartbeatTests() => _api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, RequestTimeout = TimeSpan.FromSeconds(10) });

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LeaseHeartbeat Heartbeat(string node) => new(_api, new LeaseHeartbeatOptions
    {
        Namespace = Ns,
        LeaseName = "heartbeat-" + node,
        Holder = "agent-" + node,
        Labels = new Dictionary<string, string> { ["example.com/heartbeat"] = "node" },
    });

    [Fact]
    public async Task A_heartbeat_creates_its_lease_then_renews_it_alone()
    {
        LeaseHeartbeat heartbeat = Heartbeat("n1");

        Assert.True(await heartbeat.BeatAsync(Ct));
        V1Lease created = _server.Get<V1Lease>(Ns, "heartbeat-n1")!;
        Assert.Equal("agent-n1", created.Spec!.HolderIdentity);
        Assert.Equal(40, created.Spec.LeaseDurationSeconds);
        Assert.Equal("node", created.Metadata!.Labels!["example.com/heartbeat"]);

        Assert.True(await heartbeat.BeatAsync(Ct));
        V1Lease renewed = _server.Get<V1Lease>(Ns, "heartbeat-n1")!;
        Assert.NotEqual(created.Metadata.ResourceVersion, renewed.Metadata!.ResourceVersion);
        Assert.True(renewed.Spec!.RenewTime > created.Spec.RenewTime);
        Assert.Equal("node", renewed.Metadata.Labels!["example.com/heartbeat"]);
        Assert.Equal(["create", "patch"], _server.Writes.Select(w => w.Verb));
    }

    [Fact]
    public async Task A_heartbeat_without_the_right_to_write_says_false()
    {
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Forbidden, "PATCH", "leases"));
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Forbidden, "PATCH", "leases"));

        Assert.False(await Heartbeat("n1").BeatAsync(Ct));
        Assert.False(await Heartbeat("n1").BeatAsync(Ct));
        Assert.True(await Heartbeat("n1").BeatAsync(Ct));
    }

    [Fact]
    public async Task A_renewal_past_its_own_bound_is_a_timeout_not_a_cancellation()
    {
        _server.Inject(FakeFault.Hang("PATCH", "leases"));
        var heartbeat = new LeaseHeartbeat(_api, new LeaseHeartbeatOptions
        {
            Namespace = Ns,
            LeaseName = "heartbeat-n1",
            Holder = "agent-n1",
            CallTimeout = TimeSpan.FromMilliseconds(100),
        });

        KubernetesTransportException late = await Assert.ThrowsAsync<KubernetesTransportException>(() => heartbeat.BeatAsync(Ct).AsTask());
        Assert.True(late.IsTimeout);

        // The caller's own cancellation stays one.
        _server.Inject(FakeFault.Hang("PATCH", "leases"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task beating = Heartbeat("n1").BeatAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => beating);
    }

    [Fact]
    public async Task A_monitor_vouches_for_a_node_once_it_saw_its_lease_change()
    {
        LeaseHeartbeat n1 = Heartbeat("n1");
        await n1.BeatAsync(Ct);
        await using var monitor = new LeaseHeartbeatMonitor(_api, Ns, "example.com/heartbeat=node");
        await monitor.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // Found at the first list: known, not vouched for.
        Assert.Null(monitor.SilenceOf("heartbeat-n1"));
        Assert.False(monitor.Vouches("heartbeat-n1", TimeSpan.FromMinutes(1)));
        Assert.NotNull(monitor.RenewalOf("heartbeat-n1"));

        await n1.BeatAsync(Ct);
        await Wait.Until(() => monitor.Vouches("heartbeat-n1", TimeSpan.FromMinutes(1)), "a renewal seen");
        Assert.False(monitor.Vouches("heartbeat-n1", TimeSpan.FromTicks(-1)));
        Assert.Equal(_server.Get<V1Lease>(Ns, "heartbeat-n1")!.Spec!.RenewTime!.Value.Value, monitor.RenewalOf("heartbeat-n1"));

        await _api.DeleteAsync<V1Lease>(Ns, "heartbeat-n1", cancellationToken: Ct);
        await Wait.Until(() => monitor.SilenceOf("heartbeat-n1") is null && monitor.RenewalOf("heartbeat-n1") is null, "the lease forgotten");
    }
}
