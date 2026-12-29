using System.Text;
using Fuse.Client;
using Fuse.Engine.Build;
using Fuse.Failures;
using Fuse.Judge;
using Fuse.Judge.Merge;
using Fuse.Judge.Model;
using Fuse.Operations;
using Fuse.Operations.Judge;
using Fuse.Operations.Refactor;
using Fuse.Operations.Session;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Refactor.AutoFix;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     The P0 hardening of <c>fuse judge</c> and the refactoring applier: the delta-bisect loops to a fixpoint
///     and reports unclassified candidates, judge errors name the candidate or session that wrote the cause
///     file, a candidate set from mixed worktrees is refused while one worktree judges against its own overlay,
///     a candidate touching a project or binary file conflicts whole, the diff loader sniffs binary untracked
///     files and keeps their mode, shadow tests report omitted and unprepared projects over a chunked run, the
///     applier holds one apply at a time and verifies deletes against HEAD, rollback reports what it could not
///     restore, and the auto-fix planner keeps verified fixes in other files while dropping unverified ones.
/// </summary>
public class JudgeAndRefactorHardeningTests : IDisposable
{
    private readonly string? _savedSession;

    public JudgeAndRefactorHardeningTests()
    {
        _savedSession = Environment.GetEnvironmentVariable(SessionOperation.SessionVariable);
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, null);
        RefactorApplier.SessionTransport = (root, request, timeout, cancellationToken) =>
            Task.FromResult<EngineResponse>(new EngineResponse.Acknowledged());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SessionOperation.SessionVariable, _savedSession);
        RefactorApplier.SessionTransport = (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Bisect_loops_to_a_fixpoint_along_a_dependency_chain()
    {
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            ["a", "b", "c"],
            Evaluator(
                subset => subset.Contains("a") && !subset.Contains("b")
                    ? (Clean: false, FirstError: "chain")
                    : subset.Contains("b") && !subset.Contains("c")
                        ? (Clean: false, FirstError: "chain")
                        : (Clean: true, FirstError: null),
                calls),
            TestContext.Current.CancellationToken);

        Assert.Equal(["a", "b", "c"], outcome.GreenSubset);
        Assert.Empty(outcome.FailingCandidates);
        Assert.True(calls.Count <= 6, $"the bisect evaluated {calls.Count} subsets, more than twice the 3 candidates");
    }

    [Fact]
    public async Task Bisect_reports_unclassified_candidates_when_the_evaluation_budget_runs_out()
    {
        // Six candidates spend a budget of twelve evaluations: six greedy trials, then each rejected
        // candidate needs a solo evaluation and pair evaluations against the three green partners, and
        // only the last partner conflicts, so the budget runs out during the second rejected candidate.
        var calls = new List<IReadOnlyList<string>>();
        var outcome = await DeltaBisector.BisectAsync(
            ["g-one", "g-two", "g-three", "x-one", "x-two", "x-three"],
            Evaluator(
                subset => subset.Contains("g-three") && subset.Any(name => name.StartsWith("x-", StringComparison.Ordinal))
                    ? (Clean: false, FirstError: "conflict")
                    : (Clean: true, FirstError: null),
                calls),
            TestContext.Current.CancellationToken);

        Assert.Equal(["g-one", "g-two", "g-three"], outcome.GreenSubset);
        Assert.Equal(["x-one", "x-two", "x-three"], outcome.FailingCandidates);
        Assert.Equal(["x-two", "x-three"], outcome.UnclassifiedCandidates);
        Assert.Contains("'g-three'", outcome.FailureReasons["x-one"], StringComparison.Ordinal);
        Assert.DoesNotContain("unclassified:", outcome.FailureReasons["x-two"], StringComparison.Ordinal);
        Assert.DoesNotContain("unclassified:", outcome.FailureReasons["x-three"], StringComparison.Ordinal);
        Assert.True(calls.Count <= 12, $"the bisect evaluated {calls.Count} subsets, more than twice the 6 candidates");
    }

    [Fact]
    public async Task Race_error_names_the_candidate_that_wrote_the_cause_file()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var breaking = PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("breaking", breaking)],
            JudgeMode.Race,
            TestBudget,
            TestContext.Current.CancellationToken);

        var score = Assert.Single(verdict.Verdicts);
        var error = score.Errors.Single(e => e.Id == "CS1061" && e.Path == "App/Program.cs");
        Assert.Equal("breaking", error.CausedBy);
    }

    [Fact]
    public async Task Combine_error_names_the_candidate_that_wrote_the_cause_file()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var breaking = PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(");
        var clean = PatchFor(engine, "Lib/Greeting.cs", "\"Hello \" + name", "\"Hello, \" + name");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("breaking", breaking), new JudgeCandidate("clean", clean)],
            JudgeMode.Combine,
            TestBudget,
            TestContext.Current.CancellationToken);

        var score = verdict.Verdicts.Single(v => v.Name == "breaking");
        var error = score.Errors.Single(e => e.Id == "CS1061" && e.Path == "App/Program.cs");
        Assert.Equal("breaking", error.CausedBy);
    }

    [Fact]
    public async Task Race_error_names_no_causer_when_a_session_also_wrote_the_cause_file()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Sessions.Record("worker-9", [engine.Repo.PathOf("Lib/Calc.cs")]);
        var breaking = PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root, engine.Sessions);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("cand", breaking)],
            JudgeMode.Race,
            TestBudget,
            TestContext.Current.CancellationToken);

        var score = Assert.Single(verdict.Verdicts);
        var error = score.Errors.Single(e => e.Id == "CS1061" && e.Path == "App/Program.cs");
        Assert.Null(error.CausedBy);
    }

    [Fact]
    public async Task Candidates_from_different_worktrees_are_refused()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var tiny = "diff --git a/f.cs b/f.cs\n--- a/f.cs\n+++ b/f.cs\n@@ -1 +1 @@\n-a\n+b\n";
        var first = Path.Combine(Path.GetTempPath(), "fuse-wt-a");
        var second = Path.Combine(Path.GetTempPath(), "fuse-wt-b");

        var mixed = await Assert.ThrowsAsync<FuseException>(() => service.RunAsync(
            [new JudgeCandidate("one", tiny), new JudgeCandidate("two", tiny)],
            JudgeMode.Race,
            TestBudget,
            bisect: false,
            worktreeRoots: [first, second],
            TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.InvalidPath, mixed.Code);
        Assert.Contains("different worktrees", mixed.Message, StringComparison.Ordinal);

        var patchAndWorktree = await Assert.ThrowsAsync<FuseException>(() => service.RunAsync(
            [new JudgeCandidate("one", tiny), new JudgeCandidate("two", tiny)],
            JudgeMode.Race,
            TestBudget,
            bisect: false,
            worktreeRoots: [null, first],
            TestContext.Current.CancellationToken));
        Assert.Contains("different worktrees", patchAndWorktree.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Candidates_from_one_worktree_judge_against_that_worktree()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var worktree = Path.Combine(Path.GetTempPath(), "fuse-judge-wt-" + Guid.NewGuid().ToString("N")[..8]);
        FixtureRepo.Run(engine.Repo.Root.Path, "git", "worktree", "add", worktree, "HEAD");
        try
        {
            // A new worktree has no obj/project.assets.json until it is restored, and the overlay loads its projects from it.
            FixtureRepo.Run(worktree, "dotnet", "restore", FixtureTemplate.SolutionFile, "-nologo", "-v:q", "-m:1", "-nr:false");
            var clean = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
            var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

            var verdict = await service.RunAsync(
                [new JudgeCandidate("clean", clean)],
                JudgeMode.Race,
                TestBudget,
                bisect: false,
                worktreeRoots: [worktree],
                TestContext.Current.CancellationToken);

            Assert.Equal("clean", verdict.Winner);
            Assert.True(verdict.Clean);
            var root = RepoRoot.Find(worktree);
            Assert.NotNull(root);
            Assert.NotNull(engine.Workspace.GetWorktree(root));
            Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
        }
        finally
        {
            if (RepoRoot.Find(worktree) is { } wtRoot)
                engine.Workspace.UnregisterWorktree(wtRoot);
            try
            {
                FixtureRepo.Run(engine.Repo.Root.Path, "git", "worktree", "remove", "--force", worktree);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                try
                {
                    if (Directory.Exists(worktree))
                        Directory.Delete(worktree, recursive: true);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    [Fact]
    public async Task A_candidate_touching_a_project_file_conflicts_whole()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var clean = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var projectPatch = "diff --git a/Lib/Lib.csproj b/Lib/Lib.csproj\n--- a/Lib/Lib.csproj\n+++ b/Lib/Lib.csproj\n@@ -1 +1 @@\n-<Project>\n+<Project Sdk=\"Microsoft.NET.Sdk\">\n";
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("mixed", projectPatch + clean)],
            JudgeMode.Race,
            TestBudget,
            TestContext.Current.CancellationToken);

        Assert.Null(verdict.Winner);
        Assert.False(verdict.Clean);
        var score = Assert.Single(verdict.Verdicts);
        Assert.Contains("Lib.csproj", score.ConflictReason, StringComparison.Ordinal);
        Assert.Contains("cannot be scored", score.ConflictReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_candidate_with_a_binary_source_stub_conflicts_whole()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var clean = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var binary = clean + "diff --git a/Lib/Calc.cs b/Lib/Calc.cs\nBinary files a/Lib/Calc.cs and b/Lib/Calc.cs differ\n";
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("binary", binary)],
            JudgeMode.Race,
            TestBudget,
            TestContext.Current.CancellationToken);

        Assert.Null(verdict.Winner);
        var score = Assert.Single(verdict.Verdicts);
        Assert.Contains("Lib/Calc.cs", score.ConflictReason, StringComparison.Ordinal);
        Assert.Contains("cannot be scored", score.ConflictReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bisect_green_subset_keeps_its_fork_and_generation_beside_the_verdict()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var clean = PatchFor(engine, "Lib/Greeting.cs", "\"Hello \" + name", "\"Hello, \" + name");
        var breaking = PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var verdict = await service.RunAsync(
            [new JudgeCandidate("clean", clean), new JudgeCandidate("breaking", breaking)],
            JudgeMode.Combine,
            TestBudget,
            bisect: true,
            TestContext.Current.CancellationToken);

        Assert.NotNull(verdict.Bisect);
        Assert.Equal(["clean"], verdict.Bisect.GreenSubset);
        Assert.Equal(["breaking"], verdict.Bisect.FailingCandidates);
        var (generation, greenFork, greenTouched) = service.JudgedExtrasOf(verdict);
        Assert.NotNull(generation);
        Assert.NotNull(greenFork);
        Assert.NotNull(greenTouched);
        var ct = TestContext.Current.CancellationToken;
        var calc = greenFork!.Projects.SelectMany(p => p.Documents).First(d => d.Name == "Calc.cs");
        var calcText = (await calc.GetTextAsync(ct)).ToString();
        Assert.Contains("public int Add(", calcText, StringComparison.Ordinal);
        Assert.DoesNotContain("Plus", calcText, StringComparison.Ordinal);
        var greeting = greenFork.Projects.SelectMany(p => p.Documents).First(d => d.Name == "Greeting.cs");
        var greetingText = (await greeting.GetTextAsync(ct)).ToString();
        Assert.Contains("\"Hello, \"", greetingText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loader_sniffs_a_binary_untracked_file_and_keeps_an_executable_ones_mode()
    {
        using var repo = FixtureRepo.CreateStandard();
        File.WriteAllBytes(Path.Combine(repo.Path, "blob.bin"), [0, 1, 2, 3, 255, 254, 0, 9]);
        var script = Path.Combine(repo.Path, "run.sh");
        File.WriteAllText(script, "echo hi\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            var loaded = await JudgeOperation.LoadCandidateAsync(repo.Root.Path, repo.Root.Path, TestContext.Current.CancellationToken);
            var candidate = Assert.IsType<ParseResult<JudgeRequest.Candidate>.Parsed>(loaded).Value;
            Assert.Contains("Binary files /dev/null and b/blob.bin differ", candidate.Diff, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
                Assert.Contains("diff --git a/run.sh b/run.sh\nnew file mode 100755", candidate.Diff, StringComparison.Ordinal);
        }
        finally
        {
            repo.Delete("blob.bin");
            repo.Delete("run.sh");
        }
    }

    [Fact]
    public async Task Shadow_run_over_the_judged_generation_reports_no_omitted_or_unprepared_projects()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var patch = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var verdict = await service.RunAsync(
            [new JudgeCandidate("clean", patch)],
            JudgeMode.Combine,
            TestBudget,
            bisect: true,
            TestContext.Current.CancellationToken);
        Assert.True(verdict.Clean);
        var (generation, _, _) = service.JudgedExtrasOf(verdict);
        Assert.NotNull(generation);

        var outcome = await new JudgeShadowTester(engine.Workspace)
            .RunAsync(verdict, generation!, TestContext.Current.CancellationToken);

        Assert.True(outcome.TestsPassed, outcome.TestOutput);
        Assert.Equal(4, outcome.Passed);
        Assert.Equal(0, outcome.OmittedTestProjects);
        Assert.Equal(0, outcome.UnpreparedTestProjects);
    }

    [Fact]
    public void Judge_report_defaults_carry_no_omission_subset_or_unclassified_candidates()
    {
        var report = new JudgeReport("race", Clean: true, Summary: "ok");

        Assert.Equal(0, report.OmittedTestProjects);
        Assert.Equal(0, report.UnpreparedTestProjects);
        Assert.Null(report.SubsetLabel);
        Assert.Null(report.UnclassifiedCandidates);
    }

    [Fact]
    public void A_second_apply_is_refused_while_the_apply_lock_is_held()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { int Old() => 1; }\n" });
        var plan = CleanPlan([Edit(repo, "Lib/Calc.cs", "Old", "New")], [], []);
        Directory.CreateDirectory(repo.Root.StateDirectory);
        using (var holder = new FileStream(Path.Combine(repo.Root.StateDirectory, "apply.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            var refused = Assert.IsType<ApplyOutcome.Refused>(RefactorApplier.Apply(repo.Root, plan, allowErrors: false));
            Assert.Equal(2, refused.ExitCode);
            Assert.Contains("another refactor apply", refused.Message, StringComparison.Ordinal);
            Assert.Contains("Old", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
        }

        var applied = Assert.IsType<ApplyOutcome.Applied>(RefactorApplier.Apply(repo.Root, plan, allowErrors: false));
        Assert.Equal(1, applied.EditedFiles);
        Assert.Contains("New", repo.Read("Lib/Calc.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_delete_of_a_file_changed_since_planning_is_refused()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { }\n" });
        var plan = CleanPlan([], [], ["Lib/Calc.cs"]);
        repo.Write("Lib/Calc.cs", "class Calc { int Touched() => 2; }\n");

        var refused = Assert.IsType<ApplyOutcome.Refused>(RefactorApplier.Apply(repo.Root, plan, allowErrors: false));

        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Lib/Calc.cs", refused.Message, StringComparison.Ordinal);
        Assert.Equal("class Calc { int Touched() => 2; }\n", repo.Read("Lib/Calc.cs"));
    }

    [Fact]
    public void A_delete_of_an_unmodified_committed_file_applies()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "class Calc { }\n" });
        var plan = CleanPlan([], [], ["Lib/Calc.cs"]);

        var applied = Assert.IsType<ApplyOutcome.Applied>(RefactorApplier.Apply(repo.Root, plan, allowErrors: false));

        Assert.Equal(1, applied.DeletedFiles);
        Assert.False(File.Exists(repo.Full("Lib/Calc.cs")));
    }

    [Fact]
    public void Rollback_restores_atomically_and_reports_the_file_it_could_not_restore()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-journal-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        try
        {
            var blocked = Path.Combine(directory, "Blocked.cs");
            Directory.CreateDirectory(blocked);
            var normal = Path.Combine(directory, "Normal.cs");
            File.WriteAllText(normal, "changed\n");
            var journal = AtomicFileMover.BeginJournal();
            journal.NoteWritten(blocked, Encoding.UTF8.GetBytes("class Blocked { }\n"));
            journal.NoteWritten(normal, Encoding.UTF8.GetBytes("original\n"));

            var unrestored = journal.RollBack();

            Assert.Contains(blocked, unrestored);
            Assert.Equal("original\n", File.ReadAllText(normal));
            Assert.Empty(Directory.GetFiles(directory, "*.fuse-tmp", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AutoFixPlanner_keeps_the_verified_fix_and_drops_the_unverified_one()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Write("Lib/Widget.cs", "namespace Lib;\npublic sealed class Widget<T> { }\n");
        engine.Repo.Write("Lib/BadUsingTarget.cs", "namespace App;\npublic sealed class BadUsingTarget { public Widget? Held; }\n");
        engine.Repo.Write("Lib/TypoTarget.cs", "namespace Lib;\npublic sealed class TypoTarget { public int Compute() { var c = new Calc(); return c.Ad(1, 2); } }\n");
        var planner = new AutoFixPlanner(engine.Workspace, engine.Repo.Root, engine.Sessions, static (_, _) => []);

        var result = await planner.PlanAsync(
            session: null,
            paths: [engine.Repo.PathOf("Lib/BadUsingTarget.cs"), engine.Repo.PathOf("Lib/TypoTarget.cs")],
            includeDiff: false,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsClean);
        var edited = result.Edits.Select(edit => edit.Path.Relative).ToList();
        Assert.Contains("Lib/TypoTarget.cs", edited);
        Assert.DoesNotContain("Lib/BadUsingTarget.cs", edited);
    }

    /// <summary>A subset evaluation that records every subset it is handed, in order.</summary>
    private static Func<IReadOnlyList<string>, CancellationToken, Task<(bool Clean, string? FirstError)>> Evaluator(
        Func<IReadOnlyList<string>, (bool Clean, string? FirstError)> evaluate,
        List<IReadOnlyList<string>> calls) =>
        (subset, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            calls.Add([.. subset]);
            return Task.FromResult(evaluate(subset));
        };

    /// <summary>The judge budget the tests score with: the protocol limits, so the tests refuse what the engine refuses.</summary>
    private static JudgeBudget TestBudget => new(JudgeLimits.MaxCandidates, JudgeLimits.MaxDiffBytes, JudgeLimits.MaxTotalDiffBytes);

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

    /// <summary>A clean plan holding the given edits, moves, and deletes, as the engine answers one.</summary>
    private static RefactorPlanReport CleanPlan(PlannedEdit[] edits, PlannedMove[] moves, string[] deletes) =>
        new(true, "test", moves, edits, deletes, [], [], [], null, 0);

    /// <summary>The planned edit replacing oldText with newText in the file at its planned base.</summary>
    private static PlannedEdit Edit(FixtureRepo repo, string relative, string oldText, string newText)
    {
        var content = repo.Read(relative);
        var start = content.IndexOf(oldText, StringComparison.Ordinal);
        Assert.True(start >= 0, $"test setup: '{oldText}' not found for {relative}");
        return new PlannedEdit(relative, BaseOf(repo, relative), [new TextSpanEdit(start, oldText.Length, newText)]);
    }

    /// <summary>The base SHA-256 of the file's normalized text at planning time.</summary>
    private static string BaseOf(FixtureRepo repo, string relative)
    {
        var bytes = File.ReadAllBytes(repo.Full(relative));
        var decoded = FileEncodingPreserver.Decode(bytes);
        return FileEncodingPreserver.BaseSha256(FileEncodingPreserver.Normalize(decoded));
    }
}
