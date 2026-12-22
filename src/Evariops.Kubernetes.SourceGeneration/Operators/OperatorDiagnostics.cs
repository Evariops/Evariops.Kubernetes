using Microsoft.CodeAnalysis;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>
/// The risks of an operator's code (PLAN L9): warnings, from the lineages' incidents. Each message says what goes wrong
/// and the way out.
/// </summary>
internal static class OperatorDiagnostics
{
    private const string Category = "Evariops.Kubernetes.Operators";

    public static readonly DiagnosticDescriptor ImpureDecide = new(
        "EVKUBE201",
        "Decide is not a function of its observation",
        "Decide of '{0}' {1}: a decision comes from its observation alone (no API, no log, no clock, no state written), so that it is tested alone and replayed the same; read it in ObserveAsync, or delegate to a static function",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnnamedVerdictMember = new(
        "EVKUBE202",
        "A switch on an action or a blocker does not name each one",
        "The switch on '{0}' names no arm for {1}: its default would decide a new one without anyone deciding it; name each, the default being only for what cannot happen",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor WallClock = new(
        "EVKUBE203",
        "Reconciliation code reads the wall clock",
        "'{0}' reads the machine's clock in the reconciliation code of '{1}': take the time, delays and timers from the TimeProvider the runtime is given, so that a test's clock drives them",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ControllerCollectionState = new(
        "EVKUBE204",
        "A controller keeps a collection in a field",
        "'{0}' keeps a {1} in a field of '{2}': one instance serves every pass and passes of different resources run at once, and a scoped registration would empty it at each pass; keep a pass's state in locals, a resource's in its status, or memory in a thread-safe store keyed by resource that forgets deleted ones",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor VariableFinalizer = new(
        "EVKUBE205",
        "A finalizer identifier is not a constant",
        "The finalizer identifier {0} is not a constant: a resource keeps the identifier it was given, and one computed at run time (a version, a name, a setting) can change, leaving resources waiting for a finalizer nobody removes; use a constant, and list former ones as legacy identifiers",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor SilentLeaderService = new(
        "EVKUBE206",
        "A leader service never beats",
        "'{0}' runs while leading but never calls LeaderScope.Beat: its heartbeat probe cannot tell a loop that works from one that hangs; beat at each round of its work",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.CompilationEnd);
}
