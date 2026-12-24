using System.Text.Json;
using Fuse.Harnesses.Adapters;
using Fuse.Harnesses.Setup;
using Fuse.Mcp;
using Fuse.Tests.Fixtures;
using ModelContextProtocol.Protocol;
namespace Fuse.Tests.Unit;

/// <summary>The swarm tools over MCP: <c>brief</c> and <c>partition</c> modes of <c>fuse_inspect</c>, the <c>autofix</c> operation of <c>fuse_refactor_preview</c>, their schemas, and the harness guidance that names them.</summary>
public class McpSwarmToolsTests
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

    private static string[] EnumOf(ModelContextProtocol.Protocol.Tool tool, string property)
    {
        var schema = tool.InputSchema.GetProperty("properties").GetProperty(property);
        return [.. schema.GetProperty("enum").EnumerateArray().Select(e => e.GetString() ?? "")];
    }

    [Fact]
    public void Inspect_modes_name_brief_and_partition_with_budget_and_workers()
    {
        var tool = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_inspect");

        Assert.Equal(["outline", "find", "refs", "path", "graph", "impact", "brief", "partition"], EnumOf(tool, "mode"));
        var properties = tool.InputSchema.GetProperty("properties");
        Assert.True(properties.TryGetProperty("budget", out _));
        Assert.True(properties.TryGetProperty("workers", out _));
        Assert.Contains("brief", tool.Description, StringComparison.Ordinal);
        Assert.Contains("partition", tool.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Refactor_operations_name_autofix_with_a_session_argument()
    {
        var tool = Assert.Single(McpCommand.Tools, t => t.Name == "fuse_refactor_preview");

        Assert.Equal(["rename", "move", "adjust_namespaces", "fix_usings", "batch", "autofix"], EnumOf(tool, "operation"));
        Assert.True(tool.InputSchema.GetProperty("properties").TryGetProperty("session", out _));
        Assert.Contains("auto-fix", tool.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{}""", """fuse: mode takes "outline", "find", "refs", "path", "graph", "impact", "brief" or "partition"; give one to choose what fuse_inspect reads""")]
    [InlineData("""{"mode":"watch"}""", "fuse: mode takes \"outline\", \"find\", \"refs\", \"path\", \"graph\", \"impact\", \"brief\" or \"partition\", not \"watch\"")]
    public async Task Inspect_without_a_known_mode_names_all_four_modes(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{}""", """fuse: operation takes "rename", "move", "adjust_namespaces", "fix_usings", "batch" or "autofix"; give one to choose what fuse_refactor_preview plans""")]
    [InlineData("""{"operation":"split"}""", "fuse: operation takes \"rename\", \"move\", \"adjust_namespaces\", \"fix_usings\", \"batch\" or \"autofix\", not \"split\"")]
    public async Task Refactor_without_a_known_operation_names_autofix_too(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_refactor_preview", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{"mode":"brief"}""", "fuse: brief takes paths, an array of the files, directories, or glob patterns the worker slice owns")]
    [InlineData("""{"mode":"brief","paths":[]}""", "fuse: brief takes paths, an array of the files, directories, or glob patterns the worker slice owns")]
    [InlineData("""{"mode":"brief","paths":"Lib"}""", "fuse: paths takes an array of files, directories, or glob patterns")]
    [InlineData("""{"mode":"brief","paths":[""]}""", "fuse: a path named in the brief is empty; name each path by its path")]
    [InlineData("""{"mode":"brief","paths":["Lib"],"budget":100}""", "fuse: budget takes a byte count of 2048 to 131072")]
    [InlineData("""{"mode":"brief","paths":["Lib"],"budget":200000}""", "fuse: budget takes a byte count of 2048 to 131072")]
    [InlineData("""{"mode":"brief","paths":["Lib"],"budget":"big"}""", "fuse: budget takes an integer count")]
    [InlineData("""{"mode":"brief","paths":["Lib"],"budget":2.5}""", "fuse: budget takes an integer count")]
    public async Task Brief_with_arguments_the_command_cannot_read_is_refused(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{"mode":"partition","workers":0}""", "fuse: workers takes a count of 1 to 64")]
    [InlineData("""{"mode":"partition","workers":65}""", "fuse: workers takes a count of 1 to 64")]
    [InlineData("""{"mode":"partition","workers":"many"}""", "fuse: workers takes an integer count")]
    [InlineData("""{"mode":"partition","workers":1.5}""", "fuse: workers takes an integer count")]
    [InlineData("""{"mode":"partition","paths":"Lib"}""", "fuse: paths takes an array of files, directories, or glob patterns")]
    [InlineData("""{"mode":"partition","paths":[""]}""", "fuse: a path named in the partition is empty; name each path by its path")]
    public async Task Partition_with_arguments_the_command_cannot_read_is_refused(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{"operation":"autofix","paths":"Lib"}""", "fuse: paths takes an array of files, directories, or glob patterns")]
    [InlineData("""{"operation":"autofix","paths":[""]}""", "fuse: a path named in the refactor is empty; name each path by its path")]
    [InlineData("""{"operation":"autofix","session":5}""", "fuse: session takes a session name")]
    public async Task Autofix_with_arguments_the_command_cannot_read_is_refused(string arguments, string text)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_refactor_preview", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Fact]
    public async Task A_brief_call_with_a_budget_in_range_is_not_refused_for_its_arguments()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", """{"mode":"brief","paths":["Lib"],"budget":4096}"""), repo.Path, TestContext.Current.CancellationToken);

        var text = TextOf(result);
        Assert.DoesNotContain("brief takes paths", text, StringComparison.Ordinal);
        Assert.DoesNotContain("budget takes", text, StringComparison.Ordinal);
        Assert.DoesNotContain("paths takes", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_partition_call_with_a_worker_count_in_range_is_not_refused_for_its_arguments()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_inspect", """{"mode":"partition","workers":4}"""), repo.Path, TestContext.Current.CancellationToken);

        var text = TextOf(result);
        Assert.DoesNotContain("workers takes", text, StringComparison.Ordinal);
        Assert.DoesNotContain("paths takes", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_autofix_call_with_a_session_name_is_not_refused_for_its_arguments()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        var result = await McpCommand.CallAsync(Request("fuse_refactor_preview", """{"operation":"autofix","paths":["Lib"],"session":"w1"}"""), repo.Path, TestContext.Current.CancellationToken);

        var text = TextOf(result);
        Assert.DoesNotContain("session takes", text, StringComparison.Ordinal);
        Assert.DoesNotContain("paths takes", text, StringComparison.Ordinal);
        Assert.DoesNotContain("operation takes", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fuse_inspect", true)]
    [InlineData("mcp__fuse__fuse_inspect", true)]
    [InlineData("fuse_refactor_preview", true)]
    [InlineData("mcp__fuse__fuse_refactor_preview", true)]
    [InlineData("fuse_refactor_apply", false)]
    [InlineData("mcp__fuse__fuse_refactor_apply", false)]
    [InlineData("fuse_refactor", false)]
    [InlineData("mcp__fuse__fuse_refactor", false)]
    public void Read_only_tools_fast_path_and_mutating_refactor_never_fast_paths(string? tool, bool readOnly)
    {
        Assert.Equal(readOnly, MuseCode.IsReadOnlyTool(tool));
    }

    [Fact]
    public void Instructions_name_the_swarm_commands_and_the_worker_gate_guidance()
    {
        Assert.Contains("fuse fix", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("fuse brief", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("fuse partition", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("fuse gate --autofix", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("fuse judge --combine", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("--bisect", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("fuse gate --session <name>", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("coalesced `fuse build`", InstructionsFile.Section, StringComparison.Ordinal);
        Assert.Contains("raw `dotnet build`", InstructionsFile.Section, StringComparison.Ordinal);
    }
}
