using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Kubernetes.SourceGeneration;

/// <summary>What the generator writes for one <c>[KubernetesResource]</c> class, compared by value for the cache.</summary>
internal sealed record ResourceModel(
    string? Namespace,
    string Name,
    string Group,
    string Version,
    string Kind,
    string Plural,
    int Scope,
    int Subresources,
    bool CanGenerate,
    EquatableArray<DiagnosticInfo> Diagnostics);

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
