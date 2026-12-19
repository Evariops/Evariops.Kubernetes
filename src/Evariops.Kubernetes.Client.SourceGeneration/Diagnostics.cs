using System;
using Microsoft.CodeAnalysis;

namespace Evariops.Kubernetes.SourceGeneration;

/// <summary>The errors of the resource generator and its analyzer: a shape it cannot handle is an error, never a guess.</summary>
internal static class Diagnostics
{
    private const string Category = "Evariops.Kubernetes";

    public static readonly DiagnosticDescriptor NotPartial = new(
        "EVKUBE001",
        "A Kubernetes resource must be partial",
        "The class '{0}' must be partial for the generator to write its descriptor and its codec",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NotCustomResource = new(
        "EVKUBE002",
        "A Kubernetes resource derives from CustomResource<TSpec, TStatus>",
        "The class '{0}' must derive from CustomResource<TSpec, TStatus>, whose codec the generated code calls",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedShape = new(
        "EVKUBE003",
        "The class cannot be a Kubernetes resource",
        "The class '{0}' cannot be a Kubernetes resource: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidDescriptor = new(
        "EVKUBE004",
        "The resource's descriptor is invalid",
        "The {1} of '{0}' is invalid: {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NoCodec = new(
        "EVKUBE005",
        "A spec or status has no codec",
        "'{0}' is the {1} of '{2}' but has no codec: mark it [SimdJsonSerializable] (and partial), or implement ISimdJsonSerializable<{0}>",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor GeneratorFailure = new(
        "EVKUBE999",
        "The resource generator failed",
        "The resource generator failed on '{0}': {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static DiagnosticDescriptor Get(string id) => id switch
    {
        "EVKUBE001" => NotPartial,
        "EVKUBE002" => NotCustomResource,
        "EVKUBE003" => UnsupportedShape,
        "EVKUBE004" => InvalidDescriptor,
        "EVKUBE005" => NoCodec,
        "EVKUBE999" => GeneratorFailure,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "unknown diagnostic"),
    };
}
