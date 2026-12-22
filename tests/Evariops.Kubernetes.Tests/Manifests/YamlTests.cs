using System.Text;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Tests.Operators;

namespace Evariops.Kubernetes.Tests.Manifests;

/// <summary>The YAML emitter and reader of the manifests (PLAN L6): what is written reads back the same.</summary>
public sealed class YamlTests
{
    private static JsonNode Json(ReadOnlySpan<byte> utf8) => JsonNode.Parse(utf8)!;

    private static JsonNode RoundTrip(string json)
    {
        string yaml = YamlWriter.FromJson(Encoding.UTF8.GetBytes(json));
        return Json(Assert.Single(YamlManifests.ToJson(yaml)));
    }

    [Fact]
    public void A_generated_crd_reads_back_the_same_and_is_written_the_same_twice()
    {
        string yaml = YamlWriter.Write(Gadget.CustomResourceDefinition());

        Assert.Equal(yaml, YamlWriter.Write(Gadget.CustomResourceDefinition()));
        Assert.True(JsonNode.DeepEquals(Json(Gadget.CustomResourceDefinitionJson), Json(Assert.Single(YamlManifests.ToJson(yaml)))), yaml);
        Assert.StartsWith("apiVersion: apiextensions.k8s.io/v1\nkind: CustomResourceDefinition\nmetadata:\n  name: gadgets.tests.evariops.io\n", yaml, StringComparison.Ordinal);
        V1CustomResourceDefinition read = Assert.Single(YamlManifests.Read<V1CustomResourceDefinition>(yaml));
        Assert.Equal("Gadget", read.Spec!.Names!.Kind);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("On")]
    [InlineData("null")]
    [InlineData("~")]
    [InlineData("")]
    [InlineData(" padded")]
    [InlineData("1.0")]
    [InlineData("007")]
    [InlineData("1e3")]
    [InlineData(".5")]
    [InlineData("-x")]
    [InlineData("#comment")]
    [InlineData("a: b")]
    [InlineData("a #b")]
    [InlineData("ends:")]
    [InlineData("{json}")]
    [InlineData("*alias")]
    [InlineData("quote\"inside")]
    [InlineData("tab\there")]
    [InlineData("plain text")]
    [InlineData("x-kubernetes-int-or-string")]
    [InlineData("^[a-z]+$")]
    [InlineData("été")]
    [InlineData("<<")]
    [InlineData("a\u2028b")]
    [InlineData("a\u0085")]
    [InlineData("\u00a0a")]
    [InlineData("\ta\nb")]
    public void A_string_reads_back_as_the_same_string(string value)
    {
        JsonNode read = RoundTrip(new JsonObject { ["k"] = value, [value] = "key" }.ToJsonString());

        Assert.Equal(value, read["k"]!.GetValue<string>());
        Assert.Equal("key", read[value]!.GetValue<string>());
    }

    [Theory]
    [InlineData("line one\nline two")]
    [InlineData("line one\nline two\n")]
    [InlineData("kept\n\n")]
    [InlineData("  indented first\nsecond")]
    [InlineData("a\n\n  b\n")]
    public void Text_on_several_lines_reads_back_with_its_newlines(string value)
    {
        var json = new JsonObject { ["rule"] = value, ["list"] = new JsonArray(value) }.ToJsonString();
        string yaml = YamlWriter.FromJson(Encoding.UTF8.GetBytes(json));
        JsonNode read = Json(Assert.Single(YamlManifests.ToJson(yaml)));

        Assert.Equal(value, read["rule"]!.GetValue<string>());
        Assert.Equal(value, read["list"]![0]!.GetValue<string>());
    }

    [Fact]
    public void Numbers_booleans_nulls_and_empty_collections_keep_their_types()
    {
        const string json = """{"i":42,"neg":-7,"big":9007199254740993,"f":1.5,"whole":2.0,"e":1e-7,"t":true,"n":null,"o":{},"a":[],"nested":[[1,2],[{"x":1}]]}""";

        JsonNode read = RoundTrip(json);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), read), read.ToJsonString());
        Assert.Equal(System.Text.Json.JsonValueKind.Number, read["whole"]!.GetValueKind());
    }

    // As kubectl types them (annotate --local -o json), so that a manifest means here what it means to the cluster.
    [Theory]
    [InlineData("0644", "420")]
    [InlineData("0o644", "420")]
    [InlineData("-0644", "-420")]
    [InlineData("0b11", "3")]
    [InlineData("0x1F", "31")]
    [InlineData("1_000", "1000")]
    [InlineData("089", "89")]
    [InlineData("+1", "1")]
    [InlineData("9223372036854775807", "9223372036854775807")]
    [InlineData("-9223372036854775808", "-9223372036854775808")]
    [InlineData("1e400", "\"1e400\"")]
    [InlineData("0x", "\"0x\"")]
    [InlineData("1:30", "\"1:30\"")]
    [InlineData("2001-01-01", "\"2001-01-01\"")]
    [InlineData("yes", "true")]
    [InlineData("Off", "false")]
    [InlineData("y", "true")]
    [InlineData("~", "null")]
    public void A_plain_scalar_is_typed_as_kubectl_types_it(string scalar, string json)
        => Assert.Equal("{\"v\":" + json + "}", Encoding.UTF8.GetString(Assert.Single(YamlManifests.ToJson("v: " + scalar))));

    [Fact]
    public void A_stream_holds_several_documents()
    {
        string stream = YamlWriter.Documents([YamlWriter.FromJson("""{"kind":"A"}"""u8), "# a comment alone\n", YamlWriter.FromJson("""{"kind":"B"}"""u8)]);

        Assert.Equal(["A", "B"], YamlManifests.ToJson(stream).Select(d => Json(d)["kind"]!.GetValue<string>()));
        Assert.StartsWith("---\nkind: A\n---\n", stream, StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_written_by_another_tool_reads()
    {
        const string yaml = """
            # kubebuilder style
            apiVersion: apiextensions.k8s.io/v1
            kind: CustomResourceDefinition
            metadata:
              annotations:
                helm.sh/resource-policy: keep
              name: things.example.com
            spec:
              group: example.com
              names:
                kind: Thing
                plural: things
              scope: Namespaced
              versions:
              - name: v1
                served: true
                storage: true
                schema:
                  openAPIV3Schema:
                    type: object
                    properties:
                      spec:
                        type: object
                        x-kubernetes-validations:
                        - rule: self.a <= self.b
                          message: 'a above b: refused'
                        properties:
                          a: {type: integer, minimum: 0}
                          b:
                            type: integer
                            description: >-
                              folded
                              text
            """;

        V1CustomResourceDefinition crd = Assert.Single(YamlManifests.Read<V1CustomResourceDefinition>(yaml));

        V1JSONSchemaProps spec = crd.Spec!.Versions![0].Schema!.OpenAPIV3Schema!.Properties!["spec"];
        Assert.Equal("a above b: refused", spec.XKubernetesValidations![0].Message);
        Assert.Equal(0d, spec.Properties!["a"].Minimum);
        Assert.Equal("folded text", spec.Properties["b"].Description);
        Assert.Equal("keep", crd.Metadata!.Annotations!["helm.sh/resource-policy"]);
    }
}
