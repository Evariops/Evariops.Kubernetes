using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Testing;

/// <summary>The audit of the boundary (PLAN §3.1): each rule, flagged and let through.</summary>
public sealed class BoundaryAuditTests
{
    private static readonly BoundaryNames Shop = new()
    {
        Application = "shop-operator",
        Namespaces = ["shop"],
        Domains = ["shop.example.com"],
        FieldManagers = ["shop-operator"],
        ClusterObjects = ["carts.shop.example.com"],
    };

    private static readonly BoundaryNames Bank = new()
    {
        Application = "bank-operator",
        Namespaces = ["bank"],
        Domains = ["bank.example.com"],
        FieldManagers = ["bank-operator"],
    };

    private static V1ConfigMap Map(string ns, Dictionary<string, string>? labels = null, Dictionary<string, string>? annotations = null,
        List<string>? finalizers = null, string? manager = null) => new()
    {
        Kind = "ConfigMap",
        Metadata = new V1ObjectMeta
        {
            Name = "m",
            Namespace = ns,
            Labels = labels,
            Annotations = annotations,
            Finalizers = finalizers,
            ManagedFields = manager is null ? null : [new V1ManagedFieldsEntry { Manager = manager }],
        },
    };

    [Fact]
    public void An_object_carries_only_its_own_applications_names()
    {
        IReadOnlyList<string> violations = BoundaryAudit.Objects(
        [
            Map("shop", labels: new() { ["shop.example.com/part"] = "a", ["app.kubernetes.io/name"] = "shop" }, finalizers: ["shop.example.com/cleanup"], manager: "shop-operator"),
            Map("shop", labels: new() { ["tier"] = "web" }),
            Map("shop", annotations: new() { ["bank.example.com/owner"] = "x" }),
            Map("shop", finalizers: ["evariops.io/cleanup"]),
            Map("shop", manager: "Evariops.Kubernetes"),
            Map("bank", labels: new() { ["sub.bank.example.com/part"] = "b" }, manager: "bank-operator"),
            Map("elsewhere", labels: new() { ["anything"] = "goes" }),
            new V1CustomResourceDefinition { Kind = "CustomResourceDefinition", Metadata = new V1ObjectMeta { Name = "carts.shop.example.com", ManagedFields = [new() { Manager = "kube-apiserver" }] } },
            new Eventsv1Event { Kind = "Event", Metadata = new V1ObjectMeta { Name = "e", Namespace = "bank" }, ReportingController = "shop.example.com/operator" },
        ], Shop, Bank);

        Assert.Equal(
        [
            "ConfigMap shop/m: label 'tier' is not in shop-operator's domains",
            "ConfigMap shop/m: annotation 'bank.example.com/owner' is not in shop-operator's domains",
            "ConfigMap shop/m: finalizer 'evariops.io/cleanup' is not in shop-operator's domains",
            "ConfigMap shop/m: field manager 'Evariops.Kubernetes' is not shop-operator's",
            "Event bank/e: reporting controller 'shop.example.com/operator' is not in bank-operator's domains",
        ], violations);
    }

    [Fact]
    public void A_write_is_in_a_declared_place_under_its_applications_field_manager()
    {
        IReadOnlyList<string> violations = BoundaryAudit.Writes(
        [
            new FakeWrite("create", "", "configmaps", null, "shop", "a", "shop-operator"),
            new FakeWrite("patch", "shop.example.com", "carts", "status", "shop", "c", "bank-operator"),
            new FakeWrite("create", "coordination.k8s.io", "leases", null, "shop", "leader", null),
            new FakeWrite("delete", "", "configmaps", null, "shop", "a", null),
            new FakeWrite("create", "", "configmaps", null, "default", "x", "shop-operator"),
            new FakeWrite("create", "apiextensions.k8s.io", "customresourcedefinitions", null, null, "carts.shop.example.com", "shop-operator"),
            new FakeWrite("create", "apiextensions.k8s.io", "customresourcedefinitions", null, null, "things.evariops.io", "shop-operator"),
        ], Shop, Bank);

        Assert.Equal(
        [
            "patch carts.shop.example.com/status shop/c: field manager 'bank-operator' is not shop-operator's",
            "create leases.coordination.k8s.io shop/leader: no field manager (the API server names it after the client's User-Agent)",
            "create configmaps default/x: in no application's namespaces",
            "create customresourcedefinitions.apiextensions.k8s.io things.evariops.io: in no application's cluster-scoped names",
        ], violations);
    }
}
