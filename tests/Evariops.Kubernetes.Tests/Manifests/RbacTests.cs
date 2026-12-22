using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;
using Evariops.Kubernetes.Tests.Operators;

namespace Evariops.Kubernetes.Tests.Manifests;

/// <summary>RBAC from what the application declares, checked against what it does (PLAN L6, F6).</summary>
public sealed class RbacTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Text(IReadOnlyList<V1PolicyRule> rules)
        => string.Join("\n", rules.Select(r => $"{string.Join(",", r.ApiGroups!.Select(g => g.Length == 0 ? "core" : g))} [{string.Join(",", r.Resources ?? [])}] {string.Join(",", r.Verbs!)}"
            + (r.ResourceNames is { Count: > 0 } names ? " names=" + string.Join(",", names) : "")));

    [Fact]
    public void The_rules_are_merged_by_group_and_verbs_in_a_stable_order()
    {
        RbacRules rules = new RbacRules().Reconciles<Gadget>().Owns<V1ConfigMap>().Owns<V1Secret>().Watches<V1Pod>().LeaderElection("gadgets-leader").Events().InstallsCrds("gadgets.tests.evariops.io")
            .Add(new V1PolicyRule { ApiGroups = [""], Resources = ["secrets"], ResourceNames = ["tls"], Verbs = ["get"] });

        Assert.Equal("""
            core [configmaps,secrets] create,delete,get,list,patch,update,watch
            core [pods] get,list,watch
            apiextensions.k8s.io [customresourcedefinitions] create
            coordination.k8s.io [leases] create
            events.k8s.io [events] create,delete,get,patch
            tests.evariops.io [gadgets] get,list,patch,update,watch
            tests.evariops.io [gadgets/status] get,patch,update
            tests.evariops.io [gadgets/finalizers] update
            apiextensions.k8s.io [customresourcedefinitions] get,patch names=gadgets.tests.evariops.io
            core [secrets] get names=tls
            coordination.k8s.io [leases] get,update names=gadgets-leader
            """.Replace("\r", "", StringComparison.Ordinal), Text(rules.Build()));
        Assert.Equal("""
            apiextensions.k8s.io [customresourcedefinitions] create
            apiextensions.k8s.io [customresourcedefinitions] get,patch names=gadgets.tests.evariops.io
            """.Replace("\r", "", StringComparison.Ordinal), Text(rules.Build(clusterScopedOnly: true)));
        Assert.DoesNotContain("customresourcedefinitions", Text(rules.Build(namespacedOnly: true)), StringComparison.Ordinal);
    }

    [Fact]
    public void What_holds_in_one_namespace_is_no_right_elsewhere()
    {
        var rules = new RbacRules().Watches<V1Pod>().In("ops", static r => r.Leases()).In(null, static r => r.Add(new V1PolicyRule { ApiGroups = [""], Resources = ["secrets"], Verbs = ["get"] }));

        Assert.Equal("core [pods] get,list,watch", Text(rules.Everywhere()));
        Assert.Equal([(null, "core [secrets] get"), ("ops", "coordination.k8s.io [leases] create,delete,get,list,patch,update,watch")],
            rules.Places().Select(p => (p.Namespace, Text(p.Rules))));
        Assert.Equal("core [secrets] get\ncore [pods] get,list,watch", Text(rules.Build(namespacedOnly: true)));
        // A Role grants nothing on what no namespace holds.
        Assert.Throws<ArgumentException>(() => new RbacRules().In("ops", static r => r.InstallsCrds("a.example.com")));
        Assert.Throws<ArgumentException>(() => new RbacRules().In("ops", static r => r.Add(new V1PolicyRule { NonResourceURLs = ["/metrics"], Verbs = ["get"] })));
        Assert.Throws<ArgumentException>(() => new RbacRules().InstallsCrds());
    }

    private sealed class Owner : IEntityController<Gadget>, IEntityFinalizer<Gadget>
    {
        public required StatusWriter<Gadget> Status { get; init; }

        public required EventRecorder Events { get; init; }

        public string Identifier => "tests.evariops.io/cleanup";

        public async ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context)
        {
            var child = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = entity.Metadata!.Name + "-config", Namespace = entity.Metadata.Namespace } };
            OwnerReferences.SetController(child, entity);
            await context.Api.CreateIfAbsentAsync(child, cancellationToken: context.CancellationToken);
            Gadget next = SimdJsonCopy(entity);
            next.Status = new GadgetStatus { Phase = "Running" };
            await Status.WriteAsync(entity, next, context.CancellationToken);
            Events.Normal(entity, "Configured", "the child is there");
            return ReconcileResult.Done;
        }

        public ValueTask<ReconcileResult> FinalizeAsync(Gadget entity, ReconcileContext context) => new(ReconcileResult.Done);

        private static Gadget SimdJsonCopy(Gadget value)
            => Formats.SimdJson.SimdJsonSerializer.Deserialize<Gadget>(Formats.SimdJson.SimdJsonSerializer.SerializeToUtf8Bytes(value))!;
    }

    [Fact]
    public async Task The_rules_cover_what_the_engine_does_and_a_missing_declaration_shows()
    {
        using var server = new FakeApiServer { BookmarkInterval = null };
        server.Register<Gadget>();
        using KubernetesApi api = server.CreateClient(o => o with { ReadRetries = 0 });
        var events = new EventRecorder(api, new EventRecorderOptions { ReportingController = "tests.evariops.io/operator" });
        var owner = new Owner { Status = new StatusWriter<Gadget>(api), Events = events };
        // Seeded, not created: the server's record holds what the engine did, not what the test did.
        server.Seed(Gadget.Of("shop", "a"));
        await using (ReconcileDriver<Gadget> driver = await ReconcileDriver<Gadget>.StartAsync(new EntityRuntime<Gadget>(api, owner, owner, options: new EntityRuntimeOptions
        {
            Watch = new InformerOptions { Namespace = "shop" },
        }).Owns<V1ConfigMap>(), Ct))
        {
            await driver.RunUntilIdleAsync(server, cancellationToken: Ct);
            await events.FlushAsync(Ct);
        }
        Assert.Contains(server.Accesses, a => a.Resource == "gadgets" && a.Subresource == "status" && a.Verb == "patch");

        IReadOnlyList<V1PolicyRule> declared = new RbacRules().Reconciles<Gadget>().Owns<V1ConfigMap>().Events().Build();
        Assert.Equal("", string.Join("; ", RbacRules.Refused(declared, server.Accesses)));

        IReadOnlyList<V1PolicyRule> forgotten = new RbacRules().Reconciles<Gadget>().Events().Build();
        Assert.Contains(new ApiAccess("create", "", "configmaps"), RbacRules.Refused(forgotten, server.Accesses));
    }

    [Fact]
    public void Wildcards_subresources_and_names_are_matched_as_the_api_server_does()
    {
        IReadOnlyList<V1PolicyRule> rules =
        [
            new V1PolicyRule { ApiGroups = ["apps"], Resources = ["*"], Verbs = ["get"] },
            new V1PolicyRule { ApiGroups = [""], Resources = ["pods/*"], Verbs = ["*"] },
            new V1PolicyRule { ApiGroups = ["*"], Resources = ["*/scale"], Verbs = ["update"] },
            new V1PolicyRule { ApiGroups = [""], Resources = ["secrets"], ResourceNames = ["tls"], Verbs = ["get"] },
        ];

        Assert.True(RbacRules.Allow(rules, new ApiAccess("get", "apps", "deployments")));
        Assert.True(RbacRules.Allow(rules, new ApiAccess("create", "", "pods", "eviction")));
        Assert.False(RbacRules.Allow(rules, new ApiAccess("create", "", "pods")));
        Assert.True(RbacRules.Allow(rules, new ApiAccess("update", "apps", "statefulsets", "scale")));
        Assert.True(RbacRules.Allow(rules, new ApiAccess("get", "", "secrets", Name: "tls")));
        Assert.False(RbacRules.Allow(rules, new ApiAccess("get", "", "secrets", Name: "other")));
        Assert.False(RbacRules.Allow(rules, new ApiAccess("list", "", "secrets")));
    }

    [Fact]
    public void Granting_what_the_operator_does_not_hold_is_an_escalation()
    {
        IReadOnlyList<V1PolicyRule> held = new RbacRules().Owns<V1ConfigMap>().Watches<V1Pod>().Build();
        IReadOnlyList<V1PolicyRule> granted =
        [
            new V1PolicyRule { ApiGroups = [""], Resources = ["configmaps"], Verbs = ["get", "update"] },
            new V1PolicyRule { ApiGroups = [""], Resources = ["pods", "pods/log"], Verbs = ["get", "delete"] },
        ];

        Assert.Equal(["delete pods", "get pods/log", "delete pods/log"], RbacRules.Escalations(held, granted).Select(a => a.ToString()));
    }

    [Fact]
    public void Impersonation_is_granted_by_name_and_in_the_cluster_role_alone()
    {
        RbacRules rules = new RbacRules().Watches<V1ConfigMap>().Impersonates(["console:operator", "console:break-glass"], ["acme:operators"]);

        IReadOnlyList<V1PolicyRule> cluster = rules.Build(clusterScopedOnly: true);
        Assert.Equal(["users", "groups"], cluster.Select(r => r.Resources![0]));
        Assert.All(cluster, r => Assert.Equal(["impersonate"], r.Verbs!));
        Assert.True(RbacRules.Allow(cluster, new ApiAccess("impersonate", "", "users", Name: "console:operator")));
        // Never any user: a ServiceAccount is one, by its name.
        Assert.False(RbacRules.Allow(cluster, new ApiAccess("impersonate", "", "users", Name: "system:serviceaccount:kube-system:admin")));
        Assert.DoesNotContain(rules.Build(namespacedOnly: true), r => r.Verbs!.Contains("impersonate"));
        Assert.Throws<ArgumentException>(() => new RbacRules().Impersonates([]));
    }
}
