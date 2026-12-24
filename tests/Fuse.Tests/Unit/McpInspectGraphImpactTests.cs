using System.Text.Json;
using Fuse.Mcp;
using Fuse.Tests.Fixtures;
using ModelContextProtocol.Protocol;
namespace Fuse.Tests.Unit;

/// <summary>
///     The <c>graph</c> and <c>impact</c> modes of <c>fuse_inspect</c>, and its <c>callers</c> and <c>kind</c>
///     arguments in <c>refs</c> mode, forwarded to the <c>fuse graph</c>, <c>fuse impact</c> and <c>fuse refs</c>
///     commands. The refusals prove the arguments reach the command, without an engine for the answer.
/// </summary>
public class McpInspectGraphImpactTests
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

    private static ModelContextProtocol.Protocol.Tool Inspect() =>
        Assert.Single(McpCommand.Tools, tool => tool.Name == "fuse_inspect");

    private static string[] Modes()
    {
        var schema = Inspect().InputSchema.GetProperty("properties").GetProperty("mode");
        return [.. schema.GetProperty("enum").EnumerateArray().Select(entry => entry.GetString() ?? "")];
    }

    [Fact]
    public void Inspect_offers_graph_and_impact_and_the_refs_callers_and_kind_arguments()
    {
        var tool = Inspect();

        Assert.Equal(["outline", "find", "refs", "path", "graph", "impact", "brief", "partition"], Modes());
        var properties = tool.InputSchema.GetProperty("properties");
        Assert.Equal("boolean", properties.GetProperty("callers").GetProperty("type").GetString());
        Assert.Equal("integer", properties.GetProperty("depth").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("kind").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("from").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("to").GetProperty("type").GetString());
        Assert.Equal("boolean", properties.GetProperty("all").GetProperty("type").GetString());
        Assert.Equal("array", properties.GetProperty("assets").GetProperty("type").GetString());
        Assert.Contains("graph", tool.Description, StringComparison.Ordinal);
        Assert.Contains("impact", tool.Description, StringComparison.Ordinal);
        Assert.Contains("path", tool.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"mode":"impact"}""", "fuse: impact takes paths, an array of the files, directories, or glob patterns to report the impact of")]
    [InlineData("""{"mode":"impact","paths":[]}""", "fuse: impact takes paths, an array of the files, directories, or glob patterns to report the impact of")]
    [InlineData("""{"mode":"impact","paths":"Lib"}""", "fuse: paths takes an array of files, directories, or glob patterns")]
    [InlineData("""{"mode":"impact","paths":[""]}""", "fuse: a path named in the impact is empty; name each path by its path")]
    public async Task Impact_with_arguments_the_command_cannot_read_is_refused(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{"mode":"refs"}""", "fuse: refs takes --at <path:line:col> or --symbol <qualified-name>; give one to name the symbol")]
    [InlineData("""{"mode":"refs","symbol":"Lib.Calc","callers":true,"kind":"call"}""", "fuse: refs takes --callers or --kind, not both; --callers already asks for the call kind")]
    [InlineData("""{"mode":"refs","symbol":"Lib.Calc","kind":""}""", "fuse: --kind takes a reference kind such as call, read, write, type, base, attribute, using, or cref")]
    public async Task Refs_forwards_callers_and_kind_to_the_command(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{"mode":"refs","symbol":"Lib.Calc","callers":"yes"}""", "fuse: callers takes true or false")]
    [InlineData("""{"mode":"refs","symbol":"Lib.Calc","kind":5}""", "fuse: kind takes a reference kind such as call, read, write, type, base, attribute, using, or cref")]
    public async Task Refs_refuses_a_callers_or_kind_of_another_type(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{"mode":"path"}""", "fuse: path takes <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>] [--kinds <list>] [--json]")]
    [InlineData("""{"mode":"path","from":"A","to":"B","max_depth":20}""", "fuse: --max-depth takes a count of 1 to 16, not '20'")]
    [InlineData("""{"mode":"find","query":"Foo","assets":["badkind"]}""", "fuse: --assets does not recognize 'badkind'; use ts, svelte, frontend, yaml, specs, markdown, docs, or sql\nusage: fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]")]
    public async Task Path_and_find_asset_options_are_forwarded_and_validated(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }
}
