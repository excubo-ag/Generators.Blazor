using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Excubo.Generators.Blazor
{
    [Generator]
    public partial class EventParameterGenerator : IIncrementalGenerator
    {
        private const string GenerateEventsAttributeMetadataName = "Excubo.Generators.Blazor.ExperimentalDoNotUseYet.GenerateEventsAttribute";

        private static readonly DiagnosticDescriptor EventNotUsed = new DiagnosticDescriptor(
            id: "BB0002",
            title: "Event parameter not used",
            messageFormat: "Event {0} is a parameter, but is not used in markup",
            category: "Missing",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Event parameter is generated but never used in BuildRenderTree.");
        private static readonly DiagnosticDescriptor EventStopPropagationNotUsed = new DiagnosticDescriptor(
            id: "BB0006",
            title: "EventStopPropagation parameter not used",
            messageFormat: "{0}StopPropagation is a parameter for an event, but is not used in markup",
            category: "Missing",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "EventStopPropagation parameter is generated but never used in BuildRenderTree.");
        private static readonly DiagnosticDescriptor EventPreventDefaultNotUsed = new DiagnosticDescriptor(
            id: "BB0007",
            title: "EventPreventDefault parameter not used",
            messageFormat: "{0}PreventDefault is a parameter for an event, but is not used in markup",
            category: "Missing",
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "EventPreventDefault parameter is generated but never used in BuildRenderTree.");

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var components = context.SyntaxProvider
                .ForAttributeWithMetadataName(
                    fullyQualifiedMetadataName: GenerateEventsAttributeMetadataName,
                    predicate: static (syntaxNode, _) => syntaxNode is ClassDeclarationSyntax classDecl && classDecl.Identifier.ValueText != "_Imports",
                    transform: static (ctx, ct) => TransformComponent(ctx, ct))
                .Where(static m => m is not null)
                .Select(static (m, _) => m!.Value);

            var parametersToGenerate = components.Select(static (m, _) => m.ParametersModel);
            context.RegisterSourceOutput(parametersToGenerate, static (spc, model) => GenerateParametersSource(spc, model));

            var diagnostics = components
                .Select(static (m, _) => m.Diagnostics)
                .Where(static d => !d.IsEmpty);
            context.RegisterSourceOutput(diagnostics, static (spc, diags) =>
            {
                foreach (var diag in diags)
                {
                    spc.ReportDiagnostic(diag.ToDiagnostic());
                }
            });
        }

        private static EventComponentToGenerate? TransformComponent(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol || classSymbol.Name == "_Imports")
            {
                return null;
            }

            var positiveAttributeSymbol = ctx.SemanticModel.Compilation.GetTypeByMetadataName(GenerateEventsAttributeMetadataName);
            if (positiveAttributeSymbol is null)
            {
                return null;
            }

            var attributes = classSymbol.GetAttributes();
            var firstPositiveAttr = attributes.FirstOrDefault(ad => SymbolEqualityComparer.Default.Equals(ad.AttributeClass, positiveAttributeSymbol));
            if (firstPositiveAttr?.ApplicationSyntaxReference is { } attrSyntaxRef)
            {
                if (attrSyntaxRef.SyntaxTree != ctx.TargetNode.SyntaxTree
                    || attrSyntaxRef.GetSyntax(ct).Parent?.Parent != ctx.TargetNode)
                {
                    return null;
                }
            }

            var namespaceName = classSymbol.ContainingNamespace.ToDisplayString();
            var className = classSymbol.Name;
            var typeParameters = string.Join(", ", classSymbol.TypeArguments.Select(static t => t.Name));
            typeParameters = string.IsNullOrEmpty(typeParameters) ? typeParameters : "<" + typeParameters + ">";
            var displayName = classSymbol.ToDisplayString();

            var attrs = attributes
                .Where(static a => a.AttributeClass is not null && (a.AttributeClass.Name == "GenerateEvents" || a.AttributeClass.Name == "GenerateEventsAttribute"))
                .ToList();

            var allParameters = new List<string>();
            var eventNames = new List<string>();
            foreach (var eventAttribute in attrs)
            {
                if (eventAttribute.ConstructorArguments.IsEmpty)
                {
                    continue;
                }

                var arg = eventAttribute.ConstructorArguments[0];
                if (arg.Value is int value && arg.Type is ITypeSymbol category)
                {
                    foreach (var (code, name) in GetParameters(category, value))
                    {
                        allParameters.Add(code);
                        eventNames.Add(name);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();

            var usedEventNames = new List<string>();
            var usedEventNamesStop = new List<string>();
            var usedEventNamesPrevent = new List<string>();

            var buildRenderTreeMethod = classSymbol.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(static m => m.Name == "BuildRenderTree");
            var methodSyntaxRef = buildRenderTreeMethod?.DeclaringSyntaxReferences.FirstOrDefault();
            var buildRenderTreeMethodBody = (methodSyntaxRef?.GetSyntax(ct) as MethodDeclarationSyntax)?.Body;
            if (buildRenderTreeMethodBody is not null)
            {
                foreach (var statement in buildRenderTreeMethodBody.Statements.OfType<ExpressionStatementSyntax>())
                {
                    if (statement.Expression is InvocationExpressionSyntax ies && ies.Expression is MemberAccessExpressionSyntax maes)
                    {
                        var memberName = maes.Name.ToString();
                        if (memberName == "AddAttribute")
                        {
                            if (ies.ArgumentList.Arguments.Count > 1 && ies.ArgumentList.Arguments[1].Expression is LiteralExpressionSyntax les)
                            {
                                usedEventNames.Add(les.Token.ValueText);
                            }
                        }
                        else if (memberName == "AddEventStopPropagationAttribute")
                        {
                            if (ies.ArgumentList.Arguments.Count > 2 && ies.ArgumentList.Arguments[2].Expression is IdentifierNameSyntax ins)
                            {
                                usedEventNamesStop.Add(ins.Identifier.ValueText.Replace("StopPropagation", ""));
                            }
                        }
                        else if (memberName == "AddEventPreventDefaultAttribute")
                        {
                            if (ies.ArgumentList.Arguments.Count > 2 && ies.ArgumentList.Arguments[2].Expression is IdentifierNameSyntax ins)
                            {
                                usedEventNamesPrevent.Add(ins.Identifier.ValueText.Replace("PreventDefault", ""));
                            }
                        }
                    }
                }
            }

            var location = classSymbol.Locations.FirstOrDefault();
            var diagnostics = new List<DiagnosticInfo>();
            foreach (var name in eventNames.Except(usedEventNames))
            {
                diagnostics.Add(new DiagnosticInfo(EventNotUsed, location, name));
            }
            foreach (var name in eventNames.Except(usedEventNamesStop))
            {
                diagnostics.Add(new DiagnosticInfo(EventStopPropagationNotUsed, location, name));
            }
            foreach (var name in eventNames.Except(usedEventNamesPrevent))
            {
                diagnostics.Add(new DiagnosticInfo(EventPreventDefaultNotUsed, location, name));
            }

            var parametersModel = new EventParametersModel(
                displayName,
                namespaceName,
                className,
                typeParameters,
                allParameters.ToEquatableArray());

            return new EventComponentToGenerate(parametersModel, diagnostics.ToEquatableArray());
        }

        private static void GenerateParametersSource(SourceProductionContext context, EventParametersModel model)
        {
            context.AddCode(model.DisplayName + "_parameters.cs", $@"
using Microsoft.AspNetCore.Components;
using System.Threading.Tasks;

namespace {model.NamespaceName}
{{
    public partial class {model.ClassName}{model.TypeParameters}
    {{
        {string.Join("\n", model.AllParameters)}
    }}
}}");
        }

        private static string GetParameter(ITypeSymbol category, string eventName)
        {
            var argsType = category.Name switch
            {
                "Clipboard" => eventName switch
                {
                    "onbeforecut" => "System.EventArgs",
                    "onbeforecopy" => "System.EventArgs",
                    "onbeforepaste" => "System.EventArgs",
                    _ => "Microsoft.AspNetCore.Components.Web.ClipboardEventArgs",
                },
                "Drag" => "Microsoft.AspNetCore.Components.Web.DragEventArgs",
                "Error" => "Microsoft.AspNetCore.Components.Web.ErrorEventArgs",
                "Focus" => "Microsoft.AspNetCore.Components.Web.FocusEventArgs",
                "Input" => eventName switch
                {
                    "oninvalid" => "System.EventArgs",
                    "onreset" => "System.EventArgs",
                    "onselect" => "System.EventArgs",
                    "onselectionchange" => "System.EventArgs",
                    "onselectstart" => "System.EventArgs",
                    "onsubmit" => "System.EventArgs",
                    _ => "Microsoft.AspNetCore.Components.ChangeEventArgs",
                },
                "Keyboard" => "Microsoft.AspNetCore.Components.Web.KeyboardEventArgs",
                "Mouse" => "Microsoft.AspNetCore.Components.Web.MouseEventArgs",
                "Pointer" => "Microsoft.AspNetCore.Components.Web.PointerEventArgs",
                "Wheel" => "Microsoft.AspNetCore.Components.Web.WheelEventArgs",
                "Progress" => "Microsoft.AspNetCore.Components.Web.ProgressEventArgs",
                "Touch" => "Microsoft.AspNetCore.Components.Web.TouchEventArgs",
                _ => "System.EventArgs"
            };
            var callback = $"[Parameter] public EventCallback<{argsType}> {eventName} {{ get; set; }}";
            var stopPropagation = $"[Parameter] public bool {eventName}StopPropagation {{ get; set; }}";
            var preventDefault = $"[Parameter] public bool {eventName}PreventDefault {{ get; set; }}";
            return $"{callback} {stopPropagation} {preventDefault}";
        }

        private static IEnumerable<(string Code, string Name)> GetParameters(ITypeSymbol category, int values)
        {
            if (values == -1)
            {
                foreach (var enumValue in category.GetMembers().OfType<IFieldSymbol>())
                {
                    if (enumValue.Name == "all")
                    {
                        continue;
                    }

                    yield return (GetParameter(category, enumValue.Name), enumValue.Name);
                }
            }
            else
            {
                foreach (var enumValue in category.GetMembers().OfType<IFieldSymbol>())
                {
                    if (enumValue.ConstantValue is not int constantValue)
                    {
                        continue;
                    }

                    var name = enumValue.Name;
                    if ((values & constantValue) == constantValue)
                    {
                        yield return (GetParameter(category, name), name);
                    }
                }
            }
        }

        private readonly record struct EventParametersModel(
            string DisplayName,
            string NamespaceName,
            string ClassName,
            string TypeParameters,
            EquatableArray<string> AllParameters);

        private readonly record struct EventComponentToGenerate(
            EventParametersModel ParametersModel,
            EquatableArray<DiagnosticInfo> Diagnostics);
    }
}
