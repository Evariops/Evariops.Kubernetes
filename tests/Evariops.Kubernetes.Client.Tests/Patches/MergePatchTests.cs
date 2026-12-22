using System.Text;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Patches;

public sealed class MergePatchTests
{
    private static V1ConfigMap Map(Action<V1ConfigMap>? change = null)
    {
        var map = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = "a",
                Namespace = "default",
                ResourceVersion = "42",
                Labels = new Dictionary<string, string> { ["app"] = "x", ["acme.com/tier"] = "web" },
                ManagedFields = [new V1ManagedFieldsEntry { Manager = "kubectl", Operation = "Update" }],
            },
            Data = new Dictionary<string, string> { ["k"] = "v", ["gone"] = "soon" },
        };
        change?.Invoke(map);
        return map;
    }

    private static string Json(KubernetesPatch? patch) => Encoding.UTF8.GetString(Assert.NotNull(patch).Body.Span);

    [Fact]
    public void Two_equal_states_give_no_patch() => Assert.Null(MergePatch.Diff(Map(), Map()));

    [Fact]
    public void Managed_fields_and_resource_version_are_not_changes()
        => Assert.Null(MergePatch.Diff(Map(), Map(m =>
        {
            m.Metadata!.ResourceVersion = "43";
            m.Metadata.ManagedFields = [new V1ManagedFieldsEntry { Manager = "other" }];
        })));

    [Fact]
    public void Changed_added_and_removed_members()
    {
        KubernetesPatch? patch = MergePatch.Diff(Map(), Map(m =>
        {
            m.Data!.Remove("gone");
            m.Data["k"] = "w";
            m.Data["new"] = "n";
            m.Metadata!.Labels!.Remove("acme.com/tier");
        }));
        Assert.Equal(PatchType.Merge, patch?.Type);
        Assert.Equal("""{"data":{"gone":null,"k":"w","new":"n"},"metadata":{"labels":{"acme.com/tier":null}}}""", Json(patch));
    }

    [Fact]
    public void A_removed_object_is_null_and_a_new_one_is_whole()
    {
        Assert.Equal("""{"data":null}""", Json(MergePatch.Diff(Map(), Map(m => m.Data = null))));
        Assert.Equal("""{"binaryData":{"b":"AQI="}}""", Json(MergePatch.Diff(Map(), Map(m => m.BinaryData = new() { ["b"] = [1, 2] }))));
    }

    [Fact]
    public void Arrays_are_replaced_whole()
    {
        V1ConfigMap before = Map(m => m.Metadata!.Finalizers = ["a", "b"]);
        Assert.Equal("""{"metadata":{"finalizers":["a"]}}""", Json(MergePatch.Diff(before, Map(m => m.Metadata!.Finalizers = ["a"]))));
        Assert.Null(MergePatch.Diff(before, Map(m => m.Metadata!.Finalizers = ["a", "b"])));
    }

    [Fact]
    public void An_empty_collection_differs_from_none()
        => Assert.Equal("""{"metadata":{"finalizers":[]}}""", Json(MergePatch.Diff(Map(), Map(m => m.Metadata!.Finalizers = []))));

    [Fact]
    public void A_guarded_patch_carries_the_original_version()
    {
        Assert.Equal("""{"data":{"k":"w"},"metadata":{"resourceVersion":"42"}}""",
            Json(MergePatch.DiffGuarded(Map(), Map(m => m.Data!["k"] = "w"))));
        Assert.Equal("""{"metadata":{"labels":{"app":"y"},"resourceVersion":"42"}}""",
            Json(MergePatch.DiffGuarded(Map(), Map(m => m.Metadata!.Labels!["app"] = "y"))));
        Assert.Null(MergePatch.DiffGuarded(Map(), Map(m => m.Metadata!.ResourceVersion = "50")));
    }

    [Fact]
    public void A_guard_needs_a_version()
        => Assert.Throws<ArgumentException>(() => MergePatch.DiffGuarded(Map(m => m.Metadata!.ResourceVersion = null), Map()));

    [Fact]
    public void Names_and_values_are_escaped()
        => Assert.Equal("""{"data":{"quote\"key":"line\nbreak"}}""", Json(MergePatch.Diff(Map(), Map(m => m.Data!["quote\"key"] = "line\nbreak"))));

    [Fact]
    public void The_status_scope_keeps_status_alone_and_the_main_scope_leaves_it_out()
    {
        var before = new V1Deployment { Metadata = new V1ObjectMeta { Name = "d", ResourceVersion = "7" }, Spec = new V1DeploymentSpec { Replicas = 1 }, Status = new V1DeploymentStatus { Replicas = 1 } };
        var after = new V1Deployment { Metadata = new V1ObjectMeta { Name = "d", ResourceVersion = "7" }, Spec = new V1DeploymentSpec { Replicas = 3 }, Status = new V1DeploymentStatus { Replicas = 2 } };
        Assert.Equal("""{"status":{"replicas":2},"metadata":{"resourceVersion":"7"}}""", Json(MergePatch.Diff(before, after, MergeScope.StatusOnly, "7")));
        Assert.Equal("""{"spec":{"replicas":3},"metadata":{"resourceVersion":"7"}}""", Json(MergePatch.Diff(before, after, MergeScope.WithoutStatus, "7")));
        var statusOnly = new V1Deployment { Metadata = new V1ObjectMeta { Name = "d", ResourceVersion = "7" }, Spec = new V1DeploymentSpec { Replicas = 1 }, Status = new V1DeploymentStatus { Replicas = 5 } };
        Assert.Null(MergePatch.Diff(before, statusOnly, MergeScope.WithoutStatus, "7"));
    }

    [Fact]
    public void Numbers_compare_by_value()
    {
        var before = new V1Deployment { Spec = new V1DeploymentSpec { Replicas = 2, ProgressDeadlineSeconds = 600 } };
        Assert.Null(MergePatch.Diff(before, new V1Deployment { Spec = new V1DeploymentSpec { Replicas = 2, ProgressDeadlineSeconds = 600 } }));
        Assert.Equal("""{"spec":{"replicas":0}}""", Json(MergePatch.Diff(before, new V1Deployment { Spec = new V1DeploymentSpec { Replicas = 0, ProgressDeadlineSeconds = 600 } })));
    }
}
