using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Testing;

/// <summary>The helpers of a suite against a real cluster, on the fake (PLAN L9).</summary>
public sealed class ClusterHelperTests : IDisposable
{
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly KubernetesApi _api;

    public ClusterHelperTests()
    {
        _server.Register<ArgoCdApplication>();
        _api = _server.CreateClient();
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private V1Pod OnNode(string name, string node, V1OwnerReference? owner = null, Dictionary<string, string>? annotations = null)
    {
        V1Pod pod = TestPods.Pod("shop", name);
        pod.Spec!.NodeName = node;
        pod.Metadata!.OwnerReferences = owner is null ? null : [owner];
        pod.Metadata.Annotations = annotations;
        return _server.Seed(pod);
    }

    [Fact]
    public async Task A_wait_ends_when_its_condition_holds_and_a_timeout_says_what_it_last_saw()
    {
        V1Pod pod = _server.Seed(TestPods.Pod("shop", "web"));
        Task<V1Pod> ready = _api.WaitForPodReadyAsync("shop", "web", TimeSpan.FromSeconds(10), Ct);
        await Task.Delay(100, Ct);
        Assert.False(ready.IsCompleted);
        pod.Status = new V1PodStatus { Phase = "Running", Conditions = [new V1PodCondition { Type = "Ready", Status = "True" }] };
        await _api.ReplaceStatusAsync(pod, cancellationToken: Ct);
        Assert.True(ClusterWaits.Ready(await ready));
        Assert.Single(await _api.WaitForPodsReadyAsync("shop", "app.kubernetes.io/name=web", 1, TimeSpan.FromSeconds(5), Ct));

        _server.Seed(new V1PersistentVolumeClaim { Metadata = new V1ObjectMeta { Name = "data", Namespace = "shop" }, Status = new V1PersistentVolumeClaimStatus { Phase = "Pending" } });
        TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(() => _api.WaitForClaimBoundAsync("shop", "data", TimeSpan.FromMilliseconds(600), Ct));
        Assert.Equal("claim bound: not after 1 s; PersistentVolumeClaim shop/data last seen phase Pending.", timeout.Message);
    }

    [Fact]
    public async Task A_drain_cordons_evicts_what_would_not_come_back_and_waits_out_a_budget()
    {
        _server.Seed(new V1Node { Metadata = new V1ObjectMeta { Name = "node-1" } });
        OnNode("web", "node-1");
        OnNode("db", "node-1");
        OnNode("agent", "node-1", new V1OwnerReference { ApiVersion = "apps/v1", Kind = "DaemonSet", Name = "agent", Uid = "u", Controller = true });
        OnNode("static", "node-1", annotations: new() { ["kubernetes.io/config.mirror"] = "x" });
        OnNode("elsewhere", "node-2");
        int refusals = 0;
        _server.BlockEviction = key => key.Name == "db" && refusals++ < 2;

        IReadOnlyList<string> evicted = await _api.DrainAsync("node-1", new NodeDrainOptions { RetryInterval = TimeSpan.FromMilliseconds(20) }, Ct);

        Assert.Equal(["shop/db", "shop/web"], evicted.Order());
        Assert.True((await _api.GetAsync<V1Node>(null, "node-1", Ct))!.Spec!.Unschedulable);
        Assert.NotNull(await _api.GetAsync<V1Pod>("shop", "agent", Ct));
        Assert.NotNull(await _api.GetAsync<V1Pod>("shop", "static", Ct));
        Assert.NotNull(await _api.GetAsync<V1Pod>("shop", "elsewhere", Ct));
        await _api.UncordonAsync("node-1", Ct);
        Assert.Null((await _api.GetAsync<V1Node>(null, "node-1", Ct))!.Spec?.Unschedulable);

        // A budget that never yields: the drain says which pod it blocks.
        OnNode("stuck", "node-1");
        _server.BlockEviction = key => key.Name == "stuck";
        TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(() =>
            _api.DrainAsync("node-1", new NodeDrainOptions { Timeout = TimeSpan.FromMilliseconds(100), RetryInterval = TimeSpan.FromMilliseconds(20) }, Ct));
        Assert.Contains("still blocks shop/stuck", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_taint_is_taken_off_even_when_the_test_fails()
    {
        _server.Seed(new V1Node { Metadata = new V1ObjectMeta { Name = "node-1" }, Spec = new V1NodeSpec { Taints = [new V1Taint { Key = "kept", Effect = "NoSchedule" }] } });
        var taint = new V1Taint { Key = "tests.evariops.io/fault", Value = "x", Effect = "NoExecute" };

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using IAsyncDisposable guard = await _api.TaintAsync("node-1", taint, Ct);
            Assert.Equal(["kept", "tests.evariops.io/fault"], (await _api.GetAsync<V1Node>(null, "node-1", Ct))!.Spec!.Taints!.Select(t => t.Key));
            throw new InvalidOperationException("the test failed");
        });

        Assert.Equal(["kept"], (await _api.GetAsync<V1Node>(null, "node-1", Ct))!.Spec!.Taints!.Select(t => t.Key));
    }

    [Fact]
    public async Task The_leader_pod_is_read_from_its_lease()
    {
        _server.Seed(TestPods.Pod("ops", "operator-1"));
        _server.Seed(new V1Lease { Metadata = new V1ObjectMeta { Name = "operator", Namespace = "ops" }, Spec = new V1LeaseSpec { HolderIdentity = "operator-1" } });
        _server.Seed(new V1Lease { Metadata = new V1ObjectMeta { Name = "idle", Namespace = "ops" }, Spec = new V1LeaseSpec() });

        Assert.Equal("operator-1", (await _api.LeaderPodAsync("ops", "operator", Ct))!.Metadata!.Name);
        Assert.Null(await _api.LeaderPodAsync("ops", "idle", Ct));
        Assert.Null(await _api.LeaderPodAsync("ops", "missing", Ct));

        // The hosted elector's identity, the pod's incarnation: that pod, and not another of its name.
        string uid = _server.Seed(TestPods.Pod("ops", "operator-2")).Metadata!.Uid!;
        _server.Seed(new V1Lease { Metadata = new V1ObjectMeta { Name = "incarnation", Namespace = "ops" }, Spec = new V1LeaseSpec { HolderIdentity = "operator-2_" + uid } });
        _server.Seed(new V1Lease { Metadata = new V1ObjectMeta { Name = "replaced", Namespace = "ops" }, Spec = new V1LeaseSpec { HolderIdentity = "operator-2_0f8fad5b-d9cb-469f-a165-70867728950e" } });
        Assert.Equal("operator-2", (await _api.LeaderPodAsync("ops", "incarnation", Ct))!.Metadata!.Name);
        Assert.Null(await _api.LeaderPodAsync("ops", "replaced", Ct));
    }

    [Fact]
    public async Task Argo_cd_auto_sync_is_suspended_for_the_suite_and_restored_as_it_was()
    {
        _server.Seed(new ArgoCdApplication
        {
            Metadata = new V1ObjectMeta { Name = "shop", Namespace = "argocd" },
            Spec = new ArgoCdApplicationSpec { SyncPolicy = new ArgoCdSyncPolicy { Automated = RawJson.Parse("""{"prune":true,"selfHeal":true}""") } },
        });

        await using (ArgoCdSyncGuard guard = await ArgoCdSyncGuard.SuspendAsync(_api, "argocd", "shop", Ct))
        {
            Assert.True(guard.Suspended);
            Assert.Null((await _api.GetAsync<ArgoCdApplication>("argocd", "shop", Ct))!.Spec!.SyncPolicy!.Automated);
        }

        Assert.Equal("""{"prune":true,"selfHeal":true}""", (await _api.GetAsync<ArgoCdApplication>("argocd", "shop", Ct))!.Spec!.SyncPolicy!.Automated!.ToString());
        // Nothing to suspend: no Application, or a manual one.
        await using ArgoCdSyncGuard none = await ArgoCdSyncGuard.SuspendAsync(_api, "argocd", "missing", Ct);
        Assert.False(none.Suspended);
    }

    [Fact]
    public void A_test_pod_is_hardened()
    {
        V1Pod pod = TestPods.Pod("shop", "probe", "busybox:1.37", "sleep", "3600");
        V1Container container = pod.Spec!.Containers![0];
        Assert.Equal((true, "RuntimeDefault", "Never"), (pod.Spec.SecurityContext!.RunAsNonRoot, pod.Spec.SecurityContext.SeccompProfile!.Type, pod.Spec.RestartPolicy));
        Assert.Equal((false, true), (container.SecurityContext!.AllowPrivilegeEscalation, container.SecurityContext.ReadOnlyRootFilesystem));
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities!.Drop!);
        Assert.Equal(["sleep", "3600"], container.Command!);
    }

    [Fact]
    public void Kubectl_is_pinned_to_the_suites_target()
    {
        TargetGuard.Decision decision = TargetGuard.Decide(false, "TESTS_CONTEXT", "kind-e2e", ["kind-e2e", "prod"], "prod");
        IReadOnlyList<string> arguments = decision.KubectlArguments();
        Assert.Equal(["--context", "kind-e2e"], arguments.Skip(arguments.Count - 2));
        Assert.Empty(TargetGuard.Decide(true, "TESTS_CONTEXT", TargetGuard.InClusterContext, [], null).KubectlArguments());
        Assert.Throws<InvalidOperationException>(() => TargetGuard.Decide(false, "TESTS_CONTEXT", null, ["prod"], "prod").KubectlArguments());
    }
}
