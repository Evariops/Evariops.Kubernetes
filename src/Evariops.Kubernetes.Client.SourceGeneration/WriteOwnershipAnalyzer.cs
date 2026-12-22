using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Kubernetes.SourceGeneration;

/// <summary>
/// Who writes what (PLAN L9, from spdk-csi's SPDK009, SPDK010 and SPDK021): a replace of a custom resource's whole object
/// or whole status outside the type that declares it owns them (EVKUBE020, EVKUBE022), and a fact or a status section
/// assigned outside its declared writer (EVKUBE021). The owners are named by type, so a rename breaks the build, not the rule.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class WriteOwnershipAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Diagnostics.WholeObjectReplace, Diagnostics.FactWrittenOutsideOwner, Diagnostics.WholeStatusReplace];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            Compilation compilation = start.Compilation;
            INamedTypeSymbol? api = compilation.GetTypeByMetadataName("Evariops.Kubernetes.KubernetesApi");
            INamedTypeSymbol? objectOwner = compilation.GetTypeByMetadataName("Evariops.Kubernetes.ObjectOwnerAttribute");
            INamedTypeSymbol? statusOwner = compilation.GetTypeByMetadataName("Evariops.Kubernetes.FullStatusOwnerAttribute");
            INamedTypeSymbol? factOwner = compilation.GetTypeByMetadataName("Evariops.Kubernetes.FactOwnerAttribute");
            INamedTypeSymbol? section = compilation.GetTypeByMetadataName("Evariops.Kubernetes.StatusSectionAttribute");
            if (api is not null && objectOwner is not null && statusOwner is not null)
            {
                start.RegisterOperationAction(c => AnalyzeReplace(c, api, objectOwner, statusOwner), OperationKind.Invocation);
            }
            if (factOwner is not null && section is not null)
            {
                start.RegisterOperationAction(c => AnalyzeAssignment(c, factOwner, section),
                    OperationKind.SimpleAssignment, OperationKind.CompoundAssignment, OperationKind.CoalesceAssignment);
            }
        });
    }

    private static void AnalyzeReplace(OperationAnalysisContext context, INamedTypeSymbol api, INamedTypeSymbol objectOwner, INamedTypeSymbol statusOwner)
    {
        IMethodSymbol method = ((IInvocationOperation)context.Operation).TargetMethod;
        if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, api) || method.TypeArguments.Length != 1
            || method.TypeArguments[0] is not INamedTypeSymbol resource || !IsCustomResource(resource))
        {
            return;
        }
        (DiagnosticDescriptor descriptor, INamedTypeSymbol owner) = method.Name switch
        {
            "ReplaceAsync" or "ReplaceOrCreateAsync" => (Diagnostics.WholeObjectReplace, objectOwner),
            "ReplaceStatusAsync" => (Diagnostics.WholeStatusReplace, statusOwner),
            _ => (null!, null!),
        };
        if (descriptor is null || DeclaresOwnership(context.ContainingSymbol, owner, resource))
        {
            return;
        }
        string name = resource.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        context.ReportDiagnostic(descriptor == Diagnostics.WholeObjectReplace
            ? Diagnostic.Create(descriptor, context.Operation.Syntax.GetLocation(), method.Name, name)
            : Diagnostic.Create(descriptor, context.Operation.Syntax.GetLocation(), name));
    }

    private static void AnalyzeAssignment(OperationAnalysisContext context, INamedTypeSymbol factOwner, INamedTypeSymbol section)
    {
        IOperation target = context.Operation switch
        {
            ISimpleAssignmentOperation simple => simple.Target,
            ICompoundAssignmentOperation compound => compound.Target,
            ICoalesceAssignmentOperation coalesce => coalesce.Target,
            _ => null!,
        };
        ISymbol? member = target switch
        {
            IPropertyReferenceOperation property => property.Property.OriginalDefinition,
            IFieldReferenceOperation field => field.Field.OriginalDefinition,
            _ => null,
        };
        if (member is null)
        {
            return;
        }
        INamedTypeSymbol? writer = WriterOf(member.GetAttributes(), factOwner);
        string what = "its [FactOwner]";
        if (writer is null)
        {
            writer = WriterOf(member.ContainingType.GetAttributes(), section);
            what = "the [StatusSection] " + member.ContainingType.Name;
        }
        // The type that declares the member sets its own defaults; its generated codec reads into it.
        if (writer is null || IsInside(context.ContainingSymbol, writer) || IsInside(context.ContainingSymbol, member.ContainingType))
        {
            return;
        }
        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.FactWrittenOutsideOwner, target.Syntax.GetLocation(),
            member.ContainingType.Name + "." + member.Name, writer.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), what));
    }

    private static INamedTypeSymbol? WriterOf(ImmutableArray<AttributeData> attributes, INamedTypeSymbol attribute)
    {
        foreach (AttributeData data in attributes)
        {
            if (SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute) && data.ConstructorArguments.Length == 1
                && data.ConstructorArguments[0].Value is INamedTypeSymbol writer)
            {
                return writer;
            }
        }
        return null;
    }

    // The member that holds the operation, or one of the types around it, declares the attribute for the resource.
    private static bool DeclaresOwnership(ISymbol? symbol, INamedTypeSymbol attribute, INamedTypeSymbol resource)
    {
        for (; symbol is not null and not INamespaceSymbol; symbol = symbol.ContainingSymbol)
        {
            foreach (AttributeData data in symbol.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute) && data.ConstructorArguments.Length == 1
                    && data.ConstructorArguments[0].Value is INamedTypeSymbol declared
                    && SymbolEqualityComparer.Default.Equals(declared.OriginalDefinition, resource.OriginalDefinition))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsInside(ISymbol? symbol, INamedTypeSymbol type)
    {
        for (; symbol is not null and not INamespaceSymbol; symbol = symbol.ContainingSymbol)
        {
            if (symbol is INamedTypeSymbol named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, type.OriginalDefinition))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsCustomResource(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (KubernetesResourceGenerator.IsCustomResource(current))
            {
                return true;
            }
        }
        return false;
    }
}
