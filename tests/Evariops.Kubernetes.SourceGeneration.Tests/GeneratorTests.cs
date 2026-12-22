using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Evariops.Kubernetes.SourceGeneration.Tests;

public sealed class GeneratorTests
{
    private static string Resource(string attribute, string declaration = "public sealed partial class Thing : CustomResource<Spec, Status>;") => $$"""
        using Evariops.Kubernetes;
        using Shapes;

        namespace App;

        [KubernetesResource({{attribute}})]
        {{declaration}}
        """;

    private static string[] Ids(IEnumerable<Diagnostic> diagnostics) => [.. diagnostics.Select(d => d.Id).Order(StringComparer.Ordinal)];

    [Fact]
    public void A_resource_gets_its_descriptor_and_its_codec()
    {
        var (diagnostics, sources, output) = GeneratorHarness.Run(GeneratorHarness.Codecs,
            Resource("""Group = "garnet.io", Version = "v1alpha1", Kind = "GarnetCluster", Plural = "garnetclusters" """));
        Assert.Empty(diagnostics);
        Assert.Empty(GeneratorHarness.Problems(output));
        GeneratedSourceResult source = Assert.Single(sources);
        Assert.Equal("App.Thing.KubernetesResource.g.cs", source.HintName);
        string code = source.SourceText.ToString();
        Assert.Contains("""new("garnet.io", "v1alpha1", "GarnetCluster", "garnetclusters", global::Evariops.Kubernetes.ResourceScope.Namespaced, global::Evariops.Kubernetes.ResourceSubresources.Status)""", code, StringComparison.Ordinal);
        Assert.Contains("partial class Thing : global::Evariops.Kubernetes.IKubernetesResource<Thing>", code, StringComparison.Ordinal);
    }

    [Fact]
    public void The_kind_defaults_to_the_class_name_and_scope_and_subresources_are_written()
    {
        var (diagnostics, sources, output) = GeneratorHarness.Run(GeneratorHarness.Codecs,
            Resource("""Group = "a.example.com", Version = "v2beta1", Plural = "things", Scope = ResourceScope.Cluster, Subresources = ResourceSubresources.Status | ResourceSubresources.Scale"""));
        Assert.Empty(diagnostics);
        Assert.Empty(GeneratorHarness.Problems(output));
        string code = Assert.Single(sources).SourceText.ToString();
        Assert.Contains("""new("a.example.com", "v2beta1", "Thing", "things", global::Evariops.Kubernetes.ResourceScope.Cluster, global::Evariops.Kubernetes.ResourceSubresources.Status | global::Evariops.Kubernetes.ResourceSubresources.Scale)""", code, StringComparison.Ordinal);
    }

    [Fact]
    public void A_resource_without_a_status_has_no_status_subresource()
    {
        const string Declaration = "public sealed partial class Thing : CustomResource<Spec>;";
        var (diagnostics, sources, output) = GeneratorHarness.Run(GeneratorHarness.Codecs, Resource("""Group = "a.example.com", Version = "v1", Plural = "things" """, Declaration));
        Assert.Empty(diagnostics);
        Assert.Empty(GeneratorHarness.Problems(output));
        Assert.Contains("global::Evariops.Kubernetes.ResourceSubresources.None", Assert.Single(sources).SourceText.ToString(), StringComparison.Ordinal);

        var (refused, none, _) = GeneratorHarness.Run(GeneratorHarness.Codecs,
            Resource("""Group = "a.example.com", Version = "v1", Plural = "things", Subresources = ResourceSubresources.Status""", Declaration));
        Assert.Equal(["EVKUBE004"], Ids(refused));
        Assert.Empty(none);
    }

