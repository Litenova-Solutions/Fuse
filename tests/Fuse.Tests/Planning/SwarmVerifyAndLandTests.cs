using Fuse.Check.Model;
using Fuse.Operations;
using Fuse.Operations.Swarm;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Planning;

/// <summary>
///     Covers <c>fuse swarm verify</c> and <c>fuse swarm land</c>: argument parsing, the strict green landing
///     rule read off a judge report, per-slice outcomes, and the client operations against a fake engine over
///     real slot and integration worktrees (the engine merge, shadow tests, and ledger stay engine-side).
/// </summary>
public class SwarmVerifyAndLandTests
{
    /// <summary>A fake engine: records every request and answers from the test's handler.</summary>
    private sealed class FakeEngine
    {
        /// <summary>Every request the operation sent, in order.</summary>
        public List<EngineRequest> Requests { get; } = [];

        /// <summary>The answer for the next request.</summary>
        public required Func<EngineRequest, EngineResponse> Answer { get; init; }

        /// <summary>Sends one request to the fake engine.</summary>
        public Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> Send =>
            (root, request, timeout, cancellationToken) =>
            {
                Requests.Add(request);
                return Task.FromResult(Answer(request));
            };

        /// <summary>The judge specs sent so far, in order.</summary>
        public JudgeRequest[] JudgeSpecs => [.. Requests.OfType<EngineRequest.Judge>().Select(request => request.Spec)];
    }

    /// <summary>One plan slice entry for a fake plan report.</summary>
    /// <param name="sliceId">Slice identifier.</param>
    /// <param name="status">Ledger status.</param>
    /// <param name="wave">Wave index.</param>
    /// <param name="worktreePath">Slot worktree path, if the slice holds one.</param>
    /// <param name="dependencies">Upstream slice ids.</param>
    /// <param name="ownedFiles">The repository-relative files the slice owns.</param>
    /// <returns>The slice entry.</returns>
    private static PlanReport.SliceEntry Slice(
        string sliceId,
        string status,
        int wave = 0,
        string? worktreePath = null,
        string[]? dependencies = null,
        string[]? ownedFiles = null) =>
        new(sliceId, "key-" + sliceId, wave, "backend", 1, status)
        {
            Dependencies = dependencies ?? [],
            WorktreePath = worktreePath,
            OwnedFiles = ownedFiles ?? [],
        };

    /// <summary>A plan report answering status for <paramref name="slices"/> at the given oids.</summary>
    /// <param name="planId">Plan identifier.</param>
    /// <param name="baseOid">Plan base commit.</param>
    /// <param name="integrationOid">Ledger integration commit.</param>
    /// <param name="slices">The plan slices.</param>
    /// <returns>The status report.</returns>
    private static PlanReport StatusReport(string planId, string baseOid, string integrationOid, params PlanReport.SliceEntry[] slices) =>
        new("status", planId, BaseHeadOid: baseOid, IntegrationOid: integrationOid, Slices: slices);

    /// <summary>A clean combine verdict for one candidate name.</summary>
    /// <param name="name">Candidate (slice) name.</param>
    /// <param name="rank">One-based rank.</param>
    /// <returns>The compiling verdict.</returns>
    private static JudgeReport.CandidateVerdict CleanVerdict(string name, int rank = 1) =>
        new(name, rank, true, 0, ElapsedMs: 10);

    /// <summary>A judge report over <paramref name="verdicts"/> with the given gate fields.</summary>
    /// <param name="verdicts">Per-candidate verdicts.</param>
    /// <param name="clean">Whether the combined fork compiled.</param>
    /// <param name="testsPassed">Shadow test outcome, or null when none ran.</param>
    /// <param name="testOutput">Shadow test summary text.</param>
    /// <param name="omitted">Omitted test projects.</param>
    /// <param name="unprepared">Unprepared test projects.</param>
    /// <param name="conflicts">Report conflicts.</param>
    /// <param name="bisect">Bisect outcome, if any.</param>
    /// <returns>The judge report.</returns>
    private static JudgeReport Report(
        JudgeReport.CandidateVerdict[] verdicts,
        bool clean = true,
        bool? testsPassed = true,
        string? testOutput = "passed",
        int omitted = 0,
        int unprepared = 0,
        string[]? conflicts = null,
        JudgeBisectReport? bisect = null) =>
        new("combine", clean, "judged", Verdicts: verdicts, Conflicts: conflicts ?? [], Bisect: bisect, TestOutput: testOutput, TestsPassed: testsPassed, OmittedTestProjects: omitted, UnpreparedTestProjects: unprepared);

