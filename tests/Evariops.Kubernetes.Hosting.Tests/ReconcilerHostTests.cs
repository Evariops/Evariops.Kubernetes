using System.Net;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting.Tests;

/// <summary>An Observe → Decide → Act reconciler in the host (PLAN L5, L7).</summary>
public sealed class ReconcilerHostTests : IAsyncDisposable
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

    public enum Blocker
    {
        InSync,
        NoSource,
    }

    public readonly record struct Pair(V1ConfigMap? Source, V1ConfigMap? Copy);

    /// <summary>Keeps a copy <c>&lt;name&gt;-copy</c> of each ConfigMap labelled <c>copy=true</c>.</summary>
    public sealed class Copier(KubernetesApi api, ResourceInformer<V1ConfigMap> maps, ReconcilerOptions options)
        : Reconciler<ResourceKey, Pair, V1ConfigMap, Blocker>("Copier", options)
    {
        public int Copies;

        /// <summary>A source wakes itself; a copy wakes its source.</summary>
        public static void KeysOf(V1ConfigMap map, List<ResourceKey> keys)
        {
            string name = map.Metadata!.Name!;
            if (map.Metadata.Labels?.GetValueOrDefault("copy") == "true")
            {
                keys.Add(new ResourceKey(map.Metadata.Namespace, name));
            }
            else if (name.EndsWith("-copy", StringComparison.Ordinal))
            {
                keys.Add(new ResourceKey(map.Metadata.Namespace, name[..^"-copy".Length]));
            }
        }

        protected override ValueTask<Pair> ObserveAsync(ResourceKey key, CancellationToken cancellationToken)
        {
            maps.TryGet(key.Namespace, key.Name, out V1ConfigMap? source);
            maps.TryGet(key.Namespace, key.Name + "-copy", out V1ConfigMap? copy);
            return new(new Pair(source, copy));
        }

        protected override Verdict<V1ConfigMap, Blocker> Decide(in Pair observation)
        {
            if (observation.Source is not { } source)
            {
                return Verdict<V1ConfigMap, Blocker>.NoOp(Blocker.NoSource);
            }
            string? wanted = source.Data?.GetValueOrDefault("v");
            return observation.Copy?.Data?.GetValueOrDefault("v") == wanted
                ? Verdict<V1ConfigMap, Blocker>.NoOp(Blocker.InSync)
                : Verdict<V1ConfigMap, Blocker>.Act(new V1ConfigMap
                {
                    Metadata = new V1ObjectMeta { Name = source.Metadata!.Name + "-copy", Namespace = source.Metadata.Namespace },
                    Data = new Dictionary<string, string> { ["v"] = wanted ?? "" },
                });
        }

        protected override async ValueTask<ActionResult> ActAsync(ResourceKey key, V1ConfigMap action, CancellationToken cancellationToken)
        {
            await api.ApplyAsync(action, "copier", force: true, cancellationToken: cancellationToken);
            Interlocked.Increment(ref Copies);
            return ActionResult.Applied;
        }

        protected override bool IsSettled(Blocker blocker) => true;
    }

    [Fact]
    public async Task A_reconciler_runs_in_the_host_under_its_leadership_woken_by_its_cache()
    {
        var leadership = new FakeLeadership();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--hostBuilder:reloadConfigOnChange=false"] });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_server.CreateClient(o => o with { ReadRetries = 0 }));
        builder.Services.AddSingleton<Coordination.ILeadership>(leadership);
        builder.Services.AddOperator(o => o.FieldManager("copier"))
            .AddInformer<V1ConfigMap>()
            .AddReconciler((sp, options) =>
            {
                ResourceInformer<V1ConfigMap> maps = sp.GetRequiredService<ResourceInformer<V1ConfigMap>>();
                var copier = new Copier(sp.GetRequiredService<KubernetesApi>(), maps, options);
                copier.AddSource(new CacheEdgeSource<V1ConfigMap, ResourceKey>(maps, Copier.KeysOf));
                return copier;
            });
        _app = builder.Build();
        _app.MapOperatorEndpoints();
        await _app.StartAsync(Ct);
        KubernetesApi api = _app.Services.GetRequiredService<KubernetesApi>();
        Copier copier = _app.Services.GetRequiredService<Copier>();

        await api.CreateAsync(new V1ConfigMap
        {
            Metadata = new V1ObjectMeta { Name = "settings", Namespace = "shop", Labels = new Dictionary<string, string> { ["copy"] = "true" } },
            Data = new Dictionary<string, string> { ["v"] = "1" },
        }, cancellationToken: Ct);
        // A follower: its queue is warm, nothing is done.
        await Wait.Until(() => copier.Queue.Depth == 1);
        Assert.Equal(0, copier.Copies);

        leadership.Grant();
        await Wait.Until(async () => await api.GetAsync<V1ConfigMap>("shop", "settings-copy", Ct) is not null);
        Assert.Equal("1", (await api.GetAsync<V1ConfigMap>("shop", "settings-copy", Ct))!.Data!["v"]);

        // A change of the source is copied; the copy's own change wakes the source, which finds it in sync. The wake of the
        // first copy and the change of the source may come in one pass: three passes at least, each woken by a change.
        V1ConfigMap source = (await api.GetAsync<V1ConfigMap>("shop", "settings", Ct))!;
        source.Data!["v"] = "2";
        await api.ReplaceAsync(source, cancellationToken: Ct);
        await Wait.Until(async () => (await api.GetAsync<V1ConfigMap>("shop", "settings-copy", Ct))!.Data!["v"] == "2");
        // An action's verdict has no blocker, which reads as the first, InSync: a pass that did nothing is waited for.
        await Wait.Until(() => Volatile.Read(ref copier.Copies) == 2
            && copier.GetTrace(new ResourceKey("shop", "settings"))[^1].Verdict is { IsAct: false, Blocker: Blocker.InSync });
        Assert.Equal(2, copier.Copies);
        Assert.True(copier.PassesBy(EdgeCause.Changed) >= 3);

        using HttpClient client = _app.GetTestClient();
        using HttpResponseMessage health = await client.GetAsync("/healthz", Ct);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Contains("copier-queue: Healthy", await health.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }
}
