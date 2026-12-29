using Fuse.Ide.Hints;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Tests.Ide;

public class InlayHintProviderTests
{
    [Fact]
    public async Task Emits_var_type_lambda_parameter_and_non_obvious_argument_hints()
    {
        const string source = """
            using System;
            namespace Demo;

            public sealed class Calculator
            {
                public int Compute(int factor, bool rounded) => factor;

                public void Run()
                {
                    var total = Compute(7, true);
                    Func<int, int> doubler = x => x * 2;
                    _ = doubler(total);
                }
            }
            """;

        using var workspace = new AdhocWorkspace();
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        };
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var systemRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
        if (File.Exists(systemRuntime))
            refs.Add(MetadataReference.CreateFromFile(systemRuntime));

        var project = workspace.AddProject("Demo", LanguageNames.CSharp).AddMetadataReferences(refs);
        var doc = project.AddDocument("Calculator.cs", SourceText.From(source));

        var provider = new RoslynInlayHintProvider();
        var hints = await provider.GetHintsAsync(doc, startLine: 0, endLine: 20, TestContext.Current.CancellationToken);

        Assert.Contains(hints, h => h.Kind == 1 && h.Label == ": int");
        Assert.Contains(hints, h => h.Kind == 2 && h.Label == "factor:");
        Assert.Contains(hints, h => h.Kind == 2 && h.Label == "rounded:");
    }
}
