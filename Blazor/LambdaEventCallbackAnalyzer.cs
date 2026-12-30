using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Excubo.Generators.Blazor
{
    // This analyzer is waay too chatty, as every @bind will be reported. This isn't a good idea as of right now, so disabled until this is better understood.
    //[Generator]
    public partial class LambdaEventCallbackAnalyzer : IIncrementalGenerator
    {
        private static readonly DiagnosticDescriptor LambdaUsedParameter = new DiagnosticDescriptor(
            id: "BB0009",
            title: "Use of lambda within attribute",
            messageFormat: "Consider replacing the lambda callback in {0} by a method",
            category: "Correctness",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Lambdas may cause unnecessary re-rendering (see https://github.com/dotnet/aspnetcore/issues/18919).");

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var diagnostics = context.SyntaxProvider
                .CreateSyntaxProvider(
                    predicate: static (syntaxNode, _) => syntaxNode is InvocationExpressionSyntax invocation
                        && invocation.ArgumentList.Arguments.Count == 3
                        && invocation.Expression is MemberAccessExpressionSyntax maes
                        && maes.Name.ToString() == "AddAttribute",
                    transform: static (ctx, ct) => AnalyzeInvocation((InvocationExpressionSyntax)ctx.Node, ctx.SemanticModel, ct))
                .Where(static d => !d.IsEmpty);

            context.RegisterSourceOutput(diagnostics, static (spc, diags) =>
            {
                foreach (var diag in diags)
                {
                    spc.ReportDiagnostic(diag.ToDiagnostic());
                }
            });
        }

        private static EquatableArray<DiagnosticInfo> AnalyzeInvocation(InvocationExpressionSyntax invocation, SemanticModel sm, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var diagnostics = new List<DiagnosticInfo>();
            try
            {
                if (invocation.Expression is MemberAccessExpressionSyntax)
                {
                    var compilation = sm.Compilation;
                    var rf = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.RenderFragment");
                    var ec = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.EventCallback");
                    var ect = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.EventCallback`1");
                    var rtb = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder");

                    if (sm.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol invocationMs || invocationMs.Parameters.Length < 3)
                    {
                        return EquatableArray<DiagnosticInfo>.Empty;
                    }

                    var valueType = invocationMs.Parameters[2].Type;
                    if (SymbolEqualityComparer.Default.Equals(valueType, ec)
                        || SymbolEqualityComparer.Default.Equals(valueType.OriginalDefinition, ect))
                    {
                        var valueArgument = invocation.ArgumentList.Arguments[2];
                        var lambda = valueArgument
                            .DescendantNodes()
                            .FirstOrDefault(static n => n.IsKind(SyntaxKind.ParenthesizedLambdaExpression) || n.IsKind(SyntaxKind.SimpleLambdaExpression));
                        if (lambda is not null)
                        {
                            var dataFlow = sm.AnalyzeDataFlow(lambda);
                            if (dataFlow is null || !dataFlow.Captured.Any())
                            {
                                return EquatableArray<DiagnosticInfo>.Empty;
                            }

                            var symbol = sm.GetSymbolInfo(lambda, ct);
                            if (symbol.Symbol is IMethodSymbol ms
                                && ms.Parameters.Length == 1
                                && (SymbolEqualityComparer.Default.Equals(ms.ReturnType, rf)
                                    || SymbolEqualityComparer.Default.Equals(ms.Parameters[0].Type, rtb)))
                            {
                                // Exclude lambdas that are just RenderFragments (e.g. ChildContent) or RenderFragment<T> (i.e. templates)
                                return EquatableArray<DiagnosticInfo>.Empty;
                            }

                            diagnostics.Add(new DiagnosticInfo(LambdaUsedParameter, lambda.GetLocation(), invocation.ArgumentList.Arguments[1].ToString()));
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                diagnostics.Add(new DiagnosticInfo(RequiredParameterAnalyzer.FatalError, null, nameof(LambdaEventCallbackAnalyzer), "an AddAttribute invocation", e.StackTrace));
            }

            return diagnostics.Count == 0 ? EquatableArray<DiagnosticInfo>.Empty : diagnostics.ToEquatableArray();
        }
    }
}
