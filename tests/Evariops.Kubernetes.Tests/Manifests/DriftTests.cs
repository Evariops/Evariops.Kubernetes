using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Tests.Operators;

namespace Evariops.Kubernetes.Tests.Manifests;

/// <summary>Comparing CRDs by meaning, their breaking changes, and the drift of versioned manifests (PLAN L6).</summary>
public sealed class DriftTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evk-drift-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private const string Template = """
        {"apiVersion":"apiextensions.k8s.io/v1","kind":"CustomResourceDefinition","metadata":{"name":"things.example.com"},
         "spec":{"group":"example.com","scope":"Namespaced","names":{"kind":"Thing","plural":"things"},
          "versions":[{"name":"v1","served":true,"storage":true,"schema":{"openAPIV3Schema":{"type":"object","properties":{"spec":SPEC}}}}VERSIONS]}}
        """;

    private static V1CustomResourceDefinition Crd(string spec, string versions = "") => SimdJsonSerializer.Deserialize<V1CustomResourceDefinition>(
        Encoding.UTF8.GetBytes(Template.Replace("SPEC", spec, StringComparison.Ordinal).Replace("VERSIONS", versions, StringComparison.Ordinal)))!;

    [Fact]
    public void The_same_crd_written_in_another_order_has_no_difference()
    {
        V1CustomResourceDefinition a = Crd("""{"type":"object","required":["a","b"],"properties":{"a":{"type":"integer","maximum":5},"b":{"type":"string","enum":["x","y"]}}}""");
        V1CustomResourceDefinition b = Crd("""{"properties":{"b":{"enum":["y","x"],"type":"string"},"a":{"maximum":5.0,"type":"integer"}},"required":["b","a"],"type":"object"}""");
        b.Metadata!.Annotations = new() { ["helm.sh/resource-policy"] = "keep" };

        Assert.Empty(CrdComparison.Compare(a, b));
        Assert.Single(CrdComparison.Compare(a, b, new ManifestComparisonOptions { CompareMetadata = true }));
    }

    [Fact]
    public void A_difference_names_its_path()
    {
        V1CustomResourceDefinition a = Crd("""{"type":"object","properties":{"a":{"type":"integer","maximum":5,"description":"A."}}}""");
        V1CustomResourceDefinition b = Crd("""{"type":"object","properties":{"a":{"type":"integer","maximum":6,"description":"Another."},"c":{"type":"string"}}}""");

        IReadOnlyList<ManifestDifference> differences = CrdComparison.Compare(a, b);

        string prefix = "spec.versions[v1].schema.openAPIV3Schema.properties.spec.properties.";
        Assert.Equal([prefix + "a.description", prefix + "a.maximum", prefix + "c"], differences.Select(d => d.Path).Order(StringComparer.Ordinal));
        Assert.Equal(2, CrdComparison.Compare(a, b, new ManifestComparisonOptions { IgnoreDescriptions = true }).Count);
    }

    [Fact]
    public void A_change_that_refuses_what_was_valid_is_breaking_and_one_that_widens_is_not()
    {
        V1CustomResourceDefinition before = Crd("""{"type":"object","required":["a"],"properties":{"a":{"type":"integer","maximum":5},"b":{"type":"string","enum":["x","y"]},"c":{"type":"string"}}}""");
        V1CustomResourceDefinition wider = Crd("""{"type":"object","properties":{"a":{"type":"integer","maximum":9},"b":{"type":"string","enum":["x","y","z"]},"c":{"type":"string"},"d":{"type":"string"}}}""");
        V1CustomResourceDefinition narrower = Crd("""{"type":"object","required":["a","c"],"properties":{"a":{"type":"integer","maximum":3},"b":{"type":"string","enum":["x"]},"c":{"type":"string","pattern":"^c$"}},"x-kubernetes-validations":[{"rule":"self.a > 1"}]}""");

        Assert.Empty(CrdComparison.Breaking(before, wider));
        string[] why = [.. CrdComparison.Breaking(before, narrower).Select(c => c.Path[(c.Path.LastIndexOf("spec.", StringComparison.Ordinal) + 5)..])];
        Assert.Equal(["properties.a.maximum", "properties.b.enum", "properties.c.pattern", "required", "x-kubernetes-validations"], why.Order(StringComparer.Ordinal));
        Assert.Contains(CrdComparison.Breaking(before, Crd("""{"type":"object","properties":{"a":{"type":"integer"}}}""")),
            c => c.Why!.Contains("pruned", StringComparison.Ordinal));
    }

    [Fact]
    public void A_version_no_longer_served_is_breaking()
    {
        V1CustomResourceDefinition before = Crd("""{"type":"object"}""", """,{"name":"v1beta1","served":true,"storage":false}""");
        V1CustomResourceDefinition after = Crd("""{"type":"object"}""", """,{"name":"v1beta1","served":false,"storage":false}""");

        ManifestDifference change = Assert.Single(CrdComparison.Breaking(before, after));
        Assert.Equal("spec.versions[v1beta1]", change.Path);
    }

    [Fact]
    public void The_drift_of_versioned_manifests_is_found_and_accepted_on_demand()
    {
        string generated = YamlWriter.Documents([YamlWriter.Write(Gadget.CustomResourceDefinition()), YamlWriter.FromJson("""{"apiVersion":"v1","kind":"ServiceAccount","metadata":{"name":"op","namespace":"ops"}}"""u8)]);
        var files = new Dictionary<string, string> { ["crds/gadgets.yaml"] = generated };

        Assert.Contains(ManifestDrift.Compare(_directory, files), d => d.Why == "the file is not versioned");
        Assert.Empty(ManifestDrift.Compare(_directory, files, accept: true));
        Assert.Empty(ManifestDrift.Compare(_directory, files));

        // A hand edit of the versioned file: found, with its file, its document and its path.
        string path = Path.Combine(_directory, "crds", "gadgets.yaml");
        File.WriteAllText(path, File.ReadAllText(path).Replace("plural: gadgets", "plural: widgets", StringComparison.Ordinal).Replace("name: op\n", "name: other\n", StringComparison.Ordinal));
        IReadOnlyList<ManifestDifference> drift = ManifestDrift.Compare(_directory, files);
        Assert.Contains(drift, d => d.Path == "crds/gadgets.yaml: CustomResourceDefinition/gadgets.tests.evariops.io: spec.names.plural");
        Assert.Contains(drift, d => d.Path == "crds/gadgets.yaml: ServiceAccount/ops/other" && d.Why == "the code no longer generates it");
        Assert.Contains(drift, d => d.Path == "crds/gadgets.yaml: ServiceAccount/ops/op" && d.Why == "the document is not versioned");
    }
}
