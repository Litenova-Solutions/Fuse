using Fuse.Graph;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Blueprints;
namespace Fuse.Tests.Unit;

public class BlueprintExtractionTests
{
    [Fact]
    public async Task Concurrent_extractions_share_one_session()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var engine = await InProcessEngine.StartAsync();
        var graph = await RepoGraph.EvaluateAsync(engine.Repo.Root, cancellationToken);
        var app = graph.Projects.Single(p => p.Name == "App");

        var evaluations = 0;
        void Log(string line)
        {
            if (line.Contains("blueprint evaluated", StringComparison.Ordinal))
                Interlocked.Increment(ref evaluations);
        }

        var first = BlueprintEvaluator.EnsureProjectsAsync(engine.Repo.Root, graph, [app], Log, cancellationToken);
        var second = BlueprintEvaluator.EnsureProjectsAsync(engine.Repo.Root, graph, [app], Log, cancellationToken);
        var outcomes = await Task.WhenAll(first, second);

        Assert.All(outcomes, o => Assert.NotNull(o.Blueprint));
        Assert.All(outcomes, o => Assert.Empty(o.Failures));
        Assert.Equal(1, evaluations);
    }

    [Fact]
    public async Task Extraction_runs_in_the_engine_process()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var engine = await InProcessEngine.StartAsync();
        var graph = await RepoGraph.EvaluateAsync(engine.Repo.Root, cancellationToken);
        var app = graph.Projects.Single(p => p.Name == "App");
        var lines = new List<string>();

        var outcome = await BlueprintEvaluator.EnsureProjectsAsync(engine.Repo.Root, graph, [app], lines.Add, cancellationToken);

        Assert.NotNull(outcome.Blueprint);
        Assert.Empty(outcome.Failures);
        var line = Assert.Single(lines, l => l.Contains("blueprint evaluated", StringComparison.Ordinal));
        Assert.Contains(" project(s) in ", line, StringComparison.Ordinal);
        Assert.Contains("(0 failed)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("child", line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Partial_blueprint_is_reused_when_an_unrelated_project_file_changed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var repo = FixtureRepo.CreateStandard();
        var graph = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var app = graph.Find(repo.PathOf("App/App.csproj"))!;
        var shared = await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, [app], _ => { }, cancellationToken);
        Assert.NotNull(shared.Blueprint);

        using var worktree = WorktreeHarness.Add(repo, "partial-blueprint-unrelated");
        var unrelated = worktree.Root.PathOf("Strict/Strict.csproj").Absolute;
        File.WriteAllText(unrelated, File.ReadAllText(unrelated) + "<!-- unrelated edit -->\n");
        var worktreeGraph = await RepoGraph.EvaluateAsync(worktree.Root, cancellationToken);
        var worktreeApp = worktreeGraph.Find(worktree.Root.PathOf("App/App.csproj"))!;

        Assert.False(File.Exists(worktree.Root.PathOf("App/obj/project.assets.json").Absolute));
        Assert.NotEqual(shared.Blueprint.Key, CompilationBlueprint.ComputeKey(worktree.Root, worktreeGraph));

        var reusable = BlueprintEvaluator.TryFindReusableBlueprint(worktree.Root, worktreeGraph, [worktreeApp]);

        Assert.NotNull(reusable);
        Assert.Equal(shared.Blueprint.Key, reusable.Key);
    }

    [Fact]
    public async Task Partial_blueprint_is_refused_when_a_closure_project_file_changed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var repo = FixtureRepo.CreateStandard();
        var graph = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var app = graph.Find(repo.PathOf("App/App.csproj"))!;
        var shared = await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, [app], _ => { }, cancellationToken);
        Assert.NotNull(shared.Blueprint);

        using var worktree = WorktreeHarness.Add(repo, "partial-blueprint-closure");
        var worktreeGraph = await RepoGraph.EvaluateAsync(worktree.Root, cancellationToken);
        var worktreeApp = worktreeGraph.Find(worktree.Root.PathOf("App/App.csproj"))!;

        Assert.False(File.Exists(worktree.Root.PathOf("App/obj/project.assets.json").Absolute));
        Assert.Equal(shared.Blueprint.Key, BlueprintEvaluator.TryFindReusableBlueprint(worktree.Root, worktreeGraph, [worktreeApp])?.Key);

        var changed = worktree.Root.PathOf("App/App.csproj").Absolute;
        File.WriteAllText(changed, File.ReadAllText(changed) + "<!-- closure edit -->\n");
        var editedGraph = await RepoGraph.EvaluateAsync(worktree.Root, cancellationToken);
        var editedApp = editedGraph.Find(worktree.Root.PathOf("App/App.csproj"))!;

        Assert.Null(BlueprintEvaluator.TryFindReusableBlueprint(worktree.Root, editedGraph, [editedApp]));
    }

    [Fact]
    public async Task Zero_restore_worktree_loads_a_closure_when_an_unrelated_project_file_changed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var repo = FixtureRepo.CreateStandard();
        var graph = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var app = graph.Find(repo.PathOf("App/App.csproj"))!;
        var shared = await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, [app], _ => { }, cancellationToken);
        Assert.NotNull(shared.Blueprint);

        using var worktree = WorktreeHarness.Add(repo, "partial-blueprint-load");
        var unrelated = worktree.Root.PathOf("Strict/Strict.csproj").Absolute;
        File.WriteAllText(unrelated, File.ReadAllText(unrelated) + "<!-- unrelated edit -->\n");

        using var loader = new ProjectLoader(worktree.Root, _ => { });
        await loader.EvaluateAsync(cancellationToken);
        var worktreeApp = loader.Graph.Find(worktree.Root.PathOf("App/App.csproj"))!;

        await loader.LoadAsync([worktreeApp], cancellationToken);

        Assert.True(loader.IsUsingZeroRestoreBlueprint);
        Assert.True(loader.IsLoaded(worktreeApp));
        Assert.Equal(shared.Blueprint.Key, loader.ActiveBlueprint!.Key);
    }

    [Fact]
    public async Task Slice_scoped_restore_loads_a_closure_while_unrelated_projects_are_unrestored()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var repo = FixtureRepo.CreateStandard();
        var graph = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var app = graph.Find(repo.PathOf("App/App.csproj"))!;
        Assert.NotNull((await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, [app], _ => { }, cancellationToken)).Blueprint);

        using var worktree = WorktreeHarness.Add(repo, "slice-restore");
        FixtureRepo.Run(worktree.Root.Path, "dotnet", "restore", "App/App.csproj", "-nologo", "-v:q", "-m:1", "-nr:false");
        var unrelated = worktree.Root.PathOf("Strict/Strict.csproj").Absolute;
        File.WriteAllText(unrelated, File.ReadAllText(unrelated) + "<!-- unrelated edit -->\n");

        Assert.True(File.Exists(worktree.Root.PathOf("App/obj/project.assets.json").Absolute));
        Assert.False(File.Exists(worktree.Root.PathOf("Strict/obj/project.assets.json").Absolute));

        using var loader = new ProjectLoader(worktree.Root, _ => { });
        await loader.EvaluateAsync(cancellationToken);
        var worktreeApp = loader.Graph.Find(worktree.Root.PathOf("App/App.csproj"))!;

        await loader.LoadAsync([worktreeApp], cancellationToken);

        Assert.True(loader.IsLoaded(worktreeApp));
        Assert.False(loader.IsUsingZeroRestoreBlueprint);
    }
}