    [Fact]
    public void A_resource_in_the_global_namespace_compiles()
    {
        var (diagnostics, sources, output) = GeneratorHarness.Run(GeneratorHarness.Codecs, """
            using Evariops.Kubernetes;
            using Shapes;

            [KubernetesResource(Group = "a.example.com", Version = "v1", Plural = "things", Subresources = ResourceSubresources.None)]
            public sealed partial class Thing : CustomResource<Spec, Status>;
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(GeneratorHarness.Problems(output));
        Assert.Equal("Thing.KubernetesResource.g.cs", Assert.Single(sources).HintName);
    }

    [Fact]
    public void A_resource_can_be_used_as_one()
    {
        var (_, _, output) = GeneratorHarness.Run(GeneratorHarness.Codecs,
            Resource("""Group = "a.example.com", Version = "v1", Plural = "things" """), """
            using Evariops.Kubernetes;

            namespace App;

            public static class Use
            {
                public static string Describe() => Thing.Descriptor.ToString();
                public static System.Threading.Tasks.ValueTask<Thing?> Get(KubernetesApi api) => api.GetAsync<Thing>("ns", "a");
            }
            """);
        Assert.Empty(GeneratorHarness.Problems(output));
    }

    public static TheoryData<string, string, string> Invalid() => new()
    {
        { """Group = "a.example.com", Version = "v1", Plural = "things" """, "public sealed class Thing : CustomResource<Spec, Status>;", "EVKUBE001" },
        { """Group = "a.example.com", Version = "v1", Plural = "things" """, "public sealed partial class Thing;", "EVKUBE002" },
        { """Group = "a.example.com", Version = "v1", Plural = "things" """, "public abstract partial class Thing : CustomResource<Spec, Status>;", "EVKUBE003" },
        { """Group = "a.example.com", Version = "v1", Plural = "things" """, "public sealed partial class Thing<T> : CustomResource<Spec, Status>;", "EVKUBE003" },
        { """Group = "a.example.com", Version = "v1", Plural = "things" """, "public sealed partial class Thing(int size) : CustomResource<Spec, Status> { public int Size => size; }", "EVKUBE003" },
        { """Group = "example", Version = "v1", Plural = "things" """, "public sealed partial class Thing : CustomResource<Spec, Status>;", "EVKUBE004" },
        { """Group = "A.example.com", Version = "v1", Plural = "things" """, "public sealed partial class Thing : CustomResource<Spec, Status>;", "EVKUBE004" },
        { """Group = "a.example.com", Version = "1", Plural = "things" """, "public sealed partial class Thing : CustomResource<Spec, Status>;", "EVKUBE004" },
        { """Group = "a.example.com", Version = "v1gamma1", Plural = "things" """, "public sealed partial class Thing : CustomResource<Spec, Status>;", "EVKUBE004" },
        { """Group = "a.example.com", Version = "v1", Kind = "thing", Plural = "things" """, "public sealed partial class Thing : CustomResource<Spec, Status>;", "EVKUBE004" },
        { """Group = "a.example.com", Version = "v1" """, "public sealed partial class Thing : CustomResource<Spec, Status>;", "EVKUBE004" },
        { """Group = "a.example.com", Version = "v1", Plural = "Things" """, "public sealed partial class Thing : CustomResource<Spec, Status>;", "EVKUBE004" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void An_unsupported_shape_is_an_error_and_generates_nothing(string attribute, string declaration, string id)
    {
        var (diagnostics, sources, _) = GeneratorHarness.Run(GeneratorHarness.Codecs, Resource(attribute, declaration));
        Assert.Contains(id, Ids(diagnostics));
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.Empty(sources);
    }

    [Fact]
    public void A_nested_resource_is_refused()
    {
        var (diagnostics, sources, _) = GeneratorHarness.Run(GeneratorHarness.Codecs, """
            using Evariops.Kubernetes;
            using Shapes;

            namespace App;

            public static partial class Outer
            {
                [KubernetesResource(Group = "a.example.com", Version = "v1", Plural = "things")]
                public sealed partial class Thing : CustomResource<Spec, Status>;
            }
            """);
        Assert.Equal(["EVKUBE003"], Ids(diagnostics));
        Assert.Empty(sources);
    }

    [Fact]
    public void Every_descriptor_error_is_reported_at_once()
    {
        var (diagnostics, _, _) = GeneratorHarness.Run(GeneratorHarness.Codecs, Resource("""Group = "x", Version = "1", Kind = "k", Plural = "" """));
        Assert.Equal(4, diagnostics.Count(d => d.Id == "EVKUBE004"));
    }

    [Fact]
    public async Task A_spec_without_a_codec_is_named()
    {
        var (_, _, output) = GeneratorHarness.Run(GeneratorHarness.Codecs, """
            using Evariops.Kubernetes;
            using Shapes;

            namespace App;

            public sealed class PlainSpec;

            [KubernetesResource(Group = "a.example.com", Version = "v1", Plural = "things")]
            public sealed partial class Thing : CustomResource<PlainSpec, Status>;
            """);
        Diagnostic diagnostic = Assert.Single(await GeneratorHarness.AnalyzeAsync(output));
        Assert.Equal("EVKUBE005", diagnostic.Id);
        Assert.Contains("'PlainSpec' is the spec of 'Thing'", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Specs_with_codecs_raise_nothing()
    {
        var (_, _, output) = GeneratorHarness.Run(GeneratorHarness.Codecs, Resource("""Group = "a.example.com", Version = "v1", Plural = "things" """));
        Assert.Empty(await GeneratorHarness.AnalyzeAsync(output));
    }

    [Fact]
    public void An_unrelated_edit_does_not_build_the_model_again()
    {
        CSharpCompilation first = GeneratorHarness.Compile(GeneratorHarness.Codecs, Resource("""Group = "a.example.com", Version = "v1", Plural = "things" """), "namespace App; public static class Other { }");
        CancellationToken ct = TestContext.Current.CancellationToken;
        GeneratorDriver driver = GeneratorHarness.CreateDriver(trackSteps: true).RunGenerators(first, ct);
        SyntaxTree other = first.SyntaxTrees.Last();
        CSharpCompilation second = first.ReplaceSyntaxTree(other, CSharpSyntaxTree.ParseText("namespace App; public static class Other { public const int X = 1; }", GeneratorHarness.ParseOptions, path: other.FilePath, cancellationToken: ct));
        driver = driver.RunGenerators(second, ct);
        GeneratorRunResult result = driver.GetRunResult().Results[0];
        Assert.All(result.TrackedSteps[KubernetesResourceGenerator.ModelsStep].SelectMany(s => s.Outputs),
            output => Assert.True(output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, output.Reason.ToString()));
    }
}
