using System.Collections.Concurrent;
using System.Net;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Generated;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Pods;
using Evariops.Kubernetes.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting.Tests;

/// <summary>The operator in the .NET host (PLAN L7), on the fake API server and the test server.</summary>
public sealed class OperatorHostTests : IAsyncDisposable
{
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly List<WebApplication> _extra = [];
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        foreach (WebApplication app in _extra)
        {
            await app.DisposeAsync();
        }
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Counts the passes, and signals the first.</summary>
    public sealed class ThingController : IEntityController<Thing>
    {
        public TaskCompletionSource<string> Reconciled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<string> Passes { get; } = new();

        public ValueTask<ReconcileResult> ReconcileAsync(Thing entity, ReconcileContext context)
        {
            Passes.Enqueue(entity.Metadata!.Namespace + "/" + entity.Metadata.Name);
            Reconciled.TrySetResult(entity.Metadata!.Name!);
            return new(ReconcileResult.Done);
        }
    }

    /// <summary>Beats while it leads.</summary>
    public sealed class Sweeper : ILeaderScopedService
    {
        public TaskCompletionSource<LeadershipTerm?> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(LeaderScope scope, CancellationToken leading)
        {
            Started.TrySetResult(scope.Term);
            try
            {
                while (true)
                {
                    scope.Beat();
                    await Task.Delay(20, leading);
                }
            }
            finally
            {
                Stopped.TrySetResult();
            }
        }
    }

