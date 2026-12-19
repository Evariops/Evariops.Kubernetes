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
