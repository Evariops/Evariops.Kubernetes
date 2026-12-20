using System.Net;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Generated;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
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

        public ValueTask<ReconcileResult> ReconcileAsync(Thing entity, ReconcileContext context)
        {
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
        for (int i = 0; i < 500 && (await GetAsync(path)).Status != expected; i++)
        {
            await Task.Delay(10, Ct);
        }
        (HttpStatusCode status, string body) = await GetAsync(path);
        Assert.True(status == expected, $"{path}: {status}\n{body}");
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
        Assert.True(_app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        for (int i = 0; i < 300 && exitCode < 0; i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.Equal(3, exitCode);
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
        for (int i = 0; i < 500 && _server.Writes.All(w => w.Resource != "customresourcedefinitions"); i++)
        {
            await Task.Delay(10, Ct);
        }
        await api.CreateAsync(new Thing { Metadata = new V1ObjectMeta { Name = "b", Namespace = "shop" } }, cancellationToken: Ct);

        Assert.Equal("b", await _app!.Services.GetRequiredService<ThingController>().Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task Generate_writes_manifests_whose_rbac_comes_from_the_registrations()
    {
        string directory = Path.Combine(Path.GetTempPath(), "evk-generate-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(_server.CreateClient());
            builder.Services.AddOperator(o => o.FieldManager("things-operator").LeaderElection("things-leader", "ops").Events("hosting.evariops.io/operator")
                    .InstallCrds(CustomResourceDefinitions.All()).Manifests("registry.example.com/things:1.0.0", "ops"))
                .AddController<Thing, ThingController>().Owns<V1ConfigMap>();
            await using WebApplication app = builder.Build();

            Assert.Equal(0, await app.RunOperatorAsync(["generate", directory]));

            string rbac = await File.ReadAllTextAsync(Path.Combine(directory, "manifests", "rbac.yaml"), Ct);
            V1ClusterRole role = Manifests.YamlManifests.Read<V1ClusterRole>(rbac).Single(r => r.Kind == "ClusterRole");
            string[] resources = [.. role.Rules!.SelectMany(r => r.Resources!)];
            Assert.Equal(["configmaps", "customresourcedefinitions", "events", "leases", "things", "things/finalizers", "things/status"], resources.Order(StringComparer.Ordinal));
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
