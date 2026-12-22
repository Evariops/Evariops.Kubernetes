using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Pods;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Pods;

/// <summary>The DaemonSet helpers: the current revision, a pod leaving, a node shutting down (PLAN L8b).</summary>
public sealed class DaemonSetTests : IDisposable
{
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly KubernetesApi _api;

    public DaemonSetTests() => _api = _server.CreateClient();

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_pod_leaves_when_deleted_ended_or_marked_for_a_disruption()
    {
        Assert.False(PodLifecycle.IsLeaving(new V1Pod { Status = new V1PodStatus { Phase = "Running" } }));
        Assert.True(PodLifecycle.IsLeaving(new V1Pod { Metadata = new V1ObjectMeta { DeletionTimestamp = TimeProvider.System.GetUtcNow() } }));
        Assert.True(PodLifecycle.IsLeaving(new V1Pod { Status = new V1PodStatus { Phase = "Succeeded" } }));
        Assert.True(PodLifecycle.IsLeaving(new V1Pod { Status = new V1PodStatus { Phase = "Running", Conditions = [new V1PodCondition { Type = "DisruptionTarget", Status = "True" }] } }));
        Assert.False(PodLifecycle.IsLeaving(new V1Pod { Status = new V1PodStatus { Phase = "Running", Conditions = [new V1PodCondition { Type = "DisruptionTarget", Status = "False" }] } }));
    }

    [Fact]
    public void A_node_shuts_down_from_what_its_kubelet_says_since_this_process_started()
    {
        DateTimeOffset started = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        static V1Node Node(string status, string message, DateTimeOffset at) => new()
        {
            Status = new V1NodeStatus { Conditions = [new V1NodeCondition { Type = "Ready", Status = status, Message = message, LastTransitionTime = at }] },
        };

        Assert.Equal(started.AddMinutes(1), PodLifecycle.ShutdownSince(Node("False", "container runtime down; node is shutting down", started.AddMinutes(1)), started));
        // A previous boot's: the Node kept it until its new kubelet spoke.
        Assert.Null(PodLifecycle.ShutdownSince(Node("False", "node is shutting down", started.AddMinutes(-10)), started));
        Assert.Null(PodLifecycle.ShutdownSince(Node("False", "PLEG is not healthy", started.AddMinutes(1)), started));
        Assert.Null(PodLifecycle.ShutdownSince(Node("True", "kubelet is posting ready status", started.AddMinutes(1)), started));
        Assert.Null(PodLifecycle.ShutdownSince(null, started));
    }

    private static V1ControllerRevision Revision(V1DaemonSet daemonSet, long number, string hash) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = "agent-" + hash,
            Namespace = "agents",
            Labels = new Dictionary<string, string> { ["app"] = "agent", [DaemonSetRevisions.HashLabel] = hash },
            OwnerReferences = [new V1OwnerReference { ApiVersion = "apps/v1", Kind = "DaemonSet", Name = "agent", Uid = daemonSet.Metadata!.Uid! }],
        },
        Revision = number,
    };

    private static V1Pod Pod(V1DaemonSet daemonSet, string hash) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = "agent-" + hash + "-x",
            Namespace = "agents",
            Labels = new Dictionary<string, string> { [DaemonSetRevisions.HashLabel] = hash },
            OwnerReferences = [new V1OwnerReference { ApiVersion = "apps/v1", Kind = "DaemonSet", Name = "agent", Uid = daemonSet.Metadata!.Uid! }],
        },
    };

    [Fact]
    public async Task A_pod_is_current_when_it_runs_the_highest_revision_of_its_own_daemonset()
    {
        V1DaemonSet daemonSet = await _api.CreateAsync(new V1DaemonSet
        {
            Metadata = new V1ObjectMeta { Name = "agent", Namespace = "agents" },
            Spec = new V1DaemonSetSpec { Selector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app"] = "agent" } } },
        }, cancellationToken: Ct);
        await _api.CreateAsync(Revision(daemonSet, 1, "aaa"), cancellationToken: Ct);
        await _api.CreateAsync(Revision(daemonSet, 3, "ccc"), cancellationToken: Ct);
        await _api.CreateAsync(Revision(daemonSet, 2, "bbb"), cancellationToken: Ct);
        // Another DaemonSet's revision, same labels, higher: not this one's.
        V1ControllerRevision foreign = Revision(daemonSet, 9, "zzz");
        foreign.Metadata!.OwnerReferences![0].Uid = "another";
        await _api.CreateAsync(foreign, cancellationToken: Ct);
        var revisions = new DaemonSetRevisions(_api);

        Assert.Equal("ccc", await revisions.CurrentAsync(daemonSet, Ct));
        Assert.True(await revisions.IsCurrentAsync(Pod(daemonSet, "ccc"), daemonSet, Ct));
        Assert.False(await revisions.IsCurrentAsync(Pod(daemonSet, "bbb"), daemonSet, Ct));
        V1Pod stranger = Pod(daemonSet, "ccc");
        stranger.Metadata!.OwnerReferences![0].Uid = "another";
        Assert.False(await revisions.IsCurrentAsync(stranger, daemonSet, Ct));

        // Kept once observed: a new revision of the same generation is not listed again.
        daemonSet.Status = new V1DaemonSetStatus { ObservedGeneration = daemonSet.Metadata!.Generation };
        Assert.Equal("ccc", await revisions.CurrentAsync(daemonSet, Ct));
        await _api.CreateAsync(Revision(daemonSet, 4, "ddd"), cancellationToken: Ct);
        Assert.Equal("ccc", await revisions.CurrentAsync(daemonSet, Ct));
        // A new template moves the generation: listed again.
        daemonSet.Metadata.Generation++;
        Assert.Equal("ddd", await revisions.CurrentAsync(daemonSet, Ct));
    }
}
