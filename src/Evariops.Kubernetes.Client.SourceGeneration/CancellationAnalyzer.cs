using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Evariops.Kubernetes.SourceGeneration;

/// <summary>
/// A cancellation is never swallowed (PLAN L9): a catch of <c>OperationCanceledException</c>, or of every exception around
/// an await that was given a token, with no filter, after which the work goes on: it continues its loop, or falls through
/// to more statements. A stop that was asked for then goes on as if nothing happened: a shutdown that hangs, a loop that
/// spins. A catch that ends the work (a rethrow, a return, a break, the end of its method) honours the stop.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CancellationAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Diagnostics.CancellationSwallowed];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            INamedTypeSymbol? canceled = start.Compilation.GetTypeByMetadataName("System.OperationCanceledException");
            INamedTypeSymbol? exception = start.Compilation.GetTypeByMetadataName("System.Exception");
            INamedTypeSymbol? token = start.Compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
            if (canceled is not null && exception is not null && token is not null)
            {
                start.RegisterSyntaxNodeAction(c => Analyze(c, canceled, exception, token), SyntaxKind.CatchClause);
            }
        });
    }

    private static void Analyze(SyntaxNodeAnalysisContext context, INamedTypeSymbol canceled, INamedTypeSymbol exception, INamedTypeSymbol token)
    {
        var clause = (CatchClauseSyntax)context.Node;
        // A filter is a decision about the cancellation, whichever it is; a catch that ends the work (a rethrow, a return,
        // a break, the end of the method) honours the stop. What is flagged is a catch after which the work goes on.
        if (clause.Filter is not null || CallsThrowIfCancellationRequested(clause.Block) || !WorkGoesOn(clause, context.SemanticModel))
        {
            return;
        }
        ITypeSymbol? caught = clause.Declaration is { } declaration
            ? context.SemanticModel.GetTypeInfo(declaration.Type, context.CancellationToken).Type
            : exception;
        if (caught is null)
        {
            return;
        }
        if (DerivesFrom(caught, canceled))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.CancellationSwallowed, clause.CatchKeyword.GetLocation(), caught.Name));
        }
        else if (SymbolEqualityComparer.Default.Equals(caught, exception) && clause.Parent is TryStatementSyntax @try
            && !CancellationIsDecidedBefore(clause, @try, context.SemanticModel, canceled, context.CancellationToken)
            && AwaitsWithToken(@try.Block, context.SemanticModel, token, context.CancellationToken))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.CancellationSwallowed, clause.CatchKeyword.GetLocation(),
                "the OperationCanceledException of the awaits it covers"));
        }
    }

    // A catch of OperationCanceledException above this one, with or without a filter, says what becomes of a stop: it is
    // judged by itself, and the catch of every exception below it is about the failures.
    private static bool CancellationIsDecidedBefore(CatchClauseSyntax clause, TryStatementSyntax @try, SemanticModel model, INamedTypeSymbol canceled,
        System.Threading.CancellationToken cancellationToken)
    {
        foreach (CatchClauseSyntax earlier in @try.Catches)
        {
            if (earlier == clause)
            {
                return false;
            }
            if (earlier.Declaration is { } declaration
                && SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(declaration.Type, cancellationToken).Type, canceled))
            {
                return true;
            }
        }
        return false;
    }

    private static bool CallsThrowIfCancellationRequested(BlockSyntax block)
    {
        foreach (SyntaxNode node in block.DescendantNodes(descendIntoChildren: n => !IsNestedFunction(n)))
        {
            if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ThrowIfCancellationRequested" } })
            {
                return true;
            }
        }
        return false;
    }

    // The catch continues its loop, or falls through to more work: a loop around the try, or statements after it.
    private static bool WorkGoesOn(CatchClauseSyntax clause, SemanticModel model)
    {
        ControlFlowAnalysis? flow = model.AnalyzeControlFlow(clause.Block);
        if (flow is not { Succeeded: true })
        {
            return false;
        }
        foreach (SyntaxNode exit in flow.ExitPoints)
        {
            if (exit is ContinueStatementSyntax)
            {
                return true;
            }
        }
        if (!flow.EndPointIsReachable || clause.Parent is not TryStatementSyntax @try)
        {
            return false;
        }
        for (SyntaxNode node = @try; node.Parent is { } parent && !IsFunctionBoundary(parent); node = parent)
        {
            if (parent is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or ForEachStatementSyntax)
            {
                return true;
            }
            if (parent is BlockSyntax block && block.Statements.IndexOf((StatementSyntax)node) < block.Statements.Count - 1)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsFunctionBoundary(SyntaxNode node)
        => node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax;

    private static bool AwaitsWithToken(BlockSyntax block, SemanticModel model, INamedTypeSymbol token, System.Threading.CancellationToken cancellationToken)
    {
        bool awaits = false;
        bool givesToken = false;
        foreach (SyntaxNode node in block.DescendantNodes(descendIntoChildren: n => !IsNestedFunction(n)))
        {
            if (node is AwaitExpressionSyntax || node is ForEachStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }
                || node is UsingStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }
                || node is LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword })
            {
                awaits = true;
            }
            else if (!givesToken && node is ArgumentSyntax argument
                && SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(argument.Expression, cancellationToken).Type, token))
            {
                givesToken = true;
            }
            if (awaits && givesToken)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsNestedFunction(SyntaxNode node) => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;

    private static bool DerivesFrom(ITypeSymbol type, INamedTypeSymbol baseType)
    {
        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }
        return false;
    }
}
