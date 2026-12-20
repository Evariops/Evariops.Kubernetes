using System.Diagnostics;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Tests.Operators;

namespace Evariops.Kubernetes.Tests.Manifests;

/// <summary>The manifests and the Helm chart of an operator (PLAN L6).</summary>
public sealed class OperatorManifestTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evk-manifests-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static OperatorManifestOptions Options(bool clusterWide = true) => new()
    {
        Name = "gadgets-operator",
        Namespace = "ops",
        Image = "registry.example.com/gadgets-operator:1.4.2",
        Replicas = 2,
        ClusterWide = clusterWide,
        Rbac = new RbacRules().Reconciles<Gadget>().Owns<V1ConfigMap>().Leases().Events().InstallsCrds(),
        CustomResourceDefinitions = [Gadget.CustomResourceDefinition()],
        KeepCustomResourceDefinitions = true,
        Labels = new Dictionary<string, string> { ["app.kubernetes.io/part-of"] = "gadgets" },
        Arguments = ["--log-level", "info"],
    };

    [Fact]
    public void The_deployment_is_hardened_and_knows_its_pod()
    {
        IReadOnlyDictionary<string, string> files = OperatorManifests.Files(Options());

        Assert.Equal(["crds/gadgets.tests.evariops.io.yaml", "deployment.yaml", "rbac.yaml"], files.Keys);
        V1Deployment deployment = Assert.Single(YamlManifests.Read<V1Deployment>(files["deployment.yaml"]));
        V1PodSpec pod = deployment.Spec!.Template!.Spec!;
        V1Container container = Assert.Single(pod.Containers!);
        Assert.Equal(("ops", 2, "gadgets-operator"), (deployment.Metadata!.Namespace, deployment.Spec.Replicas, pod.ServiceAccountName));
        Assert.Equal("registry.example.com/gadgets-operator:1.4.2", container.Image);
        Assert.Equal((false, true, true), (container.SecurityContext!.AllowPrivilegeEscalation, container.SecurityContext.ReadOnlyRootFilesystem, container.SecurityContext.RunAsNonRoot));
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities!.Drop!);
        Assert.Equal("RuntimeDefault", pod.SecurityContext!.SeccompProfile!.Type);
        Assert.Equal("metadata.name", container.Env!.Single(e => e.Name == "POD_NAME").ValueFrom!.FieldRef!.FieldPath);
        Assert.Equal(("/healthz", "/readyz"), (container.LivenessProbe!.HttpGet!.Path, container.ReadinessProbe!.HttpGet!.Path));
        Assert.Equal("256Mi", container.Resources!.Limits!["memory"].ToString());
        Assert.Equal("gadgets", deployment.Spec.Template.Metadata!.Labels!["app.kubernetes.io/part-of"]);
        Assert.Equal("gadgets-operator", deployment.Spec.Selector!.MatchLabels!["app.kubernetes.io/name"]);

        V1CustomResourceDefinition crd = Assert.Single(YamlManifests.Read<V1CustomResourceDefinition>(files["crds/gadgets.tests.evariops.io.yaml"]));
        Assert.Equal("keep", crd.Metadata!.Annotations!["helm.sh/resource-policy"]);
    }

    [Theory]
    [InlineData(true, "ServiceAccount,ClusterRole,ClusterRoleBinding")]
    [InlineData(false, "ServiceAccount,Role,RoleBinding,ClusterRole,ClusterRoleBinding")]
    public void The_roles_follow_the_scope(bool clusterWide, string kinds)
    {
        string rbac = OperatorManifests.Files(Options(clusterWide))["rbac.yaml"];

        Assert.Equal(kinds, string.Join(",", YamlManifests.Read<V1PartialObjectMetadata>(rbac).Select(d => d.Kind)));
        if (!clusterWide)
        {
            V1ClusterRole cluster = YamlManifests.Read<V1ClusterRole>(rbac).Single(r => r.Kind == "ClusterRole");
            Assert.Equal(["customresourcedefinitions"], Assert.Single(cluster.Rules!).Resources!);
        }
    }

    [Fact]
    public void The_prestop_hook_runs_the_operator_to_drain_it_over_the_loopback()
    {
        V1Container without = YamlManifests.Read<V1Deployment>(OperatorManifests.Files(Options())["deployment.yaml"]).Single().Spec!.Template!.Spec!.Containers![0];
        Assert.Null(without.Lifecycle);

        V1Deployment deployment = YamlManifests.Read<V1Deployment>(OperatorManifests.Files(Options() with
        {
            Executable = "/app/gadgets-operator", HealthPort = 9090, TerminationGracePeriodSeconds = 45,
        })["deployment.yaml"]).Single();

        Assert.Equal(["/app/gadgets-operator", "drain", "http://127.0.0.1:9090/prestop"], deployment.Spec!.Template!.Spec!.Containers![0].Lifecycle!.PreStop!.Exec!.Command!);
        Assert.Equal(45, deployment.Spec.Template.Spec.TerminationGracePeriodSeconds);
    }

    private static readonly WebhookManifest GadgetWebhook = new(false, "/validate/tests.evariops.io/v1/gadgets", "tests.evariops.io", "v1", "gadgets");

    private static List<string> ClusterScoped(IReadOnlyDictionary<string, string> files)
        => YamlManifests.Read<V1PartialObjectMetadata>(files["rbac.yaml"] + "---\n" + files["webhooks.yaml"])
            .Where(d => d.Metadata!.Namespace is null).Select(d => d.Kind + "/" + d.Metadata!.Name).ToList();

    [Fact]
    public void Two_namespaced_installations_never_share_a_cluster_scoped_object()
    {
        OperatorManifestOptions options = Options(clusterWide: false) with { Webhooks = [GadgetWebhook] };
        IReadOnlyDictionary<string, string> ops = OperatorManifests.Files(options);
        IReadOnlyDictionary<string, string> other = OperatorManifests.Files(options with { Namespace = "other" });

        Assert.Equal(["ClusterRole/gadgets-operator-ops", "ClusterRoleBinding/gadgets-operator-ops", "ValidatingWebhookConfiguration/gadgets-operator-ops"], ClusterScoped(ops));
        Assert.Empty(ClusterScoped(ops).Intersect(ClusterScoped(other)));
        // Each installation's webhook answers for its namespace alone.
        V1ValidatingWebhook webhook = YamlManifests.Read<V1ValidatingWebhookConfiguration>(ops["webhooks.yaml"]).Single(d => d.Kind == "ValidatingWebhookConfiguration").Webhooks!.Single();
        V1LabelSelectorRequirement selected = Assert.Single(webhook.NamespaceSelector!.MatchExpressions!);
        Assert.Equal(("kubernetes.io/metadata.name", "In", "ops"), (selected.Key, selected.Operator, Assert.Single(selected.Values!)));

        IReadOnlyDictionary<string, string> wide = OperatorManifests.Files(Options() with { Webhooks = [GadgetWebhook] });
        Assert.Equal(["ClusterRole/gadgets-operator", "ClusterRoleBinding/gadgets-operator", "ValidatingWebhookConfiguration/gadgets-operator"], ClusterScoped(wide));
        Assert.Null(YamlManifests.Read<V1ValidatingWebhookConfiguration>(wide["webhooks.yaml"]).Single(d => d.Kind == "ValidatingWebhookConfiguration").Webhooks!.Single().NamespaceSelector);
    }

    [Fact]
    public void Generate_writes_the_manifests_and_the_chart_and_nothing_else_runs()
    {
        Assert.Null(OperatorManifests.Generate(["run"], Options()));
        Assert.Equal(2, OperatorManifests.Generate(["generate"], Options()));

        Assert.Equal(0, OperatorManifests.Generate(["generate", _directory], Options()));

        Assert.True(File.Exists(Path.Combine(_directory, "manifests", "deployment.yaml")));
        Assert.True(File.Exists(Path.Combine(_directory, "chart", "templates", "deployment.yaml")));
        Assert.Contains("appVersion: \"1.4.2\"", File.ReadAllText(Path.Combine(_directory, "chart", "Chart.yaml")), StringComparison.Ordinal);
    }

    private static string Helm(string arguments)
    {
        var start = new ProcessStartInfo("helm", arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        // Offline: no cluster is read, the machine's kubeconfig least of all.
        start.Environment["KUBECONFIG"] = "/dev/null";
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"helm {arguments}: {error}");
        return output;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_chart_renders_the_same_manifests_and_takes_its_values(bool clusterWide)
    {
        if (!File.Exists("/home/linuxbrew/.linuxbrew/bin/helm") && !File.Exists("/usr/local/bin/helm") && !File.Exists("/usr/bin/helm"))
        {
            Assert.Skip("helm is not installed");
        }
        OperatorManifestOptions options = Options(clusterWide) with { Webhooks = [GadgetWebhook] };
        foreach (KeyValuePair<string, string> file in OperatorManifests.HelmChart(options))
        {
            string path = Path.Combine(_directory, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Value);
        }

        Helm($"lint {_directory}");
        string rendered = Helm($"template gadgets {_directory} --namespace ops");
        IReadOnlyDictionary<string, string> files = OperatorManifests.Files(options);
        Assert.Empty(ManifestDrift.CompareYaml("chart", files["deployment.yaml"] + files["rbac.yaml"] + files["webhooks.yaml"], rendered));

        string custom = Helm($"template gadgets {_directory} --namespace other --set replicas=3 --set image.tag=2.0.0 --set nodeSelector.disk=ssd");
        V1Deployment deployment = YamlManifests.Read<V1Deployment>(custom).Single(d => d.Kind == "Deployment");
        Assert.Equal((3, "other"), (deployment.Spec!.Replicas, deployment.Metadata!.Namespace));
        Assert.Equal("registry.example.com/gadgets-operator:2.0.0", deployment.Spec.Template!.Spec!.Containers![0].Image);
        Assert.Equal("ssd", deployment.Spec.Template.Spec.NodeSelector!["disk"]);
        V1ValidatingWebhookConfiguration configuration = YamlManifests.Read<V1ValidatingWebhookConfiguration>(custom).Single(d => d.Kind == "ValidatingWebhookConfiguration");
        Assert.Equal(clusterWide ? "gadgets-operator" : "gadgets-operator-other", configuration.Metadata!.Name);
        Assert.Equal("other", configuration.Webhooks![0].ClientConfig!.Service!.Namespace);
    }
}
