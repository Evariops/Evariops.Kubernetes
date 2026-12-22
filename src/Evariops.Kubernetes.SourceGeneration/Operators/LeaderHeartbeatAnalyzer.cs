using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>
/// Every leader service beats (PLAN L7, L9): a concrete <c>LeaderGatedService</c> or <c>ILeaderScopedService</c> whose
/// type never calls <c>LeaderScope.Beat</c>. Its heartbeat probe then sees only the beat of its start: it fails a service
/// that works, or, without a probe, nobody sees one that hangs. A beat in a helper of another type is not seen: say so
/// with a suppression.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LeaderHeartbeatAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [OperatorDiagnostics.SilentLeaderService];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var symbols = OperatorSymbols.Of(start.Compilation);
            if (symbols.LeaderScope is null || symbols.LeaderGatedService is null && symbols.LeaderScopedService is null)
            {
                return;
            }
            var services = new ConcurrentDictionary<INamedTypeSymbol, byte>(SymbolEqualityComparer.Default);
            var beating = new ConcurrentDictionary<INamedTypeSymbol, byte>(SymbolEqualityComparer.Default);
            start.RegisterSymbolAction(c =>
            {
                var type = (INamedTypeSymbol)c.Symbol;
                if (type is { IsAbstract: false, TypeKind: TypeKind.Class }
                    && (OperatorSymbols.DerivesFrom(type, symbols.LeaderGatedService) || OperatorSymbols.Implements(type, symbols.LeaderScopedService)))
                {
                    services.TryAdd(type, 0);
                }
            }, SymbolKind.NamedType);
            start.RegisterOperationAction(c =>
            {
                var invocation = (IInvocationOperation)c.Operation;
                if (invocation.TargetMethod.Name == "Beat" && SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, symbols.LeaderScope))
                {
                    // The beat counts for every type around it: a nested type's or a lambda's beat is the service's.
                    for (ISymbol? symbol = c.ContainingSymbol; symbol is not null and not INamespaceSymbol; symbol = symbol.ContainingSymbol)
                    {
                        if (symbol is INamedTypeSymbol type)
                        {
                            beating.TryAdd(type, 0);
                        }
                    }
                }
            }, OperationKind.Invocation);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (INamedTypeSymbol service in services.Keys)
                {
                    if (!Beats(service, beating))
                    {
                        end.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.SilentLeaderService, service.Locations[0], service.Name));
                    }
                }
            });
        });
    }

    // A beat in the service or in a base class of it, from this compilation.
    private static bool Beats(INamedTypeSymbol service, ConcurrentDictionary<INamedTypeSymbol, byte> beating)
    {
        for (INamedTypeSymbol? current = service; current is not null; current = current.BaseType)
        {
            if (beating.ContainsKey(current))
            {
                return true;
            }
        }
        return false;
    }
}
