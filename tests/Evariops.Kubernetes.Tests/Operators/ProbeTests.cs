using System.Diagnostics.Metrics;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The engine's probes and gauges (PLAN L4, §4.6).</summary>
// The queue gauges are the process's: the other tests' runtimes would show in them.
[Collection(nameof(ProcessTelemetry))]
public sealed class ProbeTests : IDisposable
{
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;

    public ProbeTests()
    {
        _server = new FakeApiServer(_time) { BookmarkInterval = null };
        _server.Register<Gadget>();
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_queue_probe_fails_on_a_stuck_pass_and_warns_of_a_backlog()
    {
        using var queue = new WorkQueue<ResourceKey>(new WorkQueueOptions { TimeProvider = _time });
        IProbe probe = Probes.Queue("gadget-queue", queue, stuckAfter: TimeSpan.FromMinutes(11), backlogAfter: TimeSpan.FromMinutes(5));
        var a = new ResourceKey("shop", "a");
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);

        queue.Add(a);
        Assert.Equal(a, await queue.GetAsync(Ct));
        queue.Add(new ResourceKey("shop", "b"));
        _time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(ProbeStatus.Degraded, (await probe.CheckAsync(Ct)).Status);

        _time.Advance(TimeSpan.FromMinutes(6));
        ProbeResult stuck = await probe.CheckAsync(Ct);
        Assert.Equal(ProbeStatus.Unhealthy, stuck.Status);
        Assert.Contains("in flight for 720 s", stuck.Description, StringComparison.Ordinal);

        queue.Done(a, success: true);
        Assert.NotEqual(ProbeStatus.Unhealthy, (await probe.CheckAsync(Ct)).Status);
    }

    [Fact]
    public async Task The_informer_probe_waits_for_the_sync_and_says_a_silent_watch()
    {
        ResourceInformer<Gadget>? informer = null;
        IProbe probe = Probes.Informer("gadget-informer", () => informer, staleAfter: TimeSpan.FromMinutes(1), _time);
        Assert.Contains("not started", (await probe.CheckAsync(Ct)).Description, StringComparison.Ordinal);

        await using ResourceInformer<Gadget> started = _api.Informer<Gadget>(new InformerOptions { Namespace = "shop" });
        informer = started;
        await started.WaitForSyncAsync(Ct);
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);

        // Two minutes without an event or a bookmark: past the probe's minute, short of the watchdog's three.
        _time.Advance(TimeSpan.FromMinutes(2));
        // Late, and still ready: every replica would leave the Service at once, its webhooks with it.
        ProbeResult silent = await probe.CheckAsync(Ct);
        Assert.Equal(ProbeStatus.Degraded, silent.Status);
        Assert.Contains("silent", silent.Description, StringComparison.Ordinal);

