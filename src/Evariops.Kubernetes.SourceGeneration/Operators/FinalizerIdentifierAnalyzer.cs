using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>
/// Finalizer identifiers are constants (PLAN L9): the identifier given to <c>Finalizers</c>, and the value of an
/// <c>IEntityFinalizer.Identifier</c>. A resource keeps the finalizer it was given; when the identifier is computed (from
/// a version, a name, a setting) and changes, the resource waits for a finalizer nobody removes, and its namespace with it.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FinalizerIdentifierAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [OperatorDiagnostics.VariableFinalizer];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var symbols = OperatorSymbols.Of(start.Compilation);
            if (symbols.Finalizers is not null)
            {
                start.RegisterOperationAction(c => AnalyzeCall(c, symbols), OperationKind.Invocation);
            }
            if (symbols.Finalizer is not null)
            {
                start.RegisterOperationBlockAction(c => AnalyzeIdentifierBody(c, symbols));
                start.RegisterSymbolAction(c => AnalyzeIdentifierProperty(c, symbols), SymbolKind.Property);
            }
        });
    }

    private static void AnalyzeCall(OperationAnalysisContext context, OperatorSymbols symbols)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (!SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, symbols.Finalizers))
        {
            return;
        }
        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            if (argument.Parameter?.Name == "identifier" && !IsConstantOrIdentifier(argument.Value, symbols))
            {
                context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.VariableFinalizer, argument.Value.Syntax.GetLocation(),
                    "given to Finalizers." + invocation.TargetMethod.Name));
            }
        }
    }

    // The body of an Identifier: what each return gives, or the initializer of an auto-property.
    private static void AnalyzeIdentifierBody(OperationBlockAnalysisContext context, OperatorSymbols symbols)
    {
        IPropertySymbol? property = context.OwningSymbol switch
        {
            IMethodSymbol { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: IPropertySymbol getter } => getter,
            IPropertySymbol initialized => initialized,
            _ => null,
        };
        if (property is null || !IsIdentifierOfFinalizer(property, symbols))
        {
            return;
        }
        foreach (IOperation block in context.OperationBlocks)
        {
            foreach (IOperation operation in block.DescendantsAndSelf())
            {
                IOperation? value = operation switch
                {
                    IReturnOperation { ReturnedValue: { } returned } => returned,
                    IPropertyInitializerOperation initializer => initializer.Value,
                    _ => null,
                };
                if (value is not null && !IsConstantOrIdentifier(value, symbols))
                {
                    context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.VariableFinalizer, value.Syntax.GetLocation(), property.ContainingType.Name + ".Identifier"));
                }
            }
        }
    }

    // An auto-property without an initializer is set at run time, by a constructor.
    private static void AnalyzeIdentifierProperty(SymbolAnalysisContext context, OperatorSymbols symbols)
    {
        var property = (IPropertySymbol)context.Symbol;
        if (property.IsAbstract || !IsIdentifierOfFinalizer(property, symbols))
        {
            return;
        }
        foreach (SyntaxReference reference in property.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(context.CancellationToken) is PropertyDeclarationSyntax { ExpressionBody: null, Initializer: null, AccessorList: { } accessors }
                && IsAuto(accessors))
            {
                context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.VariableFinalizer, property.Locations[0], property.ContainingType.Name + ".Identifier"));
            }
        }
    }

    private static bool IsAuto(AccessorListSyntax accessors)
    {
        foreach (AccessorDeclarationSyntax accessor in accessors.Accessors)
        {
            if (accessor.Body is not null || accessor.ExpressionBody is not null)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsIdentifierOfFinalizer(IPropertySymbol property, OperatorSymbols symbols)
    {
        if (property.Name != "Identifier" && property.ExplicitInterfaceImplementations.IsEmpty)
        {
            return false;
        }
        if (SymbolEqualityComparer.Default.Equals(property.ContainingType.OriginalDefinition, symbols.Finalizer))
        {
            return true;
        }
        foreach (INamedTypeSymbol implemented in property.ContainingType.AllInterfaces)
        {
            if (!SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, symbols.Finalizer))
            {
                continue;
            }
            foreach (ISymbol member in implemented.GetMembers("Identifier"))
            {
                if (SymbolEqualityComparer.Default.Equals(property.ContainingType.FindImplementationForInterfaceMember(member), property))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // A constant, or the Identifier of a finalizer, which is checked where it is written.
    private static bool IsConstantOrIdentifier(IOperation value, OperatorSymbols symbols)
    {
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }
        return value.ConstantValue.HasValue
            || value is IPropertyReferenceOperation { Property: { } property } && IsIdentifierOfFinalizer(property, symbols);
    }
}
