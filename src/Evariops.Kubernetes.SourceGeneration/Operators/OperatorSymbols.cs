using Microsoft.CodeAnalysis;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>The library's types the operator analyzers recognize, looked up once per compilation; absent when not referenced.</summary>
internal sealed class OperatorSymbols
{
    private OperatorSymbols(Compilation compilation)
    {
        Controller = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Operators.IEntityController`1");
        Finalizer = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Operators.IEntityFinalizer`1");
        Reconciler = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Operators.Reconciler`4");
        Verdict = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Operators.Verdict`2");
        Finalizers = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Operators.Finalizers");
        LeaderGatedService = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Coordination.LeaderGatedService");
        LeaderScope = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Coordination.LeaderScope");
        LeaderScopedService = compilation.GetTypeByMetadataName("Evariops.Kubernetes.Hosting.ILeaderScopedService");
        TimeProvider = compilation.GetTypeByMetadataName("System.TimeProvider");
    }

    public INamedTypeSymbol? Controller { get; }

    public INamedTypeSymbol? Finalizer { get; }

    public INamedTypeSymbol? Reconciler { get; }

    public INamedTypeSymbol? Verdict { get; }

    public INamedTypeSymbol? Finalizers { get; }

    public INamedTypeSymbol? LeaderGatedService { get; }

    public INamedTypeSymbol? LeaderScope { get; }

    public INamedTypeSymbol? LeaderScopedService { get; }

    public INamedTypeSymbol? TimeProvider { get; }

    public static OperatorSymbols Of(Compilation compilation) => new(compilation);

    /// <summary>The reconciler <paramref name="type"/> derives from, constructed: its type arguments are TKey, TObs, TAction, TBlocker.</summary>
    public INamedTypeSymbol? ReconcilerBase(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null && Reconciler is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, Reconciler))
            {
                return current;
            }
        }
        return null;
    }

    /// <summary>A controller, a finalizer or a reconciler: a type of reconciliation code.</summary>
    public bool IsReconciliationType(INamedTypeSymbol type)
        => ReconcilerBase(type) is not null || Implements(type, Controller) || Implements(type, Finalizer);

    /// <summary>Whether <paramref name="symbol"/> is in a type of reconciliation code, or nested in one.</summary>
    public INamedTypeSymbol? ReconciliationTypeAround(ISymbol? symbol)
    {
        for (; symbol is not null and not INamespaceSymbol; symbol = symbol.ContainingSymbol)
        {
            if (symbol is INamedTypeSymbol type && IsReconciliationType(type))
            {
                return type;
            }
        }
        return null;
    }

    public static bool Implements(INamedTypeSymbol type, INamedTypeSymbol? generic)
    {
        if (generic is null)
        {
            return false;
        }
        foreach (INamedTypeSymbol implemented in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, generic))
            {
                return true;
            }
        }
        return false;
    }

    public static bool DerivesFrom(ITypeSymbol type, INamedTypeSymbol? baseType)
    {
        for (ITypeSymbol? current = type; current is not null && baseType is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType))
            {
                return true;
            }
        }
        return false;
    }
}
