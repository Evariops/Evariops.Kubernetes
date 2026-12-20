using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>
/// <c>Decide</c> is a function of its observation (PLAN L5, L9, from spdk-csi's SPDK013): in an override of
/// <c>Reconciler.Decide</c>, a read of the API, a log, a clock, a service provider or the process's environment, and a
/// write to the reconciler's own state. What it calls is not followed: delegate to a static function, which has nothing
/// of the instance to reach.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DecideAnalyzer : DiagnosticAnalyzer
{
    // Types whose use is I/O, a log, a clock, configuration or entropy: a decision does not reach them.
    private static readonly string[] ImpureTypes =
    [
        "Evariops.Kubernetes.KubernetesApi",
        "Evariops.Kubernetes.Diagnostics.IKubernetesLog",
        "Evariops.Kubernetes.Diagnostics.KubernetesLog",
        "Microsoft.Extensions.Logging.ILogger",
        "System.TimeProvider",
        "System.Net.Http.HttpMessageInvoker",
        "System.IServiceProvider",
        "Microsoft.Extensions.Configuration.IConfiguration",
        "System.Random",
    ];

    private static readonly string[] ImpureStatics = ["System.IO.File", "System.IO.Directory", "System.Environment", "System.Console", "System.Random"];

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [OperatorDiagnostics.ImpureDecide];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var symbols = OperatorSymbols.Of(start.Compilation);
            if (symbols.Reconciler is null)
            {
                return;
            }
            var impure = new List<INamedTypeSymbol>();
            foreach (string name in ImpureTypes)
            {
                if (start.Compilation.GetTypeByMetadataName(name) is { } type)
                {
                    impure.Add(type);
                }
            }
            start.RegisterOperationBlockStartAction(block =>
            {
                if (block.OwningSymbol is not IMethodSymbol { Name: "Decide", IsOverride: true } method
                    || symbols.ReconcilerBase(method.ContainingType) is null)
                {
                    return;
                }
                string owner = method.ContainingType.Name;
                block.RegisterOperationAction(c => AnalyzeReference(c, owner, impure), OperationKind.FieldReference, OperationKind.PropertyReference,
                    OperationKind.ParameterReference, OperationKind.LocalReference);
                block.RegisterOperationAction(c => AnalyzeStaticCall(c, owner), OperationKind.Invocation, OperationKind.ObjectCreation);
                block.RegisterOperationAction(c => AnalyzeWrite(c, owner), OperationKind.SimpleAssignment, OperationKind.CompoundAssignment,
                    OperationKind.CoalesceAssignment, OperationKind.Increment, OperationKind.Decrement);
            });
        });
    }

    private static void AnalyzeReference(OperationAnalysisContext context, string owner, List<INamedTypeSymbol> impure)
    {
        (ITypeSymbol? type, string name) = context.Operation switch
        {
            IFieldReferenceOperation field => (field.Field.Type, field.Field.Name),
            IPropertyReferenceOperation property => (property.Property.Type, property.Property.Name),
            IParameterReferenceOperation parameter => (parameter.Parameter.Type, parameter.Parameter.Name),
            ILocalReferenceOperation local => (local.Local.Type, local.Local.Name),
            _ => (null, ""),
        };
        // A member reached through an impure object is reported at the object, once.
        if (type is null || context.Operation is IMemberReferenceOperation { Instance: { } instance } && IsImpure(instance.Type, impure))
        {
            return;
        }
        if (IsImpure(type, impure))
        {
            context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.ImpureDecide, context.Operation.Syntax.GetLocation(), owner,
                $"reads '{name}', a {type.Name}"));
        }
    }

    private static void AnalyzeStaticCall(OperationAnalysisContext context, string owner)
    {
        IMethodSymbol? method = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null,
        };
        if (method is null || !(method.IsStatic || method.MethodKind == MethodKind.Constructor))
        {
            return;
        }
        string type = method.ContainingType.ToDisplayString();
        bool impure = System.Array.IndexOf(ImpureStatics, type) >= 0 || type == "System.Guid" && method.Name == "NewGuid";
        if (impure)
        {
            context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.ImpureDecide, context.Operation.Syntax.GetLocation(), owner,
                $"calls {method.ContainingType.Name}.{(method.MethodKind == MethodKind.Constructor ? "new" : method.Name)}"));
        }
    }

    // A write to the reconciler's own fields or properties: state carried from one decision to the next.
    private static void AnalyzeWrite(OperationAnalysisContext context, string owner)
    {
        IOperation target = context.Operation switch
        {
            IAssignmentOperation assignment => assignment.Target,
            IIncrementOrDecrementOperation step => step.Target,
            _ => null!,
        };
        if (target is not IMemberReferenceOperation reference)
        {
            return;
        }
        // The instance's own members, or the static members of its type: what outlives the call.
        bool own = reference.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
            || reference.Member.IsStatic && SymbolEqualityComparer.Default.Equals(reference.Member.ContainingType, context.ContainingSymbol.ContainingType);
        if (own)
        {
            context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.ImpureDecide, target.Syntax.GetLocation(), owner, $"writes '{reference.Member.Name}'"));
        }
    }

    private static bool IsImpure(ITypeSymbol? type, List<INamedTypeSymbol> impure)
    {
        if (type is null)
        {
            return false;
        }
        foreach (INamedTypeSymbol candidate in impure)
        {
            if (OperatorSymbols.DerivesFrom(type, candidate) || type is INamedTypeSymbol named && OperatorSymbols.Implements(named, candidate.OriginalDefinition)
                || SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, candidate))
            {
                return true;
            }
        }
        return false;
    }
}
