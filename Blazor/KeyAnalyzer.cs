using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Excubo.Generators.Blazor
{
    internal static class StatementSyntaxExtension
    {
        internal static IEnumerable<ExpressionStatementSyntax> RecurseExpressions(this StatementSyntax syntax)
        {
            if (syntax is ExpressionStatementSyntax ess)
            {
                yield return ess;
            }
            else
            {
                foreach (var child in syntax.ChildNodes().OfType<StatementSyntax>())
                {
                    foreach (var result in RecurseExpressions(child))
                    {
                        yield return result;
                    }
                }
            }
        }
    }

    [Generator]
    public partial class KeyAnalyzer : IIncrementalGenerator
    {
        private static readonly DiagnosticDescriptor KeylessForeach = new DiagnosticDescriptor(
            id: "BB0003",
            title: "foreach without key",
            messageFormat: "A key must be used when rendering loops in Blazor",
            category: "Correctness",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Not using a @key within a for-loop or foreach-loop in Blazor not only can have a negative performance impact, but also cause problems with disposable components.");
        private static readonly DiagnosticDescriptor ConstantKey = new DiagnosticDescriptor(
            id: "BB0005",
            title: "key should not be a constant",
            messageFormat: "A key must be unique per loop iteration. Did you mean @{0} instead of {0}?",
            category: "Correctness",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "A key must be unique per loop iteration. Therefore, it cannot be a constant expression.");

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var methodDiagnostics = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (syntaxNode, _) => syntaxNode is MethodDeclarationSyntax method
                        && method.Identifier.ValueText == "BuildRenderTree"
                        && method.Body is not null,
                    transform: static (ctx, ct) => AnalyzeMethod((MethodDeclarationSyntax)ctx.Node, ctx.SemanticModel, ct))
                .Where(static d => !d.IsEmpty);

            var lambdaDiagnostics = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (syntaxNode, _) => syntaxNode is ParenthesizedLambdaExpressionSyntax lambda
                        && lambda.ParameterList.Parameters.Count == 1
                        && lambda.ParameterList.Parameters[0].Identifier.ValueText.Contains("builder")
                        && lambda.Body is BlockSyntax,
                    transform: static (ctx, ct) => AnalyzeLambda((ParenthesizedLambdaExpressionSyntax)ctx.Node, ctx.SemanticModel, ct))
                .Where(static d => !d.IsEmpty);

            context.RegisterSourceOutput(methodDiagnostics, static (spc, diagnostics) => ReportDiagnostics(spc, diagnostics));
            context.RegisterSourceOutput(lambdaDiagnostics, static (spc, diagnostics) => ReportDiagnostics(spc, diagnostics));
        }

        private static void ReportDiagnostics(SourceProductionContext context, EquatableArray<DiagnosticInfo> diagnostics)
        {
            foreach (var diagnostic in diagnostics)
            {
                context.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
        }

        private static EquatableArray<DiagnosticInfo> AnalyzeMethod(MethodDeclarationSyntax method, SemanticModel semanticModel, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (method.Body is null)
            {
                return EquatableArray<DiagnosticInfo>.Empty;
            }

            var diagnostics = new List<DiagnosticInfo>();
            AnalyzeRenderTreeMethod(semanticModel, diagnostics, method.Body.Statements, ct);
            return diagnostics.Count == 0 ? EquatableArray<DiagnosticInfo>.Empty : diagnostics.ToEquatableArray();
        }

        private static EquatableArray<DiagnosticInfo> AnalyzeLambda(ParenthesizedLambdaExpressionSyntax lambda, SemanticModel semanticModel, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (lambda.Body is not BlockSyntax block)
            {
                return EquatableArray<DiagnosticInfo>.Empty;
            }

            var diagnostics = new List<DiagnosticInfo>();
            AnalyzeRenderTreeMethod(semanticModel, diagnostics, block.Statements, ct);
            return diagnostics.Count == 0 ? EquatableArray<DiagnosticInfo>.Empty : diagnostics.ToEquatableArray();
        }

        private static void AnalyzeRenderTreeMethod(SemanticModel semanticModel, List<DiagnosticInfo> diagnostics, SyntaxList<StatementSyntax> statements, CancellationToken ct)
        {
            foreach (var statement in statements)
            {
                ct.ThrowIfCancellationRequested();
                if (statement.IsKind(SyntaxKind.ForEachStatement) || statement.IsKind(SyntaxKind.ForStatement))
                {
                    var forKeyword = (statement as ForEachStatementSyntax)?.ForEachKeyword ?? (statement as ForStatementSyntax)?.ForKeyword;
                    var forBody = (statement as ForEachStatementSyntax)?.Statement ?? (statement as ForStatementSyntax)?.Statement;
                    if (forBody is not BlockSyntax forBlock)
                    {
                        continue;
                    }

                    var level = -1;
                    var sawKey = false;
                    AnalyzeStatements(semanticModel, diagnostics, forKeyword, forBlock.Statements, ref level, ref sawKey, ct);
                }
            }
        }

        private static void AnalyzeStatements(SemanticModel semanticModel, List<DiagnosticInfo> diagnostics, SyntaxToken? forKeyword, SyntaxList<StatementSyntax> statements, ref int level, ref bool sawKey, CancellationToken ct)
        {
            foreach (var invocation in statements.SelectMany(static s => s.RecurseExpressions()).Select(static s => s.Expression).OfType<InvocationExpressionSyntax>())
            {
                ct.ThrowIfCancellationRequested();
                AnalyzeInvocation(semanticModel, diagnostics, forKeyword, ref level, ref sawKey, invocation, ct);
            }
        }

        private static void AnalyzeInvocation(SemanticModel semanticModel, List<DiagnosticInfo> diagnostics, SyntaxToken? forKeyword, ref int level, ref bool sawKey, InvocationExpressionSyntax invocation, CancellationToken ct)
        {
            if (invocation.Expression is MemberAccessExpressionSyntax maes)
            {
                var name = maes.Name.ToString();
                if (name == "OpenElement" || name.StartsWith("OpenComponent"))
                {
                    ++level;
                    if (level == 0)
                    {
                        // this is a top level element, we therefore have to reset whether we saw a key yet. All top-level elements/components within a loop need a key
                        sawKey = false;
                    }
                }
                else if (name == "CloseElement" || name == "CloseComponent")
                {
                    if (level == 0 && !sawKey)
                    {
                        diagnostics.Add(new DiagnosticInfo(KeylessForeach, forKeyword!.Value.GetLocation()));
                    }
                    --level;
                }
                else if (level == 0 && name == "SetKey")
                {
                    if (invocation.ArgumentList.Arguments.Any() && invocation.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax les)
                    {
                        diagnostics.Add(new DiagnosticInfo(ConstantKey, invocation.ArgumentList.Arguments[0].GetLocation(), les.Token.ValueText));
                    }
                    sawKey = true;
                }
                else if (invocation.ArgumentList.Arguments.Any(static a => a.Expression is IdentifierNameSyntax ins && ins.Identifier.ValueText.Contains("builder")))
                {
                    var model = invocation.SyntaxTree == semanticModel.SyntaxTree
                        ? semanticModel
                        : semanticModel.Compilation.GetSemanticModel(invocation.SyntaxTree);
                    var calledMethod = model.GetSymbolInfo(invocation, ct);
                    if (calledMethod.Symbol is IMethodSymbol ims)
                    {
                        var syntaxReference = ims.DeclaringSyntaxReferences.FirstOrDefault();
                        if (syntaxReference?.GetSyntax(ct) is MethodDeclarationSyntax definition && definition.Body is not null)
                        {
                            AnalyzeStatements(semanticModel, diagnostics, forKeyword, definition.Body.Statements, ref level, ref sawKey, ct);
                        }
                    }
                }
            }
        }
    }
}
