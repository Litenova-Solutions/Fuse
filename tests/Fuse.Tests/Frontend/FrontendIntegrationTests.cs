using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Engine.Build;
using Fuse.Engine.Routing;
using Fuse.Judge;
using Fuse.Judge.Model;
using Fuse.Languages;
using Fuse.Languages.Model;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Operations;
using Fuse.Operations.Check;
using Fuse.Operations.Navigation;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Refactor.AutoFix;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Indexing;
namespace Fuse.Tests.Frontend;

/// <summary>
///     The frontend seam wired through check, judge, outline, refs, auto-fix, virtual build, and gate: a fake
///     <see cref="IFrontendBackend"/> stands in for the Node sidecars, so these tests prove the engine-side wiring
///     and the zero-change behavior on .NET-only repositories without a Node process. Real sidecar behavior is
///     covered by the worker tests.
/// </summary>
public class FrontendIntegrationTests
{
    private const string AppTs = "export function add(a: number, b: number): number {\n  return a + b;\n}\n";

    [Fact]
    public async Task Check_all_changes_reports_frontend_errors_from_the_backend()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        repo.Write("web/src/app.ts", "export function add(a: number, b: number): number {\n  return a + missing;\n}\n");
        var fake = new FakeFrontendBackend
        {
            CheckErrors = [new CompilerError("web/src/app.ts", 2, 12, "TS2304", "Cannot find name 'missing'.")],
        };
        var checker = new Checker(engine.Workspace, engine.Sessions, frontend: fake);

        var result = await checker.CheckAsync(new CheckScope.AllChanges(), PhaseTimes.None, TestContext.Current.CancellationToken);

