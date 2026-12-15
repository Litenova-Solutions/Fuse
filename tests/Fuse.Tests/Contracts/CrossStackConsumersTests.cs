using System.Text;
using System.Text.Json;
using Fuse.Contracts.Model;
using Fuse.Engine.Routing;
using Fuse.Failures;
using Fuse.Inspection;
using Fuse.Inspection.Brief;
using Fuse.Judge;
using Fuse.Judge.Model;
using Fuse.Operations.Swarm;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Contracts;

/// <summary>
///     The contract index consumed by graph, impact, brief, and the mixed judge: frontend roots and cross-stack
///     edges ride the graph and impact reports, the brief carries a ranked contract surface inside its exact byte
///     budget in either rendering, frontend and mixed slices build without a .NET owner, and a stale DTO, artifact,
///     or generated-client triple refuses clean in the judge instead of scoring clean.
/// </summary>
public class CrossStackConsumersTests
{
    private const string AppTs = "import { api } from \"./api\";\n\nexport function total(): number {\n  return api();\n}\n";

    [Fact]
    public async Task Graph_carries_frontend_roots_edges_and_completeness()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var generation = engine.Workspace.PinGeneration();

        var graph = GraphAnalysis.Build(generation, SampleContracts());
        var root = Assert.Single(graph.FrontendRoots);
        Assert.Equal("web", root.Name);
        Assert.Equal("web", root.RootDirectory);
        Assert.Equal("web/package.json", root.PackageJsonPath);
        Assert.Contains("web/tsconfig.json", root.TsConfigPaths);
        Assert.True(root.HasTypeScript);
        Assert.Contains("web/openapi.json", root.OpenApiArtifacts);
        Assert.Equal(3, graph.CrossStackEdges.Length);
        Assert.Equal("emits_schema", graph.CrossStackEdges[0].Relation);
        Assert.Equal(ContractProvenance.SchemaArtifact.ToString(), graph.CrossStackEdges[0].Provenance);
        Assert.True(graph.ContractsComplete);
        Assert.True(graph.HasCommittedArtifact);

        var report = FeatureReports.ToGraphReport(graph);
        Assert.Single(report.FrontendRoots);
        Assert.Equal(3, report.CrossStackEdges.Length);
        Assert.True(report.ContractsComplete);
        Assert.True(report.HasCommittedArtifact);

