using Fuse.Engine.Routing;
using Fuse.Failures;
using Fuse.Judge;
using Fuse.Judge.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Tests.Fixtures;
using Fuse.Tests.Frontend;
namespace Fuse.Tests.Scale;

/// <summary>
///     Judge scale: sixty-four candidates race and combine in memory (mixed C# and TypeScript through
///     the recording frontend backend), binary stubs refuse instead of scoring clean, renames and mode
///     changes apply as the diffs say, and a bisect splits one breaking candidate from the clean
///     subset. Two hundred fifty-six candidates run at the single-source limit under the heavy
///     trait; two hundred fifty-seven refuse before anything is scored. Every candidate is an
///     in-memory fork of one fixture repository, so no count here writes the working tree.
/// </summary>
public class JudgeScaleTests
{
    /// <summary>How many candidates the CI race and combine cases score.</summary>
    private const int CiCandidates = 64;

    /// <summary>How many candidates the mixed C# and TypeScript race scores, split evenly.</summary>
    private const int MixedCandidates = 64;

    [Fact]
    public async Task Sixty_four_clean_candidates_race_and_a_clean_candidate_wins()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var candidates = Enumerable.Range(0, CiCandidates - 1)
            .Select(i => new JudgeCandidate($"clean-{i}", PatchFor(engine, "Lib/Calc.cs", "a * b;", $"a * b + {i};")))
            .ToList();
        candidates.Add(new JudgeCandidate("breaking", PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(")));
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var report = await JudgeAsync(service, JudgeMode.Race, [.. candidates]);

        Assert.Equal(CiCandidates, report.Verdicts.Length);
        Assert.NotNull(report.Winner);
        Assert.True(report.Clean);
        var winner = report.Verdicts.Single(v => v.Name == report.Winner);
        Assert.True(winner.Compiles);
        var breaking = report.Verdicts.Single(v => v.Name == "breaking");
        Assert.False(breaking.Compiles);
        Assert.Contains(breaking.Errors, e => e.Error.Id == "CS1061");
        Assert.All(
            report.Verdicts.Where(v => v.Name.StartsWith("clean-", StringComparison.Ordinal)),
            v => Assert.True(v.Compiles, $"'{v.Name}' was clean and must compile"));
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Mixed_csharp_and_typescript_candidates_score_in_one_race()
    {
        using var repo = StandardWithWebProjects();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var half = MixedCandidates / 2;
        var candidates = new List<JudgeCandidate>();
        for (var i = 0; i < half; i++)
            candidates.Add(new JudgeCandidate($"cs-clean-{i}", PatchFor(engine, "Lib/Calc.cs", "a * b;", $"a * b + {i};")));
        for (var i = 0; i < half; i++)
        {
            var breaking = i % 2 == 1;
            var replacement = breaking ? "return a + missing;" : "return a + b + 0;";
            candidates.Add(new JudgeCandidate($"ts-{(breaking ? "bad" : "clean")}-{i}", PatchFor(engine, "web/src/app.ts", "return a + b;", replacement)));
        }

        var backend = new FrontendFixtures.RecordingFrontendBackend
        {
            OverlayCheck = overlays => overlays.Values.Any(text => text is not null && text.Contains("missing", StringComparison.Ordinal))
                ? [new Fuse.Check.Model.CompilerError("web/src/app.ts", 2, 14, "TS2304", "Cannot find name 'missing'.")]
                : [],
        };
        var judge = new CandidateJudge(engine.Workspace, repo.Root, frontend: backend);

        var report = await JudgeAsync(judge, JudgeMode.Race, [.. candidates]);

        Assert.Equal(MixedCandidates, report.Verdicts.Length);
        Assert.NotNull(report.Winner);
        Assert.True(report.Clean, string.Join(" ", report.Conflicts));
        Assert.All(
            report.Verdicts.Where(v => v.Name.StartsWith("ts-bad-", StringComparison.Ordinal)),
            v =>
            {
                Assert.False(v.Compiles);
                Assert.Contains(v.Errors, e => e.Error.Id == "TS2304");
            });
        Assert.True(backend.CheckCalls >= half, $"the frontend backend answered {backend.CheckCalls} checks for {half} TypeScript candidates");
        Assert.Equal("", FixtureRepo.Run(repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Sixty_four_disjoint_added_files_combine_clean()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var candidates = Enumerable.Range(0, CiCandidates)
            .Select(i => new JudgeCandidate($"add-{i}", AddedFileDiff($"Lib/Gen{i}.cs", $"namespace Lib;\n\npublic static class Gen{i}\n{{\n    public static int Value{i}() => {i};\n}}\n")))
            .ToArray();
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var report = await JudgeAsync(service, JudgeMode.Combine, candidates);

        Assert.True(report.Clean, string.Join(" ", report.Conflicts));
        Assert.Empty(report.Conflicts);
        Assert.Equal(CiCandidates, report.Verdicts.Length);
        Assert.All(report.Verdicts, v => Assert.Null(v.ConflictReason));
        Assert.False(File.Exists(engine.Repo.Full("Lib/Gen0.cs")));
    }

    [Fact]
    public async Task A_binary_candidate_refuses_instead_of_scoring_clean()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var binary = "diff --git a/Lib/Calc.cs b/Lib/Calc.cs\nBinary files a/Lib/Calc.cs and b/Lib/Calc.cs differ\n";
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var report = await JudgeAsync(service, JudgeMode.Race, new JudgeCandidate("binary", binary), new JudgeCandidate("clean", PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;")));

        Assert.Equal("clean", report.Winner);
        var binaryVerdict = report.Verdicts.Single(v => v.Name == "binary");
        Assert.False(binaryVerdict.Compiles);
        Assert.Contains("cannot be scored", binaryVerdict.ConflictReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rename_with_a_breaking_edit_is_scored_at_its_new_path()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var path = Path.Combine(engine.Repo.Root.Path, "Lib", "Calc.cs");
        var original = File.ReadAllText(path);
        File.Move(path, Path.Combine(engine.Repo.Root.Path, "Lib", "Calculator.cs"));
        string diff;
        try
        {
            var renamed = File.ReadAllText(Path.Combine(engine.Repo.Root.Path, "Lib", "Calculator.cs"))
                .Replace("public int Add(", "public int Plus(", StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(engine.Repo.Root.Path, "Lib", "Calculator.cs"), renamed);
            FixtureRepo.Run(engine.Repo.Root.Path, "git", "add", "-A", "--", "Lib/Calc.cs", "Lib/Calculator.cs");
            diff = FixtureRepo.Run(engine.Repo.Root.Path, "git", "diff", "--cached", "-M", "--no-color", "--", "Lib/Calc.cs", "Lib/Calculator.cs");
            Assert.Contains("rename from", diff, StringComparison.Ordinal);
        }
        finally
        {
            FixtureRepo.Run(engine.Repo.Root.Path, "git", "reset", "-q", "--hard", "HEAD");
            File.WriteAllText(path, original);
        }

        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var report = await JudgeAsync(service, JudgeMode.Race, new JudgeCandidate("renamed-breaking", diff));

        var verdict = Assert.Single(report.Verdicts);
        Assert.False(verdict.Compiles);
        Assert.Contains(verdict.Errors, e => e.Error.Id == "CS1061");
    }

    [Fact]
    public async Task A_mode_change_with_a_clean_edit_scores_clean()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var clean = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var headerEnd = clean.IndexOf('\n');
        var withMode = clean[..(headerEnd + 1)] + "old mode 100644\nnew mode 100755\n" + clean[(headerEnd + 1)..];
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var report = await JudgeAsync(service, JudgeMode.Race, new JudgeCandidate("mode-clean", withMode));

        var verdict = Assert.Single(report.Verdicts);
        Assert.True(verdict.Compiles, verdict.ConflictReason ?? "mode-change candidate must compile clean");
        Assert.Equal("mode-clean", report.Winner);
    }

    [Fact]
    public async Task Bisect_separates_one_breaking_candidate_from_the_clean_subset()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var cleanCount = 24;
        var candidates = Enumerable.Range(0, cleanCount)
            .Select(i => new JudgeCandidate($"clean-{i}", AddedFileDiff($"Lib/Gen{i}.cs", $"namespace Lib;\n\npublic static class Gen{i}\n{{\n    public static int Value{i}() => {i};\n}}\n")))
            .ToList();
        candidates.Add(new JudgeCandidate("breaking", PatchFor(engine, "Lib/Calc.cs", "public int Add(", "public int Plus(")));
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var verdict = await service.RunAsync(candidates, JudgeMode.Combine, TestBudget, bisect: true, TestContext.Current.CancellationToken);

        Assert.NotNull(verdict.Bisect);
        Assert.Contains("breaking", verdict.Bisect.FailingCandidates);
        Assert.Equal(cleanCount, verdict.Bisect.GreenSubset.Count);
        Assert.DoesNotContain("breaking", verdict.Bisect.GreenSubset);
        var report = FeatureReports.ToJudgeReport(verdict);
        Assert.Equal(cleanCount + 1, report.Verdicts.Length);
    }

    [Fact]
    public async Task Two_hundred_fifty_seven_candidates_are_refused_before_scoring()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var tiny = "diff --git a/f.cs b/f.cs\n--- a/f.cs\n+++ b/f.cs\n@@ -1 +1 @@\n-a\n+b\n";
        var many = Enumerable.Range(0, JudgeLimits.MaxCandidates + 1)
            .Select(i => new JudgeCandidate($"c{i}", tiny))
            .ToArray();

        var error = await Assert.ThrowsAsync<FuseException>(() => service.RunAsync(
            many,
            JudgeMode.Race,
            TestBudget,
            TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.InvalidPath, error.Code);
        Assert.Contains($"more than the {JudgeLimits.MaxCandidates}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Scale", "Heavy")]
    public async Task Two_hundred_fifty_six_candidates_race_at_the_limit()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var candidates = Enumerable.Range(0, JudgeLimits.MaxCandidates)
            .Select(i => new JudgeCandidate($"add-{i}", AddedFileDiff($"Lib/Gen{i}.cs", $"namespace Lib;\n\npublic static class Gen{i}\n{{\n    public static int Value{i}() => {i};\n}}\n")))
            .ToArray();
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);

        var report = await JudgeAsync(service, JudgeMode.Race, candidates);

        Assert.Equal(JudgeLimits.MaxCandidates, report.Verdicts.Length);
        Assert.NotNull(report.Winner);
        Assert.All(report.Verdicts, v => Assert.True(v.Compiles, $"'{v.Name}' must compile: {v.ConflictReason}"));
    }

    /// <summary>Scores the candidates with the protocol judge limits and maps the verdict to the wire report.</summary>
    private static async Task<JudgeReport> JudgeAsync(CandidateJudge service, JudgeMode mode, params JudgeCandidate[] candidates)
    {
        var verdict = await service.RunAsync(candidates, mode, TestBudget, TestContext.Current.CancellationToken);
        return FeatureReports.ToJudgeReport(verdict);
    }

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

    /// <summary>A unified diff adding one new file with the given content, as git writes it for an intent-to-add file.</summary>
    /// <param name="relative">The repository-relative path of the added file.</param>
    /// <param name="content">The added file's text with LF endings.</param>
    private static string AddedFileDiff(string relative, string content)
    {
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var body = string.Join("\n", lines.Select(line => "+" + line));
        return $"diff --git a/{relative} b/{relative}\nnew file mode 100644\n--- /dev/null\n+++ b/{relative}\n@@ -0,0 +1,{lines.Length} @@\n{body}\n";
    }

    /// <summary>A standard .NET fixture repository with the frontend tree committed on top, so the TypeScript file the candidates edit exists at HEAD.</summary>
    private static FixtureRepo StandardWithWebProjects()
    {
        var repo = FixtureRepo.CreateStandard();
        foreach (var (relative, content) in FrontendFixtures.StandardFiles)
            repo.Write(relative, content);
        repo.Commit("add frontend fixture tree");
        return repo;
    }
}
