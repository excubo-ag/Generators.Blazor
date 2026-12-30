using Excubo.Generators.Blazor;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace Tests_Blazor
{
    public class IncrementalCachingTests
    {
        private static MetadataReference[] DefaultReferences => new[]
        {
            MetadataReference.CreateFromFile(typeof(Binder).GetTypeInfo().Assembly.Location),
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ValueTask).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IAsyncEnumerable<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ConcurrentBag<>).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("netstandard").Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(Microsoft.AspNetCore.Components.RenderFragment).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Microsoft.AspNetCore.Components.Web.MouseEventArgs).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(GenerateSetParametersAsyncAttribute).Assembly.Location)
        };

        private static GeneratorDriver CreateTrackingDriver<TGenerator>()
            where TGenerator : IIncrementalGenerator, new()
        {
            return CSharpGeneratorDriver.Create(
                generators: new[] { new TGenerator().AsSourceGenerator() },
                driverOptions: new GeneratorDriverOptions(
                    disabledOutputs: IncrementalGeneratorOutputKind.None,
                    trackIncrementalGeneratorSteps: true));
        }

        [Fact]
        public void SetParametersAsync_CachesOutputs_WhenMethodBodyOrUnrelatedFileChanges()
        {
            var componentTree1 = CSharpSyntaxTree.ParseText(@"
using Excubo.Generators.Blazor;
using Microsoft.AspNetCore.Components;

namespace IncrementalTest
{
    [GenerateSetParametersAsync]
    public partial class ComponentA : ComponentBase
    {
        [Parameter] public string Title { get; set; } = ""hello"";
        private int Compute() => 1;
    }
}");
            var otherTree1 = CSharpSyntaxTree.ParseText(@"
namespace IncrementalTest
{
    public class Helper
    {
        public static int Value => 42;
    }
}");
            var compilation1 = CSharpCompilation.Create(
                "compilation",
                new[] { componentTree1, otherTree1 },
                DefaultReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var driver = CreateTrackingDriver<SetParametersAsyncGenerator>();
            driver = driver.RunGenerators(compilation1);

            var firstRun = driver.GetRunResult().Results.Single();
            firstRun.GeneratedSources.Should().HaveCount(2);

            // Edit 1: Modify unrelated file -> all output steps must be Cached or Unchanged.
            var otherTree2 = CSharpSyntaxTree.ParseText(@"
namespace IncrementalTest
{
    public class Helper
    {
        public static int Value => 99;
    }
}");
            var compilation2 = compilation1.ReplaceSyntaxTree(otherTree1, otherTree2);
            driver = driver.RunGenerators(compilation2);

            var secondRunOutputs = driver.GetRunResult().Results.Single()
                .TrackedOutputSteps.Values
                .SelectMany(static steps => steps)
                .SelectMany(static step => step.Outputs)
                .ToList();
            secondRunOutputs.Should().NotBeEmpty();
            secondRunOutputs.Should().OnlyContain(static o =>
                o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);

            // Edit 2: Modify method body inside ComponentA without changing parameters -> all output steps must still be Cached or Unchanged.
            var componentTree2 = CSharpSyntaxTree.ParseText(@"
using Excubo.Generators.Blazor;
using Microsoft.AspNetCore.Components;

namespace IncrementalTest
{
    [GenerateSetParametersAsync]
    public partial class ComponentA : ComponentBase
    {
        [Parameter] public string Title { get; set; } = ""world"";
        private int Compute() => 12345;
    }
}");
            var compilation3 = compilation2.ReplaceSyntaxTree(componentTree1, componentTree2);
            driver = driver.RunGenerators(compilation3);

            var thirdRunOutputs = driver.GetRunResult().Results.Single()
                .TrackedOutputSteps.Values
                .SelectMany(static steps => steps)
                .SelectMany(static step => step.Outputs)
                .ToList();
            thirdRunOutputs.Should().NotBeEmpty();
            thirdRunOutputs.Should().OnlyContain(static o =>
                o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);

            // Edit 3: Add a new [Parameter] to ComponentA -> _override.cs remains Cached/Unchanged while _implementation.cs is Modified!
            var componentTree3 = CSharpSyntaxTree.ParseText(@"
using Excubo.Generators.Blazor;
using Microsoft.AspNetCore.Components;

namespace IncrementalTest
{
    [GenerateSetParametersAsync]
    public partial class ComponentA : ComponentBase
    {
        [Parameter] public string Title { get; set; } = ""world"";
        [Parameter] public int Count { get; set; }
        private int Compute() => 12345;
    }
}");
            var compilation4 = compilation3.ReplaceSyntaxTree(componentTree2, componentTree3);
            driver = driver.RunGenerators(compilation4);

            var fourthRunOutputs = driver.GetRunResult().Results.Single()
                .TrackedOutputSteps.Values
                .SelectMany(static steps => steps)
                .SelectMany(static step => step.Outputs)
                .ToList();
            fourthRunOutputs.Should().Contain(static o => o.Reason == IncrementalStepRunReason.Cached);
            fourthRunOutputs.Should().Contain(static o => o.Reason == IncrementalStepRunReason.Modified);
        }

        [Fact]
        public void EventParameterGenerator_CachesParametersSource_WhenOnlyBuildRenderTreeChanges()
        {
            var tree1 = CSharpSyntaxTree.ParseText(@"
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Excubo.Generators.Blazor.ExperimentalDoNotUseYet;

namespace IncrementalEvents
{
    [GenerateEvents(Error.onerror)]
    public partial class Component : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder __builder)
        {
            __builder.OpenElement(0, ""div"");
            __builder.AddAttribute(1, ""onerror"", EventCallback.Factory.Create<ErrorEventArgs>(this, onerror));
            __builder.AddEventStopPropagationAttribute(2, ""onerror"", onerrorStopPropagation);
            __builder.AddEventPreventDefaultAttribute(3, ""onerror"", onerrorPreventDefault);
            __builder.CloseElement();
        }
    }
}");
            var compilation1 = CSharpCompilation.Create(
                "compilation",
                new[] { tree1 },
                DefaultReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var driver = CreateTrackingDriver<EventParameterGenerator>();
            driver = driver.RunGenerators(compilation1);
            driver.GetRunResult().Results.Single().GeneratedSources.Should().ContainSingle();

            // Modify element tag inside BuildRenderTree without changing event attributes -> output cached!
            var tree2 = CSharpSyntaxTree.ParseText(@"
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Excubo.Generators.Blazor.ExperimentalDoNotUseYet;

namespace IncrementalEvents
{
    [GenerateEvents(Error.onerror)]
    public partial class Component : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder __builder)
        {
            __builder.OpenElement(0, ""span"");
            __builder.AddAttribute(1, ""onerror"", EventCallback.Factory.Create<ErrorEventArgs>(this, onerror));
            __builder.AddEventStopPropagationAttribute(2, ""onerror"", onerrorStopPropagation);
            __builder.AddEventPreventDefaultAttribute(3, ""onerror"", onerrorPreventDefault);
            __builder.CloseElement();
        }
    }
}");
            var compilation2 = compilation1.ReplaceSyntaxTree(tree1, tree2);
            driver = driver.RunGenerators(compilation2);

            var secondRunOutputs = driver.GetRunResult().Results.Single()
                .TrackedOutputSteps.Values
                .SelectMany(static steps => steps)
                .SelectMany(static step => step.Outputs)
                .ToList();
            secondRunOutputs.Should().NotBeEmpty();
            secondRunOutputs.Should().OnlyContain(static o =>
                o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
        }
    }
}