        var error = Assert.Single(result.Errors).Error;
        Assert.Equal("TS2304", error.Id);
        Assert.Equal("web/src/app.ts", error.Path);
        Assert.Equal(1, fake.CheckCalls);
        Assert.Equal(1, fake.LintCalls);
        Assert.True(result.FilesChecked >= 1);
    }

    [Fact]
    public async Task Check_named_frontend_file_reports_backend_errors()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var fake = new FakeFrontendBackend
        {
            CheckErrors = [new CompilerError("web/src/app.ts", 2, 12, "TS2304", "Cannot find name 'missing'.")],
        };
        var checker = new Checker(engine.Workspace, engine.Sessions, frontend: fake);

        var result = await checker.CheckAsync(
            new CheckScope.Files([repo.PathOf("web/src/app.ts")]),
            PhaseTimes.None,
            TestContext.Current.CancellationToken);

        Assert.Equal("TS2304", Assert.Single(result.Errors).Error.Id);
    }

    [Fact]
    public async Task Check_without_a_backend_ignores_frontend_changes()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        repo.Write("web/src/app.ts", "export const changed = true;\n");

        var result = await engine.CheckAllAsync();

        Assert.DoesNotContain(result.Errors, e => e.Error.Path.EndsWith(".ts", StringComparison.Ordinal));
        Assert.Equal(0, result.ErrorCount);
    }

    [Fact]
    public async Task Check_on_a_dotnet_only_repository_never_calls_the_backend()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "a * b;", "a * undefinedValue;");
        var fake = new FakeFrontendBackend();
        var checker = new Checker(engine.Workspace, engine.Sessions, frontend: fake);

        var result = await checker.CheckAsync(
            new CheckScope.Files([engine.Repo.PathOf("Lib/Calc.cs")]),
            PhaseTimes.None,
            TestContext.Current.CancellationToken);

        Assert.Contains(result.Errors, e => e.Error.Id == "CS0103");
        Assert.Equal(0, fake.CheckCalls);
        Assert.Equal(0, fake.LintCalls);
    }

    [Fact]
    public async Task Judge_race_scores_frontend_candidates_through_the_backend()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var clean = PatchFor(repo, "web/src/app.ts", "return a + b;", "return a + b + 0;");
        var breaking = PatchFor(repo, "web/src/app.ts", "return a + b;", "return a + missing;");
        var fake = new FakeFrontendBackend
        {
            OverlayCheck = overlays => overlays.Values.Any(text => text is not null && text.Contains("missing", StringComparison.Ordinal))
                ? [new CompilerError("web/src/app.ts", 2, 14, "TS2304", "Cannot find name 'missing'.")]
                : [],
        };
        var judge = new CandidateJudge(engine.Workspace, repo.Root, frontend: fake);

        var report = await JudgeAsync(judge, JudgeMode.Race, new JudgeCandidate("clean", clean), new JudgeCandidate("breaking", breaking));

        Assert.Equal("clean", report.Winner);
        Assert.True(report.Clean);
        var breakingVerdict = report.Verdicts.Single(v => v.Name == "breaking");
        Assert.False(breakingVerdict.Compiles);
        Assert.Contains(breakingVerdict.Errors, e => e.Error.Id == "TS2304");
        Assert.True(fake.CheckCalls >= 2);
        Assert.Equal("", FixtureRepo.Run(repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Judge_combine_merges_overlapping_frontend_hunks_through_the_backend()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var first = PatchFor(repo, "web/src/app.ts", "return a + b;", "return a + b + 1;");
        var second = PatchFor(repo, "web/src/app.ts", "return a + b;", "return a + b + 2;");
        string? checkedOverlay = null;
        var fake = new FakeFrontendBackend
        {
            MergeHandler = (_, _, _, leftText, _) => new FrontendMergeResult(true, leftText + "// merged second candidate\n", null),
            OverlayCheck = overlays =>
            {
                checkedOverlay = overlays.Values.FirstOrDefault(text => text is not null && text.Contains("app.ts", StringComparison.Ordinal)) ?? overlays.Values.FirstOrDefault();
                return [];
            },
        };
        var judge = new CandidateJudge(engine.Workspace, repo.Root, frontend: fake);

        var report = await JudgeAsync(judge, JudgeMode.Combine, new JudgeCandidate("first", first), new JudgeCandidate("second", second));

        Assert.True(report.Clean, string.Join(" ", report.Conflicts));
        Assert.True(fake.MergeCalls >= 1);
        Assert.Contains("+ 1;", checkedOverlay ?? "", StringComparison.Ordinal);
        Assert.Contains("// merged second candidate", checkedOverlay ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Judge_frontend_only_candidate_conflicts_without_a_backend()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var diff = PatchFor(repo, "web/src/app.ts", "return a + b;", "return a + b + 0;");
        var judge = new CandidateJudge(engine.Workspace, repo.Root);

        var report = await JudgeAsync(judge, JudgeMode.Race, new JudgeCandidate("webonly", diff));

        Assert.False(report.Clean);
        var verdict = Assert.Single(report.Verdicts);
        Assert.NotNull(verdict.ConflictReason);
    }

    [Fact]
    public async Task Outline_frontend_file_uses_the_backend()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var fake = new FakeFrontendBackend
        {
            OutlineText = "web/src/app.ts:1 class Widget\nweb/src/app.ts:3 function render\n",
        };

        var result = await SyntaxOutliner.OutlineAsync(
            engine.Workspace.PinGeneration(),
            repo.Root,
            new OutlineScope(["web/src/app.ts"], null, OutlineMode.Skeleton),
            TestContext.Current.CancellationToken,
            frontend: fake);

        var file = Assert.Single(result.Files);
        Assert.Equal("web/src/app.ts", file.Path.Relative);
        Assert.Equal(["class", "function"], file.Declarations.Select(d => d.Kind).ToList());
        Assert.Equal([1, 3], file.Declarations.Select(d => d.Line).ToList());
        Assert.True(result.TypeCount >= 1);
        Assert.Equal(1, fake.OutlineCalls);
    }

    [Fact]
    public async Task Outline_mixed_scope_combines_csharp_and_frontend_files()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var fake = new FakeFrontendBackend { OutlineText = "web/src/app.ts:1 class Widget\n" };

        var result = await SyntaxOutliner.OutlineAsync(
            engine.Workspace.PinGeneration(),
            repo.Root,
            new OutlineScope(["Lib/Calc.cs", "web/src/app.ts"], null, OutlineMode.Skeleton),
            TestContext.Current.CancellationToken,
            frontend: fake);

        Assert.Equal(["Lib/Calc.cs", "web/src/app.ts"], result.Files.Select(f => f.Path.Relative).ToList());
        Assert.Equal(2, result.FileCount);
    }

    [Fact]
    public async Task Refs_frontend_target_uses_the_backend_and_is_cached_per_generation()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var fake = new FakeFrontendBackend
        {
            Refs =
            [
                ("web/src/app.ts", 1, 17, "export function add(a: number, b: number): number {", "definition"),
                ("web/src/app.ts", 2, 10, "  return a + b;", "read"),
                ("web/src/app.ts", 2, 14, "  return a + b;", "call"),
            ],
        };
        var inspector = new SymbolInspector(fake);
        var generation = engine.Workspace.PinGeneration();
        var target = new NavigationTarget.AtLocation(repo.PathOf("web/src/app.ts"), 1, 17);

        var first = await inspector.InspectOneAsync(engine.Workspace, generation, repo.Root, target, false, 100, TestContext.Current.CancellationToken);
        var second = await inspector.InspectOneAsync(engine.Workspace, generation, repo.Root, target, false, 100, TestContext.Current.CancellationToken);

        Assert.Equal("add", first.DisplayName);
        Assert.Single(first.Definitions);
        Assert.Equal(2, first.References.Count);
        Assert.Equal(2, first.TotalReferenceCount);
        Assert.Same(first, second);
        Assert.Equal(1, fake.FindRefsCalls);
    }

    [Fact]
    public async Task Refs_finds_uses_through_a_using_alias_despite_token_narrowing()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Write("Lib/GlobalAliases.cs", "global using CalcAlias = Lib.Calc;\n");
        engine.Repo.Write(
            "Lib/AliasUse.cs",
            "namespace Lib;\n\npublic static class AliasUse\n{\n    public static int Twice(CalcAlias calc) => calc.Add(1, 2) * 2;\n}\n");
        await engine.SyncAsync("Lib/GlobalAliases.cs", "Lib/AliasUse.cs");
        var tokenIndex = new SyntaxTokenIndex(engine.Repo.Root, engine.Workspace.Log);

        var result = await SymbolInspector.InspectAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            engine.Repo.Root,
            new NavigationTarget.BySymbol("Lib.Calc"),
            includeImplementations: false,
            maxReferences: 100,
            TestContext.Current.CancellationToken,
            tokenIndex);

        Assert.Contains(result.References, r => r.Path.Relative == "Lib/AliasUse.cs");
    }

    [Fact]
    public void Refs_arguments_read_callers_and_kind()
    {
        var callers = Assert.IsType<ParseResult<RefsArguments>.Parsed>(
            RefsArguments.Parse(["--symbol", "Lib.Calc", "--callers"])).Value;
        Assert.True(callers.Callers);
        Assert.Null(callers.Kind);

        var kind = Assert.IsType<ParseResult<RefsArguments>.Parsed>(
            RefsArguments.Parse(["--symbol", "Lib.Calc", "--kind=write"])).Value;
        Assert.Equal("write", kind.Kind);

        var both = RefsArguments.Parse(["--symbol", "Lib.Calc", "--callers", "--kind", "call"]);
        var refused = Assert.IsType<ParseResult<RefsArguments>.Refused>(both);
        Assert.Contains("not both", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Refs_kind_filter_keeps_only_the_asked_references()
    {
        var report = new SymbolRefsReport(
            "method",
            "Lib.Calc.Add",
            "Lib",
            null,
            [],
            [],
            [
                new ReportedSymbolLocation("App/Program.cs", 3, 20, "App", "call", "calc.Add(1, 2)"),
                new ReportedSymbolLocation("App/Program.cs", 4, 20, "App", "read", "calc.Add"),
            ],
            2,
            0);
        var args = new RefsArguments(new SymbolTargetSpec.BySymbol("Lib.Calc.Add"), false, 100, false, Callers: true);

        var filtered = RefsOperation.ApplyKindFilter(report, args);

        var kept = Assert.Single(filtered.References);
        Assert.Equal("call", kept.Kind);
        Assert.Equal(1, filtered.TotalReferenceCount);
    }

    [Fact]
    public async Task Virtual_build_refuses_a_changed_frontend_source_in_the_closure()
    {
        using var repo = FixtureRepo.CreateStandard();
        repo.Write("Lib/package.json", "{ \"name\": \"lib-web\" }\n");
        repo.Write("Lib/wwwroot/app.ts", "export const value = 1;\n");
        repo.Commit("add frontend files to Lib");
        await using var engine = await InProcessEngine.StartAsync(repo);
        repo.Write("Lib/wwwroot/app.ts", "export const value = 2;\n");

        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);

        Assert.False(report.Eligible);
        Assert.Contains("a frontend source file changed since HEAD: Lib/wwwroot/app.ts", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Virtual_build_refuses_a_changed_frontend_manifest_in_the_closure()
    {
        using var repo = FixtureRepo.CreateStandard();
        repo.Write("Lib/package.json", "{ \"name\": \"lib-web\" }\n");
        repo.Write("Lib/wwwroot/app.ts", "export const value = 1;\n");
        repo.Commit("add frontend files to Lib");
        await using var engine = await InProcessEngine.StartAsync(repo);
        repo.Write("Lib/package.json", "{ \"name\": \"lib-web\", \"private\": true }\n");

        var report = await VerifyAsync(engine, ["Lib/Lib.csproj"]);

        Assert.False(report.Eligible);
        Assert.Contains("a frontend project file changed since HEAD: Lib/package.json", report.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_fix_plans_a_verified_frontend_edit()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var fake = new FakeFrontendBackend
        {
            AutoFixes =
            [
                new FrontendAutoFixResult("web/src/app.ts", "export function add(a: number, b: number): number {\n  return a + b + 0;\n}\n", 1, 0, true),
                new FrontendAutoFixResult("web/src/app.ts", "unverified\n", 1, 0, false),
            ],
        };
        var planner = new AutoFixPlanner(engine.Workspace, repo.Root, engine.Sessions, (_, _) => [], frontend: fake);

        var result = await planner.PlanAsync(
            null,
            [repo.PathOf("web/src/app.ts")],
            includeDiff: true,
            TestContext.Current.CancellationToken);

        var edit = Assert.Single(result.Edits, e => e.Path.Relative == "web/src/app.ts");
        Assert.Equal(64, edit.BaseSha256.Length);
        Assert.Contains("+ 0;", Assert.Single(edit.Edits).NewText, StringComparison.Ordinal);
        Assert.Equal(1, fake.PlanAutoFixCalls);
    }

    [Fact]
    public void Gate_frontend_note_names_the_dotnet_only_test_stage()
    {
        Assert.StartsWith("fuse: note: ", GateOperation.FrontendTestNoteText, StringComparison.Ordinal);
        Assert.Contains("frontend", GateOperation.FrontendTestNoteText, StringComparison.Ordinal);
        Assert.Contains(".NET tests only", GateOperation.FrontendTestNoteText, StringComparison.Ordinal);
    }

    /// <summary>The standard fixture with a committed frontend package at <c>web/</c>.</summary>
    private static FixtureRepo StandardWithWeb()
    {
        var repo = FixtureRepo.CreateStandard();
        repo.Write("web/package.json", "{ \"name\": \"web\", \"devDependencies\": { \"typescript\": \"^5\" } }\n");
        repo.Write("web/src/app.ts", AppTs);
        repo.Commit("add web package");
        return repo;
    }

    /// <summary>The git diff of replacing oldText with newText in <paramref name="relative"/>, with the file restored after.</summary>
    private static string PatchFor(FixtureRepo repo, string relative, string oldText, string newText)
    {
        repo.Replace(relative, oldText, newText);
        try
        {
            return FixtureRepo.Run(repo.Root.Path, "git", "diff", "--no-color", "--", relative);
        }
        finally
        {
            repo.Replace(relative, newText, oldText);
        }
    }

    /// <summary>Scores candidates and maps the verdict the way the engine route maps it.</summary>
    private static async Task<Fuse.Protocol.Analysis.JudgeReport> JudgeAsync(CandidateJudge judge, JudgeMode mode, params JudgeCandidate[] candidates)
    {
        var budget = new JudgeBudget(JudgeLimits.MaxCandidates, JudgeLimits.MaxDiffBytes, JudgeLimits.MaxTotalDiffBytes);
        var verdict = await judge.RunAsync(candidates, mode, budget, TestContext.Current.CancellationToken);
        return FeatureReports.ToJudgeReport(verdict);
    }

    /// <summary>Verifies one build virtually, mirroring the virtual build tests.</summary>
    private static async Task<BuildVerifyReport> VerifyAsync(InProcessEngine engine, string[] projects)
    {
        var runner = new VirtualBuildRunner(engine.Workspace);
        var response = await runner.VerifyBuildAsync(
            new EngineRequest.VerifyBuild(new BuildVerifyRequest(projects)),
            TestContext.Current.CancellationToken);
        return Assert.IsType<EngineResponse.BuildVerified>(response).Report;
    }

    /// <summary>A programmable <see cref="IFrontendBackend"/> recording every call, standing in for the Node sidecars.</summary>
    private sealed class FakeFrontendBackend : IFrontendBackend
    {
        public List<CompilerError> CheckErrors { get; init; } = [];

        public List<CompilerError> LintErrors { get; init; } = [];

        public string? Advisory { get; init; }

        public Func<IReadOnlyDictionary<RepoPath, string?>, IReadOnlyList<CompilerError>>? OverlayCheck { get; init; }

        public string? OutlineText { get; init; }

        public IReadOnlyList<(string Path, int Line, int Column, string LineText, string Kind)> Refs { get; init; } = [];

        public IReadOnlyList<FrontendAutoFixResult> AutoFixes { get; init; } = [];

        public Func<RepoRoot, RepoPath, string, string, string, FrontendMergeResult>? MergeHandler { get; init; }

        private int _checkCalls;

        public int CheckCalls => Volatile.Read(ref _checkCalls);

        private int _lintCalls;

        public int LintCalls => Volatile.Read(ref _lintCalls);

        private int _outlineCalls;

        public int OutlineCalls => Volatile.Read(ref _outlineCalls);

        private int _findRefsCalls;

        public int FindRefsCalls => Volatile.Read(ref _findRefsCalls);

        private int _planAutoFixCalls;

        public int PlanAutoFixCalls => Volatile.Read(ref _planAutoFixCalls);

        private int _mergeCalls;

        public int MergeCalls => Volatile.Read(ref _mergeCalls);

        public Task<FrontendCheckResult> CheckFilesAsync(
            RepoRoot root,
            Fuse.Graph.RepoGraph graph,
            IReadOnlyList<RepoPath> files,
            IReadOnlyDictionary<RepoPath, string?>? overlays,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _checkCalls);
            var errors = OverlayCheck is not null && overlays is not null ? OverlayCheck(overlays) : CheckErrors;
            return Task.FromResult(new FrontendCheckResult(errors, files.Count, Advisory, []));
        }

        public Task<FrontendCheckResult> LintFilesAsync(
            RepoRoot root,
            Fuse.Graph.RepoGraph graph,
            IReadOnlyList<RepoPath> files,
            bool applyFix,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _lintCalls);
            return Task.FromResult(new FrontendCheckResult(LintErrors, files.Count, null, []));
        }

        public Task<IReadOnlyList<FrontendAutoFixResult>> PlanAutoFixAsync(
            RepoRoot root,
            Fuse.Graph.RepoGraph graph,
            IReadOnlyList<RepoPath> files,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _planAutoFixCalls);
            return Task.FromResult(AutoFixes);
        }

        public Task<FrontendTestResult> RunAffectedTestsAsync(
            RepoRoot root,
            Fuse.Graph.RepoGraph graph,
            IReadOnlyList<RepoPath> changedFiles,
            bool runAll,
            int maxFailures,
            CancellationToken ct) =>
            Task.FromResult(new FrontendTestResult(true, 0, 0, 0, 0, [], "", false));

        public Task<IReadOnlyList<FrontendFileScan>> ScanFilesAsync(
            RepoRoot root,
            Fuse.Graph.RepoGraph graph,
            IReadOnlyList<RepoPath> files,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FrontendFileScan>>([]);

        public Task<FrontendMergeResult> MergeThreeWayAsync(
            RepoRoot root,
            RepoPath path,
            string baseText,
            string leftText,
            string rightText,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _mergeCalls);
            var result = MergeHandler?.Invoke(root, path, baseText, leftText, rightText)
                ?? new FrontendMergeResult(false, null, "the fake backend declines");
            return Task.FromResult(result);
        }

        public Task<string?> OutlineAsync(
            RepoRoot root,
            Fuse.Graph.RepoGraph graph,
            IReadOnlyList<RepoPath> files,
            bool typesOnly,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _outlineCalls);
            return Task.FromResult(OutlineText);
        }

        public Task<IReadOnlyList<(string Path, int Line, int Column, string LineText, string Kind)>> FindRefsAsync(
            RepoRoot root,
            Fuse.Graph.RepoGraph graph,
            RepoPath file,
            int line,
            int column,
            int maxRefs,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _findRefsCalls);
            return Task.FromResult(Refs);
        }

        public long GetMemoryUsageBytes() => 0;

        public Task ShedAsync(CancellationToken ct) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