    /// <summary>Goes on after its leadership ended, until told to stop.</summary>
    public sealed class Stubborn : ILeaderScopedService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(LeaderScope scope, CancellationToken leading)
        {
            scope.Beat();
            Started.TrySetResult();
            await Release.Task;
        }
    }

    /// <summary>Fails at once.</summary>
    public sealed class Failing : ILeaderScopedService
    {
        public Task RunAsync(LeaderScope scope, CancellationToken leading)
        {
            scope.Beat();
            throw new InvalidOperationException("broken");
        }
    }

    private async Task<WebApplication> StartAsync(Action<WebApplicationBuilder> configure, Action<OperatorBuilder>? register = null, Action<OperatorOptions>? options = null)
    {
        Build(configure, register, options);
        await _app!.StartAsync(Ct);
        return _app;
    }

    private WebApplication Build(Action<WebApplicationBuilder> configure, Action<OperatorBuilder>? register = null, Action<OperatorOptions>? options = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_server.CreateClient(o => o with { ReadRetries = 0 }));
        configure(builder);
        OperatorBuilder op = builder.Services.AddOperator(o =>
        {
            o.FieldManager("things-operator").ForcedExitAfter(TimeSpan.FromMilliseconds(200));
            options?.Invoke(o);
        });
        register?.Invoke(op);
        if (_app is not null)
        {
            _extra.Add(_app);
        }
        _app = builder.Build();
        _app.MapOperatorEndpoints();
        _app.MapGet("/act", static context => context.Response.WriteAsync("acted")).RequireLeader();
        // A test's process is not exited.
        _app.Services.GetRequiredService<OperatorState>().Exit = static _ => { };
        return _app;
    }

    private async Task<(HttpStatusCode Status, string Body)> GetAsync(string path)
    {
        using HttpClient client = _app!.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(path, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private async Task EventuallyAsync(string path, HttpStatusCode expected)
    {
        await Wait.Until(async () => (await GetAsync(path)).Status == expected, $"{path}: {expected}");
    }

    [Fact]
    public async Task An_operator_reconciles_and_reports_its_health()
    {
        _server.Register<Thing>();
        _server.Seed(new Thing { Metadata = new V1ObjectMeta { Name = "a", Namespace = "shop" } });
        await StartAsync(_ => { }, op => op.AddController<Thing, ThingController>().Owns<V1ConfigMap>().AddInformer<V1Secret>());

        Assert.Equal("a", await _app!.Services.GetRequiredService<ThingController>().Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await EventuallyAsync("/readyz", HttpStatusCode.OK);
        (_, string body) = await GetAsync("/readyz");
        Assert.Contains("thing-informer: Healthy", body, StringComparison.Ordinal);
        Assert.Contains("secret-informer: Healthy", body, StringComparison.Ordinal);
        Assert.Contains("api-server: Healthy", body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/healthz")).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/act")).Status);
    }

    private static Thing ThingOf(string ns, string name) => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = ns } };

    private static V1ConfigMap ConfigMapOf(string ns, string name) => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = ns } };

    // The second registration used to be the first one again: a namespace nobody watched, without a word.
    [Fact]
    public async Task A_type_registered_for_two_namespaces_is_watched_in_both()
    {
        _server.Register<Thing>();
        _server.Seed(ThingOf("east", "a"));
        _server.Seed(ThingOf("west", "b"));
        _server.Seed(ThingOf("north", "c"));
        _server.Seed(ConfigMapOf("east", "x"));
        _server.Seed(ConfigMapOf("west", "y"));
        await StartAsync(_ => { }, op => op
            .AddController<Thing, ThingController>(o => o with { Watch = o.Watch with { Namespace = "east" } })
            .AddController<Thing, ThingController>(o => o with { Watch = o.Watch with { Namespace = "west" } })
            .AddInformer<V1ConfigMap>(new InformerOptions { Namespace = "east" })
            .AddInformer<V1ConfigMap>(new InformerOptions { Namespace = "west" }));

        await EventuallyAsync("/readyz", HttpStatusCode.OK);
        IServiceProvider services = _app!.Services;
        ThingController controller = services.GetRequiredService<ThingController>();
        await Wait.Until(() => controller.Passes.Contains("east/a") && controller.Passes.Contains("west/b"));
        Assert.DoesNotContain("north/c", controller.Passes);
        Assert.Equal(2, services.GetServices<EntityRuntime<Thing>>().Distinct().Count());
        ResourceInformer<V1ConfigMap>[] informers = [.. services.GetServices<ResourceInformer<V1ConfigMap>>()];
        Assert.Equal(2, informers.Length);
        Assert.True(informers[0].TryGet("east", "x", out _));
        Assert.True(informers[1].TryGet("west", "y", out _));
        Assert.Same(informers[1], services.GetRequiredService<ResourceInformer<V1ConfigMap>>());
    }

    // An agent's stream tells of a change the API server knows nothing of: it had no way to wake the key.
    [Fact]
    public async Task The_runtime_in_the_services_is_the_one_that_runs_and_wakes_a_key()
    {
        _server.Register<Thing>();
        _server.Seed(ThingOf("shop", "a"));
        await StartAsync(_ => { }, op => op.AddController<Thing, ThingController>());
        ThingController controller = _app!.Services.GetRequiredService<ThingController>();
        await Wait.Until(() => controller.Passes.Count == 1);

        _app.Services.GetRequiredService<EntityRuntime<Thing>>().Enqueue(new ResourceKey("shop", "a"));

        await Wait.Until(() => controller.Passes.Count == 2);
    }

    [Fact]
    public async Task An_owned_resource_wakes_its_parent_for_the_changes_that_matter()
    {
        _server.Register<Thing>();
        Thing parent = _server.Seed(ThingOf("shop", "a"));
        await StartAsync(_ => { }, op => op.AddController<Thing, ThingController>()
            .Owns<V1ConfigMap>(matters: static (in ResourceChange<V1ConfigMap> change) => change.Current?.Data?.ContainsKey("matters") != false));
        ThingController controller = _app!.Services.GetRequiredService<ThingController>();
        await EventuallyAsync("/readyz", HttpStatusCode.OK);
        await Wait.Until(() => controller.Passes.Count == 1);
        using KubernetesApi api = _server.CreateClient();
        V1ConfigMap child = ConfigMapOf("shop", "child");
        child.Metadata!.OwnerReferences = [OwnerReferences.ControllerReferenceTo(parent)];
        child = await api.CreateAsync(child, cancellationToken: Ct);
        await Wait.Until(() => controller.Passes.Count == 2);

        child.Data = new Dictionary<string, string> { ["idle"] = "1" };
        child = await api.ReplaceAsync(child, cancellationToken: Ct);
        // Told on the runtime's own watch, after the runtime.
        await using (ResourceInformer<V1ConfigMap> informer = _app.Services.GetRequiredService<KubernetesApi>().Informer<V1ConfigMap>())
        {
            string? version = child.Metadata!.ResourceVersion;
            await Wait.Until(() => informer.TryGet("shop", "child", out V1ConfigMap? told) && told.Metadata!.ResourceVersion == version);
        }
        Assert.Equal(0, _app.Services.GetRequiredService<EntityRuntime<Thing>>().Queue.Depth);
        Assert.Equal(2, controller.Passes.Count);

        child.Data = new Dictionary<string, string> { ["matters"] = "1" };
        await api.ReplaceAsync(child, cancellationToken: Ct);
        await Wait.Until(() => controller.Passes.Count == 3);
    }

    // It stopped the whole operator, for a CRD the cluster may well not have.
    [Fact]
    public async Task An_optional_resource_that_is_absent_stops_nothing()
    {
        await StartAsync(_ => { }, op => op.AddInformer<Thing>(new InformerOptions { Optional = true }));

        await EventuallyAsync("/readyz", HttpStatusCode.OK);
        await Wait.Until(() => GetAsync("/readyz").GetAwaiter().GetResult().Body.Contains("thing-informer: Degraded", StringComparison.Ordinal));
        await Task.Delay(200, Ct);
        Assert.False(_app!.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/readyz")).Status);
    }

    [Fact]
    public async Task Under_a_leadership_the_leader_acts_and_its_loss_stops_the_process()
    {
        _server.Register<Thing>();
        var leadership = new FakeLeadership();
        int exitCode = -1;
        await StartAsync(builder => builder.Services.AddSingleton<ILeadership>(leadership),
            op => op.AddController<Thing, ThingController>().AddLeaderScoped<Sweeper>("sweeper", heartbeat: TimeSpan.FromSeconds(30)));
        _app!.Services.GetRequiredService<OperatorState>().Exit = code => exitCode = code;
        Sweeper sweeper = _app.Services.GetRequiredService<Sweeper>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GetAsync("/act")).Status);
        Assert.False(sweeper.Started.Task.IsCompleted);

        LeadershipTerm term = leadership.Grant();
        Assert.Equal(term, await sweeper.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/act")).Status);
        await EventuallyAsync("/healthz", HttpStatusCode.OK);
        Assert.Contains("sweeper-heartbeat: Healthy", (await GetAsync("/healthz")).Body, StringComparison.Ordinal);

        // The lease is lost: the readiness falls, the application stops, and the process exits if it does not stop in time.
        leadership.Revoke();
        await sweeper.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await EventuallyAsync("/readyz", HttpStatusCode.ServiceUnavailable);
        CancellationToken stopping = _app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await Wait.Until(() => stopping.IsCancellationRequested);
        Assert.Equal(3, _app.Services.GetRequiredService<OperatorState>().ExitCode);
        // What acted has stopped: the rest of the process has the host's own time to stop.
        await Task.Delay(400, Ct);
        Assert.Equal(-1, exitCode);
    }

    [Fact]
    public async Task What_still_acts_after_the_leadership_costs_the_process()
    {
        var leadership = new FakeLeadership();
        await StartAsync(builder => builder.Services.AddSingleton<ILeadership>(leadership), op => op.AddLeaderScoped<Stubborn>("stubborn"));
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _app!.Services.GetRequiredService<OperatorState>().Exit = code => exited.TrySetResult(code);
        Stubborn stubborn = _app.Services.GetRequiredService<Stubborn>();
        leadership.Grant();
        await stubborn.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        leadership.Revoke();

        Assert.Equal(3, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        stubborn.Release.SetResult();
    }

    [Fact]
    public async Task A_request_only_the_leader_answers_ends_with_the_leadership()
    {
        var leadership = new FakeLeadership();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Build(builder => builder.Services.AddSingleton<ILeadership>(leadership));
        WebApplication app = _app!;
        app.MapGet("/long", async context =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
        }).RequireLeader();
        app.MapGet("/deaf", _ => held.Task).RequireLeader();
        await app.StartAsync(Ct);
        OperatorState state = app.Services.GetRequiredService<OperatorState>();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.Exit = code => exited.TrySetResult(code);
        leadership.Grant();
        Task<(HttpStatusCode Status, string Body)> asked = GetAsync("/long");
        Task<(HttpStatusCode Status, string Body)> deaf = GetAsync("/deaf");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Wait.Until(() => state.LeaderRequests == 2);

        leadership.Revoke();

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "not the leader\n"), await asked.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        // The one that does not listen acts still: the process exits.
        Assert.Equal(3, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        held.SetResult();
        await deaf;
        Assert.Equal(0, state.LeaderRequests);
    }

    private static LeaderElectorOptions Quick(LeaderElectorOptions options) => options with
    {
        Identity = "pod-a",
        LeaseDuration = TimeSpan.FromSeconds(3),
        RetryPeriod = TimeSpan.FromMilliseconds(100),
        ClockSkewMargin = TimeSpan.FromMilliseconds(200),
    };

    [Fact]
    public async Task A_stop_hands_the_lease_over_once_the_parts_have_stopped()
    {
        await StartAsync(_ => { }, op => op.AddLeaderScoped<Stubborn>("stubborn"), o => o.LeaderElection("things-leader", "ops", Quick));
        Stubborn stubborn = _app!.Services.GetRequiredService<Stubborn>();
        await stubborn.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal("pod-a", _server.Get<V1Lease>("ops", "things-leader")!.Spec!.HolderIdentity);

        Task stop = _app.StopAsync(Ct);
        // It still works: the lease is renewed for it, more than once.
        int Renewals() => _server.Writes.Count(w => w is { Resource: "leases", Verb: "update" });
        int before = Renewals();
        await Wait.Until(() => Renewals() >= before + 3, "renewed while the part stops");
        Assert.False(stop.IsCompleted);
        Assert.Equal("pod-a", _server.Get<V1Lease>("ops", "things-leader")!.Spec!.HolderIdentity);

        stubborn.Release.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal("", _server.Get<V1Lease>("ops", "things-leader")!.Spec!.HolderIdentity);
        Assert.Equal(0, _app.Services.GetRequiredService<OperatorState>().ExitCode);
    }

    [Fact]
    public async Task A_lease_lost_during_the_stop_still_bounds_what_acts()
    {
        await StartAsync(_ => { }, op => op.AddLeaderScoped<Stubborn>("stubborn"), o => o.LeaderElection("things-leader", "ops", Quick));
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _app!.Services.GetRequiredService<OperatorState>().Exit = code => exited.TrySetResult(code);
        Stubborn stubborn = _app.Services.GetRequiredService<Stubborn>();
        await stubborn.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Task stop = _app.StopAsync(Ct);

        using KubernetesApi api = _server.CreateClient();
        await api.DeleteAsync<V1Lease>("ops", "things-leader", cancellationToken: Ct);

        Assert.Equal(3, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        stubborn.Release.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    // A forced exit of 10 s under a lease of 15 s: the next leader had started 7 s before.
    [Fact]
    public async Task The_delay_before_the_forced_exit_is_the_one_the_lease_is_checked_with()
    {
        LeaderElector elector = Build(_ => { }, options: o => o.LeaderElection("things-leader", "ops").ForcedExitAfter(TimeSpan.FromMilliseconds(1500)))
            .Services.GetRequiredService<LeaderElector>();
        Assert.Equal(TimeSpan.FromMilliseconds(1500), elector.Options.ExitDelay);

        WebApplication unsafeTiming = Build(_ => { }, options: o => o.LeaderElection("things-leader", "ops").ForcedExitAfter(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => unsafeTiming.StartAsync(Ct));
    }

    // Found on a real cluster: a leader frozen past its lease woke, stopped, and exited 0; its pod said Completed.
    [Fact]
    public async Task The_process_exits_3_when_the_leadership_is_lost_and_1_when_a_part_ends()
    {
        var leadership = new FakeLeadership();
        WebApplication lost = Build(builder => builder.Services.AddSingleton<ILeadership>(leadership), op => op.AddLeaderScoped<Sweeper>("sweeper"));
        Task<int> running = lost.RunOperatorAsync([]);
        leadership.Grant();
        await lost.Services.GetRequiredService<Sweeper>().Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        leadership.Revoke();
        Assert.Equal(3, await running.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        WebApplication failing = Build(_ => { }, op => op.AddLeaderScoped<Failing>("failing"));
        Assert.Equal(1, await failing.RunOperatorAsync([]).WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task A_part_that_fails_stops_the_application()
    {
        await StartAsync(_ => { }, op => op.AddLeaderScoped<Failing>("failing"));

        IHostApplicationLifetime lifetime = _app!.Services.GetRequiredService<IHostApplicationLifetime>();
        await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.ApplicationStopping).ContinueWith(static _ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await EventuallyAsync("/readyz", HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Installed_crds_open_the_runtimes_gate()
    {
        // Not registered: served only once the installer has applied its generated CRD.
        await StartAsync(_ => { }, op => op.AddController<Thing, ThingController>(), o => o.InstallCrds(CustomResourceDefinitions.All()));
        using KubernetesApi api = _server.CreateClient();
        await Wait.Until(() => _server.Writes.Any(w => w.Resource == "customresourcedefinitions"));
        await api.CreateAsync(new Thing { Metadata = new V1ObjectMeta { Name = "b", Namespace = "shop" } }, cancellationToken: Ct);

        Assert.Equal("b", await _app!.Services.GetRequiredService<ThingController>().Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    // It asked for a resource the API server did not know, again and again, each time later, and was the last to be ready.
    [Fact]
    public async Task An_informer_of_an_installed_crd_waits_for_it()
    {
        var leadership = new FakeLeadership();
        _server.Inject(FakeFault.Respond(HttpStatusCode.NotFound, "GET", "things"));
        await StartAsync(builder => builder.Services.AddSingleton<ILeadership>(leadership),
            op => op.AddInformer<Thing>().AddInformer<V1ConfigMap>(), o => o.InstallCrds(CustomResourceDefinitions.All()));
        await _app!.Services.GetRequiredService<ResourceInformer<V1ConfigMap>>().WaitForSyncAsync(Ct);
        ResourceInformer<Thing> things = _app.Services.GetRequiredService<ResourceInformer<Thing>>();
        await Task.Delay(200, Ct);
        Assert.False(things.IsSynced);
        Assert.Equal(1, _server.PendingFaults); // not asked for

        leadership.Grant();

        await things.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(0, _server.PendingFaults);
    }

    [Fact]
    public void The_identity_of_the_election_is_the_pods_incarnation_else_one_of_this_process()
    {
        const string Uid = "0f8fad5b-d9cb-469f-a165-70867728950e";
        Assert.Equal("operator-0_" + Uid, OperatorOptions.ElectionIdentity(new PodIdentity("operator-0", "ops", null, null, Uid)));
        // Without the uid, a pod recreated under the same name must not take its predecessor's lease at once.
        string first = OperatorOptions.ElectionIdentity(new PodIdentity("operator-0", "ops", null, null, null));
        Assert.StartsWith("operator-0_", first, StringComparison.Ordinal);
        Assert.NotEqual(first, OperatorOptions.ElectionIdentity(new PodIdentity("operator-0", "ops", null, null, null)));
        Assert.StartsWith(Environment.MachineName + "_", OperatorOptions.ElectionIdentity(null), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_writes_manifests_whose_rbac_comes_from_the_registrations()
    {
        string directory = Path.Combine(Path.GetTempPath(), "evk-generate-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(_server.CreateClient());
            builder.Services.AddOperator(o => o.FieldManager("things-operator").Events("hosting.evariops.io/operator")
                    .LeaderElection("things-leader", configure: static e => e with { PodLabel = new LeaderPodLabel(e.Namespace, PodIdentity.TryFromEnvironment()?.Name ?? "", "example.com/leader") })
                    .InstallCrds(CustomResourceDefinitions.All()).Manifests("registry.example.com/things:1.0.0", "ops"))
                .AddController<Thing, ThingController>().Owns<V1ConfigMap>();
            await using WebApplication app = builder.Build();

            Assert.Equal(0, await app.RunOperatorAsync(["generate", directory]));

            string rbac = await File.ReadAllTextAsync(Path.Combine(directory, "manifests", "rbac.yaml"), Ct);
            V1ClusterRole role = Manifests.YamlManifests.Read<V1ClusterRole>(rbac).Single(r => r.Kind == "ClusterRole");
            string[] resources = [.. role.Rules!.SelectMany(r => r.Resources!)];
            Assert.Equal(["configmaps", "customresourcedefinitions", "events", "things", "things/finalizers", "things/status"], resources.Distinct().Order(StringComparer.Ordinal));
            Assert.Equal(["things.hosting.evariops.io"], role.Rules!.Single(r => r.ResourceNames is not null).ResourceNames!);
            // The election: its lease by name, and the label on the leader's pod, in the operator's namespace.
            V1Role own = Manifests.YamlManifests.Read<V1Role>(rbac).Single(r => r.Kind == "Role");
            Assert.Equal(("things-operator", "ops"), (own.Metadata!.Name, own.Metadata.Namespace));
            Assert.Equal(["leases:create", "leases:get,update:things-leader", "pods:patch"],
                own.Rules!.Select(r => string.Join(":", [string.Join(",", r.Resources!), string.Join(",", r.Verbs!), .. r.ResourceNames ?? []])).Order(StringComparer.Ordinal));
            Assert.True(File.Exists(Path.Combine(directory, "manifests", "crds", "things.hosting.evariops.io.yaml")));
            Assert.Contains("name: things-operator", await File.ReadAllTextAsync(Path.Combine(directory, "manifests", "deployment.yaml"), Ct), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void The_log_reaches_ilogger_on_one_line()
    {
        var provider = new ListLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(b => b.AddProvider(provider).SetMinimumLevel(LogLevel.Debug));
        var log = new LoggerKubernetesLog(factory);

        Assert.False(log.IsEnabled(KubernetesLogLevel.Trace));
        log.Write(KubernetesLogLevel.Warning, "Evariops.Kubernetes.Informers", "bad name: a\nFAKE: forged line\r", null);

        (string Category, LogLevel Level, string Message) entry = Assert.Single(provider.Entries);
        Assert.Equal(("Evariops.Kubernetes.Informers", LogLevel.Warning, "bad name: a\\nFAKE: forged line\\r"), entry);
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ListLogger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class ListLogger(ListLoggerProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => provider.Entries.Add((category, logLevel, formatter(state, exception)));
        }
    }
}
