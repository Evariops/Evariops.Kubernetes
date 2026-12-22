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
        "The class '{0}' must derive from CustomResource<TSpec, TStatus>, or from CustomResource<TSpec> without a status, whose codec the generated code calls",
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

    // The risks of a use of the client (PLAN L9, F8): warnings, each with the way to say it is meant.
    private const string Usage = "Evariops.Kubernetes.Usage";

    public static readonly DiagnosticDescriptor WholeObjectReplace = new(
        "EVKUBE020",
        "A custom resource's whole object is replaced outside its owner",
        "{0}<{1}> sends the whole object: the fields this model does not know, a newer version's or another writer's, are erased; patch or apply what this code owns, or declare [ObjectOwner(typeof({1}))] on the one type that owns the object",
        Usage, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor FactWrittenOutsideOwner = new(
        "EVKUBE021",
        "A fact is written outside its writer",
        "'{0}' is written only by '{1}' ({2}): one fact, one writer, or two writers take turns overwriting it",
        Usage, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor WholeStatusReplace = new(
        "EVKUBE022",
        "A custom resource's whole status is replaced outside its owner",
        "ReplaceStatusAsync<{0}> replaces every field of the status, another writer's too; apply or patch the fields this code owns (StatusWriter, ApplyStatusAsync), or declare [FullStatusOwner(typeof({0}))] on the one type that owns the status",
        Usage, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor CancellationSwallowed = new(
        "EVKUBE023",
        "A cancellation is swallowed",
        "This catch swallows {0}: a stop that was asked for goes on as if nothing happened; rethrow it, or filter the catch (when (!cancellationToken.IsCancellationRequested), when (exception is not OperationCanceledException))",
        Usage, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InterpolatedPatch = new(
        "EVKUBE024",
        "A JSON pointer or a patch is built from strings",
        "The {0} of {1} is built from strings: a value holding '/', '~' or '\"' changes the target or the document; build the pointer with JsonPointer.Of (it escapes each segment), the patch with JsonPatchBuilder or MergePatch",
        Usage, DiagnosticSeverity.Warning, isEnabledByDefault: true);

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
        "EVKUBE020" => WholeObjectReplace,
        "EVKUBE021" => FactWrittenOutsideOwner,
        "EVKUBE022" => WholeStatusReplace,
        "EVKUBE023" => CancellationSwallowed,
        "EVKUBE024" => InterpolatedPatch,
        "EVKUBE999" => GeneratorFailure,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "unknown diagnostic"),
    };
}