        await _api.CreateAsync(Gadget.Of("shop", "a"), cancellationToken: Ct);
        for (int i = 0; i < 500 && (await probe.CheckAsync(Ct)).Status != ProbeStatus.Healthy; i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);
    }

    [Fact]
    public async Task The_informer_probe_says_a_refused_resource_and_objects_that_do_not_read()
    {
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, ReadRetries = 0 });
        for (int i = 0; i < 2; i++)
        {
            _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Forbidden, "GET", "gadgets"));
        }
        await using ResourceInformer<Gadget> optional = api.Informer<Gadget>(new InformerOptions { Namespace = "shop", Optional = true });
        await using ResourceInformer<Gadget> needed = api.Informer<Gadget>(new InformerOptions { Namespace = "shop" });
        for (int i = 0; i < 500 && !needed.IsUnavailable; i++)
        {
            await Task.Delay(5, Ct);
        }
        Assert.Equal(ProbeStatus.Unhealthy, (await Probes.Informer("needed", () => needed).CheckAsync(Ct)).Status);
        Assert.Equal(ProbeStatus.Degraded, (await Probes.Informer("optional", () => optional).CheckAsync(Ct)).Status);
        await needed.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(ProbeStatus.Healthy, (await Probes.Informer("needed", () => needed).CheckAsync(Ct)).Status);

        await api.CreateAsync(Gadget.Of("shop", "bad"), cancellationToken: Ct);
        await api.PatchAsync<PartialObjectMetadata<Gadget>>("shop", "bad", KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"size":"large"}}"""), cancellationToken: Ct);
        for (int i = 0; i < 500 && needed.Unreadable.Count == 0; i++)
        {
            await Task.Delay(5, Ct);
        }
        ProbeResult unread = await Probes.Informer("needed", () => needed).CheckAsync(Ct);
        Assert.Equal(ProbeStatus.Degraded, unread.Status);
        Assert.Contains("1 gadgets do not read (shop/bad", unread.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_api_server_probe_asks_readyz_at_most_once_per_interval()
    {
        IProbe probe = Probes.ApiServer("api-server", _api, cacheFor: TimeSpan.FromSeconds(10));
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);

        // Unreachable now, but the answer stands for ten seconds.
        _server.Inject(FakeFault.LoseRequest("GET"));
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);
        _time.Advance(TimeSpan.FromSeconds(10));
        // Degraded, and still served: the pod answers its webhooks without the API server, which would refuse every write
        // without them.
        ProbeResult down = await probe.CheckAsync(Ct);
        Assert.Equal(ProbeStatus.Degraded, down.Status);
        Assert.Contains("cannot be reached", down.Description, StringComparison.Ordinal);

        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);
    }

    [Theory]
    [InlineData(FakeFaultKind.Hang)]
    [InlineData(FakeFaultKind.LoseRequest)]
    [InlineData(FakeFaultKind.Status)]
    public async Task The_api_server_probe_answers_whatever_fails_and_is_not_ready_before_a_first_answer(FakeFaultKind kind)
    {
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        _server.Inject(kind switch
        {
            FakeFaultKind.Hang => FakeFault.Hang("GET"),
            FakeFaultKind.LoseRequest => FakeFault.LoseRequest("GET"),
            _ => FakeFault.Respond((System.Net.HttpStatusCode)429, "GET", retryAfter: TimeSpan.FromSeconds(20)),
        });
        IProbe probe = Probes.ApiServer("api-server", api, cacheFor: TimeSpan.Zero);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        Assert.Equal(ProbeStatus.Unhealthy, (await probe.CheckAsync(Ct)).Status);
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct)).Status);
    }

    [Fact]
    public async Task The_api_server_probe_does_not_wait_behind_the_client_s_requests()
    {
        using KubernetesApi api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, RateLimit = new ClientRateLimit(0.01, 1) });
        Assert.Empty((await api.ListAsync<Gadget>("nowhere", cancellationToken: Ct)).Items); // the burst, spent
        IProbe probe = Probes.ApiServer("api-server", api);
        Assert.Equal(ProbeStatus.Healthy, (await probe.CheckAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)).Status);
    }

    private sealed class Idle : IEntityController<Gadget>
    {
        public ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context) => new(ReconcileResult.Done);
    }

    private sealed class Held : IEntityController<Gadget>
    {
        public SemaphoreSlim Entered { get; } = new(0);

        public SemaphoreSlim Release { get; } = new(0);

        public async ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context)
        {
            Entered.Release();
            await Release.WaitAsync(context.CancellationToken);
            return ReconcileResult.Done;
        }
    }

    // What an alert reads: a pass that hangs, and a kind whose passes no longer succeed. Nothing from a replica that does
    // not lead: its silence is no fault.
    [Fact]
    public async Task The_gauges_tell_a_pass_that_hangs_and_the_time_since_a_success()
    {
        var gauges = new Dictionary<string, double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("k8s.operator.reconcile.", StringComparison.Ordinal) && instrument.IsObservable)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => gauges[instrument.Name] = value);
        listener.Start();
        Dictionary<string, double> Read()
        {
            gauges.Clear();
            listener.RecordObservableInstruments();
            return gauges;
        }

        var controller = new Held();
        var leadership = new FakeLeadership();
        await using var runtime = new EntityRuntime<Gadget>(_api, controller, leadership: leadership);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = runtime.RunAsync(stop.Token);
        await _api.CreateAsync(new Gadget { Metadata = new() { Name = "a", Namespace = "shop" } }, cancellationToken: Ct);
        for (int i = 0; i < 500 && runtime.Queue.Depth == 0; i++)
        {
            await Task.Delay(10, Ct);
        }
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.DoesNotContain("k8s.operator.reconcile.since_success", Read().Keys);

        leadership.Grant();
        await controller.Entered.WaitAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal((40, 40), (Read()["k8s.operator.reconcile.oldest"], gauges["k8s.operator.reconcile.since_success"]));

        controller.Release.Release(100);
        for (int i = 0; i < 500 && runtime.Queue.InFlight != 0; i++)
        {
            await Task.Delay(10, Ct);
        }
        await Task.Delay(50, Ct);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal((0, 5), (Read()["k8s.operator.reconcile.oldest"], gauges["k8s.operator.reconcile.since_success"]));

        await stop.CancelAsync();
        await run;
        Assert.Empty(Read());
    }

    [Fact]
    public async Task A_running_runtime_reports_its_queue_and_its_probes()
    {
        await using var runtime = new EntityRuntime<Gadget>(_api, new Idle(), options: new EntityRuntimeOptions { Watch = new InformerOptions { Namespace = "shop" } });
        // A second runtime of the kind, in another namespace: one series per kind, the depths summed.
        await using var other = new EntityRuntime<Gadget>(_api, new Idle(), options: new EntityRuntimeOptions { Watch = new InformerOptions { Namespace = "store" } });
        Assert.Equal("gadget-queue", runtime.LivenessProbe().Name);
        IProbe readiness = runtime.ReadinessProbe();
        Assert.Equal(ProbeStatus.Unhealthy, (await readiness.CheckAsync(Ct)).Status);

        var depths = new List<(string Kind, int Depth)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "k8s.operator.queue.depth")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "k8s.kind")
                {
                    depths.Add(((string)tag.Value!, value));
                }
            }
        });
        listener.Start();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = runtime.RunAsync(stop.Token);
        Task runOther = other.RunAsync(stop.Token);
        for (int i = 0; i < 500 && (await readiness.CheckAsync(Ct)).Status != ProbeStatus.Healthy; i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.Equal(ProbeStatus.Healthy, (await readiness.CheckAsync(Ct)).Status);
        listener.RecordObservableInstruments();
        Assert.Single(depths, d => d.Kind == "Gadget");

        await stop.CancelAsync();
        await run;
        await runOther;
        depths.Clear();
        listener.RecordObservableInstruments();
        Assert.DoesNotContain(depths, d => d.Kind == "Gadget");
    }
}

/// <summary>The tests that read the process's telemetry: they run alone, after the others.</summary>
[CollectionDefinition(nameof(ProcessTelemetry), DisableParallelization = true)]
public sealed class ProcessTelemetry;