        var unindexed = GraphAnalysis.Build(generation);
        Assert.Single(unindexed.FrontendRoots);
        Assert.Empty(unindexed.CrossStackEdges);
        Assert.False(unindexed.ContractsComplete);
    }

    [Fact]
    public async Task Impact_expands_along_cross_stack_edges()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var generation = engine.Workspace.PinGeneration();
        var contracts = SampleContracts();

        var impact = await ChangeImpact.BuildAsync(
            engine.Workspace, generation, ["Lib/Calc.cs"], TestContext.Current.CancellationToken, contracts);
        Assert.Contains("web/openapi.json", impact.AffectedFiles);
        Assert.Contains("web/src/api.ts", impact.AffectedFiles);
        Assert.Contains("web/src/app.ts", impact.AffectedFiles);
        Assert.Contains("cross-stack", impact.Summary, StringComparison.Ordinal);

        var report = FeatureReports.ToImpactReport(impact, generation.Graph, contracts);
        Assert.Contains("web", report.FrontendRoots);
        Assert.Equal(3, report.CrossStackEdges.Length);
        Assert.True(report.ContractsComplete);
        Assert.True(report.HasCommittedArtifact);

        var plain = await ChangeImpact.BuildAsync(
            engine.Workspace, generation, ["Lib/Calc.cs"], TestContext.Current.CancellationToken);
        Assert.DoesNotContain("cross-stack", plain.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Brief_carries_ranked_contract_surface_within_the_exact_budget()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var brief = await ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            ["Lib/Calc.cs"],
            ContextBriefBuilder.DefaultBudgetBytes,
            activeGuardPatterns: null,
            TestContext.Current.CancellationToken,
            SampleContracts());

        Assert.NotNull(brief.ContractSurface);
        var surface = brief.ContractSurface!;
        Assert.Contains(surface, line => line.Contains("emits_schema", StringComparison.Ordinal));
        Assert.Contains(surface, line => line.Contains("imports_client", StringComparison.Ordinal));
        Assert.Contains(surface, line => line.StartsWith("breaking ", StringComparison.Ordinal));
        Assert.Empty(brief.FrontendRoots);
        AssertExactBudget(brief);
    }

    [Fact]
    public async Task Brief_budget_leaves_out_contract_entries_that_do_not_fit()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var edges = Enumerable.Range(0, 40)
            .Select(i => new CrossStackEdge(
                "dto",
                "Lib/Calc.cs",
                "frontend_caller",
                $"web/src/generated/client{i:D2}/{new string('x', 60)}.ts",
                "imports_client",
                ContractProvenance.Inferred,
                0.5))
            .ToArray();
        var contracts = new ContractIndex([], [], edges, true, true, ["Lib/Calc.cs"], [], []);

        var brief = await ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            ["Lib/Calc.cs"],
            ContextBriefBuilder.MinBudgetBytes,
            activeGuardPatterns: null,
            TestContext.Current.CancellationToken,
            contracts);

        Assert.True(brief.Truncated);
        Assert.True(brief.UsedBytes <= brief.BudgetBytes, $"used {brief.UsedBytes} of {brief.BudgetBytes}");
        AssertExactBudget(brief);
    }

    [Fact]
    public async Task A_frontend_only_brief_needs_no_project_owner()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);

        var brief = await ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            ["web/src/app.ts"],
            ContextBriefBuilder.DefaultBudgetBytes,
            TestContext.Current.CancellationToken);
        Assert.Equal(["web/src/app.ts"], brief.OwnedFiles);
        Assert.Empty(brief.OwningProjects);
        Assert.Equal(["web"], brief.FrontendRoots);
        Assert.Null(brief.ContractSurface);
        AssertExactBudget(brief);

        var directory = await ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            ["web"],
            ContextBriefBuilder.DefaultBudgetBytes,
            TestContext.Current.CancellationToken);
        Assert.Contains("web/src/app.ts", directory.OwnedFiles);
        Assert.Contains("web/src/api.ts", directory.OwnedFiles);
        Assert.Equal(["web"], directory.FrontendRoots);
        AssertExactBudget(directory);
    }

    [Fact]
    public async Task A_mixed_brief_covers_csharp_and_frontend_files()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var brief = await ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            ["Lib/Calc.cs", "web/src/app.ts"],
            ContextBriefBuilder.DefaultBudgetBytes,
            activeGuardPatterns: null,
            TestContext.Current.CancellationToken,
            SampleContracts());

        Assert.Contains("Lib/Calc.cs", brief.OwnedFiles);
        Assert.Contains("web/src/app.ts", brief.OwnedFiles);
        Assert.Contains("Lib", brief.OwningProjects);
        Assert.Equal(["web"], brief.FrontendRoots);
        Assert.NotNull(brief.ContractSurface);
        Assert.Contains(brief.ContractSurface!, line => line.Contains("imports_client", StringComparison.Ordinal));
        AssertExactBudget(brief);
    }

    [Fact]
    public async Task A_brief_refuses_a_frontend_path_that_matches_no_file()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var error = await Assert.ThrowsAsync<FuseException>(() => ContextBriefBuilder.BuildAsync(
            engine.Workspace,
            engine.Workspace.PinGeneration(),
            ["web/src/missing.ts"],
            ContextBriefBuilder.DefaultBudgetBytes,
            TestContext.Current.CancellationToken));
        Assert.Equal(ErrorCode.InvalidPath, error.Code);
    }

    [Fact]
    public async Task Combine_refuses_a_stale_contract_triple_instead_of_clean()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var dtoOnly = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var verdict = await service.RunAsync(
            [new JudgeCandidate("dto-only", dtoOnly)],
            JudgeMode.Combine,
            TestBudget,
            bisect: false,
            worktreeRoots: null,
            TestContext.Current.CancellationToken,
            SampleContracts());

        Assert.False(verdict.Clean);
        Assert.Contains(verdict.Conflicts, conflict => conflict.Contains("stale", StringComparison.Ordinal));
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Race_refuses_a_stale_candidate_instead_of_a_win()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var dtoOnly = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var verdict = await service.RunAsync(
            [new JudgeCandidate("dto-only", dtoOnly)],
            JudgeMode.Race,
            TestBudget,
            bisect: false,
            worktreeRoots: null,
            TestContext.Current.CancellationToken,
            SampleContracts());

        Assert.False(verdict.Clean);
        Assert.Null(verdict.Winner);
        var score = Assert.Single(verdict.Verdicts);
        Assert.Contains("stale", score.ConflictReason, StringComparison.Ordinal);
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Combine_accepts_a_current_contract_triple()
    {
        using var repo = StandardWithWeb();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var diff = PatchForAll(
            engine,
            ("Lib/Calc.cs", "a * b;", "a * b + 0;"),
            ("web/openapi.json", "\"version\": \"1.0.0\"", "\"version\": \"1.0.1\""),
            ("web/src/api.ts", "export const v = 1;", "export const v = 2;"));
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var verdict = await service.RunAsync(
            [new JudgeCandidate("current", diff)],
            JudgeMode.Combine,
            TestBudget,
            bisect: false,
            worktreeRoots: null,
            TestContext.Current.CancellationToken,
            SampleContracts());

        Assert.True(verdict.Clean, string.Join("\n", verdict.Conflicts));
        Assert.Empty(verdict.Conflicts);
        Assert.Equal("", FixtureRepo.Run(engine.Repo.Root.Path, "git", "status", "--porcelain"));
    }

    [Fact]
    public async Task Judge_without_a_contract_index_keeps_the_existing_verdict()
    {
        await using var engine = await InProcessEngine.StartAsync();
        var dtoOnly = PatchFor(engine, "Lib/Calc.cs", "a * b;", "a * b + 0;");
        var service = new CandidateJudge(engine.Workspace, engine.Repo.Root);
        var verdict = await service.RunAsync(
            [new JudgeCandidate("dto-only", dtoOnly)],
            JudgeMode.Combine,
            TestBudget,
            TestContext.Current.CancellationToken);

        Assert.True(verdict.Clean);
        Assert.Empty(verdict.Conflicts);
    }

    /// <summary>The judge budget the tests score with: the protocol limits.</summary>
    private static JudgeBudget TestBudget => new(JudgeLimits.MaxCandidates, JudgeLimits.MaxDiffBytes, JudgeLimits.MaxTotalDiffBytes);

    /// <summary>
    ///     Asserts the brief's used bytes are the exact larger of its text and JSON serializations, byte for byte
    ///     through the renderer and the wire serializer the client receives.
    /// </summary>
    private static void AssertExactBudget(SliceContextBrief brief)
    {
        var report = FeatureReports.ToBriefReport(brief);
        var text = BriefRenderer.Render(report, json: false).Text;
        var json = JsonSerializer.Serialize(report, ProtocolJson.Default.BriefReport);
        var expected = Math.Max(Encoding.UTF8.GetByteCount(text), Encoding.UTF8.GetByteCount(json));
        Assert.Equal(expected, brief.UsedBytes);
    }

    /// <summary>One contract index over the standard fixture's DTO, the web package's artifact, and its generated client.</summary>
    private static ContractIndex SampleContracts() => new(
        Operations:
        [
            new ContractOperationKey("web/openapi.json", "GET", "/api/orders/{id}", "GetOrder"),
        ],
        Changes:
        [
            new ContractChange("property_renamed", "Lib/Calc.cs", "Calc result renamed in Lib/Calc.cs", ContractProvenance.Semantic, true),
        ],
        Edges:
        [
            new CrossStackEdge("dto", "Lib/Calc.cs", "openapi", "web/openapi.json", "emits_schema", ContractProvenance.SchemaArtifact, 0.9),
            new CrossStackEdge("openapi", "web/openapi.json", "generated_client", "web/src/api.ts", "generates_client", ContractProvenance.Inferred, 0.7),
            new CrossStackEdge("generated_client", "web/src/api.ts", "frontend_caller", "web/src/app.ts", "imports_client", ContractProvenance.Inferred, 0.8),
        ],
        HasCommittedArtifact: true,
        IsComplete: true,
        ContractDtoPaths: ["Lib/Calc.cs"],
        ArtifactPaths: ["web/openapi.json"],
        GeneratedClientPaths: ["web/src/api.ts"]);

    /// <summary>The standard fixture with a committed frontend package at <c>web/</c>.</summary>
    private static FixtureRepo StandardWithWeb()
    {
        var repo = FixtureRepo.CreateStandard();
        repo.Write("web/package.json", "{ \"name\": \"web\", \"devDependencies\": { \"typescript\": \"^5\" } }\n");
        repo.Write("web/tsconfig.json", "{ \"compilerOptions\": { \"target\": \"ES2022\", \"module\": \"ESNext\" } }\n");
        repo.Write("web/src/api.ts", "export const v = 1;\n\nexport function api(): number {\n  return v;\n}\n");
        repo.Write("web/src/app.ts", AppTs);
        repo.Write(
            "web/openapi.json",
            "{ \"openapi\": \"3.0.0\", \"info\": { \"title\": \"Orders\", \"version\": \"1.0.0\" }, \"paths\": {} }\n");
        repo.Commit("add web package");
        return repo;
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

    /// <summary>The git diff of every replacement applied together, with every file restored after.</summary>
    private static string PatchForAll(InProcessEngine engine, params (string Relative, string OldText, string NewText)[] edits)
    {
        foreach (var (relative, oldText, newText) in edits)
            engine.Repo.Replace(relative, oldText, newText);
        try
        {
            return FixtureRepo.Run(engine.Repo.Root.Path, "git", "diff", "--no-color");
        }
        finally
        {
            foreach (var (relative, oldText, newText) in edits)
                engine.Repo.Replace(relative, newText, oldText);
        }
    }
}
