using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>The engine's budgets (annex C).</summary>
public sealed class OperatorAllocationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void A_known_key_is_added_taken_and_done_without_allocating(int damping)
    {
        using var queue = new WorkQueue<ResourceKey>(new WorkQueueOptions { DampingBurst = damping, DampingPeriod = TimeSpan.FromTicks(1) });
        var key = new ResourceKey("shop", "web");

        long bytes = Measure.Bytes(() =>
        {
            queue.Add(key);
            Measure.Synchronously(queue.GetAsync());
            queue.Done(key, success: true);
        });

        Measure.Report($"WorkQueue add, take, done of a known key (damping {damping}): {bytes} B");
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void A_deadline_that_replaces_another_allocates_nothing()
    {
        using var queue = new WorkQueue<ResourceKey>();
        var key = new ResourceKey("shop", "web");
        long delay = 0;

        long bytes = Measure.Bytes(() =>
        {
            // Each one earlier than the last: the deadline is replaced, the timer moved.
            queue.AddAfter(key, TimeSpan.FromHours(23) - TimeSpan.FromTicks(++delay));
        });

        Measure.Report($"WorkQueue AddAfter that moves a deadline: {bytes} B");
        Assert.Equal(0, bytes);
    }
}

/// <summary>A pass with nothing to do, through the runtime alone: the resource cached, its finalizer set, a controller that decides nothing.</summary>
public sealed class IdlePassAllocationTests
{
    private sealed class Idle : IEntityController<Models.V1ConfigMap>, IEntityFinalizer<Models.V1ConfigMap>
    {
        public string Identifier => "tests.evariops.io/cleanup";

        public ValueTask<ReconcileResult> ReconcileAsync(Models.V1ConfigMap entity, ReconcileContext context) => new(ReconcileResult.Done);

        public ValueTask<ReconcileResult> FinalizeAsync(Models.V1ConfigMap entity, ReconcileContext context) => new(ReconcileResult.Done);
    }

    [Fact]
    public async Task A_pass_with_nothing_to_do_allocates_nothing_in_the_engine()
    {
        using var server = new Testing.FakeApiServer { BookmarkInterval = null };
        using KubernetesApi api = server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        server.Seed(new Models.V1ConfigMap
        {
            Metadata = new Models.V1ObjectMeta { Name = "web", Namespace = "shop", Finalizers = ["tests.evariops.io/cleanup"] },
        });
        var idle = new Idle();
        await using var runtime = new EntityRuntime<Models.V1ConfigMap>(api, idle, idle, options: new EntityRuntimeOptions
        {
            Watch = new InformerOptions { Namespace = "shop" },
        });
        await runtime.StartManualAsync(TestContext.Current.CancellationToken);
        ReconcileContext context = runtime.NewContext();
        var key = new ResourceKey("shop", "web");
        context.Key = key;
        context.CancellationToken = CancellationToken.None;

        long bytes = Measure.Bytes(() => Measure.Synchronously(runtime.PassAsync(key, context)));

        Measure.Report($"Idle pass (runtime alone, resync scheduled): {bytes} B");
        Assert.Equal(Budgets.IdlePass, bytes);
    }
}

/// <summary>The status writer's pass with nothing to write: the status computed again, the same as the one written.</summary>
public sealed class StatusWriterAllocationTests
{
    private static Models.V1Deployment Deployment() => new()
    {
        Metadata = new Models.V1ObjectMeta { Name = "web", Namespace = "shop", Uid = "u-1", ResourceVersion = "42", Generation = 3 },
        Spec = new Models.V1DeploymentSpec { Replicas = 3 },
        Status = new Models.V1DeploymentStatus
        {
            Replicas = 3,
            ReadyReplicas = 3,
            ObservedGeneration = 3,
            Conditions =
            [
                new Models.V1DeploymentCondition { Type = "Available", Status = "True", Reason = "MinimumReplicasAvailable" },
                new Models.V1DeploymentCondition { Type = "Progressing", Status = "True", Reason = "NewReplicaSetAvailable" },
            ],
        },
    };

