using System.Diagnostics;
using System.Globalization;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract;

/// <summary>The coordination cases (PLAN L3): leases, election, CAS register, lock, epochs, heartbeats.</summary>
public static partial class ContractSuite
{
    /// <summary>A lease of one second: the cases run on the real clock, and wait for leases to expire.</summary>
    private static LeaderElectorOptions Election(ContractContext c, string identity) => new()
    {
        LeaseName = "leader",
        Namespace = c.Namespace,
        Identity = identity,
        LeaseDuration = TimeSpan.FromSeconds(1),
        ClockSkewMargin = TimeSpan.FromMilliseconds(150),
        RetryPeriod = TimeSpan.FromMilliseconds(100),
        ExitDelay = TimeSpan.FromMilliseconds(100),
    };

    private static async Task LeaseFields(ContractContext c)
    {
        var renewed = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero).AddTicks(1_234_560);
        V1Lease created = await c.Api.CreateAsync(new V1Lease
        {
            Metadata = new V1ObjectMeta { Name = "released", Namespace = c.Namespace },
            Spec = new V1LeaseSpec { HolderIdentity = "", LeaseDurationSeconds = 1, LeaseTransitions = 3, RenewTime = renewed, AcquireTime = renewed },
        }, cancellationToken: c.CancellationToken);

