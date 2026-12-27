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

    // Matched by the first of its name, the second mount of a volume was compared with the first one.
    [Fact]
    public void A_name_repeated_in_a_keyed_list_is_no_difference_and_a_change_of_one_of_them_is_a_single_one()
    {
        const string Pod = """
            apiVersion: v1
            kind: Pod
            metadata:
              name: p
            spec:
              containers:
                - name: c
                  env:
                    - name: MODE
                      value: "1"
                    - name: MODE
                      value: "2"
                  volumeMounts:
                    - name: cfg
                      mountPath: /etc/a
                      subPath: a
                    - name: cfg
                      mountPath: /etc/b
                      subPath: b

            """;

        Assert.Empty(ManifestDrift.CompareYaml("pod.yaml", Pod, Pod));

        ManifestDifference mount = Assert.Single(ManifestDrift.CompareYaml("pod.yaml", Pod, Pod.Replace("subPath: b", "subPath: other", StringComparison.Ordinal)));
        Assert.EndsWith("volumeMounts[/etc/b].subPath", mount.Path, StringComparison.Ordinal);
        ManifestDifference variable = Assert.Single(ManifestDrift.CompareYaml("pod.yaml", Pod, Pod.Replace("value: \"2\"", "value: \"3\"", StringComparison.Ordinal)));
        Assert.EndsWith("env[MODE].value", variable.Path, StringComparison.Ordinal);
        // One of the two gone is a difference, whichever side lacks it.
        string once = Pod.Replace("        - name: MODE\n          value: \"2\"\n", "", StringComparison.Ordinal);
        Assert.NotEqual(Pod, once);
        Assert.Single(ManifestDrift.CompareYaml("pod.yaml", Pod, once));
        Assert.Single(ManifestDrift.CompareYaml("pod.yaml", once, Pod));
    }

    // Only the documentation is left out: a member of the resource can be called description too.
    [Fact]
    public void A_member_called_description_is_compared_when_the_descriptions_are_not()
    {
        var quiet = new ManifestComparisonOptions { IgnoreDescriptions = true };
        V1CustomResourceDefinition before = Crd("""{"type":"object","properties":{"description":{"type":"string","description":"What it is."}}}""");

        Assert.Empty(CrdComparison.Compare(before, Crd("""{"type":"object","properties":{"description":{"type":"string","description":"Reworded."}}}"""), quiet));
        Assert.Empty(CrdComparison.Compare(before, Crd("""{"type":"object","properties":{"description":{"type":"string"}}}"""), quiet));
        Assert.EndsWith(".properties.description.type",
            Assert.Single(CrdComparison.Compare(before, Crd("""{"type":"object","properties":{"description":{"type":"integer"}}}"""), quiet)).Path, StringComparison.Ordinal);
        Assert.NotEmpty(CrdComparison.Compare(before, Crd("""{"type":"object"}"""), quiet));

        static V1CustomResourceDefinition Any(int min) => Crd("""{"type":"object","anyOf":[{"properties":{"description":{"minLength":MIN}}}]}"""
            .Replace("MIN", min.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        Assert.EndsWith(".anyOf", Assert.Single(CrdComparison.Breaking(Any(1), Any(9))).Path, StringComparison.Ordinal);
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

    // Cut at 200 characters before they were compared, two rules that differed after them were the same.
    [Fact]
    public void Long_values_are_compared_whole_and_shown_cut()
    {
        string rule = string.Join(" && ", Enumerable.Range(0, 40).Select(i => $"self.field{i:00} >= 0"));
        static string Spec(string rule, string pattern) => """{"type":"object","properties":{"a":{"type":"string","pattern":"PATTERN"}},"x-kubernetes-validations":[{"rule":"RULE"}]}"""
            .Replace("RULE", rule, StringComparison.Ordinal).Replace("PATTERN", pattern, StringComparison.Ordinal);
        string pattern = "^(" + string.Join("|", Enumerable.Range(0, 60).Select(i => $"value{i:00}")) + ")$";

        IReadOnlyList<ManifestDifference> differences = CrdComparison.Compare(
            Crd(Spec(rule + " && self.last >= 0", pattern)), Crd(Spec(rule + " && self.last >= 1", pattern.Replace("value59", "other59", StringComparison.Ordinal))));

        Assert.Equal(3, differences.Count); // the pattern, the rule gone, the rule new
        Assert.All(differences, d => Assert.InRange((d.Expected ?? d.Actual)!.Length, 1, 201));
    }

    [Theory]
    [InlineData("""{"type":"integer","default":3}""", """{"type":"integer"}""", "default")]
    [InlineData("""{"type":"integer","default":3}""", """{"type":"integer","default":4}""", "default")]
    [InlineData("""{"type":"string","nullable":true}""", """{"type":"string"}""", "nullable")]
    [InlineData("""{"type":"string"}""", """{"type":"string","format":"date-time"}""", "format")]
    [InlineData("""{"type":"integer","maximum":3}""", """{"type":"integer","maximum":3,"exclusiveMaximum":true}""", "exclusiveMaximum")]
    [InlineData("""{"type":"integer","minimum":3}""", """{"type":"integer","minimum":3,"exclusiveMinimum":true}""", "exclusiveMinimum")]
    [InlineData("""{"type":"integer","multipleOf":2}""", """{"type":"integer","multipleOf":4}""", "multipleOf")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"string"}}""", """{"type":"object","additionalProperties":{"type":"string"},"minProperties":1}""", "minProperties")]
    [InlineData("""{"type":"array","items":{"type":"string"}}""", """{"type":"array","items":{"type":"string"},"x-kubernetes-list-type":"set"}""", "x-kubernetes-list-type")]
    [InlineData("""{"type":"array","items":{"type":"object"},"x-kubernetes-list-type":"map","x-kubernetes-list-map-keys":["a"]}""",
        """{"type":"array","items":{"type":"object"},"x-kubernetes-list-type":"map","x-kubernetes-list-map-keys":["b"]}""", "x-kubernetes-list-map-keys")]
    [InlineData("""{"type":"string"}""", """{"type":"string","oneOf":[{"minLength":1}]}""", "oneOf")]
    [InlineData("""{"type":"string"}""", """{"type":"string","not":{"minLength":9}}""", "not")]
    [InlineData("""{"type":"string","anyOf":[{"minLength":1}]}""", """{"type":"string","anyOf":[{"minLength":2}]}""", "anyOf")]
    [InlineData("""{"x-kubernetes-preserve-unknown-fields":true}""", """{"type":"string","x-kubernetes-preserve-unknown-fields":true}""", "type")]
    public void What_used_to_pass_unsaid_is_breaking(string before, string after, string member)
    {
        static V1CustomResourceDefinition With(string member) => Crd("""{"type":"object","properties":{"a":MEMBER}}""".Replace("MEMBER", member, StringComparison.Ordinal));

        ManifestDifference change = Assert.Single(CrdComparison.Breaking(With(before), With(after)));
        Assert.EndsWith(".properties.a." + member, change.Path, StringComparison.Ordinal);
        Assert.Empty(CrdComparison.Breaking(With(before), With(before)));
    }

    [Theory]
    [InlineData("""{"type":"integer","format":"int32"}""", """{"type":"integer","format":"int64"}""")]
    [InlineData("""{"type":"integer"}""", """{"type":"number"}""")]
    [InlineData("""{"type":"string"}""", """{"anyOf":[{"type":"integer"},{"type":"string"}],"x-kubernetes-int-or-string":true}""")]
    [InlineData("""{"type":"integer","multipleOf":4}""", """{"type":"integer","multipleOf":2}""")]
    [InlineData("""{"type":"string","oneOf":[{"minLength":1}]}""", """{"type":"string"}""")]
    [InlineData("""{"type":"string"}""", """{"type":"string","nullable":true}""")]
    public void What_widens_is_not_breaking(string before, string after)
    {
        static V1CustomResourceDefinition With(string member) => Crd("""{"type":"object","properties":{"a":MEMBER}}""".Replace("MEMBER", member, StringComparison.Ordinal));

        Assert.Empty(CrdComparison.Breaking(With(before), With(after)));
    }

    [Fact]
    public void A_member_newly_required_with_a_default_is_not_breaking()
    {
        V1CustomResourceDefinition before = Crd("""{"type":"object","properties":{"a":{"type":"integer","default":1}}}""");
        V1CustomResourceDefinition after = Crd("""{"type":"object","required":["a"],"properties":{"a":{"type":"integer","default":1}}}""");

        Assert.Empty(CrdComparison.Breaking(before, after));
    }

    [Fact]
    public void A_subresource_gone_is_breaking()
    {
        V1CustomResourceDefinition before = Crd("""{"type":"object"}""");
        before.Spec!.Versions![0].Subresources = new V1CustomResourceSubresources { Status = new V1CustomResourceSubresourceStatus() };

        ManifestDifference change = Assert.Single(CrdComparison.Breaking(before, Crd("""{"type":"object"}""")));
        Assert.EndsWith(".subresources.status", change.Path, StringComparison.Ordinal);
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
