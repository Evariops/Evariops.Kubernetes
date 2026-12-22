using System.Collections.Concurrent;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting.Tests;

/// <summary>The scope of a reconcile pass in the logs (PLAN L7).</summary>
public sealed partial class LogScopeTests : IAsyncDisposable
{
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Keeps every line with the scopes it was written in.</summary>
    private sealed class Capture : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider? _scopes;

        public ConcurrentQueue<(string Category, string Message, List<object?> Scopes)> Lines { get; } = new();

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Capture capture, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => capture._scopes?.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var scopes = new List<object?>();
                capture._scopes?.ForEachScope(static (scope, list) => list.Add(scope), scopes);
                capture.Lines.Enqueue((category, formatter(state, exception), scopes));
            }
        }
    }

    /// <summary>Logs with its own logger in each pass.</summary>
    public sealed partial class LoggingController(ILogger<LoggingController> logger) : IEntityController<Thing>
    {
        public TaskCompletionSource Reconciled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ReconcileResult> ReconcileAsync(Thing entity, ReconcileContext context)
        {
            Sizing(logger);
            Reconciled.TrySetResult();
            return new(ReconcileResult.Done);
        }

        [LoggerMessage(1, LogLevel.Information, "sizing")]
        private static partial void Sizing(ILogger logger);
    }

    private static List<(string Key, object? Value)>? ObjectScope(List<object?> scopes)
    {
        foreach (object? scope in scopes)
        {
            if (scope is IReadOnlyList<KeyValuePair<string, object?>> pairs && pairs.Any(p => p.Key == "k8s.kind"))
            {
                return [.. pairs.Select(p => (p.Key, p.Value))];
            }
        }
        return null;
    }

    [Fact]
    public async Task The_logs_of_a_pass_carry_its_object_the_applications_included()
    {
        _server.Register<Thing>();
        _server.Seed(new Thing { Metadata = new V1ObjectMeta { Name = "a", Namespace = "shop" } });
        var capture = new Capture();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--hostBuilder:reloadConfigOnChange=false"] });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(capture);
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddSingleton(sp => _server.CreateClient(o => o with { ReadRetries = 0, Log = new LoggerKubernetesLog(sp.GetRequiredService<ILoggerFactory>()) }));
        builder.Services.AddOperator(o => o.FieldManager("things-operator")).AddController<Thing, LoggingController>();
        _app = builder.Build();
        await _app.StartAsync(Ct);

        await _app.Services.GetRequiredService<LoggingController>().Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        (string _, string _, List<object?> scopes) = Assert.Single(capture.Lines, l => l.Message == "sizing");
        Assert.Equal([("k8s.kind", (object?)"Thing"), ("k8s.namespace", "shop"), ("k8s.name", "a")], ObjectScope(scopes));
        Assert.Contains(scopes, s => s?.ToString() == "Thing shop/a");
        // Outside a pass, no object.
        (string _, string _, List<object?> outside) = capture.Lines.First(l => l.Message.Contains("runs,", StringComparison.Ordinal));
        Assert.Null(ObjectScope(outside));
    }

    // The level was asked of the root category alone: a category turned to debug on its own said nothing.
    [Fact]
    public void A_category_has_its_own_level()
    {
        var capture = new Capture();
        using ILoggerFactory factory = LoggerFactory.Create(logging => logging
            .AddProvider(capture)
            .SetMinimumLevel(LogLevel.Information)
            .AddFilter("Evariops.Kubernetes.Operators", LogLevel.Debug)
            .AddFilter("Evariops.Kubernetes.Informers", LogLevel.Warning));
        var log = new LoggerKubernetesLog(factory);
        var operators = new KubernetesLog(log, "Evariops.Kubernetes.Operators");
        var informers = new KubernetesLog(log, "Evariops.Kubernetes.Informers");
        var client = new KubernetesLog(log, "Evariops.Kubernetes.Client");

        operators.Debug($"one");
        informers.Information($"two");
        client.Debug($"three");
        client.Information($"four");

        Assert.Equal(["one", "four"], capture.Lines.Select(l => l.Message));
        Assert.True(operators.IsEnabled(KubernetesLogLevel.Debug));
        Assert.False(informers.IsEnabled(KubernetesLogLevel.Information));
    }
}
