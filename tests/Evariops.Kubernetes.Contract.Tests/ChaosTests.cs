using System.Collections.Concurrent;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>A server of its own for the chaos tests: they freeze and restart it, which the contract's servers must not see.</summary>
public sealed class ChaosServer : IAsyncLifetime
{
    public RealServer? Server { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (ApiServers.Versions.Length > 0)
        {
            Server = await RealServer.StartAsync(ApiServers.RepositoryRootPath(), ApiServers.Versions[^1], "chaos");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Server is not null)
        {
            await Server.DisposeAsync();
        }
    }
}

/// <summary>An informer against a real API server that hangs or restarts under its watch (PLAN L2, chaos).</summary>
public sealed class ChaosTests(ChaosServer chaos) : IClassFixture<ChaosServer>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CapturingLog : IKubernetesLog
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public bool IsEnabled(KubernetesLogLevel level) => true;

        public void Write(KubernetesLogLevel level, string category, string message, Exception? exception) => Lines.Enqueue(message);
    }

    private RealServer Server()
    {
        Assert.SkipWhen(chaos.Server is null, "No real API server (EVARIOPS_K8S_VERSIONS=none).");
        return chaos.Server!;
    }

    private static async Task<string> NamespaceAsync(KubernetesApi api)
    {
        string ns = "chaos-" + Guid.NewGuid().ToString("N")[..10];
        await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: Ct);
        return ns;
    }

    private static async Task Eventually(Func<bool> condition, string what, TimeSpan within)
    {
        DateTime end = DateTime.UtcNow + within;
        while (!condition())
        {
            if (DateTime.UtcNow > end)
            {
                Assert.Fail($"Not within {within.TotalSeconds:0} s: {what}.");
            }
            await Task.Delay(100, Ct);
        }
    }

    [Fact]
    public async Task An_informer_carries_on_across_an_api_server_restart()
    {
        RealServer server = Server();
        using var api = KubernetesApi.Connect(server.Options);
        string ns = await NamespaceAsync(api);
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = ns });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        await server.RestartApiServerAsync();
        await api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "after", Namespace = ns } }, cancellationToken: Ct);
        await Eventually(() => informer.TryGet(ns, "after", out _), "the object created after the restart", TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_hung_api_server_is_found_out_by_ping_and_the_informer_recovers()
    {
        RealServer server = Server();
        var log = new CapturingLog();
        // Pings every second, a second to answer: a connection that stops answering is closed in about two.
        using var api = KubernetesApi.Connect(server.Options with
        {
            KeepAlivePingDelay = TimeSpan.FromSeconds(1),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(1),
            RequestTimeout = TimeSpan.FromSeconds(3),
            Log = log,
        });
        string ns = await NamespaceAsync(api);
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = ns });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        await server.FreezeAsync();
        try
        {
            await Eventually(() => log.Lines.Any(l => l.Contains($"informer of {V1ConfigMap.Descriptor} failed", StringComparison.Ordinal)),
                "the watch's connection found dead; the log: " + string.Join(" | ", log.Lines), TimeSpan.FromSeconds(15));
        }
        finally
        {
            await server.ThawAsync();
        }
        using var other = KubernetesApi.Connect(server.Options);
        await other.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "after", Namespace = ns } }, cancellationToken: Ct);
        await Eventually(() => informer.TryGet(ns, "after", out _), "the object created once the server answered again", TimeSpan.FromSeconds(60));
    }
}
