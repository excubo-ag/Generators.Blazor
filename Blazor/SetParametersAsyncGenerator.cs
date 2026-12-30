using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Excubo.Generators.Blazor
{
    [Generator]
    public partial class SetParametersAsyncGenerator : IIncrementalGenerator
    {
        private const string PositiveAttributeMetadataName = "Excubo.Generators.Blazor.GenerateSetParametersAsyncAttribute";
        private const string NegativeAttributeMetadataName = "Excubo.Generators.Blazor.DoNotGenerateSetParametersAsyncAttribute";

        private static readonly DiagnosticDescriptor ParameterNameConflict = new DiagnosticDescriptor(
            id: "BB0001",
            title: "Parameter name conflict",
            messageFormat: "Parameter names are case insensitive. {0} conflicts with {1}.",
            category: "Conflict",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Parameter names must be case insensitive to be usable in routes. Rename the parameter to not be in conflict with other parameters.");

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var components = context.SyntaxProvider
                .ForAttributeWithMetadataName(
                    fullyQualifiedMetadataName: PositiveAttributeMetadataName,
                    predicate: static (syntaxNode, _) => syntaxNode is ClassDeclarationSyntax classDecl && classDecl.Identifier.ValueText != "_Imports",
                    transform: static (ctx, ct) => TransformComponent(ctx, ct))
                .Where(static m => m is not null)
                .Select(static (m, _) => m!.Value);

            var headers = components.Select(static (m, _) => m.Header);
            context.RegisterSourceOutput(headers, static (spc, header) => GenerateOverrideSource(spc, header));

            var implementations = components.Select(static (m, _) => m.Implementation);
            context.RegisterSourceOutput(implementations, static (spc, impl) => GenerateImplementationSource(spc, impl));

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

        private static ComponentToGenerate? TransformComponent(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol || classSymbol.Name == "_Imports")
            {
                return null;
            }

            var compilation = ctx.SemanticModel.Compilation;
            var positiveAttributeSymbol = compilation.GetTypeByMetadataName(PositiveAttributeMetadataName);
            var negativeAttributeSymbol = compilation.GetTypeByMetadataName(NegativeAttributeMetadataName);
            if (positiveAttributeSymbol is null)
            {
                return null;
            }

            var attributes = classSymbol.GetAttributes();
            if (negativeAttributeSymbol is not null
                && attributes.Any(ad => SymbolEqualityComparer.Default.Equals(ad.AttributeClass, negativeAttributeSymbol)))
            {
                return null;
            }

            // Ensure partial classes with [GenerateSetParametersAsync] on multiple partial declarations only emit once.
            var firstPositiveAttr = attributes.FirstOrDefault(ad => SymbolEqualityComparer.Default.Equals(ad.AttributeClass, positiveAttributeSymbol));
            if (firstPositiveAttr?.ApplicationSyntaxReference is { } attrSyntaxRef)
            {
                if (attrSyntaxRef.SyntaxTree != ctx.TargetNode.SyntaxTree
                    || attrSyntaxRef.GetSyntax(ct).Parent?.Parent != ctx.TargetNode)
                {
                    return null;
                }
            }

            var forceExactMatch = attributes.Any(static a => a.NamedArguments.Any(static na => na.Key == "RequireExactMatch" && na.Value.Value is bool v && v));
            var namespaceName = classSymbol.ContainingNamespace.ToDisplayString();
            var className = classSymbol.Name;
            var typeParameters = string.Join(", ", classSymbol.TypeArguments.Select(static t => t.Name));
            typeParameters = string.IsNullOrEmpty(typeParameters) ? typeParameters : "<" + typeParameters + ">";
            var displayName = classSymbol.ToDisplayString();

            var bases = classSymbol.GetTypeHierarchy().Where(t => !SymbolEqualityComparer.Default.Equals(t, classSymbol));
            var members = classSymbol.GetMembers()
                .Concat(bases.SelectMany(static t => t.GetMembers().Where(static m => m.DeclaredAccessibility != Accessibility.Private)))
                .Distinct(SymbolEqualityComparer.Default);

            var parameterSymbols = members
                .OfType<IPropertySymbol>()
                .Where(static ps => !ps.IsReadOnly)
                .Where(static ps => ps.GetAttributes().Any(static a =>
                    a.AttributeClass is not null && (
                        a.AttributeClass.Name == "Parameter"
                        || a.AttributeClass.Name == "ParameterAttribute"
                        || a.AttributeClass.Name == "CascadingParameter"
                        || a.AttributeClass.Name == "CascadingParameterAttribute")))
                .ToList();

            ct.ThrowIfCancellationRequested();

            var diagnosticList = new List<DiagnosticInfo>();
            var nameConflicts = parameterSymbols
                .GroupBy(static ps => ps.Name.ToLowerInvariant())
                .Where(static g => g.Count() > 1);
            foreach (var conflict in nameConflicts)
            {
                var conflictingParameters = conflict.ToList();
                foreach (var parameter in conflictingParameters)
                {
                    var thisName = parameter.Name;
                    var conflictingName = conflictingParameters.Select(static p => p.Name).FirstOrDefault(n => n != thisName);
                    foreach (var location in parameter.Locations)
                    {
                        diagnosticList.Add(new DiagnosticInfo(ParameterNameConflict, location, thisName, conflictingName));
                    }
                }
            }

            var catchAllParameter = parameterSymbols.FirstOrDefault(static p =>
            {
                var parameterAttr = p.GetAttributes().FirstOrDefault(static a => a.AttributeClass is not null && a.AttributeClass.Name.StartsWith("Parameter", StringComparison.Ordinal));
                return parameterAttr is not null && parameterAttr.NamedArguments.Any(static n => n.Key == "CaptureUnmatchedValues" && n.Value.Value is bool v && v);
            });

            var regularParameters = parameterSymbols
                .Where(p => !SymbolEqualityComparer.Default.Equals(p, catchAllParameter))
                .Select(static p => new ParameterModel(p.Name, p.Type.ToDisplayString()))
                .ToEquatableArray();

            var header = new ComponentHeaderModel(displayName, namespaceName, className, typeParameters);
            var implementation = new ComponentImplementationModel(
                displayName,
                namespaceName,
                className,
                typeParameters,
                forceExactMatch,
                regularParameters,
                catchAllParameter?.Name);

            return new ComponentToGenerate(header, implementation, diagnosticList.ToEquatableArray());
        }

        private static void GenerateOverrideSource(SourceProductionContext context, ComponentHeaderModel header)
        {
            // https://github.com/dotnet/AspNetCore.Docs/blob/1e199f340780f407a685695e6c4d953f173fa891/aspnetcore/blazor/webassembly-performance-best-practices.md#implement-setparametersasync-manually
            context.AddCode(header.DisplayName + "_override.cs", $@"
using Microsoft.AspNetCore.Components;
using System.Threading.Tasks;

#pragma warning disable CS0162
#pragma warning disable CS8632
namespace {header.NamespaceName}
{{
    public partial class {header.ClassName}{header.TypeParameters}
    {{
        public override Task SetParametersAsync(ParameterView parameters)
        {{
            foreach (var parameter in parameters)
            {{
                BlazorImplementation__WriteSingleParameter(parameter.Name, parameter.Value);
            }}

            // Run the normal lifecycle methods, but without assigning parameters again
            return base.SetParametersAsync(ParameterView.Empty);
        }}
    }}
}}
#pragma warning restore CS8632
#pragma warning restore CS0162
");
        }

        private static void GenerateImplementationSource(SourceProductionContext context, ComponentImplementationModel model)
        {
            var lowerCaseMatchCases = model.Parameters.Select(static p => $"case \"{p.Name.ToLowerInvariant()}\": this.{p.Name} = ({p.TypeDisplayString}) value; break;");
            var lowerCaseMatchDefault = model.CatchAllParameterName is null
                ? @"default: throw new ArgumentException($""Unknown parameter: {name}"");"
                : $@"
default:
{{
    this.{model.CatchAllParameterName} ??= new System.Collections.Generic.Dictionary<string, object>();
    var writable_dict = this.{model.CatchAllParameterName} as System.Collections.Generic.Dictionary<string, object>;
    if (!writable_dict.ContainsKey(name))
    {{
        writable_dict.Add(name, value);
    }}
    else
    {{
        writable_dict[name] = value;
    }}
    break;
}}";

            var exactMatchCases = model.Parameters.Select(static p => $"case \"{p.Name}\": this.{p.Name} = ({p.TypeDisplayString}) value; break;");
            string exactMatchDefault;
            if (model.ForceExactMatch)
            {
                if (model.CatchAllParameterName is null)
                {
                    exactMatchDefault = @"default: { throw new ArgumentException($""Unknown parameter: {name}""); }";
                }
                else
                {
                    exactMatchDefault = $@"
default:
{{
    this.{model.CatchAllParameterName} ??= new System.Collections.Generic.Dictionary<string, object>();
    var writable_dict = this.{model.CatchAllParameterName} as System.Collections.Generic.Dictionary<string, object>;
    if (!writable_dict.ContainsKey(name))
    {{
        writable_dict.Add(name, value);
    }}
    else
    {{
        writable_dict[name] = value;
    }}
    break;
}}";
                }
            }
            else
            {
                exactMatchDefault = $@"
default:
{{
    switch (name.ToLowerInvariant())
    {{
        {string.Join("\n", lowerCaseMatchCases)}
        {lowerCaseMatchDefault}
    }}
    break;
}}
";
            }

            context.AddCode(model.DisplayName + "_implementation.cs", $@"
using System;

#pragma warning disable CS0162
#pragma warning disable CS8632
namespace {model.NamespaceName}
{{
    public partial class {model.ClassName}{model.TypeParameters}
    {{
        private void BlazorImplementation__WriteSingleParameter(string name, object value)
        {{
            switch (name)
            {{
                {string.Join("\n", exactMatchCases)}
                {exactMatchDefault}
            }}
        }}
    }}
}}
#pragma warning restore CS8632
#pragma warning restore CS0162");
        }

        private readonly record struct ParameterModel(string Name, string TypeDisplayString);

        private readonly record struct ComponentHeaderModel(
            string DisplayName,
            string NamespaceName,
            string ClassName,
            string TypeParameters);

        private readonly record struct ComponentImplementationModel(
            string DisplayName,
            string NamespaceName,
            string ClassName,
            string TypeParameters,
            bool ForceExactMatch,
            EquatableArray<ParameterModel> Parameters,
            string? CatchAllParameterName);

        private readonly record struct ComponentToGenerate(
            ComponentHeaderModel Header,
            ComponentImplementationModel Implementation,
            EquatableArray<DiagnosticInfo> Diagnostics);
    }
}
