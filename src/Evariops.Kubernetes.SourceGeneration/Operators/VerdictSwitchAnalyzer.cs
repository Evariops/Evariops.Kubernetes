using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Evariops.Kubernetes.SourceGeneration.Operators;

/// <summary>
/// A switch on an action or a blocker names each one (PLAN L9, from spdk-csi's SPDK012). The actions and blockers are
/// the <c>TAction</c> and <c>TBlocker</c> of the compilation's reconcilers and verdicts: an enum, whose members are named,
/// or an abstract class, whose concrete subclasses of the compilation are. The compiler checks a switch expression with
/// no default (CS8509); this checks those with a default, which a new member would fall into without anyone deciding it.
/// A switch statement without a default is a partial filter, and not checked.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class VerdictSwitchAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [OperatorDiagnostics.UnnamedVerdictMember];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var symbols = OperatorSymbols.Of(start.Compilation);
            if (symbols.Reconciler is null && symbols.Verdict is null)
            {
                return;
            }
            Compilation compilation = start.Compilation;
            var governed = new Lazy<Governed>(() => Governed.Of(compilation, symbols), LazyThreadSafetyMode.ExecutionAndPublication);
            start.RegisterOperationAction(c => AnalyzeStatement(c, governed.Value), OperationKind.Switch);
            start.RegisterOperationAction(c => AnalyzeExpression(c, governed.Value), OperationKind.SwitchExpression);
        });
    }

    private static void AnalyzeStatement(OperationAnalysisContext context, Governed governed)
    {
        var switchOperation = (ISwitchOperation)context.Operation;
        if (governed.Find(Unconverted(switchOperation.Value).Type) is not { } type)
        {
            return;
        }
        bool hasDefault = false;
        var named = new Names();
        foreach (ISwitchCaseOperation section in switchOperation.Cases)
        {
            foreach (ICaseClauseOperation clause in section.Clauses)
            {
                switch (clause)
                {
                    case IDefaultCaseClauseOperation:
                        hasDefault = true;
                        break;
                    case ISingleValueCaseClauseOperation single:
                        named.AddValue(single.Value);
                        break;
                    case IPatternCaseClauseOperation pattern:
                        hasDefault |= pattern.Pattern is IDiscardPatternOperation;
                        named.AddPattern(pattern.Pattern);
                        break;
                }
            }
        }
        if (hasDefault)
        {
            Report(context, type, named, governed, ((SwitchStatementSyntax)switchOperation.Syntax).SwitchKeyword.GetLocation());
        }
    }

    private static void AnalyzeExpression(OperationAnalysisContext context, Governed governed)
    {
        var switchOperation = (ISwitchExpressionOperation)context.Operation;
        if (governed.Find(Unconverted(switchOperation.Value).Type) is not { } type)
        {
            return;
        }
        bool hasDefault = false;
        var named = new Names();
        foreach (ISwitchExpressionArmOperation arm in switchOperation.Arms)
        {
            hasDefault |= arm.Pattern is IDiscardPatternOperation && arm.Guard is null;
            named.AddPattern(arm.Pattern);
        }
        if (hasDefault)
        {
            Report(context, type, named, governed, ((SwitchExpressionSyntax)switchOperation.Syntax).SwitchKeyword.GetLocation());
        }
    }

    private static void Report(OperationAnalysisContext context, INamedTypeSymbol type, Names named, Governed governed, Location location)
    {
        var missing = new List<string>();
        if (type.TypeKind == TypeKind.Enum)
        {
            foreach (ISymbol member in type.GetMembers())
            {
                if (member is IFieldSymbol { HasConstantValue: true } field && !named.Values.Contains(field.ConstantValue!))
                {
                    missing.Add(field.Name);
                }
            }
        }
        else
        {
            foreach (INamedTypeSymbol leaf in governed.LeavesOf(type))
            {
                if (!named.Covers(leaf, type))
                {
                    missing.Add(leaf.Name);
                }
            }
        }
        if (missing.Count > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(OperatorDiagnostics.UnnamedVerdictMember, location, type.Name, string.Join(", ", missing)));
        }
    }

    private static IOperation Unconverted(IOperation operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }
        return operation;
    }

    /// <summary>What a switch names: constant values, and types.</summary>
    private sealed class Names
    {
        public HashSet<object> Values { get; } = [];

        private readonly List<ITypeSymbol> _types = [];

        public void AddValue(IOperation value)
        {
            if (value.ConstantValue is { HasValue: true, Value: { } constant })
            {
                Values.Add(constant);
            }
        }

        public void AddPattern(IPatternOperation pattern)
        {
            switch (pattern)
            {
                case IConstantPatternOperation constant:
                    AddValue(constant.Value);
                    break;
                case IBinaryPatternOperation binary:
                    AddPattern(binary.LeftPattern);
                    AddPattern(binary.RightPattern);
                    break;
                case ITypePatternOperation typePattern:
                    _types.Add(typePattern.MatchedType);
                    break;
                case IDeclarationPatternOperation declaration when declaration.MatchedType is { } matched:
                    _types.Add(matched);
                    break;
                case IRecursivePatternOperation recursive when recursive.MatchedType is { } matched:
                    _types.Add(matched);
                    break;
            }
        }

        // A leaf is named by itself or by a type between it and the governed type, not by the governed type itself.
        public bool Covers(INamedTypeSymbol leaf, INamedTypeSymbol governed)
        {
            foreach (ITypeSymbol type in _types)
            {
                for (INamedTypeSymbol? current = leaf; current is not null && !SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, governed.OriginalDefinition);
                    current = current.BaseType)
                {
                    if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, type.OriginalDefinition))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    /// <summary>The actions and blockers of the compilation, and the concrete subclasses of those that are classes.</summary>
    private sealed class Governed
    {
        private readonly HashSet<INamedTypeSymbol> _types = new(SymbolEqualityComparer.Default);
        private readonly List<INamedTypeSymbol> _sourceTypes = [];

        public static Governed Of(Compilation compilation, OperatorSymbols symbols)
        {
            var governed = new Governed();
            governed.Walk(compilation.Assembly.GlobalNamespace, symbols);
            return governed;
        }

        public INamedTypeSymbol? Find(ITypeSymbol? type)
            => type is INamedTypeSymbol named && _types.Contains(named.OriginalDefinition) ? (INamedTypeSymbol)named.OriginalDefinition : null;

        public IEnumerable<INamedTypeSymbol> LeavesOf(INamedTypeSymbol type)
        {
            foreach (INamedTypeSymbol candidate in _sourceTypes)
            {
                if (!candidate.IsAbstract && !SymbolEqualityComparer.Default.Equals(candidate, type) && OperatorSymbols.DerivesFrom(candidate, type))
                {
                    yield return candidate;
                }
            }
        }

        private void Walk(INamespaceOrTypeSymbol container, OperatorSymbols symbols)
        {
            foreach (ISymbol member in container.GetMembers())
            {
                if (member is INamespaceSymbol ns)
                {
                    Walk(ns, symbols);
                }
                else if (member is INamedTypeSymbol type)
                {
                    _sourceTypes.Add(type);
                    if (symbols.ReconcilerBase(type) is { } reconciler)
                    {
                        Add(reconciler.TypeArguments[2]);
                        Add(reconciler.TypeArguments[3]);
                    }
                    foreach (ISymbol typeMember in type.GetMembers())
                    {
                        if (typeMember is IMethodSymbol { ReturnType: INamedTypeSymbol returned }
                            && SymbolEqualityComparer.Default.Equals(returned.OriginalDefinition, symbols.Verdict))
                        {
                            Add(returned.TypeArguments[0]);
                            Add(returned.TypeArguments[1]);
                        }
                    }
                    Walk(type, symbols);
                }
            }
        }

        private void Add(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol named && (named.TypeKind == TypeKind.Enum || named.TypeKind == TypeKind.Class && named.IsAbstract))
            {
                _types.Add(named.OriginalDefinition);
            }
        }
    }
}
