using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>
/// No wall clock in reconciliation code (PLAN invariant 9, L9, from spdk-csi's SPDK011): in a controller, a finalizer or a
/// reconciler, the machine's clock, a delay or a timer that does not go through the <c>TimeProvider</c>. A test's manual
/// clock does not move them, so the test waits for real, or does not see the requeue at all.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class WallClockAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [OperatorDiagnostics.WallClock];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var symbols = OperatorSymbols.Of(start.Compilation);
            if (symbols.Reconciler is null && symbols.Controller is null)
            {
                return;
            }
            start.RegisterOperationAction(c => Analyze(c, symbols), OperationKind.PropertyReference, OperationKind.Invocation, OperationKind.ObjectCreation);
        });
    }

    private static void Analyze(OperationAnalysisContext context, OperatorSymbols symbols)
    {
        string? what = context.Operation switch
        {
            IPropertyReferenceOperation { Property: { IsStatic: true } property } => property.ContainingType.ToDisplayString() switch
            {
                "System.DateTime" when property.Name is "Now" or "UtcNow" or "Today" => "DateTime." + property.Name,
                "System.DateTimeOffset" when property.Name is "Now" or "UtcNow" => "DateTimeOffset." + property.Name,
                "System.Environment" when property.Name is "TickCount" or "TickCount64" => "Environment." + property.Name,
                _ => null,
            },
            IInvocationOperation { TargetMethod: { IsStatic: true } method } => method.ContainingType.ToDisplayString() switch
            {
                "System.Diagnostics.Stopwatch" when method.Name is "GetTimestamp" or "StartNew" || method is { Name: "GetElapsedTime", Parameters.Length: 1 } => "Stopwatch." + method.Name,
                "System.Threading.Tasks.Task" when method.Name == "Delay" && !TakesTimeProvider(method, symbols) => "Task.Delay",
                "System.Threading.Thread" when method.Name == "Sleep" => "Thread.Sleep",
                _ => null,
            },
            IObjectCreationOperation { Constructor: { } constructor } => constructor.ContainingType.ToDisplayString() switch
            {
                "System.Diagnostics.Stopwatch" => "new Stopwatch",
                "System.Threading.Timer" or "System.Timers.Timer" => "new Timer",
                "System.Threading.PeriodicTimer" when !TakesTimeProvider(constructor, symbols) => "new PeriodicTimer",
                "System.Threading.CancellationTokenSource" when constructor.Parameters.Length > 0 && !TakesTimeProvider(constructor, symbols) => "new CancellationTokenSource(delay)",
                _ => null,
            },
            _ => null,
        };
        if (what is not null && symbols.ReconciliationTypeAround(context.ContainingSymbol) is { } type)
        {
            context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.WallClock, context.Operation.Syntax.GetLocation(), what, type.Name));
        }
    }

    private static bool TakesTimeProvider(IMethodSymbol method, OperatorSymbols symbols)
    {
        foreach (IParameterSymbol parameter in method.Parameters)
        {
            if (SymbolEqualityComparer.Default.Equals(parameter.Type, symbols.TimeProvider))
            {
                return true;
            }
        }
        return false;
    }
}
