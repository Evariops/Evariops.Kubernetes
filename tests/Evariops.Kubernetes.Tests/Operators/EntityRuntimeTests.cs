using System.Collections.Concurrent;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The per-entity runtime against the fake API server, pass by pass (PLAN L4).</summary>
public sealed class EntityRuntimeTests : IAsyncDisposable
{
    private const string Ns = "shop";
    private const string Finalizer = "tests.evariops.io/cleanup";
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;
    private readonly KubernetesApi _admin;
    private readonly Controller _controller = new();
    private ReconcileDriver<Gadget>? _driver;

    public EntityRuntimeTests()
    {
        _server = new FakeApiServer(_time) { BookmarkInterval = null };
        _server.Register<Gadget>();
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
        _admin = _server.CreateClient(o => o with { ReadRetries = 0 });
    }

    public async ValueTask DisposeAsync()
    {
        if (_driver is not null)
        {
            await _driver.DisposeAsync();
        }
        _api.Dispose();
        _admin.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Controller : IEntityController<Gadget>, IEntityFinalizer<Gadget>
    {
        // The runtime runs two workers: the calls of different keys may come at once.
        public ConcurrentQueue<string> Calls { get; } = new();
        public Func<Gadget, ReconcileResult> Reconcile { get; set; } = _ => ReconcileResult.Done;
        public Func<Gadget, ReconcileResult> Finalize { get; set; } = _ => ReconcileResult.Done;
        public Func<Gadget, bool> Deleted { get; set; } = _ => true;
        public IReadOnlyList<string> Legacy { get; set; } = [];

        public string Identifier => Finalizer;

        public IReadOnlyList<string> LegacyIdentifiers => Legacy;

        public Func<Gadget, ReconcileContext, ValueTask>? ReconcileAsyncWith { get; set; }

        public async ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context)
        {
            Calls.Enqueue($"reconcile {entity.Metadata!.Name} size {entity.Spec!.Size}");
            if (ReconcileAsyncWith is { } with)
            {
                await with(entity, context);
            }
            return Reconcile(entity);
        }

        public ValueTask<ReconcileResult> FinalizeAsync(Gadget entity, ReconcileContext context)
        {
            Calls.Enqueue($"finalize {entity.Metadata!.Name}");
            return ValueTask.FromResult(Finalize(entity));
        }

        public ValueTask DeletedAsync(Gadget last, ReconcileContext context)
        {
            Calls.Enqueue($"deleted {last.Metadata!.Name} size {last.Spec!.Size}");
            return Deleted(last) ? default : throw new InvalidOperationException("the hook failed");
        }
    }

    private async Task<ReconcileDriver<Gadget>> StartAsync(EntityRuntimeOptions? options = null, bool finalizer = true)
    {
        var runtime = new EntityRuntime<Gadget>(_api, _controller, finalizer ? _controller : null, options: (options ?? new EntityRuntimeOptions()) with
        {
            Watch = new InformerOptions { Namespace = Ns },
            Queue = new WorkQueueOptions { DampingBurst = 0, Random = new Random(1) },
        });
        _driver = await ReconcileDriver<Gadget>.StartAsync(runtime, Ct);
        return _driver;
    }

    private Gadget Stored(string name) => _server.Get<Gadget>(Ns, name)!;

    [Fact]
    public async Task A_new_resource_gets_its_finalizer_first_then_is_reconciled_once()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync();

