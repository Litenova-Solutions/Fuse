using System.Text.Json;
using Fuse.Mcp;
using Fuse.Tests.Fixtures;
using ModelContextProtocol.Protocol;
namespace Fuse.Tests.Unit;

/// <summary>
///     A <c>fuse_check</c> call that names a file by an empty string, a string that is not a path, or something that is not
///     a string is an argument Fuse cannot check, so it is refused as an error with the message that names it, before any
///     engine starts. A call that names no known tool is refused with the five tools.
/// </summary>
public class McpCommandTests
{
    private static CallToolRequestParams Request(string name, string arguments)
    {
        using var document = JsonDocument.Parse(arguments);
        return new CallToolRequestParams
        {
            Name = name,
            Arguments = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
    }

    private static string TextOf(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    [Theory]
    [InlineData("""[""]""", "fuse: a file named in the check is empty; name each file by its path")]
    [InlineData("""["Lib/Calc.cs", "  "]""", "fuse: a file named in the check is empty; name each file by its path")]
    [InlineData("""[42]""", "fuse: a file named in the check is empty; name each file by its path")]
    [InlineData("""["Lib/Ca\u0000lc.cs"]""", "fuse: \"Lib/Ca\0lc.cs\" named in the check is not a valid path")]
    public async Task A_check_naming_a_file_that_is_not_a_path_is_an_error(string files, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        using var document = JsonDocument.Parse(files);
        var request = new CallToolRequestParams { Name = "fuse_check", Arguments = new Dictionary<string, JsonElement> { ["files"] = document.RootElement.Clone() } };

        var result = await McpCommand.CallAsync(request, repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task An_unknown_tool_names_the_twelve_tools()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_lint", "{}"), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "fuse: unknown tool fuse_lint; the tools are fuse_check, fuse_inspect, fuse_refactor_preview, fuse_status, fuse_judge, fuse_plan, fuse_test, fuse_build, fuse_refactor_apply, fuse_session, fuse_gate and fuse_swarm",
            TextOf(result));
    }

    [Theory]
    [InlineData("""{}""", "fuse: mode takes \"outline\", \"find\", \"refs\", \"path\", \"graph\", \"impact\", \"brief\" or \"partition\"; give one to choose what fuse_inspect reads")]
    [InlineData("""{"mode":"watch"}""", "fuse: mode takes \"outline\", \"find\", \"refs\", \"path\", \"graph\", \"impact\", \"brief\" or \"partition\", not \"watch\"")]
    public async Task An_inspect_call_without_a_known_mode_is_an_error(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{}""", "fuse: operation takes \"rename\", \"move\", \"adjust_namespaces\", \"fix_usings\", \"batch\" or \"autofix\"; give one to choose what fuse_refactor_preview plans")]
    [InlineData("""{"operation":"split"}""", "fuse: operation takes \"rename\", \"move\", \"adjust_namespaces\", \"fix_usings\", \"batch\" or \"autofix\", not \"split\"")]
    public async Task A_refactor_call_without_a_known_operation_is_an_error(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_refactor_preview", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }
}
