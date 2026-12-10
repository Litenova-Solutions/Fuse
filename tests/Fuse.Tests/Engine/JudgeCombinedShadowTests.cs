using System.Text.Json;
using Fuse.Engine.Build;
using Fuse.Engine.Routing;
using Fuse.Judge;
using Fuse.Judge.Merge;
using Fuse.Judge.Model;
using Fuse.Operations;
using Fuse.Operations.Judge;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     <c>fuse judge --combine --bisect --test</c>: the option parsing and rendering, the bisect mapping onto
///     the wire report, and shadow tests over a clean combined fork, which run from shadow assemblies emitted
///     out of the fork while the working tree stays as it was.
/// </summary>
public class JudgeCombinedShadowTests
{
    [Fact]
    public void Judge_parse_accepts_bisect_and_test_with_combine_in_any_order()
    {
        var parsed = Assert.IsType<ParseResult<JudgeOperation.JudgeArguments>.Parsed>(
            JudgeOperation.Parse(["--combine", "a.patch", "b.patch", "--bisect", "--test"])).Value;
        Assert.Equal(JudgeRequest.JudgeMode.Combine, parsed.Mode);
        Assert.Equal(2, parsed.Targets.Count);
        Assert.True(parsed.Bisect);
        Assert.True(parsed.RunTests);
        Assert.False(parsed.Json);

        var reordered = Assert.IsType<ParseResult<JudgeOperation.JudgeArguments>.Parsed>(
            JudgeOperation.Parse(["--test", "--bisect", "--combine", "a.patch"])).Value;
        Assert.True(reordered.Bisect);
        Assert.True(reordered.RunTests);
    }

