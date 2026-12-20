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

    [Fact]
    public void The_chart_renders_the_same_manifests_and_takes_its_values()
    {
        if (!File.Exists("/home/linuxbrew/.linuxbrew/bin/helm") && !File.Exists("/usr/local/bin/helm") && !File.Exists("/usr/bin/helm"))
        {
            Assert.Skip("helm is not installed");
        }
        OperatorManifestOptions options = Options();
        foreach (KeyValuePair<string, string> file in OperatorManifests.HelmChart(options))
        {
            string path = Path.Combine(_directory, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Value);
        }

        Helm($"lint {_directory}");
        string rendered = Helm($"template gadgets {_directory} --namespace ops");
        IReadOnlyDictionary<string, string> files = OperatorManifests.Files(options);
        Assert.Empty(ManifestDrift.CompareYaml("chart", files["deployment.yaml"] + files["rbac.yaml"], rendered));

        string custom = Helm($"template gadgets {_directory} --namespace other --set replicas=3 --set image.tag=2.0.0 --set nodeSelector.disk=ssd");
        V1Deployment deployment = YamlManifests.Read<V1Deployment>(custom).Single(d => d.Kind == "Deployment");
        Assert.Equal((3, "other"), (deployment.Spec!.Replicas, deployment.Metadata!.Namespace));
        Assert.Equal("registry.example.com/gadgets-operator:2.0.0", deployment.Spec.Template!.Spec!.Containers![0].Image);
        Assert.Equal("ssd", deployment.Spec.Template.Spec.NodeSelector!["disk"]);
    }
}
