using System.Text.Json;
using Fuse.Client;
using Fuse.Operations;
using Fuse.Operations.Check;
using Fuse.Operations.Fix;
using Fuse.Operations.Refactor;
using Fuse.Operations.Session;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary><c>fuse fix</c> argument parsing, plan rendering, preview and apply, and the <c>fuse gate --autofix</c> flag.</summary>
public class FixOperationTests : IDisposable
{
    private readonly string? _savedSession;

    private EngineRequest? _sent;

    private int _sendCount;

    public FixOperationTests()
    {
        _savedSession = Environment.GetEnvironmentVariable(SessionOperation.SessionVariable);
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, null);
        RefactorApplier.SessionTransport = (root, request, timeout, cancellationToken) =>
            Task.FromResult<EngineResponse>(new EngineResponse.Acknowledged());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, _savedSession);
        FixOperation.Transport = (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);
        RefactorApplier.SessionTransport = (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);
        GC.SuppressFinalize(this);
    }

    private static FixArguments Parsed(ParseResult<FixArguments> parsed) =>
        Assert.IsType<ParseResult<FixArguments>.Parsed>(parsed).Value;

    private static string Refused(ParseResult<FixArguments> parsed) =>
        Assert.IsType<ParseResult<FixArguments>.Refused>(parsed).Message;

    /// <summary>A plan with nothing to change, for a test that only cares about one part of the render.</summary>
    private static RefactorPlanReport Clean(string summary = "nothing to fix") =>
        new(true, summary, [], [], [], [], [], [], null, 3);

    private void StubTransport(Func<EngineResponse> response)
    {
        _sent = null;
        _sendCount = 0;
        FixOperation.Transport = (root, request, timeout, cancellationToken) =>
        {
            _sent = request;
            _sendCount++;
            return Task.FromResult(response());
        };
    }

    private AutoFixRequest SentSpec()
    {
        var plan = Assert.IsType<EngineRequest.PlanAutoFix>(_sent);
        return plan.Spec;
    }

    [Fact]
    public void Parse_reads_no_paths_and_defaults()
    {
        var arguments = Parsed(FixArguments.Parse([]));

        Assert.Empty(arguments.Paths);
        Assert.Null(arguments.Session);
        Assert.False(arguments.Diff);
        Assert.False(arguments.Apply);
        Assert.False(arguments.Json);
        Assert.Equal(FixArguments.Usage, "usage: fuse fix [paths...] [--session <name>] [--diff] [--apply] [--json]");
    }

    [Fact]
    public void Parse_reads_paths_session_and_every_flag_in_any_order()
    {
        var arguments = Parsed(FixArguments.Parse(["--json", "Lib/Calc.cs", "--session", "worker-1", "src/App/**", "--diff", "--apply"]));

        Assert.Equal(["Lib/Calc.cs", "src/App/**"], arguments.Paths);
        Assert.Equal("worker-1", arguments.Session);
        Assert.True(arguments.Diff);
        Assert.True(arguments.Apply);
        Assert.True(arguments.Json);
    }

    [Fact]
    public void Parse_reads_the_equals_session_form()
    {
        var arguments = Parsed(FixArguments.Parse(["--session=worker-2"]));

        Assert.Equal("worker-2", arguments.Session);
    }

    [Fact]
    public void Parse_drops_help_and_treats_a_single_dash_token_as_a_path()
    {
        var arguments = Parsed(FixArguments.Parse(["--help", "-Notes.cs", "-h"]));

        Assert.Equal(["-Notes.cs"], arguments.Paths);
    }

    [Fact]
    public void Parse_treats_every_token_after_two_dashes_as_a_path()
    {
        var arguments = Parsed(FixArguments.Parse(["Lib/Calc.cs", "--", "--json", "--session", "worker-1"]));

        Assert.Equal(["Lib/Calc.cs", "--json", "--session", "worker-1"], arguments.Paths);
        Assert.False(arguments.Json);
        Assert.Null(arguments.Session);
    }

    [Fact]
    public void Parse_refuses_an_unknown_option_with_the_usage()
    {
        Assert.Equal(
            $"fuse: '--allow-errors' is not a fuse fix option\n{FixArguments.Usage}",
            Refused(FixArguments.Parse(["--allow-errors"])));
    }

    [Theory]
    [InlineData("--session")]
    [InlineData("--session=")]
    [InlineData("--session=   ")]
    public void Parse_refuses_a_session_without_an_id(string token)
    {
        Assert.Equal("fuse: --session takes the session's id", Refused(FixArguments.Parse([token])));
    }

    [Fact]
    public void Parse_refuses_a_second_session()
    {
        Assert.Equal(
            "fuse: --session is given more than once; name it once",
            Refused(FixArguments.Parse(["--session", "worker-1", "--session=worker-2"])));
    }

    [Fact]
    public void ToRequest_defaults_to_the_environment_session_and_prefers_the_named_one()
    {
        var unnamed = Parsed(FixArguments.Parse(["Lib/Calc.cs", "--diff"])).ToRequest("worker-env");
        var named = Parsed(FixArguments.Parse(["--session", "worker-1"])).ToRequest("worker-env");
        var sessionless = Parsed(FixArguments.Parse([])).ToRequest(null);

        Assert.Equal("worker-env", unnamed.Session);
        Assert.Equal(["Lib/Calc.cs"], unnamed.Paths);
        Assert.True(unnamed.IncludeDiff);
        Assert.Equal("worker-1", named.Session);
        Assert.Null(sessionless.Session);
        Assert.Empty(sessionless.Paths);
        Assert.False(sessionless.IncludeDiff);
    }

    [Fact]
    public void A_preview_lists_moves_edits_deletes_conflicts_errors_and_mentions()
    {
        var plan = new RefactorPlanReport(
            false,
            "add the missing using",
            [new PlannedMove("src/Old.cs", "src/New.cs", "base")],
            [new PlannedEdit("src/App.cs", "base", [new TextSpanEdit(0, 3, "using Lib;")])],
            ["src/Gone.cs"],
            [new ReportedRefactorConflict("SessionOwnership", "src/App.cs", "session claude-2 owns it")],
            [ReportedError.Create("src/App.cs", 4, 9, "CS0103", "no Calc") with { Cause = new ReportedCause(CauseKind.Removed, "public class Calc") }],
            ["docs/readme.md"],
            null,
            12);

        var lines = FixRenderer.Render(plan, includeDiff: false, applied: false).Split('\n');

        Assert.Equal(
            [
                "fuse fix (preview): add the missing using",
                "  move: src/Old.cs -> src/New.cs",
                "  edit: src/App.cs (1 edit(s))",
                "  delete: src/Gone.cs",
                "  conflict: SessionOwnership src/App.cs: session claude-2 owns it",
                "  error: src/App.cs(4,9): error CS0103: no Calc",
                "    removed: public class Calc",
                "  mention: docs/readme.md",
                "  mentions name changed names in non-C# files; they are advisory and not edited",
                "  plan: not clean",
            ],
            lines);
    }

    [Fact]
    public void A_diff_renders_the_diff_alone_for_piping_and_none_when_absent()
    {
        var plan = Clean() with { UnifiedDiff = "--- a/src/A.cs\n+++ b/src/A.cs" };

        Assert.Equal(plan.UnifiedDiff, FixRenderer.Render(plan, includeDiff: true, applied: false));
        Assert.Contains("diff: none", FixRenderer.Render(Clean(), includeDiff: true, applied: false), StringComparison.Ordinal);
    }

    [Fact]
    public void An_applied_plan_reads_applied_and_carries_its_diff()
    {
        var plan = Clean() with { UnifiedDiff = "--- a/src/A.cs\n+++ b/src/A.cs" };

        var text = FixRenderer.Render(plan, includeDiff: true, applied: true);

        Assert.StartsWith("fuse fix (applied): nothing to fix", text, StringComparison.Ordinal);
        Assert.Contains("  plan: clean", text, StringComparison.Ordinal);
        Assert.EndsWith(plan.UnifiedDiff, text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_list_is_capped_and_counts_the_rest()
    {
        var edits = Enumerable.Range(1, FixRenderer.MaxListed + 2)
            .Select(i => new PlannedEdit($"src/F{i}.cs", "base", [new TextSpanEdit(0, 1, "x")]))
            .ToArray();
        var plan = new RefactorPlanReport(true, "", [], edits, [], [], [], [], null, 1);

        var lines = FixRenderer.Render(plan, includeDiff: false, applied: false).Split('\n');

        Assert.Equal($"fuse fix (preview): 0 move(s), {edits.Length} edit(s), 0 delete(s), 0 conflict(s), 0 error(s)", lines[0]);
        Assert.Equal(FixRenderer.MaxListed + 3, lines.Length);
        Assert.Equal("  ... 2 more edit(s)", lines[^2]);
        Assert.Equal("  plan: clean", lines[^1]);
    }

    [Fact]
    public void Json_renders_the_plan_object()
    {
        var plan = Clean("add the missing using");

        using var document = JsonDocument.Parse(FixRenderer.RenderJson(plan));

        Assert.True(document.RootElement.GetProperty("isClean").GetBoolean());
        Assert.Equal("add the missing using", document.RootElement.GetProperty("summary").GetString());
        Assert.Empty(document.RootElement.GetProperty("edits").EnumerateArray());
    }

    [Fact]
    public async Task Preview_sends_a_plan_auto_fix_request_and_writes_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        var plan = CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")]);
        StubTransport(() => new EngineResponse.RefactorPlanned(plan));

        var result = await FixOperation.RunAsync(repo.Root, Parsed(FixArguments.Parse(["Lib/Calc.cs", "--session", "worker-1", "--diff"])), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.StartsWith("fuse fix (preview): test", result.Text, StringComparison.Ordinal);
        Assert.Contains("Old", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
        var spec = SentSpec();
        Assert.Equal("worker-1", spec.Session);
        Assert.Equal(["Lib/Calc.cs"], spec.Paths);
        Assert.True(spec.IncludeDiff);
        Assert.Equal(1, _sendCount);
    }

    [Fact]
    public async Task Preview_defaults_the_session_to_the_environment()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { }\n" });
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, "worker-env");
        StubTransport(() => new EngineResponse.RefactorPlanned(CleanPlan([])));

        var result = await FixOperation.RunAsync(repo.Root, Parsed(FixArguments.Parse([])), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Equal("worker-env", SentSpec().Session);
    }

    [Fact]
    public async Task Json_answers_with_the_plan_object()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { }\n" });
        StubTransport(() => new EngineResponse.RefactorPlanned(CleanPlan([])));

        var result = await FixOperation.RunAsync(repo.Root, Parsed(FixArguments.Parse(["--json"])), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        using var document = JsonDocument.Parse(result.Text);
        Assert.True(document.RootElement.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task Apply_writes_the_verified_edit()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        StubTransport(() => new EngineResponse.RefactorPlanned(CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")])));

        var result = await FixOperation.RunAsync(repo.Root, Parsed(FixArguments.Parse(["--apply"])), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.StartsWith("fuse fix (applied): test", result.Text, StringComparison.Ordinal);
        Assert.Contains("New", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_refuses_an_unclean_plan_and_writes_nothing()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        var plan = new RefactorPlanReport(
            false,
            "test",
            [],
            [Edit(repo, "Lib/Calc.cs", "Old", "New")],
            [],
            [new ReportedRefactorConflict("SessionOwnership", "Lib/Calc.cs", "owned by worker-1")],
            [],
            [],
            null,
            0);
        StubTransport(() => new EngineResponse.RefactorPlanned(plan));

        var result = await FixOperation.RunAsync(repo.Root, Parsed(FixArguments.Parse(["--apply"])), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.ProblemsFound, result.Outcome);
        Assert.Contains("owned by worker-1", result.Text, StringComparison.Ordinal);
        Assert.Contains("fuse fix (preview): test", result.Text, StringComparison.Ordinal);
        Assert.Contains("Old", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_refuses_a_stale_base_as_unanswered()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        var plan = CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")]);
        StubTransport(() => new EngineResponse.RefactorPlanned(plan));
        repo.Write("Lib/Calc.cs", "class Calc { int Changed() => 2; }\n");

        var result = await FixOperation.RunAsync(repo.Root, Parsed(FixArguments.Parse(["--apply"])), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Contains("Lib/Calc.cs", result.Text, StringComparison.Ordinal);
        Assert.Contains("Changed", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_engine_refusal_is_unanswered()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { }\n" });
        StubTransport(() => new EngineResponse.Unanswered(Fuse.Failures.ErrorCode.Internal, "the engine could not plan fixes"));

        var result = await FixOperation.RunAsync(repo.Root, Parsed(FixArguments.Parse(["--apply"])), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Contains("the engine could not plan fixes", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_auto_fix_plans_once_for_the_session_and_applies()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        StubTransport(() => new EngineResponse.RefactorPlanned(CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")])));

        var result = await FixOperation.ApplyAutoFixAsync(repo.Root, "worker-1", TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Equal(1, _sendCount);
        var spec = SentSpec();
        Assert.Equal("worker-1", spec.Session);
        Assert.Empty(spec.Paths);
        Assert.False(spec.IncludeDiff);
        Assert.Contains("New", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Gate_parse_reads_the_autofix_flag()
    {
        var parsed = Assert.IsType<ParseResult<GateOperation.GateArguments>.Parsed>(
            GateOperation.Parse(["--session", "worker-1", "--brief", "--autofix", "--test", "--max-failures=5", "--json"])).Value;

        Assert.Equal(("worker-1", true, true, true, 5, true), (parsed.Session, parsed.Brief, parsed.Autofix, parsed.RunTests, parsed.MaxFailures, parsed.Json));
        Assert.StartsWith("usage: fuse gate [--session <name>] [--brief] [--autofix] [--test]", GateOperation.Usage, StringComparison.Ordinal);
    }

    [Fact]
    public void Gate_parse_defaults_autofix_off()
    {
        var parsed = Assert.IsType<ParseResult<GateOperation.GateArguments>.Parsed>(GateOperation.Parse(["--brief"])).Value;

        Assert.False(parsed.Autofix);
    }

    private static RefactorPlanReport CleanPlan(PlannedEdit[] edits) =>
        new(true, "test", [], edits, [], [], [], [], null, 0);

    private static PlannedEdit Edit(FixtureRepo repo, string relative, string oldText, string newText)
    {
        var content = repo.Read(relative);
        var start = content.IndexOf(oldText, StringComparison.Ordinal);
        Assert.True(start >= 0, $"test setup: '{oldText}' not found for {relative}");
        var bytes = File.ReadAllBytes(repo.Full(relative));
        var decoded = FileEncodingPreserver.Decode(bytes);
        var baseSha = FileEncodingPreserver.BaseSha256(FileEncodingPreserver.Normalize(decoded));
        return new PlannedEdit(relative, baseSha, [new TextSpanEdit(start, oldText.Length, newText)]);
    }
}
