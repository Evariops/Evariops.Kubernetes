using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>
/// The helpers of a suite against a real cluster, on each real API server (PLAN L9): a node cordoned and drained by
/// eviction, its DaemonSet's pod left, a taint always taken off. No kubelet: the pods are bound by hand, evicted with
/// no grace period, and the namespace's default service account is made here, as its controller would.
/// </summary>
public sealed class ClusterHelperTests(ApiServers servers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Versions() => new(ApiServers.Versions);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Versions))]
    public async Task A_node_is_cordoned_drained_by_eviction_and_tainted_under_guard(string version)
    {
        using var api = new KubernetesApi(servers[version].Options);
        string ns = "drain-" + Guid.NewGuid().ToString("N")[..8];
        string node = "node-" + ns;
        await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: Ct);
        await api.CreateAsync(new V1ServiceAccount { Metadata = new V1ObjectMeta { Name = "default", Namespace = ns } }, cancellationToken: Ct);
        await api.CreateAsync(new V1Node { Metadata = new V1ObjectMeta { Name = node } }, cancellationToken: Ct);
        try
        {
            foreach (string name in (string[])["web", "agent"])
            {
                V1Pod pod = TestPods.Pod(ns, name);
                pod.Spec!.NodeName = node;
                if (name == "agent")
                {
                    pod.Metadata!.OwnerReferences = [new V1OwnerReference { ApiVersion = "apps/v1", Kind = "DaemonSet", Name = "agent", Uid = Guid.NewGuid().ToString(), Controller = true }];
                }
                await api.CreateAsync(pod, cancellationToken: Ct);
            }

            IReadOnlyList<string> evicted = await api.DrainAsync(node, new NodeDrainOptions { GracePeriodSeconds = 0 }, Ct);

            Assert.Equal([ns + "/web"], evicted);
            Assert.True((await api.GetAsync<V1Node>(null, node, Ct))!.Spec!.Unschedulable);
            await api.WaitForDeletionAsync<V1Pod>(ns, "web", TimeSpan.FromSeconds(10), Ct);
            Assert.NotNull(await api.GetAsync<V1Pod>(ns, "agent", Ct));
            Assert.Equal(EvictionResult.Gone, await api.EvictAsync(ns, "web", 0, Ct));

            // The API server taints a new node not-ready by itself (admission), others come from controllers: the guard keeps them all.
            string[] before = await TaintKeysAsync(api, node);
            var taint = new V1Taint { Key = "tests.evariops.io/fault", Effect = "NoSchedule" };
            await using (await api.TaintAsync(node, taint, Ct))
            {
                string[] during = await TaintKeysAsync(api, node);
                Assert.Equal([.. before, taint.Key], during);
            }
            string[] after = await TaintKeysAsync(api, node);
            Assert.Equal(before, after);
            await api.UncordonAsync(node, Ct);
            Assert.Null((await api.GetAsync<V1Node>(null, node, Ct))!.Spec?.Unschedulable);
        }
        finally
        {
            await api.DeleteAsync<V1Node>(null, node, cancellationToken: CancellationToken.None);
        }
    }

    private static async Task<string[]> TaintKeysAsync(KubernetesApi api, string node)
        => [.. ((await api.GetAsync<V1Node>(null, node, Ct))!.Spec!.Taints ?? []).Select(t => t.Key!)];
}