    [Theory]
    [InlineData("--test")]
    [InlineData("--bisect")]
    public void Judge_parse_refuses_test_and_bisect_with_race(string option)
    {
        var refused = Assert.IsType<ParseResult<JudgeOperation.JudgeArguments>.Refused>(
            JudgeOperation.Parse(["--race", "cand1.patch", option]));
        Assert.Contains(option, refused.Message, StringComparison.Ordinal);
        Assert.Contains("--combine", refused.Message, StringComparison.Ordinal);
        Assert.Contains(JudgeOperation.Usage, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_parse_still_refuses_an_unknown_option()
    {
        var refused = Assert.IsType<ParseResult<JudgeOperation.JudgeArguments>.Refused>(
            JudgeOperation.Parse(["--combine", "cand1.patch", "--frobnicate"]));
        Assert.Contains("'--frobnicate' is not a fuse judge option", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_render_names_the_bisect_outcome_and_the_shadow_tests_and_failing_tests_are_problems()
    {
        var rendered = JudgeOperation.Render(ReportWithBisectAndTests(), json: false);

        Assert.Equal(Outcome.ProblemsFound, rendered.Outcome);
        Assert.Contains("bisect: green subset cand1; failing cand2", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("  failing: cand2: CS1061", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("tests: 2 passed, 1 failed, 0 skipped (42 ms)", rendered.Text, StringComparison.Ordinal);
        Assert.Contains("failed: Lib.Tests.CalcTests.Adds:", rendered.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_render_json_carries_the_bisect_outcome_and_the_shadow_test_summary()
    {
        var rendered = JudgeOperation.Render(ReportWithBisectAndTests(), json: true);

        Assert.Equal(Outcome.ProblemsFound, rendered.Outcome);
        using var parsed = JsonDocument.Parse(rendered.Text);
        var bisect = parsed.RootElement.GetProperty("bisect");
        Assert.Equal("cand1", bisect.GetProperty("greenSubset")[0].GetString());
        Assert.Equal("cand2", bisect.GetProperty("failingCandidates")[0].GetString());
        Assert.Contains("CS1061", bisect.GetProperty("failureReasons").GetProperty("cand2").GetString(), StringComparison.Ordinal);
        Assert.Contains("1 failed", parsed.RootElement.GetProperty("testOutput").GetString(), StringComparison.Ordinal);
        Assert.False(parsed.RootElement.GetProperty("testsPassed").GetBoolean());
    }

    [Fact]
    public void Feature_reports_map_a_bisect_outcome_and_the_shadow_test_fields_onto_the_report()
    {
        var verdict = new JudgeVerdict(
            "combine",
            Clean: false,
            Summary: "combined 1 of 2 introduces 1 error, 1 conflict",
            Verdicts: [],
            Conflicts: ["second: hunks overlap first in Lib/Calc.cs"],
            Bisect: new BisectOutcome(
                ["first"],
                ["second"],
                new Dictionary<string, string> { ["second"] = "CS1061: 'Calc' does not contain a definition for 'Add'" }));

        var report = FeatureReports.ToJudgeReport(verdict, "2 passed, 0 failed, 0 skipped (7 ms)", testsPassed: true);

        Assert.NotNull(report.Bisect);
        Assert.Equal(["first"], report.Bisect.GreenSubset);
        Assert.Equal(["second"], report.Bisect.FailingCandidates);
        Assert.Equal("CS1061: 'Calc' does not contain a definition for 'Add'", report.Bisect.FailureReasons["second"]);
        Assert.Equal("2 passed, 0 failed, 0 skipped (7 ms)", report.TestOutput);
        Assert.True(report.TestsPassed);

        var plain = FeatureReports.ToJudgeReport(new JudgeVerdict("race", Clean: true, Summary: "best of 1: cand1 compiles with no errors introduced", Winner: "cand1"));
        Assert.Null(plain.Bisect);
        Assert.Null(plain.TestOutput);
        Assert.Null(plain.TestsPassed);
    }

    [Fact]
    public async Task Shadow_tester_names_why_no_test_ran_for_a_verdict_it_cannot_run_over()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var tester = new JudgeShadowTester(engine.Workspace);
        var generation = engine.Workspace.PinGeneration();
        var cancellationToken = TestContext.Current.CancellationToken;

        var race = await tester.RunAsync(
            new JudgeVerdict("race", Clean: true, Summary: "best of 1: cand1 compiles with no errors introduced", Winner: "cand1"),
            generation,
            cancellationToken);
        Assert.Null(race.TestsPassed);
        Assert.Contains("not to a race verdict", race.TestOutput, StringComparison.Ordinal);

        var notClean = await tester.RunAsync(
            new JudgeVerdict("combine", Clean: false, Summary: "combined 1 of 1 introduces 1 error"),
            generation,
            cancellationToken);
        Assert.Null(notClean.TestsPassed);
        Assert.Contains("does not compile cleanly", notClean.TestOutput, StringComparison.Ordinal);

        var noFork = await tester.RunAsync(
            new JudgeVerdict("combine", Clean: true, Summary: "combined 1 of 1 with no errors introduced"),
            generation,
            cancellationToken);
        Assert.Null(noFork.TestsPassed);
        Assert.Contains("was not kept", noFork.TestOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shadow_tests_over_a_clean_combined_fork_pass_when_the_change_keeps_every_test_green()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var patch = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var verdict = await CombinedVerdictAsync(engine, "clean", patch);
        Assert.True(verdict.Clean);
        Assert.NotNull(verdict.CombinedSolution);

        var outcome = await new JudgeShadowTester(engine.Workspace)
            .RunAsync(verdict, engine.Workspace.PinGeneration(), TestContext.Current.CancellationToken);

        Assert.True(outcome.TestsPassed);
        Assert.Equal(4, outcome.Passed);
        Assert.Equal(0, outcome.Failed);
        Assert.Contains("4 passed, 0 failed, 0 skipped", outcome.TestOutput, StringComparison.Ordinal);
        Assert.Contains("a * b;", engine.Repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Shadow_tests_over_a_clean_combined_fork_fail_when_the_change_breaks_a_test()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var patch = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 1;");
        var verdict = await CombinedVerdictAsync(engine, "breaking", patch);
        Assert.True(verdict.Clean);
        Assert.NotNull(verdict.CombinedSolution);

        var outcome = await new JudgeShadowTester(engine.Workspace)
            .RunAsync(verdict, engine.Workspace.PinGeneration(), TestContext.Current.CancellationToken);

        Assert.False(outcome.TestsPassed);
        Assert.Equal(1, outcome.Failed);
        Assert.Contains("CalcTests.Multiplies", outcome.TestOutput, StringComparison.Ordinal);
        Assert.Contains("a * b;", engine.Repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    /// <summary>A combine report with a bisect outcome and a failing shadow test summary, as the engine answers it.</summary>
    private static JudgeReport ReportWithBisectAndTests() => new(
        "combine",
        Clean: true,
        Summary: "combined 2 of 2 with no errors introduced",
        Winner: null,
        Verdicts: [new JudgeReport.CandidateVerdict("cand1", 1, true, 0)],
        Conflicts: [],
        Bisect: new JudgeBisectReport(
            ["cand1"],
            ["cand2"],
            new Dictionary<string, string> { ["cand2"] = "CS1061: 'Calc' does not contain a definition for 'Add'" }),
        TestOutput: "2 passed, 1 failed, 0 skipped (42 ms)\nfailed: Lib.Tests.CalcTests.Adds: Assert.Equal() Failure: Expected: 3, Actual: 4",
        TestsPassed: false);

    /// <summary>Scores one candidate in combine mode, with the bisect ask that keeps its combined fork for shadow testing.</summary>
    private static async Task<JudgeVerdict> CombinedVerdictAsync(InProcessEngine engine, string name, string diff)
    {
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var budget = new JudgeBudget(JudgeLimits.MaxCandidates, JudgeLimits.MaxDiffBytes, JudgeLimits.MaxTotalDiffBytes);
        return await service.RunAsync(
            [new JudgeCandidate(name, diff)],
            JudgeMode.Combine,
            budget,
            true,
            TestContext.Current.CancellationToken);
    }

    /// <summary>The git diff of replacing oldText with newText in the file, with the file restored after.</summary>
    private static string PatchFor(InProcessEngine engine, string relative, string oldText, string newText)
    {
        engine.Repo.Replace(relative, oldText, newText);
        try
        {
            return FixtureRepo.Run(engine.Repo.Root.Path, "git", "diff", "--no-color", "--", relative);
        }
        finally
        {
            engine.Repo.Replace(relative, newText, oldText);
        }
    }
}