    [Fact]
    public void An_unchanged_status_is_skipped_without_allocating()
    {
        using var server = new Testing.FakeApiServer { BookmarkInterval = null };
        using KubernetesApi api = server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        var writer = new StatusWriter<Models.V1Deployment>(api);
        Models.V1Deployment original = Deployment();
        Models.V1Deployment modified = Deployment();

        long bytes = Measure.Bytes(() => Measure.Synchronously(writer.WriteAsync(original, modified)));

        Measure.Report($"StatusWriter, unchanged status skipped: {bytes} B");
        Assert.Equal(Budgets.StatusSkipped, bytes);
    }

    private enum Idle
    {
        Synced,
    }

    /// <summary>A reconciler whose keys are in sync: it observes a value from memory, and does nothing.</summary>
    private sealed class InSync(Diagnostics.IKubernetesLog log) : Reconciler<int, int, int, Idle>("InSync", new ReconcilerOptions { Log = log, DampingBurst = 0 })
    {
        protected override ValueTask<int> ObserveAsync(int key, CancellationToken cancellationToken) => new(key);

        protected override Verdict<int, Idle> Decide(in int observation) => Verdict<int, Idle>.NoOp(Idle.Synced);

        protected override ValueTask<ActionResult> ActAsync(int key, int action, CancellationToken cancellationToken) => new(ActionResult.Applied);

        protected override bool IsSettled(Idle blocker) => true;
    }

    /// <summary>Every level on, every line dropped: a stable state must not even format one.</summary>
    private sealed class Listening : Diagnostics.IKubernetesLog
    {
        public bool IsEnabled(Diagnostics.KubernetesLogLevel level) => true;

        public void Write(Diagnostics.KubernetesLogLevel level, string category, string message, Exception? exception)
        {
        }
    }

    [Fact]
    public void A_reconcile_pass_that_does_nothing_allocates_nothing_its_log_on()
    {
        var reconciler = new InSync(new Listening());

        long bytes = Measure.Bytes(() =>
        {
            reconciler.Requeue(7, EdgeCause.Resync);
            if (!reconciler.Queue.TryTake(out int key))
            {
                throw new InvalidOperationException("The key is not queued.");
            }
            Task pass = reconciler.PassAsync(key, CancellationToken.None);
            if (!pass.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("The pass did not complete synchronously.");
            }
        });

        Measure.Report($"Reconciler pass without action (wake, take, observe, decide, publish, trace): {bytes} B");
        Assert.Equal(Budgets.ReconcilePassWithoutAction, bytes);
    }
}

/// <summary>Tests that count the bytes of every thread: they run alone, or the other tests' bytes are theirs.</summary>
[CollectionDefinition(nameof(ProcessWide), DisableParallelization = true)]
public sealed class ProcessWide;

/// <summary>An Event aggregated in its window (annex C): no allocation, no request, no wake of the writer.</summary>
[Collection(nameof(ProcessWide))]
public sealed class EventAllocationTests
{
    [Fact]
    public async Task A_repeat_within_its_interval_allocates_nothing_and_writes_nothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var server = new Testing.FakeApiServer { BookmarkInterval = null };
        using KubernetesApi api = server.CreateClient();
        var pod = server.Seed(new Models.V1Pod { Metadata = new Models.V1ObjectMeta { Name = "web-0", Namespace = "shop" } });
        var recorder = new EventRecorder(api, new EventRecorderOptions { ReportingController = "shop.example.com/operator", ReportingInstance = "op-0" });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task run = recorder.RunAsync(stop.Token);
        recorder.Normal(pod, "Scaled", "3 replicas");
        for (int i = 0; i < 500 && server.Writes.Count == 0; i++)
        {
            await Task.Delay(10, ct);
        }
        int writes = server.Writes.Count;
        Assert.Equal(1, writes);

        // The written Event waits for its series interval: a repeat only counts.
        long bytes = Measure.Bytes(() => recorder.Normal(pod, "Scaled", "3 replicas"));
        Measure.Report($"Event aggregated in its window: {bytes} B");
        Assert.Equal(0, bytes);
        // Nor on the writer's thread: a repeat does not wake it (each wake cost ~400 B there, PLAN LP).
        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < 10_000; i++)
        {
            recorder.Normal(pod, "Scaled", "3 replicas");
        }
        await Task.Delay(50, ct);
        long process = GC.GetTotalAllocatedBytes(precise: true) - before;
        Measure.Report($"10,000 aggregated Events, every thread: {process} B");
        Assert.InRange(process, 0, 64 * 1024);
        Assert.Equal(writes, server.Writes.Count);
        await stop.CancelAsync();
        await run;
    }
}
