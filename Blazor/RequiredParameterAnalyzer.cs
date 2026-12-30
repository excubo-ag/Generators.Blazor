using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Excubo.Generators.Blazor
{
    [Generator]
    public partial class RequiredParameterAnalyzer : IIncrementalGenerator
    {
        private static readonly DiagnosticDescriptor MissingRequiredParameter = new DiagnosticDescriptor(
            id: "BB0004",
            title: "Missing parameter assignment",
            messageFormat: "Component {0} requires assignment of parameter {1}",
            category: "Correctness",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "A parameter marked as required may not be omitted when using the component.");
        private static readonly DiagnosticDescriptor ParameterTooMuch = new DiagnosticDescriptor(
            id: "BB0008",
            title: "Unmatched parameter assignment",
            messageFormat: "Component {0} does not have a parameter called {1}",
            category: "Correctness",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "When a component does not define a parameter and also no CaptureUnmatched parameter, then using anything but the parameters will result in failure.");
        internal static readonly DiagnosticDescriptor FatalError = new DiagnosticDescriptor(
            id: "BB9999",
            title: "Fatal error",
            messageFormat: "{0} encountered an error while processing {1}. We know from context it has something to do with {2}. Please consider reporting this as an issue.",
            category: "Build",
            defaultSeverity: DiagnosticSeverity.Info,
            isEnabledByDefault: true,
            description: "No software is perfect...");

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
            try
            {
                AnalyzeRenderTreeMethod(semanticModel, diagnostics, method.Body.Statements, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                diagnostics.Add(new DiagnosticInfo(FatalError, null, nameof(RequiredParameterAnalyzer), "a method", e.StackTrace));
            }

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
            try
            {
                AnalyzeRenderTreeMethod(semanticModel, diagnostics, block.Statements, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                diagnostics.Add(new DiagnosticInfo(FatalError, null, nameof(RequiredParameterAnalyzer), "a lambda", e.StackTrace));
            }

            return diagnostics.Count == 0 ? EquatableArray<DiagnosticInfo>.Empty : diagnostics.ToEquatableArray();
        }

        private static void AnalyzeRenderTreeMethod(SemanticModel semanticModel, List<DiagnosticInfo> diagnostics, SyntaxList<StatementSyntax> statements, CancellationToken ct)
        {
            var currentComponents = new Stack<(SyntaxNode? SyntaxNode, INamedTypeSymbol? Symbol, Dictionary<string, InvocationExpressionSyntax>? AssignedParameters)>();
            AnalyzeStatements(semanticModel, diagnostics, statements, ref currentComponents, ct);
        }

        private static void AnalyzeStatements(
            SemanticModel semanticModel,
            List<DiagnosticInfo> diagnostics,
            SyntaxList<StatementSyntax> statements,
            ref Stack<(SyntaxNode? SyntaxNode, INamedTypeSymbol? Symbol, Dictionary<string, InvocationExpressionSyntax>? AssignedParameters)> currentComponents,
            CancellationToken ct)
        {
            foreach (var invocation in statements.SelectMany(static s => s.RecurseExpressions()).Select(static s => s.Expression).OfType<InvocationExpressionSyntax>())
            {
                ct.ThrowIfCancellationRequested();
                AnalyzeInvocation(semanticModel, diagnostics, invocation, ref currentComponents, ct);
            }
        }

        private static SemanticModel GetSemanticModel(SemanticModel rootModel, SyntaxTree targetTree)
        {
            return targetTree == rootModel.SyntaxTree ? rootModel : rootModel.Compilation.GetSemanticModel(targetTree);
        }

        private static void AnalyzeInvocation(
            SemanticModel semanticModel,
            List<DiagnosticInfo> diagnostics,
            InvocationExpressionSyntax invocation,
            ref Stack<(SyntaxNode? SyntaxNode, INamedTypeSymbol? Symbol, Dictionary<string, InvocationExpressionSyntax>? AssignedParameters)> currentComponents,
            CancellationToken ct)
        {
            if (invocation.Expression is MemberAccessExpressionSyntax maes)
            {
                var memberName = maes.Name.ToString();
                if (memberName.StartsWith("OpenComponent", StringComparison.Ordinal))
                {
                    if (maes.Name is GenericNameSyntax gns)
                    {
                        var typeArg = gns.TypeArgumentList.Arguments[0];
                        var comp = GetSemanticModel(semanticModel, typeArg.SyntaxTree).GetSymbolInfo(typeArg, ct);
                        if (comp.Symbol is INamedTypeSymbol compSymbol)
                        {
                            currentComponents.Push((invocation, compSymbol, new Dictionary<string, InvocationExpressionSyntax>()));
                        }
                        else
                        {
                            currentComponents.Push((null, null, null));
                        }
                    }
                    else
                    {
                        currentComponents.Push((null, null, null));
                    }
                }
                else if (memberName == "CloseComponent")
                {
                    try
                    {
                        var (node, component, assignedParameters) = currentComponents.Peek();
                        if (component is not null && assignedParameters is not null)
                        {
                            Func<IPropertySymbol, bool> parameterCondition = component.GetAttributes().Any(static a => a.AttributeClass is not null && (a.AttributeClass.Name == "ParametersAreRequiredByDefault" || a.AttributeClass.Name == "ParametersAreRequiredByDefaultAttribute"))
                                ? static _ => true
                                : static ps => ps.GetAttributes().Any(static a => a.AttributeClass is not null && (a.AttributeClass.Name == "Required" || a.AttributeClass.Name == "RequiredAttribute"));

                            var bases = component.GetTypeHierarchy().Where(t => !SymbolEqualityComparer.Default.Equals(t, component));
                            var members = component.GetMembers()
                                .Concat(bases.SelectMany(static t => t.GetMembers().Where(static m => m.DeclaredAccessibility != Accessibility.Private)))
                                .Distinct(SymbolEqualityComparer.Default);
                            var componentParams = members
                                .OfType<IPropertySymbol>()
                                .Where(static ps => ps.GetAttributes().Any(static a => a.AttributeClass is not null && (a.AttributeClass.Name == "Parameter" || a.AttributeClass.Name == "ParameterAttribute")))
                                .ToList();
                            var catchAllParameter = componentParams.FirstOrDefault(static p =>
                            {
                                var parameterAttr = p.GetAttributes().FirstOrDefault(static a => a.AttributeClass is not null && a.AttributeClass.Name.StartsWith("Parameter", StringComparison.Ordinal));
                                return parameterAttr is not null && parameterAttr.NamedArguments.Any(static n => n.Key == "CaptureUnmatchedValues" && n.Value.Value is bool v && v);
                            });

                            var missingParameters = componentParams
                                .Where(p => !SymbolEqualityComparer.Default.Equals(p, catchAllParameter))
                                .Where(parameterCondition)
                                .Select(static ps => ps.Name)
                                .Except(assignedParameters.Keys);

                            foreach (var missingParameter in missingParameters)
                            {
                                diagnostics.Add(new DiagnosticInfo(MissingRequiredParameter, node!.GetLocation(), component.Name, missingParameter));
                            }

                            if (catchAllParameter is null)
                            {
                                var validParamNames = new HashSet<string>(componentParams.Select(static ps => ps.Name));
                                foreach (var kv in assignedParameters)
                                {
                                    if (!validParamNames.Contains(kv.Key))
                                    {
                                        diagnostics.Add(new DiagnosticInfo(ParameterTooMuch, kv.Value.GetLocation(), component.Name, kv.Key));
                                    }
                                }
                            }
                        }

                        try
                        {
                            currentComponents.Pop();
                        }
                        catch (Exception)
                        {
                            diagnostics.Add(new DiagnosticInfo(FatalError, invocation.GetLocation(), nameof(RequiredParameterAnalyzer), invocation.ToString(), "stack peek for CloseComponent"));
                        }
                    }
                    catch (Exception)
                    {
                        diagnostics.Add(new DiagnosticInfo(FatalError, invocation.GetLocation(), nameof(RequiredParameterAnalyzer), invocation.ToString(), "stack pop for CloseComponent"));
                    }
                }
                else if (memberName.StartsWith("OpenElement", StringComparison.Ordinal))
                {
                    currentComponents.Push((null, null, null));
                }
                else if (memberName == "CloseElement")
                {
                    try
                    {
                        currentComponents.Pop();
                    }
                    catch (Exception)
                    {
                        diagnostics.Add(new DiagnosticInfo(FatalError, invocation.GetLocation(), nameof(RequiredParameterAnalyzer), invocation.ToString(), "stack pop for CloseElement"));
                    }
                }
                else if (memberName == "AddAttribute")
                {
                    try
                    {
                        var (_, component, assignedParameters) = currentComponents.Peek();
                        if (component is not null && assignedParameters is not null && invocation.ArgumentList.Arguments.Count >= 2)
                        {
                            var nameArgument = invocation.ArgumentList.Arguments[1];
                            if (nameArgument.Expression is LiteralExpressionSyntax les)
                            {
                                assignedParameters.Add(les.Token.ValueText, invocation);
                            }
                            else if (nameArgument.Expression is InvocationExpressionSyntax nameofIes)
                            {
                                var nameofOp = GetSemanticModel(semanticModel, nameofIes.SyntaxTree).GetOperation(nameofIes, ct);
                                var nameofResult = nameofOp?.ConstantValue.Value as string;
                                assignedParameters.Add(nameofResult!, invocation);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        diagnostics.Add(new DiagnosticInfo(FatalError, invocation.GetLocation(), nameof(RequiredParameterAnalyzer), invocation.ToString(), "stack peek for AddAttribute"));
                    }
                }
                else if (invocation.ArgumentList.Arguments.Any(static a => a.Expression is IdentifierNameSyntax ins && ins.Identifier.ValueText.Contains("builder")))
                {
                    var model = GetSemanticModel(semanticModel, invocation.SyntaxTree);
                    var calledMethod = model.GetSymbolInfo(invocation, ct);
                    if (calledMethod.Symbol is IMethodSymbol ims)
                    {
                        var syntaxReference = ims.DeclaringSyntaxReferences.FirstOrDefault();
                        if (syntaxReference?.GetSyntax(ct) is MethodDeclarationSyntax definition && definition.Body is not null)
                        {
                            AnalyzeStatements(semanticModel, diagnostics, definition.Body.Statements, ref currentComponents, ct);
                        }
                    }
                }
            }
        }
    }
}