        V1Lease read = (await c.Api.GetAsync<V1Lease>(c.Namespace, "released", c.CancellationToken))!;
        // client-go and KubernetesClient read an empty holder as released, and a missing one as a missing lease.
        Check.Equal("", read.Spec?.HolderIdentity, "holderIdentity");
        Check.Equal(new MicroTime(renewed), read.Spec!.RenewTime!.Value, "renewTime, to the microsecond");
        Check.True(read.Metadata?.CreationTimestamp is not null, "a creation timestamp");
        Check.Equal(read.Metadata!.CreationTimestamp!.Value.Value.ToUnixTimeSeconds(), LeadershipTerm.Of(read).LeaseCreated.ToUnixTimeSeconds(), "the term's creation");
        Check.Equal(3, LeadershipTerm.Of(created).Transitions, "the term's transitions");
    }

    private static async Task UnchangedReplace(ContractContext c)
    {
        V1Lease created = await c.Api.CreateAsync(new V1Lease
        {
            Metadata = new V1ObjectMeta { Name = "same", Namespace = c.Namespace },
            Spec = new V1LeaseSpec { HolderIdentity = "a", LeaseDurationSeconds = 15 },
        }, cancellationToken: c.CancellationToken);

        V1Lease replaced = await c.Api.ReplaceAsync(created, cancellationToken: c.CancellationToken);

        Check.Equal(created.Metadata!.ResourceVersion, replaced.Metadata!.ResourceVersion, "the version of an unchanged replace");
    }

    private static async Task ElectorRelease(ContractContext c)
    {
        using var a = new LeaderElector(c.Api, Election(c, "pod-a"));
        using var stopA = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        Task runA = a.RunAsync(stopA.Token);
        await a.WaitForLeadershipAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
        LeadershipTerm term = a.Term!.Value;
        await Task.Delay(500, c.CancellationToken);
        Check.True(a.IsLeader, "pod-a leading after a few renewals");
        V1Lease renewed = (await c.Api.GetAsync<V1Lease>(c.Namespace, "leader", c.CancellationToken))!;
        Check.Equal("pod-a", renewed.Spec?.HolderIdentity, "holder");
        Check.True(renewed.Spec!.RenewTime!.Value > renewed.Spec.AcquireTime!.Value, "renewed since acquired");

        await stopA.CancelAsync();
        await runA.WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
        Check.True(await a.ReleaseAsync(c.CancellationToken), "released");
        V1Lease released = (await c.Api.GetAsync<V1Lease>(c.Namespace, "leader", c.CancellationToken))!;
        Check.Equal("", released.Spec?.HolderIdentity, "an empty holder");
        Check.Equal(1, released.Spec!.LeaseDurationSeconds, "a duration of one second");

        using var b = new LeaderElector(c.Api, Election(c, "pod-b"));
        using var stopB = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        long started = Stopwatch.GetTimestamp();
        Task runB = b.RunAsync(stopB.Token);
        await b.WaitForLeadershipAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
        Check.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(0.9), "a released lease taken without waiting for it to expire");
        Check.True(b.Term > term, "a newer term");
        await stopB.CancelAsync();
        await runB.WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
    }

    private static async Task ElectorTakeover(ContractContext c)
    {
        using var a = new LeaderElector(c.Api, Election(c, "pod-a"));
        using var stopA = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        Task runA = a.RunAsync(stopA.Token);
        await a.WaitForLeadershipAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
        LeadershipTerm term = a.Term!.Value;
        // pod-a stops without releasing: its lease goes silent.
        await stopA.CancelAsync();
        await runA.WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);

        using var b = new LeaderElector(c.Api, Election(c, "pod-b"));
        using var stopB = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        long started = Stopwatch.GetTimestamp();
        Task runB = b.RunAsync(stopB.Token);
        await b.WaitForLeadershipAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
        TimeSpan waited = Stopwatch.GetElapsedTime(started);

        Check.True(waited >= TimeSpan.FromSeconds(1), $"a full lease duration from the first sighting (waited {waited.TotalMilliseconds:0} ms)");
        Check.True(waited < TimeSpan.FromSeconds(5), $"taken soon after (waited {waited.TotalMilliseconds:0} ms)");
        Check.Equal(term.Transitions + 1, b.Term!.Value.Transitions, "one more transition");
        await stopB.CancelAsync();
        await runB.WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
    }

    private static async Task ElectorDeposed(ContractContext c)
    {
        using var a = new LeaderElector(c.Api, Election(c, "pod-a"));
        Task runA = a.RunAsync(c.CancellationToken);
        await a.WaitForLeadershipAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);

        V1Lease lease = (await c.Api.GetAsync<V1Lease>(c.Namespace, "leader", c.CancellationToken))!;
        lease.Spec!.HolderIdentity = "intruder";
        lease.Spec.LeaseTransitions = (lease.Spec.LeaseTransitions ?? 0) + 1;
        await c.Api.ReplaceAsync(lease, cancellationToken: c.CancellationToken);

        try
        {
            await runA.WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
            throw new ContractException("Expected the deposed leader's run to throw");
        }
        catch (LeadershipLostException exception)
        {
            Check.True(exception.Message.Contains("intruder", StringComparison.Ordinal), "the new holder named: " + exception.Message);
        }
        Check.True(!a.IsLeader && a.LeadershipEnded.IsCancellationRequested, "the leadership ended");
        Check.Equal("intruder", (await c.Api.GetAsync<V1Lease>(c.Namespace, "leader", c.CancellationToken))!.Spec?.HolderIdentity, "the intruder keeps it");
    }

    private static async Task ResourceLeaseCycle(ContractContext c)
    {
        var a = new LeaseManager(c.Api, new LeaseManagerOptions { Namespace = c.Namespace, Identity = "pod-a" });
        var b = new LeaseManager(c.Api, new LeaseManagerOptions { Namespace = c.Namespace, Identity = "pod-b" });

        ResourceLease held = await a.TryAcquireAsync("volume-1", TimeSpan.FromSeconds(30), cancellationToken: c.CancellationToken)
            ?? throw new ContractException("Expected the lease");
        Check.True(await held.RenewAsync(c.CancellationToken), "renewed");
        Check.True(await b.TryAcquireAsync("volume-1", TimeSpan.FromSeconds(30), cancellationToken: c.CancellationToken) is null, "held against another");
        Check.Equal<bool?>(true, await b.IsHeldAsync("volume-1", c.CancellationToken), "held");
        Check.True(await held.ReleaseAsync(c.CancellationToken), "released");
        Check.True(await c.Api.GetAsync<V1Lease>(c.Namespace, "volume-1", c.CancellationToken) is null, "deleted");
        Check.True(await b.TryAcquireAsync("volume-1", TimeSpan.FromSeconds(30), cancellationToken: c.CancellationToken) is not null, "free again");
    }

    private sealed record Slot(long Revision, string Value);

    private sealed class SlotCodec : ICasRegisterCodec<V1ConfigMap, Slot>
    {
        public static SlotCodec Instance { get; } = new();

        public Slot Read(V1ConfigMap resource)
            => resource.Data is { } data && data.TryGetValue("revision", out string? raw) && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long revision)
                ? new Slot(revision, data.GetValueOrDefault("value") ?? "")
                : throw new InvalidDataException("no revision");

        public void Write(V1ConfigMap resource, Slot value)
        {
            resource.Data ??= [];
            resource.Data["revision"] = value.Revision.ToString(CultureInfo.InvariantCulture);
            resource.Data["value"] = value.Value;
        }

        public long RevisionOf(Slot value) => value.Revision;
    }

    private static V1ConfigMap Anchor(ContractContext c) => new()
    {
        Metadata = new V1ObjectMeta { Name = "anchor", Namespace = c.Namespace },
        Data = new() { ["revision"] = "0", ["value"] = "" },
    };

    private static async Task CasRegisterStale(ContractContext c)
    {
        var mine = new CasRegister<V1ConfigMap, Slot>(c.Api, c.Namespace, "anchor", SlotCodec.Instance);
        var theirs = new CasRegister<V1ConfigMap, Slot>(c.Api, c.Namespace, "anchor", SlotCodec.Instance);
        Check.True(await mine.CreateAsync(Anchor(c), c.CancellationToken), "created");
        Check.True(!await theirs.CreateAsync(Anchor(c), c.CancellationToken), "created once");
        Check.True((await mine.ReplaceAsync(new Slot(1, "one"), c.CancellationToken)).Written, "revision 1");

        V1ConfigMap labelled = (await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "anchor", c.CancellationToken))!;
        labelled.Metadata!.Labels = new() { ["team"] = "storage" };
        await c.Api.ReplaceAsync(labelled, cancellationToken: c.CancellationToken);
        Check.True((await mine.ReplaceAsync(new Slot(2, "two"), c.CancellationToken)).Written, "revision 2, the label absorbed");

        CasResult<Slot> refused = await theirs.ReplaceAsync(new Slot(2, "theirs"), c.CancellationToken);
        Check.True(!refused.Written, "a stale revision refused");
        Check.Equal(new Slot(2, "two"), refused.Current, "the value held");
        V1ConfigMap stored = (await c.Api.GetAsync<V1ConfigMap>(c.Namespace, "anchor", c.CancellationToken))!;
        Check.Equal("storage", stored.Metadata?.Labels?["team"], "the label kept");
    }

    private static async Task CasRegisterRace(ContractContext c)
    {
        var registers = new CasRegister<V1ConfigMap, Slot>[16];
        for (int i = 0; i < registers.Length; i++)
        {
            registers[i] = new CasRegister<V1ConfigMap, Slot>(c.Api, c.Namespace, "anchor", SlotCodec.Instance, maxConflicts: 64);
        }
        await registers[0].CreateAsync(Anchor(c), c.CancellationToken);
        for (long revision = 1; revision <= 10; revision++)
        {
            var writes = new Task<CasResult<Slot>>[registers.Length];
            for (int i = 0; i < registers.Length; i++)
            {
                CasRegister<V1ConfigMap, Slot> register = registers[i];
                var next = new Slot(revision, "writer-" + i.ToString(CultureInfo.InvariantCulture));
                writes[i] = Task.Run(async () => await register.ReplaceAsync(next, c.CancellationToken), c.CancellationToken);
            }
            CasResult<Slot>[] results = await Task.WhenAll(writes);
            int winners = 0;
            foreach (CasResult<Slot> result in results)
            {
                winners += result.Written ? 1 : 0;
                Check.Equal(revision, result.Current.Revision, "every writer sees the revision");
            }
            Check.Equal(1, winners, $"winners of revision {revision}");
        }
    }

    private static async Task OperationLockStale(ContractContext c)
    {
        var locks = new OperationLock(c.Api, new OperationLockOptions { Annotation = "example.com/operation-in-progress" });
        V1ConfigMap seenByBoth = await c.Api.CreateAsync(ConfigMap(c, "cluster"), cancellationToken: c.CancellationToken);

        Check.True((await locks.AcquireAsync(seenByBoth, "rolling-update", "rollout", cancellationToken: c.CancellationToken)).Acquired, "the first loop takes it");
        OperationLockResult<V1ConfigMap> second = await locks.AcquireAsync(seenByBoth, "scale-down", "scaler", cancellationToken: c.CancellationToken);
        Check.True(!second.Acquired, "the second loop, decided on a stale copy, refused");
        Check.Equal("rollout", second.Holder?.Owner, "the holder");

        V1ConfigMap released = await locks.ReleaseAsync(second.Resource, "rollout", c.CancellationToken);
        Check.True(locks.Read(released) is null, "released by its owner");
    }

    private sealed class FixedLeadership(LeadershipTerm term) : ILeadership
    {
        public bool IsLeader => true;

        public LeadershipTerm? Term => term;

        public DateTimeOffset? LeaderSince => DateTimeOffset.UnixEpoch;

        public CancellationToken LeadershipEnded => CancellationToken.None;

        public Task WaitForLeadershipAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static async Task EpochJudges(ContractContext c)
    {
        await c.Api.CreateAsync(new V1Lease
        {
            Metadata = new V1ObjectMeta
            {
                Name = "app-epoch-0123456789ab",
                Namespace = c.Namespace,
                Labels = new() { ["example.com/execution-epoch"] = "true" },
                Annotations = new() { ["example.com/term"] = "5" },
            },
            Spec = new V1LeaseSpec { HolderIdentity = "pod-old.0123456789ab", LeaseDurationSeconds = 1 },
        }, cancellationToken: c.CancellationToken);
        var epoch = new ExecutionEpoch(c.Api, new FixedLeadership(new LeadershipTerm(10)), new ExecutionEpochOptions
        {
            Namespace = c.Namespace,
            Identity = "pod-new",
            LeasePrefix = "app-epoch-",
            LabelKey = "example.com/execution-epoch",
            TermAnnotation = "example.com/term",
            LeaseDuration = TimeSpan.FromSeconds(1),
            RenewInterval = TimeSpan.FromMilliseconds(200),
            Retention = TimeSpan.FromSeconds(2),
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        Task run = epoch.RunAsync(stop.Token);

        await Eventually(() => epoch.HasEnded("pod-old.0123456789ab") ? "" : null, "the silent epoch ended");
        Check.True(epoch.PreviousLeadersEnded, "the previous leaders ended");
        Check.True(epoch.IsEstablished, "this epoch established");
        V1Lease own = (await c.Api.GetAsync<V1Lease>(c.Namespace, epoch.LeaseName, c.CancellationToken))!;
        Check.Equal("10", own.Metadata?.Annotations?["example.com/term"], "this epoch's term");
        for (int i = 0; i < 100 && await c.Api.GetAsync<V1Lease>(c.Namespace, "app-epoch-0123456789ab", c.CancellationToken) is not null; i++)
        {
            await Task.Delay(100, c.CancellationToken);
        }
        Check.True(await c.Api.GetAsync<V1Lease>(c.Namespace, "app-epoch-0123456789ab", c.CancellationToken) is null, "the silent lease deleted past its retention");

        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
    }

    private static async Task Heartbeat(ContractContext c)
    {
        var heartbeat = new LeaseHeartbeat(c.Api, new LeaseHeartbeatOptions
        {
            Namespace = c.Namespace,
            LeaseName = "heartbeat-node-1",
            Holder = "agent-node-1",
            Labels = new Dictionary<string, string> { ["example.com/heartbeat"] = "node" },
        });
        Check.True(await heartbeat.BeatAsync(c.CancellationToken), "created");
        V1Lease created = (await c.Api.GetAsync<V1Lease>(c.Namespace, "heartbeat-node-1", c.CancellationToken))!;
        await using var monitor = new LeaseHeartbeatMonitor(c.Api, c.Namespace, "example.com/heartbeat=node");
        await monitor.WaitForSyncAsync(c.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), c.CancellationToken);
        Check.True(!monitor.Vouches("heartbeat-node-1", TimeSpan.FromMinutes(1)), "a lease found at the first list vouches for nothing");

        Check.True(await heartbeat.BeatAsync(c.CancellationToken), "renewed");
        V1Lease renewed = (await c.Api.GetAsync<V1Lease>(c.Namespace, "heartbeat-node-1", c.CancellationToken))!;
        Check.True(renewed.Metadata!.ResourceVersion != created.Metadata!.ResourceVersion, "a new version");
        Check.True(renewed.Spec!.RenewTime!.Value > created.Spec!.RenewTime!.Value, "a later renewal");
        Check.Equal("node", renewed.Metadata.Labels?["example.com/heartbeat"], "the label kept");
        await Eventually(() => monitor.Vouches("heartbeat-node-1", TimeSpan.FromMinutes(1)) ? "" : null, "the renewal seen");
    }
}
