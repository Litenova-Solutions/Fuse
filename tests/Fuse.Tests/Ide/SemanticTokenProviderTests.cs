using Fuse.Ide.Tokens;
using Fuse.Protocol.Lsp.Payloads;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Tests.Ide;

public class SemanticTokenProviderTests
{
    [Fact]
    public async Task Emits_valid_delta_encoded_semantic_tokens_for_full_and_ranged_queries()
    {
        const string source = """
            namespace Demo;

            public interface IGreeter
            {
                string Greet(string name);
            }

            public sealed class Greeter : IGreeter
            {
                public static readonly string Prefix = "Hi ";
                public string Greet(string name) => Prefix + name;
            }
            """;

        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Demo", LanguageNames.CSharp)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        var doc = project.AddDocument("Greeter.cs", SourceText.From(source));

        var provider = new RoslynSemanticTokenProvider();
        var full = await provider.GetTokensAsync(doc, startLine: null, endLine: null, TestContext.Current.CancellationToken);
        Assert.NotEmpty(full);
        Assert.Equal(0, full.Length % 5);

        var line = 0;
        var foundInterface = false;
        var foundClass = false;
        var foundStaticModifier = false;
        var interfaceIndex = Array.IndexOf(LspSemanticTokenLegend.TokenTypes, "interface");
        var classIndex = Array.IndexOf(LspSemanticTokenLegend.TokenTypes, "class");

        for (var i = 0; i < full.Length; i += 5)
        {
            var deltaLine = full[i];
            var deltaStart = full[i + 1];
            var length = full[i + 2];
            var tokenType = full[i + 3];
            var modifiers = full[i + 4];

            Assert.True(deltaLine >= 0);
            Assert.True(deltaStart >= 0);
            Assert.True(length > 0);
            Assert.InRange(tokenType, 0, LspSemanticTokenLegend.TokenTypes.Length - 1);

            line += deltaLine;
            if (tokenType == interfaceIndex)
                foundInterface = true;
            if (tokenType == classIndex)
                foundClass = true;
            if ((modifiers & (1 << 3)) != 0)
                foundStaticModifier = true;
        }

        Assert.True(foundInterface, "Expected an interface semantic token.");
        Assert.True(foundClass, "Expected a class semantic token.");
        Assert.True(foundStaticModifier, "Expected static modifier on Prefix.");

        var ranged = await provider.GetTokensAsync(doc, startLine: 0, endLine: 4, TestContext.Current.CancellationToken);
        Assert.NotEmpty(ranged);
        Assert.True(ranged.Length < full.Length);
    }
}
