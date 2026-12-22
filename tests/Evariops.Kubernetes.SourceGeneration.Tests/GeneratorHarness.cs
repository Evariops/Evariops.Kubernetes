using System.Collections.Immutable;
using Evariops.Formats.SimdJson;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Kubernetes.SourceGeneration.Tests;

/// <summary>Runs the generator and the analyzer on source code, the way the compiler runs them in a project.</summary>
internal static class GeneratorHarness
{
    private static readonly MetadataReference[] References = BuildReferences();

    public static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14);

    /// <summary>A spec and a status with codecs written by hand: the harness runs no SimdJson generator.</summary>
    public const string Codecs = """
        using Evariops.Formats.SimdJson;

        namespace Shapes;

        public sealed class Spec : ISimdJsonSerializable<Spec>
        {
            public static bool TryReadJson(ref SimdJsonReader reader, out Spec? value) { value = new Spec(); reader.Skip(); return true; }
            public static void WriteJson(ref SimdJsonWriter writer, Spec? value) => writer.WriteRaw("{}"u8);
        }

        public sealed class Status : ISimdJsonSerializable<Status>
        {
            public static bool TryReadJson(ref SimdJsonReader reader, out Status? value) { value = new Status(); reader.Skip(); return true; }
            public static void WriteJson(ref SimdJsonWriter writer, Status? value) => writer.WriteRaw("{}"u8);
        }
        """;

    public static CSharpCompilation Compile(params string[] sources) => CSharpCompilation.Create(
        "Test",
        sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, ParseOptions, path: $"Source{i}.cs")),
        References,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    public static GeneratorDriver CreateDriver(bool trackSteps = false) => CSharpGeneratorDriver.Create(
        [new KubernetesResourceGenerator().AsSourceGenerator()],
        parseOptions: ParseOptions,
        driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: trackSteps));

    /// <summary>Runs the generator: its diagnostics, its sources, and the compilation with them added.</summary>
    public static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources, Compilation Output) Run(params string[] sources)
    {
        CSharpCompilation compilation = Compile(sources);
        GeneratorDriver driver = CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out _);
        GeneratorRunResult result = driver.GetRunResult().Results[0];
        return (result.Diagnostics, result.GeneratedSources, output);
    }

    /// <summary>The analyzer's diagnostics on a compilation (after the generator has run).</summary>
    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Compilation compilation)
        => await compilation.WithAnalyzers([new CustomResourceAnalyzer()]).GetAnalyzerDiagnosticsAsync();

    /// <summary>
    /// Runs the resource generator, checks that the sources compile with its output, then runs <paramref name="analyzer"/>:
    /// its diagnostics, as "ID line:column", in order.
    /// </summary>
    public static async Task<string[]> AnalyzeAsync(DiagnosticAnalyzer analyzer, params string[] sources)
    {
        (_, _, Compilation output) = Run(sources);
        Diagnostic[] errors = [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
        Assert.True(errors.Length == 0, "The test's sources do not compile: " + string.Join("; ", errors.Select(e => e.ToString())));
        ImmutableArray<Diagnostic> found = await output.WithAnalyzers([analyzer]).GetAnalyzerDiagnosticsAsync();
        return [.. found.OrderBy(d => d.Location.SourceSpan.Start).Select(d =>
        {
            LinePosition start = d.Location.GetLineSpan().StartLinePosition;
            return $"{d.Id} {start.Line + 1}:{start.Character + 1}";
        })];
    }

    /// <summary>The errors and warnings of a compilation (hidden and info diagnostics left out).</summary>
    public static Diagnostic[] Problems(Compilation compilation) =>
        [.. compilation.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning)];

    private static MetadataReference[] BuildReferences()
    {
        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var references = trusted.Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(SimdJsonParser).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(KubernetesApi).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(global::Evariops.Kubernetes.Operators.Finalizers).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(global::Evariops.Kubernetes.Hosting.ILeaderScopedService).Assembly.Location));
        return [.. references];
    }
}