        IReadOnlyList<DrivenPass> passes = await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Equal(["reconcile a size 1"], _controller.Calls);
        Assert.Equal([Finalizer], Stored("a").Metadata!.Finalizers);
        Assert.All(passes, p => Assert.True(p.Success));
        Assert.Equal(1, driver.Runtime.Queue.Scheduled);
    }

    [Fact]
    public async Task A_change_of_the_status_alone_is_not_queued_and_a_change_of_the_spec_is()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync();
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        _controller.Calls.Clear();

        Gadget status = Stored("a");
        status.Status = new GadgetStatus { Phase = "Running" };
        await _admin.ReplaceStatusAsync(status, cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.Empty(_controller.Calls);

        Gadget spec = Stored("a");
        spec.Spec!.Size = 2;
        await _admin.ReplaceAsync(spec, cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.Equal(["reconcile a size 2"], _controller.Calls);
    }

    [Fact]
    public async Task A_deletion_runs_the_finalizer_removes_it_and_tells_the_controller_with_the_last_state()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a", size: 7), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync();
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        _controller.Calls.Clear();

        await _admin.DeleteAsync<Gadget>(Ns, "a", cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Equal(["finalize a", "deleted a size 7"], _controller.Calls);
        Assert.Null(_server.Get<Gadget>(Ns, "a"));
        Assert.Equal(0, driver.Runtime.Queue.Scheduled);
    }

    [Fact]
    public async Task A_failing_finalizer_keeps_the_resource_and_is_backed_off()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync();
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        _controller.Finalize = _ => ReconcileResult.Failure("the database is still there");

        await _admin.DeleteAsync<Gadget>(Ns, "a", cancellationToken: Ct);
        IReadOnlyList<DrivenPass> passes = await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.False(passes[^1].Success);
        Assert.NotNull(_server.Get<Gadget>(Ns, "a"));
        _controller.Finalize = _ => ReconcileResult.Done;
        _time.Advance(TimeSpan.FromSeconds(2));
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.Null(_server.Get<Gadget>(Ns, "a"));
    }

    [Fact]
    public async Task A_legacy_finalizer_is_migrated_in_one_patch_and_a_third_partys_is_kept()
    {
        Gadget gadget = Gadget.Of(Ns, "a");
        gadget.Metadata!.Finalizers = ["old.evariops.io/cleanup", "someone.else/guard"];
        await _admin.CreateAsync(gadget, cancellationToken: Ct);
        _controller.Legacy = ["old.evariops.io/cleanup"];
        ReconcileDriver<Gadget> driver = await StartAsync();

        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Equal(["someone.else/guard", Finalizer], Stored("a").Metadata!.Finalizers);
        Assert.Equal(1, _server.Writes.Count(w => w.Verb == "patch" && w.Resource == "gadgets"));
    }

    [Fact]
    public async Task A_finalizer_patch_that_meets_a_concurrent_write_reads_again_and_keeps_the_others()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync();
        await driver.SettleAsync(_server, Ct);
        // Another writer adds its finalizer between the cache's read and the runtime's patch.
        Gadget other = Stored("a");
        other.Metadata!.Finalizers = ["someone.else/guard"];
        await _admin.ReplaceAsync(other, cancellationToken: Ct);

        DrivenPass? pass = await driver.RunOnceAsync(Ct);

        Assert.True(pass!.Success);
        Assert.Equal(["someone.else/guard", Finalizer], Stored("a").Metadata!.Finalizers);
    }

    [Fact]
    public async Task A_paused_resource_is_not_reconciled_says_so_in_its_status_and_resumes()
    {
        Gadget gadget = Gadget.Of(Ns, "a");
        gadget.Metadata!.Annotations = new() { ["tests.evariops.io/paused"] = "true" };
        await _admin.CreateAsync(gadget, cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync(new EntityRuntimeOptions
        {
            PauseAnnotation = "tests.evariops.io/paused",
            PausedCondition = "ReconcilePaused",
            FieldManager = "tests-runtime",
        });

        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Empty(_controller.Calls);
        // The finalizer is set even while paused: the deletion stays ordered.
        Assert.Equal([Finalizer], Stored("a").Metadata!.Finalizers);
        Assert.Equal(Conditions.True, Conditions.Find(Stored("a").Status?.Conditions, "ReconcilePaused")?.Status);

        Gadget resumed = Stored("a");
        resumed.Metadata!.Annotations!.Remove("tests.evariops.io/paused");
        await _admin.ReplaceAsync(resumed, cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Equal(["reconcile a size 1"], _controller.Calls);
        V1Condition condition = Conditions.Find(Stored("a").Status?.Conditions, "ReconcilePaused")!;
        Assert.Equal(Conditions.False, condition.Status);
        Assert.Equal("Resumed", condition.Reason);
    }

    // Nothing called StatusWriter.Forget: what was written for each resource stayed for the life of the process.
    [Fact]
    public async Task A_status_writer_forgets_a_deleted_resource_and_keeps_the_others()
    {
        var writer = new StatusWriter<Gadget>(_api);
        using KubernetesApi other = _server.CreateClient();
        var stranger = new StatusWriter<Gadget>(other);
        _controller.ReconcileAsyncWith = async (gadget, _) =>
        {
            Gadget modified = gadget.DeepCopy();
            modified.Status = new GadgetStatus { Phase = "Running" };
            await writer.WriteAsync(gadget, modified, Ct);
        };
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        await _admin.CreateAsync(Gadget.Of(Ns, "b"), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync(finalizer: false);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.Equal(2, writer.Known);
        Gadget kept = Stored("a").DeepCopy();
        kept.Status!.Phase = "Seen";
        await stranger.WriteAsync(Stored("a"), kept, Ct);

        await _admin.DeleteAsync<Gadget>(Ns, "a", cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Equal(1, writer.Known);
        // A writer over another client is not this runtime's.
        Assert.Equal(1, stranger.Known);
    }

    // Applied under the controller's own field manager, the pause removed the status the controller had applied.
    [Fact]
    public async Task A_pause_leaves_the_controllers_status_in_place_but_for_its_readiness()
    {
        var writer = new StatusWriter<Gadget>(_admin, new StatusWriterOptions { FieldManager = "gadgets" });
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        _controller.ReconcileAsyncWith = async (gadget, _) =>
        {
            Gadget modified = gadget.DeepCopy();
            modified.Status ??= new GadgetStatus();
            modified.Status.Phase = "Running";
            modified.Status.Conditions ??= [];
            Conditions.Set(modified.Status.Conditions, "Ready", Conditions.True, "Up", null, gadget.Metadata!.Generation, _time.GetUtcNow());
            await writer.WriteAsync(gadget, modified, Ct);
        };
        ReconcileDriver<Gadget> driver = await StartAsync(new EntityRuntimeOptions
        {
            PauseAnnotation = "tests.evariops.io/paused",
            PausedCondition = "ReconcilePaused",
            ReadyCondition = "Ready",
            FieldManager = "gadgets",
        }, finalizer: false);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.True(Conditions.IsTrue(Stored("a").Status!.Conditions, "Ready"));

        await _admin.PatchAsync<Gadget>(Ns, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"annotations":{"tests.evariops.io/paused":"true"}}}"""), cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        GadgetStatus paused = Stored("a").Status!;
        Assert.Equal("Running", paused.Phase);
        Assert.True(Conditions.IsTrue(paused.Conditions, "ReconcilePaused"));
        V1Condition ready = Conditions.Find(paused.Conditions, "Ready")!;
        Assert.Equal((Conditions.False, "Paused"), (ready.Status, ready.Reason));
        int writes = _server.Writes.Count;
        _time.Advance(TimeSpan.FromSeconds(31));
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.Equal(writes, _server.Writes.Count);

        // Resumed: the pass writes the same status as before the pause, which is not what is stored any more.
        await _admin.PatchAsync<Gadget>(Ns, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"annotations":{"tests.evariops.io/paused":null}}}"""), cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        GadgetStatus resumed = Stored("a").Status!;
        Assert.Equal("Running", resumed.Phase);
        Assert.True(Conditions.IsTrue(resumed.Conditions, "Ready"));
        Assert.False(Conditions.IsTrue(resumed.Conditions, "ReconcilePaused"));
    }

    [Fact]
    public async Task A_fresh_read_shows_a_pass_what_is_stored_and_not_what_is_cached()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync(new EntityRuntimeOptions { FreshRead = true }, finalizer: false);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Gadget? given = null;
        _controller.ReconcileAsyncWith = (gadget, _) =>
        {
            given = gadget;
            return ValueTask.CompletedTask;
        };
        Assert.True(driver.Runtime.Informer!.TryGet(Ns, "a", out Gadget? cached));
        driver.Runtime.Enqueue(new ResourceKey(Ns, "a"));
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.NotSame(cached, given);
        Assert.Equal(cached.Metadata!.Uid, given!.Metadata!.Uid);
    }

    [Fact]
    public async Task A_failure_is_backed_off_and_a_success_asks_for_its_own_delay()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        _controller.Reconcile = _ => ReconcileResult.Failure("not yet");
        ReconcileDriver<Gadget> driver = await StartAsync(finalizer: false);

        IReadOnlyList<DrivenPass> passes = await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.False(Assert.Single(passes).Success);
        Assert.Equal(1, driver.Runtime.Queue.Scheduled);

        _controller.Reconcile = _ => ReconcileResult.Success(TimeSpan.FromSeconds(30));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(Assert.Single(await driver.RunUntilIdleAsync(_server, cancellationToken: Ct)).Success);
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(await driver.RunUntilIdleAsync(_server, cancellationToken: Ct));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(await driver.RunUntilIdleAsync(_server, cancellationToken: Ct));
    }

    [Fact]
    public async Task A_deletion_hook_that_fails_is_tried_again_with_the_same_last_state()
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a", size: 3), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync(finalizer: false);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        _controller.Calls.Clear();
        int calls = 0;
        _controller.Deleted = _ => ++calls > 1;

        await _admin.DeleteAsync<Gadget>(Ns, "a", cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        _time.Advance(TimeSpan.FromSeconds(2));
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Equal(["deleted a size 3", "deleted a size 3"], _controller.Calls);
        Assert.False(driver.Passes[^2].Success);
        Assert.True(driver.Passes[^1].Success);
    }

    // Same name, same generation 1: the cache held the new object, and no pass ever looked at it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resource_created_again_is_told_deleted_then_reconciled(bool duringAGap)
    {
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        ReconcileDriver<Gadget> driver = await StartAsync(new EntityRuntimeOptions { Resync = TimeSpan.Zero }, finalizer: false);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        _controller.Calls.Clear();

        if (duringAGap)
        {
            _server.Inject(FakeFault.LoseRequest("GET", "gadgets"));
            _server.BreakWatches();
        }
        string first = Stored("a").Metadata!.Uid!;
        await _admin.DeleteAsync<Gadget>(Ns, "a", cancellationToken: Ct);
        Gadget again = Gadget.Of(Ns, "a");
        again.Spec!.Size = 2;
        again = await _admin.CreateAsync(again, cancellationToken: Ct);
        if (duringAGap)
        {
            _server.Compact();
        }
        for (int i = 0; i < 500 && !(driver.Runtime.Informer!.TryGet(Ns, "a", out Gadget? cached) && cached.Metadata!.Uid == again.Metadata!.Uid); i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100)); // the backoff of the reconnection
            await Task.Delay(5, Ct);
        }
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        Assert.Equal(["deleted a size 1", "reconcile a size 2"], _controller.Calls);
        Assert.Null(driver.Runtime.KeyOfUid(first));
        Assert.Equal(new ResourceKey(Ns, "a"), driver.Runtime.KeyOfUid(again.Metadata!.Uid!));

        // And its own deletion, once.
        await _admin.DeleteAsync<Gadget>(Ns, "a", cancellationToken: Ct);
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.Equal(["deleted a size 1", "reconcile a size 2", "deleted a size 2"], _controller.Calls);
    }

    [Fact]
    public async Task The_workers_run_only_while_the_leadership_holds()
    {
        var leadership = new FakeLeadership(_time);
        var controller = new Controller();
        await using var runtime = new EntityRuntime<Gadget>(_api, controller, null, leadership, new EntityRuntimeOptions
        {
            Watch = new InformerOptions { Namespace = Ns },
            Resync = TimeSpan.Zero,
        });
        await _admin.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);
        Task run = runtime.RunAsync(Ct);
        await Wait.Until(() => runtime.Queue.Depth == 1, "the queue of a follower is warm");
        Assert.Empty(controller.Calls);

        leadership.Grant();
        await Wait.Until(() => controller.Calls.Count == 1, "reconciled once leading");
        leadership.Revoke();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }
}
