using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Kubernetes.SourceGeneration.Crds;

/// <summary>
/// The diagnostics of the CRD schema generator (PLAN L6, AOT-13): what it cannot write is an error, what it writes with
/// less than the model says is a warning, never a silent difference.
/// </summary>
internal static class Diagnostics
{
    private const string Category = "Evariops.Kubernetes.Schema";

    public static readonly DiagnosticDescriptor NoDocumentation = new(
        "EVKUBE101",
        "The CRD has no descriptions",
        "The CRD of '{0}' has no descriptions: the compiler does not read the documentation comments; set <GenerateDocumentationFile>true</GenerateDocumentationFile>",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ForeignType = new(
        "EVKUBE102",
        "A spec or status comes from another assembly",
        "The {1} of '{0}' is '{2}', from another assembly: its descriptions, defaults and required members are not written in the CRD",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedMember = new(
        "EVKUBE103",
        "A member has no schema",
        "The member '{0}' of '{1}' has no schema: {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MisplacedFacet = new(
        "EVKUBE104",
        "A validation attribute does not apply to the member",
        "[{0}] does not apply to '{1}': {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor Collapsed = new(
        "EVKUBE105",
        "A type is kept without a schema",
        "'{0}' is {1}: its value is kept as written (x-kubernetes-preserve-unknown-fields), without validation",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InconsistentVersions = new(
        "EVKUBE106",
        "The versions of a CRD disagree",
        "The CRD {0} cannot be written: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedNamingPolicy = new(
        "EVKUBE107",
        "The naming policy is not supported",
        "'{0}' names its members with {1}, which the CRD generator does not apply: give each member a [JsonPropertyName], or use CamelCase",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor EnumAsNumber = new(
        "EVKUBE108",
        "An enum is written as a number",
        "The enum '{0}' is written as a number, and its schema is an integer: a manifest cannot name its values, and reordering them changes what is stored; mark it [JsonConverter(typeof(JsonStringEnumConverter<{0}>))]",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NullWritten = new(
        "EVKUBE109",
        "A member without a value is written as null",
        "The member '{0}' of '{1}' is written as null when it has no value, which the API server refuses; mark it [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)], or JsonIgnoreCondition.Never if null means something, which makes it nullable in the schema",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ScalePath = new(
        "EVKUBE110",
        "The scale subresource reads a member that is not there",
        "The scale subresource of '{0}' would not work: {1}; name its members with [ScalePaths]",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor GeneratorFailure = new(
        "EVKUBE199",
        "The CRD generator failed",
        "The CRD generator failed on '{0}': {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static DiagnosticDescriptor Get(string id) => id switch
    {
        "EVKUBE101" => NoDocumentation,
        "EVKUBE102" => ForeignType,
        "EVKUBE103" => UnsupportedMember,
        "EVKUBE104" => MisplacedFacet,
        "EVKUBE105" => Collapsed,
        "EVKUBE106" => InconsistentVersions,
        "EVKUBE107" => UnsupportedNamingPolicy,
        "EVKUBE108" => EnumAsNumber,
        "EVKUBE109" => NullWritten,
        "EVKUBE110" => ScalePath,
        _ => GeneratorFailure,
    };
}

/// <summary>A source location without its syntax tree.</summary>
internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan LineSpan)
{
    public Location ToLocation() => Location.Create(Path, Span, LineSpan);

    public static LocationInfo? From(Location? location)
        => location is null || location.SourceTree is null ? null : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
}

/// <summary>A diagnostic to report, without its descriptor object.</summary>
internal sealed record DiagnosticInfo(string Id, LocationInfo? Location, EquatableArray<string> Arguments)
{
    public Diagnostic ToDiagnostic() => Diagnostic.Create(Diagnostics.Get(Id), Location?.ToLocation(), [.. Arguments]);
}

/// <summary>One version of a CRD, from one <c>[KubernetesResource]</c> class, compared by value for the cache.</summary>
internal sealed record VersionModel(
    string? Namespace,
    string ClassName,
    string Group,
    string Plural,
    string Kind,
    bool ClusterScoped,
    string Version,
    bool Storage,
    bool Deprecated,
    string? DeprecationWarning,
    string VersionJson,
    EquatableArray<string> ShortNames,
    EquatableArray<string> Categories,
    EquatableArray<string> ExcludedFromStatusHash,
    bool CanGenerate,
    EquatableArray<DiagnosticInfo> Diagnostics,
    LocationInfo? Location);