    [Fact]
    public void Verify_arguments_parse_plan_wave_and_json()
    {
        var parsed = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["verify", "plan-a", "--wave", "2", "--json"])).Value;
        Assert.Equal(SwarmArguments.OperationMode.Verify, parsed.Mode);
        Assert.Equal("plan-a", parsed.PlanId);
        Assert.Equal(2, parsed.Wave);
        Assert.True(parsed.Json);
        Assert.False(parsed.Apply);

        var equals = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["verify", "plan-a", "--wave=0"])).Value;
        Assert.Equal(0, equals.Wave);
        Assert.False(equals.Json);
    }

    [Fact]
    public void Land_arguments_parse_apply_and_json()
    {
        var parsed = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["land", "plan-b", "--apply", "--json"])).Value;
        Assert.Equal(SwarmArguments.OperationMode.Land, parsed.Mode);
        Assert.Equal("plan-b", parsed.PlanId);
        Assert.True(parsed.Apply);
        Assert.True(parsed.Json);
        Assert.Null(parsed.Wave);
    }

    [Fact]
    public void Verify_arguments_parse_repeatable_slice_ids_and_refuse_them_on_land()
    {
        var parsed = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["verify", "p1", "--slice", "w0-s1", "--slice=w0-s2", "--no-tests"])).Value;
        Assert.Equal(SwarmArguments.OperationMode.Verify, parsed.Mode);
        Assert.Equal("p1", parsed.PlanId);
        Assert.True(parsed.NoTests);
        Assert.Equal(["w0-s1", "w0-s2"], parsed.SliceIds ?? []);

        var none = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["verify", "p1"])).Value;
        Assert.Null(none.SliceIds);

        var land = Assert.IsType<ParseResult<SwarmArguments>.Refused>(
            SwarmArguments.Parse(["land", "p1", "--slice", "w0-s1"]));
        Assert.Contains("--slice applies to verify, not land", land.Message, StringComparison.Ordinal);
        Assert.IsType<ParseResult<SwarmArguments>.Refused>(SwarmArguments.Parse(["verify", "p1", "--slice"]));
        Assert.IsType<ParseResult<SwarmArguments>.Refused>(SwarmArguments.Parse(["verify", "p1", "--slice="]));
    }

    [Fact]
    public void Verify_and_land_arguments_parse_no_tests()
    {
        var verify = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["verify", "plan-a", "--no-tests"])).Value;
        Assert.True(verify.NoTests);

        var land = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["land", "plan-b", "--apply", "--no-tests"])).Value;
        Assert.True(land.NoTests);
        Assert.True(land.Apply);

        var defaults = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["verify", "plan-a"])).Value;
        Assert.False(defaults.NoTests);
    }

    [Fact]
    public void Swarm_arguments_refuse_mode_misuse_and_bad_values()
    {
        string[][] refused =
        [
            [],
            ["verify"],
            ["land"],
            ["verify", "plan-a", "--apply"],
            ["land", "plan-a", "--wave", "1"],
            ["verify", "plan-a", "plan-b"],
            ["verify", "plan-a", "--wave"],
            ["verify", "plan-a", "--wave", "-1"],
            ["verify", "plan-a", "--wave", "soon"],
            ["verify", "plan-a", "--bogus"],
            ["verify", "../outside"],
            ["verify", "a/b"],
            ["verify", "Plan-Upper"],
            ["verify", "-leading-hyphen"],
            ["dance", "plan-a"],
        ];
        foreach (var args in refused)
            Assert.IsType<ParseResult<SwarmArguments>.Refused>(SwarmArguments.Parse(args));
    }

    [Fact]
    public void Swarm_arguments_take_the_plan_after_the_separator()
    {
        var parsed = Assert.IsType<ParseResult<SwarmArguments>.Parsed>(
            SwarmArguments.Parse(["verify", "--", "plan-a"])).Value;
        Assert.Equal("plan-a", parsed.PlanId);
    }

    [Fact]
    public void Strict_green_rule_passes_only_when_every_clause_holds()
    {
        var green = SwarmVerifyOperation.GreenRuleOf(Report([CleanVerdict("w1-s1")]));
        Assert.True(green.Passed);
        Assert.True(green.Compiles);
        Assert.True(green.TestsRule);
        Assert.True(green.FrontendGatePassed);
        Assert.True(green.NoStaleContracts);

        Assert.False(SwarmVerifyOperation.GreenRuleOf(Report([CleanVerdict("w1-s1")], clean: false)).Passed);
        Assert.False(SwarmVerifyOperation.GreenRuleOf(Report([CleanVerdict("w1-s1")], omitted: 1)).Passed);
        Assert.False(SwarmVerifyOperation.GreenRuleOf(Report([CleanVerdict("w1-s1")], unprepared: 2)).Passed);
        Assert.False(SwarmVerifyOperation.GreenRuleOf(Report([CleanVerdict("w1-s1")], testsPassed: false)).Passed);
    }

    [Fact]
    public void Strict_green_rule_treats_no_affected_tests_as_green_and_other_nulls_as_not()
    {
        var noAffected = SwarmVerifyOperation.GreenRuleOf(Report(
            [CleanVerdict("w1-s1")],
            testsPassed: null,
            testOutput: "shadow tests were not run: no test project is affected by the combined fork"));
        Assert.True(noAffected.TestsRule);
        Assert.True(noAffected.Passed);

        var unknown = SwarmVerifyOperation.GreenRuleOf(Report(
            [CleanVerdict("w1-s1")],
            testsPassed: null,
            testOutput: "shadow tests were not run: the combined fork was not kept for shadow testing"));
        Assert.False(unknown.TestsRule);
        Assert.False(unknown.Passed);
    }

    [Fact]
    public void Strict_green_rule_holds_the_tests_clause_when_tests_were_skipped()
    {
        var skipped = Report([CleanVerdict("w1-s1")], testsPassed: null, testOutput: null);
        var rule = SwarmVerifyOperation.GreenRuleOf(skipped, skipTests: true);
        Assert.True(rule.TestsRule);
        Assert.True(rule.Passed);

        var notSkipped = SwarmVerifyOperation.GreenRuleOf(skipped);
        Assert.False(notSkipped.TestsRule);
        Assert.False(notSkipped.Passed);
    }

    [Fact]
    public void Strict_green_rule_names_frontend_errors_and_stale_contracts()
    {
        var frontendError = new ReportedError(new CompilerError("src/App.ts", 3, 5, "TS2304", "cannot find name"));
        var frontend = SwarmVerifyOperation.GreenRuleOf(Report([
            new JudgeReport.CandidateVerdict("w1-s1", 1, true, 1, Errors: [frontendError]),
        ]));
        Assert.False(frontend.FrontendGatePassed);
        Assert.False(frontend.Passed);

        var stale = SwarmVerifyOperation.GreenRuleOf(Report(
            [CleanVerdict("w1-s1")],
            conflicts: ["stale contract artifact: modified contract DTO (Dto.cs) without updating OpenAPI artifact (api.json)"]));
        Assert.False(stale.NoStaleContracts);
        Assert.False(stale.Passed);

        var mergeConflict = SwarmVerifyOperation.GreenRuleOf(Report(
            [CleanVerdict("w1-s1")],
            conflicts: ["w1-s1: patch does not apply"]));
        Assert.True(mergeConflict.NoStaleContracts);
    }

    [Fact]
    public void Slice_outcomes_pass_the_bisect_green_subset_and_fail_the_rest_with_partners()
    {
        var bisect = new JudgeBisectReport(
            GreenSubset: ["w1-s1"],
            FailingCandidates: ["w1-s2"],
            FailureReasons: new Dictionary<string, string> { ["w1-s2"] = "Lib/B.cs(3,5): error CS0103: missing" });
        var report = Report(
            [
                CleanVerdict("w1-s1"),
                new JudgeReport.CandidateVerdict("w1-s2", 2, false, 1),
            ],
            clean: false,
            bisect: bisect);
        var judged = new[] { Slice("w1-s1", "claimed"), Slice("w1-s2", "claimed") };
        var touched = new Dictionary<string, string[]>
        {
            ["w1-s1"] = ["Lib/A.cs"],
            ["w1-s2"] = ["Lib/A.cs", "Lib/B.cs"],
        };

        var outcomes = SwarmVerifyOperation.SliceOutcomes(report, judged, touched, judged);

        Assert.True(outcomes[0].Passed);
        Assert.Empty(outcomes[0].Errors);
        Assert.False(outcomes[1].Passed);
        Assert.Contains("Lib/B.cs(3,5): error CS0103: missing", outcomes[1].Errors);
        Assert.Equal(["w1-s1"], outcomes[1].ConflictPartners);
        Assert.Equal(["w1-s2"], outcomes[0].ConflictPartners);
    }

    [Fact]
    public void Slice_outcomes_fail_every_slice_when_the_gate_fails()
    {
        var report = Report([CleanVerdict("w1-s1"), CleanVerdict("w1-s2", 2)], testsPassed: false);
        var judged = new[] { Slice("w1-s1", "claimed"), Slice("w1-s2", "claimed") };
        var touched = new Dictionary<string, string[]> { ["w1-s1"] = [], ["w1-s2"] = [] };

        var outcomes = SwarmVerifyOperation.SliceOutcomes(report, judged, touched, judged);

        Assert.All(outcomes, outcome => Assert.False(outcome.Passed));
        Assert.Contains(outcomes[0].Errors, error => error.Contains("shadow tests failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Slice_outcomes_record_landed_deps_and_unclassified_slices()
    {
        var report = Report(
            [CleanVerdict("w1-s1")],
            testsPassed: null,
            testOutput: "shadow tests were not run: no test project is affected by the combined fork",
            bisect: new JudgeBisectReport(
                GreenSubset: ["w1-s1"],
                FailingCandidates: [],
                FailureReasons: []));
        var judged = new[] { Slice("w1-s1", "claimed", dependencies: ["w0-s0"]) };
        var all = new[] { Slice("w0-s0", "landed"), judged[0] };

        var outcomes = SwarmVerifyOperation.SliceOutcomes(report, judged, new Dictionary<string, string[]> { ["w1-s1"] = [] }, all);
        Assert.True(outcomes[0].Passed);
        Assert.Equal(["w0-s0"], outcomes[0].LandedDeps);

        var unclassifiedReport = Report(
            [new JudgeReport.CandidateVerdict("w1-s2", 1, false, 0)],
            clean: false,
            bisect: new JudgeBisectReport(GreenSubset: [], FailingCandidates: [], FailureReasons: []),
            testsPassed: null,
            testOutput: "shadow tests were not run: no test project is affected by the combined fork");
        var unclassified = SwarmVerifyOperation.SliceOutcomes(
            unclassifiedReport with { UnclassifiedCandidates = ["w1-s2"] },
            [Slice("w1-s2", "claimed")],
            new Dictionary<string, string[]> { ["w1-s2"] = [] },
            [Slice("w1-s2", "claimed")]);
        Assert.False(unclassified[0].Passed);
        Assert.Contains(unclassified[0].Errors, error => error.Contains("unclassified", StringComparison.Ordinal));
    }

    [Fact]
    public void Slice_outcomes_queue_rework_for_an_edit_another_slice_owns()
    {
        var report = Report([CleanVerdict("w0-s1")]);
        var judged = new[]
        {
            Slice("w0-s1", "claimed", ownedFiles: ["Lib/A.cs"]),
            Slice("w0-s2", "claimed", ownedFiles: ["Lib/B.cs"]),
        };
        var touched = new Dictionary<string, string[]> { ["w0-s1"] = ["Lib/A.cs", "Lib\\B.cs"] };

        var outcomes = SwarmVerifyOperation.SliceOutcomes(report, [judged[0]], touched, judged);

        Assert.False(outcomes[0].Passed);
        Assert.Contains("out-of-scope edit: 'Lib/B.cs' is owned by slice 'w0-s2'", outcomes[0].Errors);
        Assert.Equal(["w0-s2"], outcomes[0].ConflictPartners);

        var inScope = SwarmVerifyOperation.SliceOutcomes(
            report,
            [judged[0]],
            new Dictionary<string, string[]> { ["w0-s1"] = ["Lib/A.cs"] },
            judged);
        Assert.True(inScope[0].Passed);
        Assert.Empty(inScope[0].ConflictPartners);
    }

    /// <summary>The fixture repository's HEAD commit.</summary>
    /// <param name="repo">The fixture repository.</param>
    /// <returns>The HEAD oid.</returns>
    private static string HeadOid(FixtureRepo repo) =>
        FixtureRepo.Run(repo.Path, "git", "rev-parse", "HEAD").Trim();

    /// <summary>Adds one detached slot worktree of the plan pool at HEAD.</summary>
    /// <param name="repo">The fixture repository.</param>
    /// <param name="planId">Plan identifier naming the pool.</param>
    /// <param name="slotName">Slot folder name inside the pool.</param>
    /// <returns>The slot path.</returns>
    private static string AddSlot(FixtureRepo repo, string planId, string slotName)
    {
        var slot = Path.Combine(SwarmVerifyOperation.PoolPath(repo.Root, planId), slotName);
        Directory.CreateDirectory(Path.GetDirectoryName(slot)!);
        FixtureRepo.Run(repo.Path, "git", "worktree", "add", "--detach", slot, "HEAD");
        return slot;
    }

    /// <summary>Removes the plan pool worktrees and folder so a test leaves no local state behind.</summary>
    /// <param name="repo">The fixture repository.</param>
    /// <param name="planId">Plan identifier naming the pool.</param>
    private static void CleanupPool(FixtureRepo repo, string planId)
    {
        var pool = SwarmVerifyOperation.PoolPath(repo.Root, planId);
        try
        {
            if (Directory.Exists(pool))
            {
                foreach (var worktree in Directory.EnumerateDirectories(pool))
                {
                    try
                    {
                        FixtureRepo.Run(repo.Path, "git", "worktree", "remove", "--force", worktree);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                Directory.Delete(pool, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Sets a commit identity on the fixture repository, as a developer machine would hold.</summary>
    /// <param name="repo">The fixture repository.</param>
    private static void SetCommitIdentity(FixtureRepo repo)
    {
        FixtureRepo.Run(repo.Path, "git", "config", "user.email", "t@example.com");
        FixtureRepo.Run(repo.Path, "git", "config", "user.name", "t");
    }

    [Fact]
    public async Task Verify_judges_the_warm_main_workspace_before_any_slice_lands()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var planId = "test-verify-clean";
        var baseOid = HeadOid(repo);
        var slot = AddSlot(repo, planId, "slot-1");
        File.WriteAllText(Path.Combine(slot, "Lib/A.cs"), "public class A { public int X => 1; }\n");
        var engine = new FakeEngine
        {
            Answer = request => request switch
            {
                EngineRequest.PlanStatus => new EngineResponse.PlanReportAnswered(
                    StatusReport(planId, baseOid, baseOid, Slice("w1-s1", "claimed", worktreePath: slot))),
                EngineRequest.Judge => new EngineResponse.JudgeAnswered(Report([CleanVerdict("w1-s1")])),
                EngineRequest.PlanRecordVerify => new EngineResponse.PlanReportAnswered(new PlanReport("verified", planId)),
                _ => throw new InvalidOperationException(request.GetType().Name),
            },
        };
        var original = SwarmVerifyOperation.Transport;
        SwarmVerifyOperation.Transport = engine.Send;
        try
        {
            var result = await SwarmVerifyOperation.RunAsync(repo.Root, ["verify", planId], TestContext.Current.CancellationToken);

            Assert.Equal(Outcome.Clean, result.Outcome);
            var spec = Assert.Single(engine.JudgeSpecs);
            Assert.True(spec.Bisect);
            Assert.True(spec.RunTests);
            var candidate = Assert.Single(spec.Candidates);
            Assert.Equal("w1-s1", candidate.Name);
            Assert.Equal(repo.Root.Path, candidate.WorktreeRoot);
            Assert.False(Directory.Exists(SwarmVerifyOperation.IntegrationPath(repo.Root, planId)));
            Assert.Contains("public int X", candidate.Diff, StringComparison.Ordinal);
            var record = Assert.Single(engine.Requests.OfType<EngineRequest.PlanRecordVerify>());
            Assert.Equal("w1-s1", record.SliceId);
            Assert.True(record.Passed);
        }
        finally
        {
            SwarmVerifyOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Verify_with_slice_ids_judges_only_the_named_slice()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var planId = "test-verify-slice";
        var baseOid = HeadOid(repo);
        var slot1 = AddSlot(repo, planId, "slot-1");
        var slot2 = AddSlot(repo, planId, "slot-2");
        File.WriteAllText(Path.Combine(slot1, "Lib/A.cs"), "public class A { public int X => 1; }\n");
        File.WriteAllText(Path.Combine(slot2, "Lib/C.cs"), "public class C {}\n");
        var engine = new FakeEngine
        {
            Answer = request => request switch
            {
                EngineRequest.PlanStatus => new EngineResponse.PlanReportAnswered(StatusReport(
                    planId,
                    baseOid,
                    baseOid,
                    Slice("w0-s1", "claimed", worktreePath: slot1),
                    Slice("w0-s2", "claimed", worktreePath: slot2))),
                EngineRequest.Judge => new EngineResponse.JudgeAnswered(Report([CleanVerdict("w0-s1")])),
                EngineRequest.PlanRecordVerify => new EngineResponse.PlanReportAnswered(new PlanReport("verified", planId)),
                _ => throw new InvalidOperationException(request.GetType().Name),
            },
        };
        var original = SwarmVerifyOperation.Transport;
        SwarmVerifyOperation.Transport = engine.Send;
        try
        {
            var result = await SwarmVerifyOperation.RunAsync(
                repo.Root,
                ["verify", planId, "--slice", "w0-s1"],
                TestContext.Current.CancellationToken);

            Assert.Equal(Outcome.Clean, result.Outcome);
            var candidate = Assert.Single(Assert.Single(engine.JudgeSpecs).Candidates);
            Assert.Equal("w0-s1", candidate.Name);
            var record = Assert.Single(engine.Requests.OfType<EngineRequest.PlanRecordVerify>());
            Assert.Equal("w0-s1", record.SliceId);
            Assert.True(record.Passed);

            var missing = await SwarmVerifyOperation.RunAsync(
                repo.Root,
                ["verify", planId, "--slice", "w9-s9"],
                TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.Unanswered, missing.Outcome);
            Assert.Contains("w9-s9", missing.Text, StringComparison.Ordinal);
            Assert.Single(engine.JudgeSpecs);
        }
        finally
        {
            SwarmVerifyOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Verify_passes_the_no_tests_flag_through_the_gate()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var planId = "test-verify-no-tests";
        var baseOid = HeadOid(repo);
        var slot = AddSlot(repo, planId, "slot-1");
        File.WriteAllText(Path.Combine(slot, "Lib/A.cs"), "public class A { public int X => 1; }\n");
        var engine = new FakeEngine
        {
            Answer = request => request switch
            {
                EngineRequest.PlanStatus => new EngineResponse.PlanReportAnswered(
                    StatusReport(planId, baseOid, baseOid, Slice("w1-s1", "claimed", worktreePath: slot))),
                EngineRequest.Judge => new EngineResponse.JudgeAnswered(Report(
                    [CleanVerdict("w1-s1")],
                    testsPassed: null,
                    testOutput: null)),
                EngineRequest.PlanRecordVerify => new EngineResponse.PlanReportAnswered(new PlanReport("verified", planId)),
                _ => throw new InvalidOperationException(request.GetType().Name),
            },
        };
        var original = SwarmVerifyOperation.Transport;
        SwarmVerifyOperation.Transport = engine.Send;
        try
        {
            var result = await SwarmVerifyOperation.RunAsync(
                repo.Root,
                ["verify", planId, "--no-tests"],
                TestContext.Current.CancellationToken);

            Assert.Equal(Outcome.Clean, result.Outcome);
            Assert.False(Assert.Single(engine.JudgeSpecs).RunTests);
            var record = Assert.Single(engine.Requests.OfType<EngineRequest.PlanRecordVerify>());
            Assert.True(record.Passed);
            Assert.Empty(record.Errors);
        }
        finally
        {
            SwarmVerifyOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Verify_queues_rework_with_caused_by_errors_and_the_brief_pointer()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var planId = "test-verify-rework";
        var baseOid = HeadOid(repo);
        var slot = AddSlot(repo, planId, "slot-1");
        File.WriteAllText(Path.Combine(slot, "Lib/A.cs"), "public class A { void M() => Missing(); }\n");
        var error = new ReportedError(new CompilerError("Lib/A.cs", 1, 30, "CS0103", "The name 'Missing' does not exist"))
        {
            CausedBy = "worker-9",
        };
        var engine = new FakeEngine
        {
            Answer = request => request switch
            {
                EngineRequest.PlanStatus => new EngineResponse.PlanReportAnswered(
                    StatusReport(planId, baseOid, baseOid, Slice("w1-s1", "claimed", worktreePath: slot))),
                EngineRequest.Judge => new EngineResponse.JudgeAnswered(Report(
                    [new JudgeReport.CandidateVerdict("w1-s1", 1, false, 1, Errors: [error])],
                    clean: false,
                    testsPassed: null,
                    testOutput: "shadow tests were not run: the combined fork does not compile cleanly")),
                EngineRequest.PlanRecordVerify => new EngineResponse.PlanReportAnswered(new PlanReport("rework", planId)),
                _ => throw new InvalidOperationException(request.GetType().Name),
            },
        };
        var original = SwarmVerifyOperation.Transport;
        SwarmVerifyOperation.Transport = engine.Send;
        try
        {
            var result = await SwarmVerifyOperation.RunAsync(repo.Root, ["verify", planId], TestContext.Current.CancellationToken);

            Assert.Equal(Outcome.ProblemsFound, result.Outcome);
            Assert.Contains("rework brief: fuse plan status --rework w1-s1", result.Text, StringComparison.Ordinal);
            var record = Assert.Single(engine.Requests.OfType<EngineRequest.PlanRecordVerify>());
            Assert.False(record.Passed);
            Assert.Contains(record.Errors, line => line.Contains("(caused by worker-9)", StringComparison.Ordinal));
        }
        finally
        {
            SwarmVerifyOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Verify_refuses_without_completed_slices_and_filters_by_wave()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/A.cs"] = "public class A {}\n" });
        var planId = "test-verify-wave";
        var baseOid = HeadOid(repo);
        var slot0 = AddSlot(repo, planId, "slot-1");
        var slot1 = AddSlot(repo, planId, "slot-2");
        File.WriteAllText(Path.Combine(slot0, "Lib/A.cs"), "public class A { public int Y => 2; }\n");
        File.WriteAllText(Path.Combine(slot1, "Lib/A.cs"), "public class A { public int Z => 3; }\n");
        var engine = new FakeEngine
        {
            Answer = request => request switch
            {
                EngineRequest.PlanStatus => new EngineResponse.PlanReportAnswered(StatusReport(
                    planId,
                    baseOid,
                    baseOid,
                    Slice("w0-s1", "claimed", wave: 0, worktreePath: slot0),
                    Slice("w1-s1", "claimed", wave: 1, worktreePath: slot1),
                    Slice("w1-s2", "pending", wave: 1))),
                EngineRequest.Judge => new EngineResponse.JudgeAnswered(Report([CleanVerdict("w1-s1")])),
                EngineRequest.PlanRecordVerify => new EngineResponse.PlanReportAnswered(new PlanReport("verified", planId)),
                _ => throw new InvalidOperationException(request.GetType().Name),
            },
        };
        var original = SwarmVerifyOperation.Transport;
        SwarmVerifyOperation.Transport = engine.Send;
        try
        {
            var none = await SwarmVerifyOperation.RunAsync(
                repo.Root,
                ["verify", planId, "--wave", "7"],
                TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.Unanswered, none.Outcome);
            Assert.Empty(engine.JudgeSpecs);

            var result = await SwarmVerifyOperation.RunAsync(
                repo.Root,
                ["verify", planId, "--wave", "1"],
                TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.Clean, result.Outcome);
            var candidate = Assert.Single(Assert.Single(engine.JudgeSpecs).Candidates);
            Assert.Equal("w1-s1", candidate.Name);
        }
        finally
        {
            SwarmVerifyOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    /// <summary>A fake engine answering one land: status, indexed judge reports, and a landed record.</summary>
    /// <param name="planId">Plan identifier.</param>
    /// <param name="baseOid">Plan base and integration commit.</param>
    /// <param name="slices">The verified slices.</param>
    /// <param name="judge">Judge report by call index (0 is the land judge, 1 the re-verification).</param>
    /// <returns>The fake engine.</returns>
    private static FakeEngine LandFake(
        string planId,
        string baseOid,
        PlanReport.SliceEntry[] slices,
        Func<int, JudgeReport> judge)
    {
        var calls = 0;
        return new FakeEngine
        {
            Answer = request => request switch
            {
                EngineRequest.PlanStatus => new EngineResponse.PlanReportAnswered(StatusReport(planId, baseOid, baseOid, slices)),
                EngineRequest.Judge => new EngineResponse.JudgeAnswered(judge(calls++)),
                EngineRequest.PlanRecordLand => new EngineResponse.PlanReportAnswered(
                    new PlanReport("landed", planId, BaseHeadOid: baseOid, IntegrationOid: baseOid)),
                _ => throw new InvalidOperationException(request.GetType().Name),
            },
        };
    }

    /// <summary>A fixture repo with two slots: slot-1 rewrites Lib/A.cs, slot-2 rewrites Lib/B.cs.</summary>
    /// <param name="planId">Plan identifier naming the pool.</param>
    /// <param name="aContent">Slot-1's Lib/A.cs content.</param>
    /// <param name="bContent">Slot-2's Lib/B.cs content.</param>
    /// <returns>The repo, base oid, and slot paths.</returns>
    private static (FixtureRepo Repo, string BaseOid, string Slot1, string Slot2) LandRepo(string planId, string aContent, string bContent)
    {
        var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/A.cs"] = "public class A {}\n",
            ["Lib/B.cs"] = "public class B {}\n",
        });
        SetCommitIdentity(repo);
        var baseOid = HeadOid(repo);
        var slot1 = AddSlot(repo, planId, "slot-1");
        var slot2 = AddSlot(repo, planId, "slot-2");
        File.WriteAllText(Path.Combine(slot1, "Lib/A.cs"), aContent);
        File.WriteAllText(Path.Combine(slot2, "Lib/B.cs"), bContent);
        return (repo, baseOid, slot1, slot2);
    }

    /// <summary>The clean land judge report over both slices.</summary>
    /// <returns>The report.</returns>
    private static JudgeReport CleanLandReport() =>
        Report([CleanVerdict("w1-s1"), CleanVerdict("w1-s2", 2)]);

    /// <summary>The clean re-verification report over the materialized tree.</summary>
    /// <returns>The report.</returns>
    private static JudgeReport CleanReverifyReport() =>
        Report([CleanVerdict("integration")]);

    [Fact]
    public async Task Land_preview_commits_the_integration_ref_and_leaves_main_untouched()
    {
        var planId = "test-land-preview";
        var (repo, baseOid, slot1, slot2) = LandRepo(planId, "public class A { public int X => 1; }\n", "public class B { public int Y => 2; }\n");
        using var disposal = repo;
        var slices = new[]
        {
            Slice("w1-s1", "verified", worktreePath: slot1),
            Slice("w1-s2", "verified", worktreePath: slot2),
        };
        var engine = LandFake(planId, baseOid, slices, call => call % 2 == 0 ? CleanLandReport() : CleanReverifyReport());
        var original = SwarmLandOperation.Transport;
        SwarmLandOperation.Transport = engine.Send;
        try
        {
            var result = await SwarmLandOperation.RunAsync(repo.Root, ["land", planId], TestContext.Current.CancellationToken);

            Assert.Equal(Outcome.Clean, result.Outcome);
            Assert.Contains("preview only", result.Text, StringComparison.Ordinal);
            var integration = SwarmVerifyOperation.IntegrationPath(repo.Root, planId);
            Assert.Equal("public class A { public int X => 1; }\n", File.ReadAllText(Path.Combine(integration, "Lib/A.cs")));
            Assert.Equal("public class B { public int Y => 2; }\n", File.ReadAllText(Path.Combine(integration, "Lib/B.cs")));
            var refOid = FixtureRepo.Run(repo.Path, "git", "rev-parse", "refs/fuse-plans/" + planId).Trim();
            Assert.Equal(FixtureRepo.Run(integration, "git", "rev-parse", "HEAD").Trim(), refOid);
            Assert.Equal("public class A {}\n", repo.Read("Lib/A.cs"));
            var record = Assert.Single(engine.Requests.OfType<EngineRequest.PlanRecordLand>());
            Assert.Equal(["w1-s1", "w1-s2"], record.SliceIds);
            Assert.Equal(refOid, record.NewIntegrationOid);
        }
        finally
        {
            SwarmLandOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Land_apply_writes_the_landed_files_to_main()
    {
        var planId = "test-land-apply";
        var (repo, baseOid, slot1, slot2) = LandRepo(planId, "public class A { public int X => 1; }\n", "public class B { public int Y => 2; }\n");
        using var disposal = repo;
        var slices = new[]
        {
            Slice("w1-s1", "verified", worktreePath: slot1),
            Slice("w1-s2", "verified", worktreePath: slot2),
        };
        var engine = LandFake(planId, baseOid, slices, call => call % 2 == 0 ? CleanLandReport() : CleanReverifyReport());
        var original = SwarmLandOperation.Transport;
        SwarmLandOperation.Transport = engine.Send;
        try
        {
            var result = await SwarmLandOperation.RunAsync(repo.Root, ["land", planId, "--apply"], TestContext.Current.CancellationToken);

            Assert.Equal(Outcome.Clean, result.Outcome);
            Assert.Contains("wrote 2 landed file(s)", result.Text, StringComparison.Ordinal);
            Assert.Equal("public class A { public int X => 1; }\n", repo.Read("Lib/A.cs"));
            Assert.Equal("public class B { public int Y => 2; }\n", repo.Read("Lib/B.cs"));
            Assert.Equal(baseOid, HeadOid(repo));
        }
        finally
        {
            SwarmLandOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Land_rolls_the_integration_tree_back_when_reverification_fails()
    {
        var planId = "test-land-reverify";
        var (repo, baseOid, slot1, slot2) = LandRepo(planId, "public class A { public int X => 1; }\n", "public class B { public int Y => 2; }\n");
        using var disposal = repo;
        var slices = new[]
        {
            Slice("w1-s1", "verified", worktreePath: slot1),
            Slice("w1-s2", "verified", worktreePath: slot2),
        };
        var failing = Report(
            [new JudgeReport.CandidateVerdict("integration", 1, false, 1)],
            clean: false,
            testsPassed: null,
            testOutput: "shadow tests were not run: the combined fork does not compile cleanly");
        var engine = LandFake(planId, baseOid, slices, call => call == 0 ? CleanLandReport() : failing);
        var original = SwarmLandOperation.Transport;
        SwarmLandOperation.Transport = engine.Send;
        try
        {
            var result = await SwarmLandOperation.RunAsync(repo.Root, ["land", planId], TestContext.Current.CancellationToken);

            Assert.Equal(Outcome.ProblemsFound, result.Outcome);
            Assert.Contains("rolled back", result.Text, StringComparison.Ordinal);
            var integration = SwarmVerifyOperation.IntegrationPath(repo.Root, planId);
            Assert.Equal("public class A {}\n", File.ReadAllText(Path.Combine(integration, "Lib/A.cs")));
            Assert.Equal("", FixtureRepo.Run(integration, "git", "status", "--porcelain"));
            Assert.Throws<InvalidOperationException>(
                () => FixtureRepo.Run(repo.Path, "git", "rev-parse", "refs/fuse-plans/" + planId));
            Assert.Empty(engine.Requests.OfType<EngineRequest.PlanRecordLand>());
        }
        finally
        {
            SwarmLandOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Land_apply_refuses_a_dirty_target_and_a_moved_main_head()
    {
        var planId = "test-land-apply-refused";
        var (repo, baseOid, slot1, slot2) = LandRepo(planId, "public class A { public int X => 1; }\n", "public class B { public int Y => 2; }\n");
        using var disposal = repo;
        var slices = new[]
        {
            Slice("w1-s1", "verified", worktreePath: slot1),
            Slice("w1-s2", "verified", worktreePath: slot2),
        };
        var engine = LandFake(planId, baseOid, slices, call => call % 2 == 0 ? CleanLandReport() : CleanReverifyReport());
        var original = SwarmLandOperation.Transport;
        SwarmLandOperation.Transport = engine.Send;
        try
        {
            repo.Write("Lib/A.cs", "public class A { public int Dirty => 0; }\n");
            var dirty = await SwarmLandOperation.RunAsync(repo.Root, ["land", planId, "--apply"], TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.Unanswered, dirty.Outcome);
            Assert.Contains("dirty in the main working tree", dirty.Text, StringComparison.Ordinal);
            Assert.Equal("public class A { public int Dirty => 0; }\n", repo.Read("Lib/A.cs"));

            repo.Write("Lib/A.cs", "public class A {}\n");
            repo.Write("Lib/C.cs", "public class C {}\n");
            repo.Commit("advance main");
            var moved = await SwarmLandOperation.RunAsync(repo.Root, ["land", planId, "--apply"], TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.Unanswered, moved.Outcome);
            Assert.Contains("plan base", moved.Text, StringComparison.Ordinal);
            Assert.Equal("public class A {}\n", repo.Read("Lib/A.cs"));
            Assert.Throws<InvalidOperationException>(
                () => FixtureRepo.Run(repo.Path, "git", "rev-parse", "refs/fuse-plans/" + planId));
        }
        finally
        {
            SwarmLandOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }

    [Fact]
    public async Task Land_refuses_two_writers_of_one_file_and_unverified_slices()
    {
        var planId = "test-land-overlap";
        var (repo, baseOid, slot1, slot2) = LandRepo(planId, "public class A { public int X => 1; }\n", "public class B {}\n");
        using var disposal = repo;
        File.WriteAllText(Path.Combine(slot2, "Lib/A.cs"), "public class A { public int Other => 9; }\n");
        var slices = new[]
        {
            Slice("w1-s1", "verified", worktreePath: slot1),
            Slice("w1-s2", "verified", worktreePath: slot2),
        };
        var engine = LandFake(planId, baseOid, slices, call => call % 2 == 0 ? CleanLandReport() : CleanReverifyReport());
        var original = SwarmLandOperation.Transport;
        SwarmLandOperation.Transport = engine.Send;
        try
        {
            var overlap = await SwarmLandOperation.RunAsync(repo.Root, ["land", planId], TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.Unanswered, overlap.Outcome);
            Assert.Contains("same file", overlap.Text, StringComparison.Ordinal);
            var integration = SwarmVerifyOperation.IntegrationPath(repo.Root, planId);
            Assert.Equal("public class A {}\n", File.ReadAllText(Path.Combine(integration, "Lib/A.cs")));

            var pending = LandFake(planId, baseOid, [Slice("w1-s1", "pending")], _ => CleanLandReport());
            SwarmLandOperation.Transport = pending.Send;
            var none = await SwarmLandOperation.RunAsync(repo.Root, ["land", planId], TestContext.Current.CancellationToken);
            Assert.Equal(Outcome.Unanswered, none.Outcome);
            Assert.Contains("no verified slice", none.Text, StringComparison.Ordinal);
            Assert.Empty(pending.JudgeSpecs);
        }
        finally
        {
            SwarmLandOperation.Transport = original;
            CleanupPool(repo, planId);
        }
    }
}
