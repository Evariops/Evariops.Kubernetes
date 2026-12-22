using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>
/// No collection state in a controller (PLAN L9, from Garnet.Operator's O-18 guard): a field of a controller, a finalizer
/// or a reconciler holding a collection that is not thread-safe, auto-properties included. The library resolves a
/// controller once, so its passes share the collection, several at once; an application that registers it scoped gets a
/// new, empty one at each pass, which is how Garnet shipped an escalation that never fired. Immutable, frozen, read-only and
/// concurrent collections are not flagged.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ControllerStateAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [OperatorDiagnostics.ControllerCollectionState];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var symbols = OperatorSymbols.Of(start.Compilation);
            INamedTypeSymbol? collection = start.Compilation.GetTypeByMetadataName("System.Collections.Generic.ICollection`1");
            INamedTypeSymbol? dictionary = start.Compilation.GetTypeByMetadataName("System.Collections.IDictionary");
            INamedTypeSymbol? list = start.Compilation.GetTypeByMetadataName("System.Collections.IList");
            if (collection is null || dictionary is null || list is null || symbols.Reconciler is null && symbols.Controller is null)
            {
                return;
            }
            start.RegisterSymbolAction(c => Analyze(c, symbols, collection, dictionary, list), SymbolKind.Field, SymbolKind.Property);
        });
    }

    private static void Analyze(SymbolAnalysisContext context, OperatorSymbols symbols, INamedTypeSymbol collection, INamedTypeSymbol dictionary,
        INamedTypeSymbol list)
    {
        ISymbol member = context.Symbol;
        if (member.IsStatic || member.IsImplicitlyDeclared || !symbols.IsReconciliationType(member.ContainingType))
        {
            return;
        }
        ITypeSymbol type;
        if (member is IFieldSymbol field)
        {
            if (field.IsConst)
            {
                return;
            }
            type = field.Type;
        }
        else
        {
            var property = (IPropertySymbol)member;
            if (!IsAutoProperty(property))
            {
                return;
            }
            type = property.Type;
        }
        if (IsMutableCollection(type, collection, dictionary, list))
        {
            context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.ControllerCollectionState, member.Locations[0], member.Name,
                type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), member.ContainingType.Name));
        }
    }

    // A property that stores its value: no accessor with a body, in source.
    private static bool IsAutoProperty(IPropertySymbol property)
    {
        if (property.IsAbstract || property.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }
        foreach (SyntaxReference reference in property.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is not PropertyDeclarationSyntax { ExpressionBody: null, AccessorList: { } accessors })
            {
                return false;
            }
            foreach (AccessorDeclarationSyntax accessor in accessors.Accessors)
            {
                if (accessor.Body is not null || accessor.ExpressionBody is not null)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsMutableCollection(ITypeSymbol type, INamedTypeSymbol collection, INamedTypeSymbol dictionary, INamedTypeSymbol list)
    {
        if (type is not INamedTypeSymbol named || named.SpecialType == SpecialType.System_String)
        {
            return false;
        }
        string ns = named.ContainingNamespace?.ToDisplayString() ?? "";
        if (ns is "System.Collections.Immutable" or "System.Collections.Frozen" or "System.Collections.Concurrent"
            || ns == "System.Collections.ObjectModel" && named.Name.StartsWith("ReadOnly", System.StringComparison.Ordinal))
        {
            return false;
        }
        if (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, collection))
        {
            return true;
        }
        foreach (INamedTypeSymbol implemented in named.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, collection)
                || SymbolEqualityComparer.Default.Equals(implemented, dictionary) || SymbolEqualityComparer.Default.Equals(implemented, list))
            {
                // Read-only views implement ICollection<T> and refuse to change: their own namespace was let through above.
                return true;
            }
        }
        return SymbolEqualityComparer.Default.Equals(named, dictionary) || SymbolEqualityComparer.Default.Equals(named, list);
    }
}
