using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Kubernetes.SourceGeneration;

/// <summary>
/// JSON pointers and patch bodies are never built from strings (PLAN invariant 8, SP-11): the path of a
/// <c>JsonPatchBuilder</c> operation and the JSON of <c>KubernetesPatch.FromJson</c>, when they are an interpolation, a
/// concatenation or a <c>string.Format</c> that is not constant. A key holding <c>/</c> or <c>~</c> moves the pointer
/// elsewhere; a value holding <c>"</c> rewrites the document.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PatchConstructionAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Diagnostics.InterpolatedPatch];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            INamedTypeSymbol? builder = start.Compilation.GetTypeByMetadataName("Evariops.Kubernetes.JsonPatchBuilder");
            INamedTypeSymbol? patch = start.Compilation.GetTypeByMetadataName("Evariops.Kubernetes.KubernetesPatch");
            if (builder is not null && patch is not null)
            {
                start.RegisterOperationAction(c => Analyze(c, builder, patch), OperationKind.Invocation);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol builder, INamedTypeSymbol patch)
    {
        var invocation = (IInvocationOperation)context.Operation;
        INamedTypeSymbol type = invocation.TargetMethod.ContainingType;
        string? parameter = SymbolEqualityComparer.Default.Equals(type, builder) ? "path"
            : SymbolEqualityComparer.Default.Equals(type, patch) && invocation.TargetMethod.Name == "FromJson" ? "json"
            : null;
        if (parameter is null)
        {
            return;
        }
        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            if (argument.Parameter?.Name == parameter && IsBuiltFromStrings(argument.Value))
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.InterpolatedPatch, argument.Value.Syntax.GetLocation(),
                    parameter == "path" ? "JSON pointer" : "JSON", type.Name + "." + invocation.TargetMethod.Name));
            }
        }
    }

    private static bool IsBuiltFromStrings(IOperation value)
    {
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }
        if (value.ConstantValue.HasValue)
        {
            return false;
        }
        return value switch
        {
            IInterpolatedStringOperation => true,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary => binary.Type?.SpecialType == SpecialType.System_String,
            IInvocationOperation { TargetMethod: { ContainingType.SpecialType: SpecialType.System_String, Name: "Format" or "Concat" or "Join" } } => true,
            _ => false,
        };
    }
}
