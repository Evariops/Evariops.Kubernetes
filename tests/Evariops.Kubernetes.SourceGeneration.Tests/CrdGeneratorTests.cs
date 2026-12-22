using System.Collections.Immutable;
using System.Text.Json;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.SourceGeneration.Crds;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Evariops.Kubernetes.SourceGeneration.Tests;

/// <summary>The CRD schema generator (PLAN L6), on source code compiled here: its schema, its names, its diagnostics.</summary>
public sealed class CrdGeneratorTests
{
    private static readonly MetadataReference[] References =
    [
        .. GeneratorHarness.Compile().References,
        MetadataReference.CreateFromFile(typeof(Manifests.PatternAttribute).Assembly.Location),
    ];

    private const string Usings = """
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using Evariops.Formats.SimdJson;
        using Evariops.Kubernetes;
        using Evariops.Kubernetes.Manifests;
        using Evariops.Kubernetes.Models;

        [assembly: GenerateCustomResourceDefinitions]

        """;

    /// <summary>Runs both generators: the resource's and the CRD's. The spec and status codecs are not needed: SimdJson's generator does not run here.</summary>
    private static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources, GeneratorDriver Driver, CSharpCompilation Compilation) Run(
        string source, bool documented = true, bool asked = true)
    {
        CSharpParseOptions options = GeneratorHarness.ParseOptions.WithDocumentationMode(documented ? DocumentationMode.Diagnose : DocumentationMode.None);
        string usings = asked ? Usings : Usings.Replace("[assembly: GenerateCustomResourceDefinitions]", "", StringComparison.Ordinal);
        CSharpCompilation compilation = CSharpCompilation.Create("Test", [CSharpSyntaxTree.ParseText(usings + source, options, path: "Source.cs")], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new CustomResourceDefinitionGenerator().AsSourceGenerator()], parseOptions: options,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);
        GeneratorRunResult result = driver.GetRunResult().Results[0];
        return (result.Diagnostics, result.GeneratedSources, driver, compilation);
    }

    /// <summary>The CRD written for a class, parsed.</summary>
    private static JsonElement Crd(ImmutableArray<GeneratedSourceResult> sources, string className)
    {
        string text = sources.Single(s => s.HintName.EndsWith("." + className + ".CustomResourceDefinition.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        int start = text.IndexOf("\"\"\"", StringComparison.Ordinal);
        int quotes = 0;
        while (text[start + quotes] == '"')
        {
            quotes++;
        }
        int end = text.IndexOf(new string('"', quotes) + "u8", start + quotes, StringComparison.Ordinal);
        return JsonDocument.Parse(text[(start + quotes)..end]).RootElement.Clone();
    }

    private static JsonElement Spec(JsonElement crd, int version = 0)
        => crd.GetProperty("spec").GetProperty("versions")[version].GetProperty("schema").GetProperty("openAPIV3Schema").GetProperty("properties").GetProperty("spec");

    private static string Resource(string spec, string status = "public sealed class S { }", string attributes = "")
        => $$"""
            namespace Shapes;

            {{attributes}}
            [KubernetesResource(Group = "shapes.example.com", Version = "v1", Plural = "things")]
            public sealed partial class Thing : CustomResource<P, S>;

            {{spec}}

            {{status}}
            """;

    private static string[] Required(JsonElement schema)
        => schema.TryGetProperty("required", out JsonElement required) ? [.. required.EnumerateArray().Select(e => e.GetString()!)] : [];

    [Fact]
    public void Without_the_assembly_attribute_nothing_is_generated_nor_said()
    {
        string source = Resource("""
            [SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
            public sealed partial class P { public int MaxReplicas { get; set; } }
            """);
        var (diagnostics, sources, _, _) = Run(source.Replace("namespace Shapes;", "namespace Shapes; // [assembly: GenerateCustomResourceDefinitions] removed", StringComparison.Ordinal),
            documented: false, asked: false);

        Assert.Empty(diagnostics);
        Assert.Empty(sources);
    }

    [Fact]
    public void A_resource_owned_elsewhere_gets_no_crd_and_is_not_listed()
    {
        string source = Resource("public sealed partial class P { public int Size { get; set; } }") + """

            [NotOwned]
            [KubernetesResource(Group = "cert-manager.io", Version = "v1", Plural = "certificates")]
            public sealed partial class Certificate : CustomResource<P, S>;
            """;

        var (diagnostics, sources, _, _) = Run(source);

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(sources, s => s.SourceText.ToString().Contains("things.shapes.example.com", StringComparison.Ordinal));
        Assert.DoesNotContain(sources, s => s.SourceText.ToString().Contains("cert-manager.io", StringComparison.Ordinal));
    }

    [Fact]
    public void Required_members_come_from_required_attributes_and_nullability()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            public sealed class P
            {
                public required string A { get; set; }
                [System.ComponentModel.DataAnnotations.Required] public string? B { get; set; }
                [JsonRequired] public int C { get; set; }
                public string D { get; set; }
                public string E { get; set; } = null!;
                public string F { get; set; } = "";
                public string? G { get; set; }
                public int H { get; set; }
                public string I => "computed";
            }
            """));

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(["A", "B", "C", "D", "E"], Required(Spec(Crd(sources, "Thing"))));
        Assert.True(Spec(Crd(sources, "Thing")).GetProperty("properties").TryGetProperty("I", out _), "a get-only member is written, so it is in the schema");
    }

    [Fact]
    public void Names_follow_json_property_name_then_the_naming_policy()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            [SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
            public sealed partial class P
            {
                public int MaxReplicas { get; set; }
                public string? URLPath { get; set; }
                [JsonPropertyName("x-custom")] public string? Custom { get; set; }
                [JsonIgnore] public string? Hidden { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Shown { get; set; }
                [JsonPropertyOrder(-1)] public int First { get; set; }
            }
            """));

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        string[] names = [.. Spec(Crd(sources, "Thing")).GetProperty("properties").EnumerateObject().Select(p => p.Name)];
        Assert.Equal(["first", "maxReplicas", "urlPath", "x-custom", "shown"], names);
    }

    [Fact]
    public void A_naming_policy_the_generator_does_not_apply_is_an_error()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            [SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
            public sealed partial class P { public int MaxReplicas { get; set; } }
            """));

        Assert.Contains(diagnostics, d => d.Id == "EVKUBE107");
        Assert.DoesNotContain(sources, s => s.HintName.Contains("Thing", StringComparison.Ordinal));
    }

    [Fact]
    public void Types_map_to_their_json_shapes()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            public enum Level { Low, High }

            [JsonConverter(typeof(JsonStringEnumConverter<Mode>))]
            public enum Mode { Fast, [JsonStringEnumMemberName("slow")] Slow }

            public sealed class P
            {
                public long Big { get; set; }
                public double Ratio { get; set; }
                public bool On { get; set; }
                public byte[]? Blob { get; set; }
                public System.DateTimeOffset? At { get; set; }
                public KubeTime? Seen { get; set; }
                public Level Level { get; set; }
                public Mode Mode { get; set; } = Mode.Slow;
                public List<string>? Names { get; set; }
                public IReadOnlyList<int>? Ports { get; set; }
                public Dictionary<string, int>? Weights { get; set; }
                public IntOrString? Port { get; set; }
                public RawJson? Free { get; set; }
                public object? Anything { get; set; }
            }
            """));

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        JsonElement p = Spec(Crd(sources, "Thing")).GetProperty("properties");
        Assert.Equal("""{"type":"integer","format":"int64"}""", p.GetProperty("Big").GetRawText());
        Assert.Equal("""{"type":"number"}""", p.GetProperty("Ratio").GetRawText());
        Assert.Equal("""{"type":"string","format":"byte"}""", p.GetProperty("Blob").GetRawText());
        Assert.Equal("date-time", p.GetProperty("At").GetProperty("format").GetString());
        Assert.Equal("date-time", p.GetProperty("Seen").GetProperty("format").GetString());
        Assert.Equal("""{"type":"integer","format":"int32"}""", p.GetProperty("Level").GetRawText());
        Assert.Equal("""{"type":"string","enum":["Fast","slow"],"default":"slow"}""", p.GetProperty("Mode").GetRawText());
        Assert.Equal("""{"type":"array","items":{"type":"string"}}""", p.GetProperty("Names").GetRawText());
        Assert.Equal("""{"type":"array","items":{"type":"integer","format":"int32"}}""", p.GetProperty("Ports").GetRawText());
        Assert.Equal("""{"type":"object","additionalProperties":{"type":"integer","format":"int32"}}""", p.GetProperty("Weights").GetRawText());
        Assert.True(p.GetProperty("Port").GetProperty("x-kubernetes-int-or-string").GetBoolean());
        Assert.Equal("""{"x-kubernetes-preserve-unknown-fields":true}""", p.GetProperty("Free").GetRawText());
        Assert.Equal("""{"x-kubernetes-preserve-unknown-fields":true}""", p.GetProperty("Anything").GetRawText());
    }

    [Fact]
    public void Facets_and_rules_are_written_where_the_api_server_reads_them()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            [CelRule("self.min <= self.max", Message = "min above max", Reason = "FieldValueInvalid")]
            public sealed class P
            {
                /// <summary>The <c>least</c> value, see <see cref="P.Max"/>.</summary>
                [Range(0, 10)] public int Min { get; set; }
                [System.ComponentModel.DataAnnotations.Range(0, 100)] public int Max { get; set; } = 10;
                [Pattern("^[a-z]+$"), Length(Min = 1, Max = 8)] public string? Name { get; set; }
                [System.ComponentModel.DataAnnotations.MaxLength(3)] public List<string>? Few { get; set; }
                [Immutable(Reason = "fixed")] public string? Class { get; set; }
                [ImmutablePresence] public string? @namespace { get; set; }
                [CelRule("self.size() > 0")] public string? Code { get; set; }
                [System.ComponentModel.Description("Explained.")] public string? Note { get; set; }
            }
            """));

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        JsonElement spec = Spec(Crd(sources, "Thing"));
        JsonElement p = spec.GetProperty("properties");
        Assert.Equal("""{"type":"integer","format":"int32","description":"The least value, see Max.","minimum":0,"maximum":10}""", p.GetProperty("Min").GetRawText());
        Assert.Equal(10, p.GetProperty("Max").GetProperty("default").GetInt32());
        Assert.Equal("""{"type":"string","pattern":"^[a-z]+$","minLength":1,"maxLength":8}""", p.GetProperty("Name").GetRawText());
        Assert.Equal(3, p.GetProperty("Few").GetProperty("maxItems").GetInt32());
        Assert.Equal("self.size() > 0", p.GetProperty("Code").GetProperty("x-kubernetes-validations")[0].GetProperty("rule").GetString());
        Assert.Equal("Explained.", p.GetProperty("Note").GetProperty("description").GetString());
        string[] rules = [.. spec.GetProperty("x-kubernetes-validations").EnumerateArray().Select(r => r.GetProperty("rule").GetString()!)];
        Assert.Equal(
        [
            "has(self.Class) == has(oldSelf.Class) && (!has(self.Class) || self.Class == oldSelf.Class)",
            "has(self.__namespace__) == has(oldSelf.__namespace__)",
            "self.min <= self.max",
        ], rules);
        Assert.Equal("fixed", spec.GetProperty("x-kubernetes-validations")[0].GetProperty("message").GetString());
        Assert.Equal("FieldValueInvalid", spec.GetProperty("x-kubernetes-validations")[2].GetProperty("reason").GetString());
    }

    // The first application migrated reads a Go operator's CRD: strings with an enum, a minimum without a maximum.
    [Fact]
    public void Allowed_values_and_a_range_open_on_one_side_are_written()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            public sealed class P
            {
                [AllowedValues("logs", "traces")] public string Signal { get; set; } = "logs";
                [System.ComponentModel.DataAnnotations.AllowedValues("a", null)] public string? Letter { get; set; }
                [System.ComponentModel.DataAnnotations.AllowedValues(7, 30)] public int? Days { get; set; }
                [Range(1, double.PositiveInfinity)] public int? AtLeast { get; set; }
                [Range(double.NegativeInfinity, 5)] public double? AtMost { get; set; }
            }
            """));

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        JsonElement p = Spec(Crd(sources, "Thing")).GetProperty("properties");
        Assert.Equal("""{"type":"string","enum":["logs","traces"],"default":"logs"}""", p.GetProperty("Signal").GetRawText());
        Assert.Equal("""["a"]""", p.GetProperty("Letter").GetProperty("enum").GetRawText());
        Assert.Equal("[7,30]", p.GetProperty("Days").GetProperty("enum").GetRawText());
        Assert.Equal(1, p.GetProperty("AtLeast").GetProperty("minimum").GetInt32());
        Assert.False(p.GetProperty("AtLeast").TryGetProperty("maximum", out _));
        Assert.Equal(5, p.GetProperty("AtMost").GetProperty("maximum").GetDouble());
        Assert.False(p.GetProperty("AtMost").TryGetProperty("minimum", out _));
    }

    // Lost, an explicit zero made the API server store nothing, and the controller read a value nobody had asked for.
    [Fact]
    public void An_initializer_is_a_default_even_when_it_is_zero_and_an_empty_string_is_not()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            [JsonConverter(typeof(JsonStringEnumConverter<Mode>))]
            public enum Mode { Fast, Slow }

            public sealed class P
            {
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Backup { get; set; } = false;
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Spare { get; set; } = 0;
                public double Ratio { get; set; } = 0.0;
                public Mode Mode { get; set; } = Mode.Fast;
                public string Name { get; set; } = "";
                public int Bare { get; set; }
            }
            """));

        Assert.Empty(diagnostics);
        JsonElement p = Spec(Crd(sources, "Thing")).GetProperty("properties");
        Assert.False(p.GetProperty("Backup").GetProperty("default").GetBoolean());
        Assert.Equal(0, p.GetProperty("Spare").GetProperty("default").GetInt32());
        Assert.Equal(0, p.GetProperty("Ratio").GetProperty("default").GetDouble());
        Assert.Equal("Fast", p.GetProperty("Mode").GetProperty("default").GetString());
        Assert.False(p.GetProperty("Name").TryGetProperty("default", out _));
        Assert.False(p.GetProperty("Bare").TryGetProperty("default", out _));
    }

    [Fact]
    public void An_enum_written_as_a_number_is_said()
    {
        var (diagnostics, _, _, _) = Run(Resource("""
            public enum Level { Low, High }
            [JsonConverter(typeof(JsonStringEnumConverter<Mode>))] public enum Mode { Fast, Slow }
            public sealed class P
            {
                public Level Level { get; set; }
                public Mode Mode { get; set; }
                [JsonConverter(typeof(JsonStringEnumConverter<Level>))] public Level Named { get; set; }
            }
            """));

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(("EVKUBE108", DiagnosticSeverity.Warning), (diagnostic.Id, diagnostic.Severity));
        Assert.Contains("Level", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    // The API server refuses a null its schema does not allow: every apply of a resource with an unset member failed.
    [Fact]
    public void A_member_written_as_null_is_said_and_one_that_means_it_is_nullable()
    {
        var (diagnostics, sources, _, _) = Run(Resource("""
            public sealed class P
            {
                public string? Bare { get; set; }
                public int? Number { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LeftOut { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int? LeftOutToo { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Meant { get; set; }
                public RawJson? Free { get; set; }
                public string Text { get; set; } = "";
            }
            """));

        Assert.All(diagnostics, d => Assert.Equal(("EVKUBE109", DiagnosticSeverity.Warning), (d.Id, d.Severity)));
        Assert.Equal(["Bare", "Number"], diagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Split('\'')[1]));
        JsonElement p = Spec(Crd(sources, "Thing")).GetProperty("properties");
        Assert.True(p.GetProperty("Meant").GetProperty("nullable").GetBoolean());
        Assert.False(p.GetProperty("LeftOut").TryGetProperty("nullable", out _));
    }

    [Fact]
    public void A_resource_without_a_status_has_neither_its_schema_nor_its_subresource()
    {
        const string Source = """
            namespace Shapes;

            [KubernetesResource(Group = "shapes.example.com", Version = "v1", Plural = "things")]
            public sealed partial class Thing : CustomResource<P>;

            public sealed class P { public int N { get; set; } }
            """;
        var (diagnostics, sources, _, _) = Run(Source);

        Assert.Empty(diagnostics);
        JsonElement version = Crd(sources, "Thing").GetProperty("spec").GetProperty("versions")[0];
        Assert.False(version.TryGetProperty("subresources", out _));
        Assert.Equal(["apiVersion", "kind", "metadata", "spec"],
            version.GetProperty("schema").GetProperty("openAPIV3Schema").GetProperty("properties").EnumerateObject().Select(p => p.Name));

        var (_, refused, _, _) = Run(Source.Replace("Plural = \"things\")", "Plural = \"things\", Subresources = ResourceSubresources.Status)", StringComparison.Ordinal));
        Assert.DoesNotContain(refused, s => s.HintName.Contains("Thing", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[Pattern(\"^a$\")] public int N { get; set; }", "EVKUBE104")]
    [InlineData("[Range(0, 1)] public string? N { get; set; }", "EVKUBE104")]
    [InlineData("[AllowedValues(\"a\")] public int N { get; set; }", "EVKUBE104")]
    [InlineData("[AllowedValues] public string? N { get; set; }", "EVKUBE104")]
    [InlineData("[AllowedValues(\"Fast\")] public Mode N { get; set; } } [JsonConverter(typeof(JsonStringEnumConverter<Mode>))] public enum Mode { Fast", "EVKUBE104")]
    [InlineData("[ListMap(\"missing\")] public List<Item>? N { get; set; }", "EVKUBE104")]
    [InlineData("public Dictionary<int, string>? N { get; set; }", "EVKUBE103")]
    public void A_shape_the_generator_cannot_write_is_an_error(string member, string id)
    {
        var (diagnostics, sources, _, _) = Run(Resource($$"""
            public sealed class Item { public string? Name { get; set; } }
            public sealed class P { {{member}} }
            """));

        Assert.Contains(diagnostics, d => d.Id == id && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(sources, s => s.HintName.Contains("Thing", StringComparison.Ordinal));
    }

    [Fact]
    public void A_recursive_type_is_kept_without_a_schema_and_said()
    {
        var (diagnostics, sources, _, _) = Run(Resource("public sealed class P { public P? Next { get; set; } public string? Name { get; set; } }"));

        Assert.Contains(diagnostics, d => d.Id == "EVKUBE105");
        JsonElement next = Spec(Crd(sources, "Thing")).GetProperty("properties").GetProperty("Next");
        Assert.True(next.GetProperty("x-kubernetes-preserve-unknown-fields").GetBoolean());
    }

    [Fact]
    public void Conditions_are_a_map_keyed_by_type_and_excluded_members_are_listed()
    {
        var (_, sources, _, _) = Run(Resource("public sealed class P { }", """
            public sealed class S
            {
                public List<V1Condition>? Conditions { get; set; }
                [ExcludeFromStatusHash] public KubeTime? Heartbeat { get; set; }
                public Inner? Inner { get; set; }
            }
            public sealed class Inner { [ExcludeFromStatusHash] public long Rate { get; set; } }
            """));

        JsonElement status = Crd(sources, "Thing").GetProperty("spec").GetProperty("versions")[0].GetProperty("schema").GetProperty("openAPIV3Schema")
            .GetProperty("properties").GetProperty("status").GetProperty("properties");
        JsonElement conditions = status.GetProperty("Conditions");
        Assert.Equal("map", conditions.GetProperty("x-kubernetes-list-type").GetString());
        Assert.Equal(["lastTransitionTime", "message", "reason", "status", "type"], Required(conditions.GetProperty("items")));
        string generated = sources.Single(s => s.HintName.EndsWith(".Thing.CustomResourceDefinition.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("ExcludedFromStatusHash { get; } = [\"Heartbeat\", \"Rate\"];", generated, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public required string Model { get; set; }", true)]
    [InlineData("public int? Teeth { get; set; }", false)]
    public void A_spec_with_a_required_member_is_required(string member, bool required)
    {
        var (_, sources, _, _) = Run(Resource("public sealed class P { " + member + " }"));

        JsonElement root = Crd(sources, "Thing").GetProperty("spec").GetProperty("versions")[0].GetProperty("schema").GetProperty("openAPIV3Schema");
        Assert.Equal(required, root.TryGetProperty("required", out JsonElement members));
        if (required)
        {
            Assert.Equal(["spec"], members.EnumerateArray().Select(m => m.GetString()));
        }
    }

    private static string Scaled(string attribute, string subresources = "ResourceSubresources.Status | ResourceSubresources.Scale")
        => $$"""
            namespace Shapes;

            {{attribute}}
            [KubernetesResource(Group = "shapes.example.com", Version = "v1", Plural = "things", Subresources = {{subresources}})]
            public sealed partial class Thing : CustomResource<P, S>;

            public sealed class P
            {
                [JsonPropertyName("size")] public Size? Size { get; set; }
                [JsonPropertyName("replicas")] public int? Replicas { get; set; }
                [JsonPropertyName("name")] public string? Name { get; set; }
            }
            public sealed class Size { [JsonPropertyName("nodes")] public int? Nodes { get; set; } }
            public sealed class S
            {
                [JsonPropertyName("ready")] public int? Ready { get; set; }
                [JsonPropertyName("selector")] public string? Selector { get; set; }
            }
            """;

    [Fact]
    public void The_scale_subresource_reads_the_members_it_is_told()
    {
        var (diagnostics, sources, _, _) = Run(Scaled("""[ScalePaths(SpecReplicas = ".spec.size.nodes", StatusReplicas = ".status.ready", LabelSelector = ".status.selector")]"""));

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        JsonElement scale = Crd(sources, "Thing").GetProperty("spec").GetProperty("versions")[0].GetProperty("subresources").GetProperty("scale");
        Assert.Equal("""{"specReplicasPath":".spec.size.nodes","statusReplicasPath":".status.ready","labelSelectorPath":".status.selector"}""", scale.GetRawText());
    }

    [Theory]
    [InlineData("", "no member is at '.status.replicas'")]
    [InlineData("""[ScalePaths(StatusReplicas = ".spec.replicas")]""", "'.spec.replicas' is not under .status")]
    [InlineData("""[ScalePaths(SpecReplicas = ".spec.name", StatusReplicas = ".status.ready")]""", "'.spec.name' is of type string, not integer")]
    [InlineData("""[ScalePaths(StatusReplicas = ".status.ready", LabelSelector = ".metadata.labels")]""", "'.metadata.labels' is not under .spec nor .status")]
    [InlineData("""[ScalePaths(SpecReplicas = ".spec.pools[0].nodes", StatusReplicas = ".status.ready")]""", "which the API server does not take here")]
    public void A_scale_subresource_that_could_not_work_is_refused(string attribute, string why)
    {
        var (diagnostics, _, _, _) = Run(Scaled(attribute));

        Diagnostic diagnostic = Assert.Single(diagnostics, d => d.Id == "EVKUBE110");
        Assert.Contains(why, diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Scale_paths_without_the_subresource_are_said()
        => Assert.Contains(Run(Scaled("[ScalePaths]", "ResourceSubresources.Status")).Diagnostics, d => d.Id == "EVKUBE110");

    [Fact]
    public void Several_versions_make_one_crd_with_its_stored_version()
    {
        const string Versions = """
            namespace Shapes;

            public sealed class P { public int N { get; set; } }
            public sealed class S { }

            [KubernetesResource(Group = "shapes.example.com", Version = "v1", Plural = "things", Kind = "Thing")]
            [StorageVersion, ShortNames("th"), PrinterColumn("N", ".spec.N", Type = "integer")]
            public sealed partial class Thing : CustomResource<P, S>;

            [KubernetesResource(Group = "shapes.example.com", Version = "v1beta1", Plural = "things", Kind = "Thing")]
            [DeprecatedVersion(Warning = "use v1")]
            public sealed partial class ThingBeta : CustomResource<P, S>;
            """;
        var (diagnostics, sources, _, _) = Run(Versions);

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        JsonElement crd = Crd(sources, "Thing");
        Assert.Equal(crd.GetRawText(), Crd(sources, "ThingBeta").GetRawText());
        JsonElement[] versions = [.. crd.GetProperty("spec").GetProperty("versions").EnumerateArray()];
        Assert.Equal(["v1", "v1beta1"], versions.Select(v => v.GetProperty("name").GetString()));
        Assert.Equal([true, false], versions.Select(v => v.GetProperty("storage").GetBoolean()));
        Assert.Equal("use v1", versions[1].GetProperty("deprecationWarning").GetString());
        Assert.Equal("th", crd.GetProperty("spec").GetProperty("names").GetProperty("shortNames")[0].GetString());
        Assert.Contains(sources, s => s.HintName == "Evariops.Kubernetes.Generated.CustomResourceDefinitions.g.cs");

        var (unmarked, _, _, _) = Run(Versions.Replace("[StorageVersion, ", "[", StringComparison.Ordinal));
        Assert.Contains(unmarked, d => d.Id == "EVKUBE106");
    }

    [Fact]
    public void Without_documentation_the_crd_has_no_descriptions_and_says_why()
    {
        var (diagnostics, sources, _, _) = Run(Resource("public sealed class P { /// <summary>Lost.</summary>\n public int N { get; set; } }"), documented: false);

        Assert.Contains(diagnostics, d => d.Id == "EVKUBE101");
        Assert.False(Spec(Crd(sources, "Thing")).GetProperty("properties").GetProperty("N").TryGetProperty("description", out _));
    }

    [Fact]
    public void An_edit_elsewhere_reuses_the_models()
    {
        var (_, _, driver, compilation) = Run(Resource("public sealed class P { public int N { get; set; } }"));
        CSharpCompilation edited = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("namespace Other; public sealed class Unrelated { }",
            GeneratorHarness.ParseOptions.WithDocumentationMode(DocumentationMode.Diagnose), cancellationToken: TestContext.Current.CancellationToken));

        GeneratorRunResult result = driver.RunGenerators(edited, TestContext.Current.CancellationToken).GetRunResult().Results[0];

        Assert.All(result.TrackedSteps[CustomResourceDefinitionGenerator.ModelsStep].SelectMany(s => s.Outputs),
            output => Assert.True(output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, output.Reason.ToString()));
    }

    [Fact]
    public void The_generated_crd_reads_back_as_a_model()
    {
        var (_, sources, _, _) = Run(Resource("public sealed class P { [Range(1, 3)] public int N { get; set; } = 2; }"));

        byte[] json = System.Text.Encoding.UTF8.GetBytes(Crd(sources, "Thing").GetRawText());
        Models.V1CustomResourceDefinition crd = SimdJsonSerializer.Deserialize<Models.V1CustomResourceDefinition>(json)!;

        Assert.Equal("things.shapes.example.com", crd.Metadata!.Name);
        Models.V1JSONSchemaProps n = crd.Spec!.Versions![0].Schema!.OpenAPIV3Schema!.Properties!["spec"].Properties!["N"];
        Assert.Equal((1d, 3d), (n.Minimum, n.Maximum));
    }
}
