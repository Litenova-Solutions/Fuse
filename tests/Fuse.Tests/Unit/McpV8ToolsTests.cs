using System.Text.Json;
using Fuse.Mcp;
using Fuse.Tests.Fixtures;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
namespace Fuse.Tests.Unit;

/// <summary>
///     The twelve MCP tools: six read-only and six mutating, each with a strict object schema (<c>additionalProperties</c>
///     false, every tool taking <c>root</c>, the session-aware tools taking <c>session</c>). Unknown arguments and
///     wrong JSON types are refused before the engine, a <c>root</c> is accepted only in the server repository or
///     under a host-announced root, the preview and apply refactor tools split the old combined tool, and a call
///     with a progress token beats a heartbeat while it runs.
/// </summary>
public class McpV8ToolsTests
{
    private static readonly string[] ReadOnlyTools =
        ["fuse_check", "fuse_inspect", "fuse_refactor_preview", "fuse_status", "fuse_judge", "fuse_plan"];

    private static readonly string[] MutatingTools =
        ["fuse_test", "fuse_build", "fuse_refactor_apply", "fuse_session", "fuse_gate", "fuse_swarm"];

    private static readonly string[] AllTools = [.. ReadOnlyTools, .. MutatingTools];

    private static CallToolRequestParams Request(string name, string arguments)
    {
        using var document = JsonDocument.Parse(arguments);
        return new CallToolRequestParams
        {
            Name = name,
            Arguments = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
    }

    private static CallToolRequestParams RequestWithRoot(string name, string root)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(root));
        return new CallToolRequestParams
        {
            Name = name,
            Arguments = new Dictionary<string, JsonElement> { ["root"] = document.RootElement.Clone() },
        };
    }

    private static string TextOf(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static ModelContextProtocol.Protocol.Tool Tool(string name) =>
        Assert.Single(McpCommand.Tools, t => t.Name == name);

    private static HashSet<string> Properties(string toolName) =>
        [.. Tool(toolName).InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name)];

    private static string[] EnumOf(string toolName, string property)
    {
        var schema = Tool(toolName).InputSchema.GetProperty("properties").GetProperty(property);
        return [.. schema.GetProperty("enum").EnumerateArray().Select(e => e.GetString() ?? "")];
    }

    private static string[] Required(string toolName)
    {
        var schema = Tool(toolName).InputSchema;
        return schema.TryGetProperty("required", out var required)
            ? [.. required.EnumerateArray().Select(e => e.GetString() ?? "")]
            : [];
    }

    private static FixtureRepo Repo() =>
        FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

    [Fact]
    public void The_tools_are_the_six_read_only_then_the_six_mutating()
    {
        Assert.Equal(AllTools, McpCommand.Tools.Select(t => t.Name));
    }

    [Fact]
    public void Read_only_tools_are_read_only_and_idempotent_and_mutating_tools_are_not_read_only()
    {
        foreach (var name in ReadOnlyTools)
        {
            var tool = Tool(name);
            Assert.True(tool.Annotations?.ReadOnlyHint, name);
            Assert.True(tool.Annotations?.IdempotentHint, name);
            Assert.False(tool.Annotations?.DestructiveHint, name);
            Assert.False(tool.Annotations?.OpenWorldHint, name);
        }

        foreach (var name in MutatingTools)
        {
            var tool = Tool(name);
            Assert.False(tool.Annotations?.ReadOnlyHint, name);
            Assert.False(tool.Annotations?.DestructiveHint, name);
            Assert.False(tool.Annotations?.OpenWorldHint, name);
        }
    }

    [Fact]
    public void Every_schema_is_a_strict_object_that_takes_root()
    {
        foreach (var tool in McpCommand.Tools)
        {
            var schema = tool.InputSchema;
            Assert.Equal(JsonValueKind.Object, schema.ValueKind);
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean(), tool.Name);
            Assert.Contains("root", Properties(tool.Name));
        }
    }

    [Fact]
    public void Session_is_taken_only_by_the_session_aware_tools()
    {
        foreach (var name in AllTools)
        {
            var takesSession = name is "fuse_check" or "fuse_test" or "fuse_refactor_preview" or "fuse_refactor_apply" or "fuse_gate";
            Assert.Equal(takesSession, Properties(name).Contains("session"));
        }
    }

    [Fact]
    public void Mode_enums_name_each_tools_modes()
    {
        Assert.Equal(["combine", "race"], EnumOf("fuse_judge", "mode"));
        Assert.Equal(["compile", "validate", "status"], EnumOf("fuse_plan", "mode"));
        Assert.Equal(["begin", "list", "end", "refresh", "guard", "guard_list"], EnumOf("fuse_session", "mode"));
        Assert.Equal(["next", "release", "verify", "land", "teardown"], EnumOf("fuse_swarm", "mode"));
    }

    [Fact]
    public void Required_arguments_name_the_mode_or_operation_each_tool_cannot_read_without()
    {
        Assert.Equal(["mode"], Required("fuse_inspect"));
        Assert.Equal(["mode", "targets"], Required("fuse_judge"));
        Assert.Equal(["mode"], Required("fuse_plan"));
        Assert.Equal(["mode"], Required("fuse_session"));
        Assert.Equal(["mode"], Required("fuse_swarm"));
        Assert.Equal(["operation"], Required("fuse_refactor_preview"));
        Assert.Equal(["operation"], Required("fuse_refactor_apply"));
    }

    [Fact]
    public void Neither_refactor_schema_takes_apply()
    {
        Assert.DoesNotContain("apply", Properties("fuse_refactor_preview"));
        Assert.DoesNotContain("apply", Properties("fuse_refactor_apply"));
        Assert.Contains("apply", Properties("fuse_swarm"));
    }

    [Fact]
    public async Task An_unknown_tool_names_the_twelve_tools()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_lint", "{}"), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            "fuse: unknown tool fuse_lint; the tools are fuse_check, fuse_inspect, fuse_refactor_preview, fuse_status, fuse_judge, fuse_plan, fuse_test, fuse_build, fuse_refactor_apply, fuse_session, fuse_gate and fuse_swarm",
            TextOf(result));
    }

    [Fact]
    public async Task The_old_combined_refactor_tool_is_unknown()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_refactor", """{"operation":"rename"}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.StartsWith("fuse: unknown tool fuse_refactor; the tools are fuse_check,", TextOf(result));
    }

    [Theory]
    [InlineData("fuse_check", """{"bogus":1}""", "fuse: unknown argument \"bogus\" for fuse_check; the arguments are files, max_errors, root, session")]
    [InlineData("fuse_status", """{"session":"w1"}""", "fuse: unknown argument \"session\" for fuse_status; the arguments are json, root")]
    [InlineData("fuse_build", """{"session":"w1"}""", "fuse: unknown argument \"session\" for fuse_build; the arguments are target, root")]
    [InlineData("fuse_plan", """{"mode":"status","apply":true}""", "fuse: unknown argument \"apply\" for fuse_plan; the arguments are mode, plan_id, scopes, workers, rework_slice_id, root")]
    [InlineData("fuse_gate", """{"files":[]}""", "fuse: unknown argument \"files\" for fuse_gate; the arguments are session, brief, autofix, test, max_failures, json, root")]
    public async Task An_argument_the_tool_does_not_take_is_refused_by_name(string tool, string arguments, string text)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request(tool, arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Fact]
    public async Task The_first_unknown_argument_alphabetically_is_named()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_check", """{"zzz":1,"aaa":2}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.StartsWith("fuse: unknown argument \"aaa\" for fuse_check;", TextOf(result));
    }

    [Theory]
    [InlineData("fuse_check", """{"max_errors":"many"}""", "fuse: max_errors takes a count of 1 to 100000")]
    [InlineData("fuse_check", """{"files":"Lib/Calc.cs"}""", "fuse: files takes an array of file paths")]
    [InlineData("fuse_test", """{"all":"yes"}""", "fuse: all takes true or false")]
    [InlineData("fuse_test", """{"failed":1}""", "fuse: failed takes true or false")]
    [InlineData("fuse_inspect", """{"mode":"brief","paths":["Lib"],"budget":"big"}""", "fuse: budget takes an integer count")]
    [InlineData("fuse_judge", """{"mode":"race","targets":"x"}""", "fuse: targets takes an array of patch files or worktree directories")]
    [InlineData("fuse_plan", """{"mode":"compile","workers":"many"}""", "fuse: workers takes an integer count")]
    [InlineData("fuse_plan", """{"mode":"status","plan_id":5}""", "fuse: plan_id takes a plan id")]
    [InlineData("fuse_gate", """{"max_failures":1.5}""", "fuse: max_failures takes an integer count")]
    [InlineData("fuse_swarm", """{"mode":"verify","wave":"first"}""", "fuse: wave takes an integer count")]
    [InlineData("fuse_session", """{"mode":"begin","name":"w1","paths":"Lib"}""", "fuse: paths takes an array of path patterns")]
    [InlineData("fuse_refactor_preview", """{"operation":"rename","diff":1}""", "fuse: diff takes true or false")]
    [InlineData("fuse_status", """{"root":5}""", "fuse: root takes a repository path")]
    [InlineData("fuse_status", """{"root":""}""", "fuse: root takes a repository path")]
    public async Task A_value_of_the_wrong_type_is_refused_by_name(string tool, string arguments, string text)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request(tool, arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("fuse_check", """{"session":5}""")]
    [InlineData("fuse_check", """{"session":""}""")]
    [InlineData("fuse_check", """{"session":"  "}""")]
    [InlineData("fuse_test", """{"session":5}""")]
    [InlineData("fuse_gate", """{"session":5}""")]
    [InlineData("fuse_refactor_preview", """{"operation":"autofix","session":5}""")]
    [InlineData("fuse_refactor_apply", """{"operation":"autofix","session":5}""")]
    public async Task A_session_that_is_no_session_name_is_refused(string tool, string arguments)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request(tool, arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal("fuse: session takes a session name", TextOf(result));
    }

    [Fact]
    public async Task A_named_session_is_read_before_the_files_it_credits()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_check", """{"session":"w1","files":[""]}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal("fuse: a file named in the check is empty; name each file by its path", TextOf(result));
    }

    [Fact]
    public void The_validator_holds_a_null_session_and_names_an_unknown_tool()
    {
        using var document = JsonDocument.Parse("""{"session":null}""");
        var arguments = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

        Assert.Null(McpSchemaValidator.Validate("fuse_check", arguments));
        Assert.Null(McpSchemaValidator.SessionValue(arguments));
        Assert.Equal("fuse: unknown tool fuse_nope", McpSchemaValidator.Validate("fuse_nope", arguments));
    }

    [Fact]
    public async Task A_root_outside_the_server_repository_is_refused_without_an_announced_root()
    {
        using var repo = Repo();
        using var other = Repo();

        var result = await McpCommand.CallAsync(RequestWithRoot("fuse_status", other.Root.Path), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(
            $"fuse: root \"{other.Root.Path}\" is outside the server repository and the host-announced roots; name the server repository, a directory under it, or a directory under a host root",
            TextOf(result));
    }

    [Fact]
    public async Task A_root_under_a_host_announced_root_is_accepted()
    {
        using var repo = Repo();
        using var other = Repo();

        var result = await McpCommand.CallAsync(
            RequestWithRoot("fuse_status", other.Root.Path),
            repo.Path,
            TestContext.Current.CancellationToken,
            announcedRoots: [other.Root.Path]);

        Assert.False(result.IsError);
        Assert.Contains(other.Root.Path, TextOf(result));
        Assert.Contains("changed file(s) since HEAD", TextOf(result));
    }

    [Fact]
    public async Task A_root_in_a_directory_under_an_announced_root_is_accepted()
    {
        using var repo = Repo();
        using var other = Repo();
        var parent = Directory.GetParent(other.Root.Path)!.FullName;

        var result = await McpCommand.CallAsync(
            RequestWithRoot("fuse_status", other.Root.Path),
            repo.Path,
            TestContext.Current.CancellationToken,
            announcedRoots: [parent]);

        Assert.False(result.IsError);
        Assert.Contains(other.Root.Path, TextOf(result));
    }

    [Theory]
    [InlineData("Lib")]
    public async Task A_root_under_the_server_repository_is_accepted(string relative)
    {
        using var repo = Repo();

        var relativeResult = await McpCommand.CallAsync(RequestWithRoot("fuse_status", relative), repo.Path, TestContext.Current.CancellationToken);
        var absoluteResult = await McpCommand.CallAsync(RequestWithRoot("fuse_status", repo.Root.Path), repo.Path, TestContext.Current.CancellationToken);

        Assert.False(relativeResult.IsError);
        Assert.Contains("changed file(s) since HEAD", TextOf(relativeResult));
        Assert.False(absoluteResult.IsError);
        Assert.Contains(repo.Root.Path, TextOf(absoluteResult));
    }

    [Fact]
    public void A_root_uri_names_its_directory_and_no_other_uri_does()
    {
        using var repo = Repo();
        var uri = new Uri(repo.Root.Path + "/").AbsoluteUri;

        Assert.Equal(repo.Root.Path.TrimEnd('/'), McpCommand.RootDirectoryFromUri(uri)?.TrimEnd('/'));
        Assert.Null(McpCommand.RootDirectoryFromUri("https://example.com/repo"));
        Assert.Null(McpCommand.RootDirectoryFromUri("relative/path"));
        Assert.Null(McpCommand.RootDirectoryFromUri(""));
        Assert.Null(McpCommand.RootDirectoryFromUri(null));
    }

    [Fact]
    public async Task Status_reads_the_tree_as_text_and_as_json()
    {
        using var repo = Repo();

        var text = await McpCommand.CallAsync(Request("fuse_status", "{}"), repo.Path, TestContext.Current.CancellationToken);
        var json = await McpCommand.CallAsync(Request("fuse_status", """{"json":true}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.False(text.IsError);
        Assert.Contains("changed file(s) since HEAD", TextOf(text));
        Assert.False(json.IsError);
        Assert.StartsWith("{", TextOf(json));
        Assert.Contains("\"changedFiles\"", TextOf(json));
    }

    [Theory]
    [InlineData("""{}""", "fuse: mode takes \"combine\" or \"race\"; give one to choose what fuse_judge scores")]
    [InlineData("""{"mode":"watch","targets":["x"]}""", "fuse: mode takes \"combine\" or \"race\", not \"watch\"")]
    [InlineData("""{"mode":"race"}""", "fuse: targets takes an array of patch files or worktree directories; name at least one to score")]
    [InlineData("""{"mode":"race","targets":[]}""", "fuse: targets takes an array of patch files or worktree directories; name at least one to score")]
    public async Task Judge_without_a_mode_or_targets_is_refused(string arguments, string text)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_judge", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Fact]
    public async Task Judge_race_with_bisect_is_the_commands_refusal()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_judge", """{"mode":"race","targets":["p.patch"],"bisect":true}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("--bisect applies to --combine, not --race", TextOf(result));
    }

    [Theory]
    [InlineData("""{}""", "fuse: mode takes \"compile\", \"validate\" or \"status\"; give one to choose what fuse_plan reads")]
    [InlineData("""{"mode":"watch"}""", "fuse: mode takes \"compile\", \"validate\" or \"status\", not \"watch\"")]
    [InlineData("""{"mode":"validate"}""", "fuse: plan_id takes a plan id; give the plan to validate")]
    [InlineData("""{"mode":"status"}""", "fuse: plan_id takes a plan id; give the plan to read")]
    [InlineData("""{"mode":"compile","workers":0}""", "fuse: workers takes a count of 1 to 256")]
    [InlineData("""{"mode":"compile","workers":257}""", "fuse: workers takes a count of 1 to 256")]
    public async Task Plan_without_a_mode_plan_or_worker_count_in_range_is_refused(string arguments, string text)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_plan", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("""{}""", "fuse: mode takes \"next\", \"release\", \"verify\", \"land\" or \"teardown\"; give one to choose what fuse_swarm does")]
    [InlineData("""{"mode":"watch"}""", "fuse: mode takes \"next\", \"release\", \"verify\", \"land\" or \"teardown\", not \"watch\"")]
    [InlineData("""{"mode":"next"}""", "fuse: plan_id takes a plan id; give the plan to claim from")]
    [InlineData("""{"mode":"release","plan_id":"p1"}""", "fuse: slice_id takes a slice id; give the slice to release")]
    [InlineData("""{"mode":"verify"}""", "fuse: plan_id takes a plan id; give the plan to verify")]
    [InlineData("""{"mode":"land"}""", "fuse: plan_id takes a plan id; give the plan to land")]
    [InlineData("""{"mode":"teardown"}""", "fuse: plan_id takes a plan id; give the plan to tear down")]
    public async Task Swarm_without_the_arguments_its_mode_needs_is_refused(string arguments, string text)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_swarm", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Fact]
    public async Task A_land_with_a_plan_id_that_is_no_slug_is_the_commands_refusal()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(
            Request("fuse_swarm", """{"mode":"land","plan_id":"Bad Plan"}"""),
            repo.Path,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("is not a plan id", TextOf(result));
    }

    [Theory]
    [InlineData("""{}""", "fuse: mode takes \"begin\", \"list\", \"end\", \"refresh\", \"guard\" or \"guard_list\"; give one to choose what fuse_session does")]
    [InlineData("""{"mode":"watch"}""", "fuse: mode takes \"begin\", \"list\", \"end\", \"refresh\", \"guard\" or \"guard_list\", not \"watch\"")]
    [InlineData("""{"mode":"begin","paths":["Lib/**"]}""", "fuse: name takes a session name; give the session to register")]
    [InlineData("""{"mode":"begin","name":"w1"}""", "fuse: paths takes an array of path patterns; give the patterns the session writes")]
    [InlineData("""{"mode":"begin","name":"w1","paths":["Lib/**"],"from_file":"sessions.tsv"}""", "fuse: from_file names the session file to register from and cannot be combined with name or paths; give one")]
    [InlineData("""{"mode":"end"}""", "fuse: name takes a session name; give the session to end")]
    [InlineData("""{"mode":"refresh"}""", "fuse: name takes a session name; give the session to refresh")]
    [InlineData("""{"mode":"guard","name":"w1"}""", "fuse: guard takes freeze, an array of path patterns to freeze, or unfreeze true; give one")]
    [InlineData("""{"mode":"guard","name":"w1","freeze":["Lib/**"],"unfreeze":true}""", "fuse: freeze and unfreeze cannot be combined; freeze patterns or unfreeze the guard")]
    public async Task Session_without_the_arguments_its_mode_needs_is_refused(string arguments, string text)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_session", arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Fact]
    public async Task Session_list_with_no_live_sessions_names_none()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_session", """{"mode":"list"}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal("fuse: no active sessions", TextOf(result));
    }

    [Fact]
    public async Task Gate_with_a_failure_cap_that_is_no_count_is_the_commands_refusal()
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request("fuse_gate", """{"max_failures":0}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("--max-failures takes a count of 1 to 100000", TextOf(result));
    }

    [Theory]
    [InlineData("""{"operation":"rename","apply":true}""", "fuse_refactor_preview")]
    [InlineData("""{"operation":"rename","apply":false}""", "fuse_refactor_apply")]
    public async Task Neither_refactor_tool_takes_an_apply_argument(string arguments, string tool)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request(tool, arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.StartsWith($"fuse: unknown argument \"apply\" for {tool};", TextOf(result));
    }

    [Theory]
    [InlineData("fuse_refactor_preview", """{}""", "fuse: operation takes \"rename\", \"move\", \"adjust_namespaces\", \"fix_usings\", \"batch\" or \"autofix\"; give one to choose what fuse_refactor_preview plans")]
    [InlineData("fuse_refactor_apply", """{"operation":"split"}""", "fuse: operation takes \"rename\", \"move\", \"adjust_namespaces\", \"fix_usings\", \"batch\" or \"autofix\", not \"split\"")]
    public async Task Each_refactor_tool_names_itself_in_its_operation_refusal(string tool, string arguments, string text)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request(tool, arguments), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(text, TextOf(result));
    }

    [Theory]
    [InlineData("fuse_refactor_preview")]
    [InlineData("fuse_refactor_apply")]
    public async Task A_rename_the_command_cannot_read_is_refused_by_both_refactor_tools(string tool)
    {
        using var repo = Repo();

        var result = await McpCommand.CallAsync(Request(tool, """{"operation":"rename","to":"NewName"}"""), repo.Path, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.StartsWith("fuse: rename takes a target:", TextOf(result));
    }

    [Fact]
    public async Task Heartbeats_report_the_tool_name_with_a_rising_count_until_stopped()
    {
        var progress = new CollectingProgress();
        using var stop = new CancellationTokenSource();
        var heartbeats = McpCommand.RunHeartbeatsAsync(progress, "fuse_check", TimeSpan.FromMilliseconds(10), stop.Token);

        await WaitFor.WaitForAsync(() => progress.Values.Count >= 3, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        stop.Cancel();
        await heartbeats;

        Assert.True(progress.Values.Count >= 3, $"expected at least 3 heartbeats, got {progress.Values.Count}");
        for (var i = 0; i < progress.Values.Count; i++)
        {
            Assert.Equal(i + 1, (int)progress.Values[i].Progress);
            Assert.Equal("fuse_check is running", progress.Values[i].Message);
        }
    }

    /// <summary>Collects every progress value a call reports, in order.</summary>
    private sealed class CollectingProgress : IProgress<ProgressNotificationValue>
    {
        /// <summary>The values reported so far.</summary>
        internal List<ProgressNotificationValue> Values { get; } = [];

        /// <inheritdoc/>
        public void Report(ProgressNotificationValue value)
        {
            lock (Values)
            {
                Values.Add(value);
            }
        }
    }
}
