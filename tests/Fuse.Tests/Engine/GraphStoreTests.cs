using System.Text.Json.Nodes;
using Fuse.Graph;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     The stored project graph, keyed by the project files and covering every import, lets a fresh engine
///     answer without evaluating again: the stored graph answers as the evaluated one does, and a changed
///     project file, a changed or appearing import, or an unreadable stored graph evaluates again.
/// </summary>
public class GraphStoreTests
{
    [Fact]
    public async Task A_stored_graph_answers_as_the_evaluated_graph_does()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;

        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Empty(evaluated.Failures);
        Assert.NotEmpty(evaluated.Projects);
        Assert.Single(Directory.EnumerateFiles(GraphStore.DirectoryFor(repo.Root.SharedStateDirectory), "graph.json", SearchOption.AllDirectories));

        var stored = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);

        AssertGraphEqual(evaluated, stored);
        var calc = repo.PathOf("Lib/Calc.cs");
        Assert.Equal(
            evaluated.OwnersOf(calc).Select(p => p.Path.Relative).Order(StringComparer.Ordinal),
            stored.OwnersOf(calc).Select(p => p.Path.Relative).Order(StringComparer.Ordinal));
        var lib = evaluated.Find(repo.PathOf("Lib/Lib.csproj"))!;
        Assert.Equal(
            evaluated.DependentsOf(lib).Select(p => p.Path.Relative).Order(StringComparer.Ordinal),
            stored.DependentsOf(stored.Find(repo.PathOf("Lib/Lib.csproj"))!).Select(p => p.Path.Relative).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_changed_project_file_evaluates_again_and_is_stored_under_its_new_key()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var paths = evaluated.Projects.Select(p => p.Path).ToList();
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));

        repo.Write("Lib/Lib.csproj", repo.Read("Lib/Lib.csproj") + "<!-- stored graph test -->\n");

        Assert.Null(GraphStore.TryLoad(repo.Root, paths));
        var again = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Empty(again.Failures);
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));
        AssertGraphEqual(evaluated, again);
    }

    [Fact]
    public async Task An_appearing_or_changed_import_evaluates_again()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var paths = evaluated.Projects.Select(p => p.Path).ToList();
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));

        repo.Write("Directory.Build.props", "<Project></Project>\n");
        Assert.Null(GraphStore.TryLoad(repo.Root, paths));

        await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));

        repo.Write("Directory.Build.props", "<Project><!-- changed --></Project>\n");
        Assert.Null(GraphStore.TryLoad(repo.Root, paths));
    }

    [Fact]
    public async Task An_unreadable_stored_graph_evaluates_again()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var paths = evaluated.Projects.Select(p => p.Path).ToList();
        var file = Assert.Single(Directory.EnumerateFiles(GraphStore.DirectoryFor(repo.Root.SharedStateDirectory), "graph.json", SearchOption.AllDirectories));
        File.WriteAllText(file, "not a stored graph");

        Assert.Null(GraphStore.TryLoad(repo.Root, paths));
        var again = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);

        AssertGraphEqual(evaluated, again);
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));
    }

    [Fact]
    public async Task A_default_sdk_root_namespace_survives_evaluation_and_the_stored_graph()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;

        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Empty(evaluated.Failures);
        var evaluatedLib = evaluated.Find(repo.PathOf("Lib/Lib.csproj"));
        var evaluatedApp = evaluated.Find(repo.PathOf("App/App.csproj"));
        Assert.NotNull(evaluatedLib);
        Assert.NotNull(evaluatedApp);
        Assert.Equal("Lib", evaluatedLib.RootNamespace);
        Assert.Equal("App", evaluatedApp.RootNamespace);

        var stored = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);

        AssertGraphEqual(evaluated, stored);
        var storedLib = stored.Find(repo.PathOf("Lib/Lib.csproj"));
        Assert.NotNull(storedLib);
        Assert.Equal("Lib", storedLib.RootNamespace);
    }

    [Fact]
    public async Task A_custom_root_namespace_survives_evaluation_and_the_stored_graph()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        repo.Replace(
            "Lib/Lib.csproj",
            "<TargetFramework>net11.0</TargetFramework>",
            "<RootNamespace>Custom.Root</RootNamespace>\n    <TargetFramework>net11.0</TargetFramework>");

        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Empty(evaluated.Failures);
        var evaluatedLib = evaluated.Find(repo.PathOf("Lib/Lib.csproj"));
        Assert.NotNull(evaluatedLib);
        Assert.Equal("Custom.Root", evaluatedLib.RootNamespace);

        var stored = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);

        AssertGraphEqual(evaluated, stored);
        var storedLib = stored.Find(repo.PathOf("Lib/Lib.csproj"));
        Assert.NotNull(storedLib);
        Assert.Equal("Custom.Root", storedLib.RootNamespace);
        Assert.Contains("\"RootNamespace\":\"Custom.Root\"", File.ReadAllText(GraphFile(repo)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_graph_of_an_earlier_format_version_evaluates_again()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var paths = evaluated.Projects.Select(p => p.Path).ToList();
        var file = GraphFile(repo);
        var stored = JsonNode.Parse(File.ReadAllText(file));
        Assert.NotNull(stored);
        var version = stored["Version"];
        Assert.NotNull(version);
        Assert.Equal(5, version.GetValue<int>());

        // A graph written by Fuse 7.1.0 carries version 2 and no root namespace: it is another graph, not this one.
        stored["Version"] = 2;
        File.WriteAllText(file, stored.ToJsonString());

        Assert.Null(GraphStore.TryLoad(repo.Root, paths));
        var again = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);

        AssertGraphEqual(evaluated, again);
        var rewritten = JsonNode.Parse(File.ReadAllText(file));
        Assert.NotNull(rewritten);
        var rewrittenVersion = rewritten["Version"];
        Assert.NotNull(rewrittenVersion);
        Assert.Equal(5, rewrittenVersion.GetValue<int>());
    }

    [Fact]
    public void Pruning_keeps_the_two_most_recently_written_graphs()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["a.txt"] = "x" });
        var directory = GraphStore.DirectoryFor(repo.Root.SharedStateDirectory);
        var oldest = Directory.CreateDirectory(Path.Combine(directory, "oldest")).FullName;
        var middle = Directory.CreateDirectory(Path.Combine(directory, "middle")).FullName;
        var newest = Directory.CreateDirectory(Path.Combine(directory, "newest")).FullName;
        foreach (var (key, written) in new[] { (oldest, DateTime.UtcNow.AddDays(-3)), (middle, DateTime.UtcNow.AddDays(-2)), (newest, DateTime.UtcNow.AddDays(-1)) })
        {
            var file = Path.Combine(key, "graph.json");
            File.WriteAllText(file, "{}");
            File.SetLastWriteTimeUtc(file, written);
            Directory.SetLastWriteTimeUtc(key, written);
        }

        GraphStore.Prune(repo.Root.SharedStateDirectory);

        Assert.False(Directory.Exists(oldest));
        Assert.True(Directory.Exists(middle));
        Assert.True(Directory.Exists(newest));
    }

    [Fact]
    public async Task Shared_additional_files_are_deduplicated_in_the_stored_graph()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        repo.Write("specs/a.yaml", "kind: spec\n");
        repo.Write("specs/b.yaml", "kind: spec\n");
        repo.Write("Directory.Build.props", """
            <Project>
              <ItemGroup>
                <AdditionalFiles Include="$(MSBuildThisFileDirectory)specs/**/*.yaml" />
              </ItemGroup>
            </Project>
            """);

        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Empty(evaluated.Failures);
        var rawJson = File.ReadAllText(GraphFile(repo));
        Assert.Contains("\"SharedAdditionalFileSets\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"AdditionalFilesSetId\":0", rawJson, StringComparison.Ordinal);

        var stored = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        AssertGraphEqual(evaluated, stored);
        foreach (var proj in stored.Projects)
        {
            Assert.Contains(proj.AdditionalFiles, f => f.Relative == "specs/a.yaml");
            Assert.Contains(proj.NonSources, f => f.Relative == "specs/a.yaml");
        }
    }

    [Fact]
    public async Task Editing_one_project_salvages_unchanged_projects_and_rebuilds_exact_graph()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;

        var initial = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Empty(initial.Failures);
        Assert.NotNull(GraphStore.TryReadLatestForSalvage(repo.Root));

        // Modify only App.csproj (adding a benign comment); Lib.csproj and App.Tests.csproj stay unchanged and salvageable.
        repo.Write("App/App.csproj", repo.Read("App/App.csproj") + "<!-- salvage test -->\n");
        var paths = initial.Projects.Select(p => p.Path).ToList();
        Assert.Null(GraphStore.TryLoad(repo.Root, paths));

        var salvaged = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Empty(salvaged.Failures);
        AssertGraphEqual(initial, salvaged);
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));
    }

    private static string GraphFile(FixtureRepo repo) =>
        Assert.Single(Directory.EnumerateFiles(GraphStore.DirectoryFor(repo.Root.SharedStateDirectory), "graph.json", SearchOption.AllDirectories));

    private static void AssertGraphEqual(RepoGraph expected, RepoGraph actual)
    {
        Assert.Equal(
            expected.Projects.Select(p => p.Path.Relative).Order(StringComparer.Ordinal),
            actual.Projects.Select(p => p.Path.Relative).Order(StringComparer.Ordinal));
        Assert.Equal(expected.Failures, actual.Failures);
        foreach (var project in expected.Projects)
        {
            var stored = actual.Find(project.Path)!;
            Assert.NotNull(stored);
            Assert.Equal(project.Name, stored.Name);
            Assert.Equal(project.RootNamespace, stored.RootNamespace);
            Assert.Equal(project.Directory.Relative, stored.Directory.Relative);
            Assert.Equal(project.References.Select(r => r.Relative).Order(StringComparer.Ordinal), stored.References.Select(r => r.Relative).Order(StringComparer.Ordinal));
            Assert.Equal(project.Sources.Select(s => s.Relative).Order(StringComparer.Ordinal), stored.Sources.Select(s => s.Relative).Order(StringComparer.Ordinal));
            Assert.Equal(project.NonSources.Select(s => s.Relative).Order(StringComparer.Ordinal), stored.NonSources.Select(s => s.Relative).Order(StringComparer.Ordinal));
            Assert.Equal(project.BuildOnlyReferences.Select(r => r.Relative).Order(StringComparer.Ordinal), stored.BuildOnlyReferences.Select(r => r.Relative).Order(StringComparer.Ordinal));
            Assert.Equal(project.EvaluationInputs.Select(i => i.Relative).Order(StringComparer.Ordinal), stored.EvaluationInputs.Select(i => i.Relative).Order(StringComparer.Ordinal));
            Assert.Equal(project.AssetsFile.Relative, stored.AssetsFile.Relative);
            Assert.Equal(project.IsTest, stored.IsTest);
            Assert.Equal(project.IsExecutable, stored.IsExecutable);
            Assert.Equal(project.UsesTestingPlatform, stored.UsesTestingPlatform);
            Assert.Equal(project.Framework, stored.Framework);
            Assert.Equal(project.RequiresContainerRuntime, stored.RequiresContainerRuntime);
            Assert.Equal(project.TargetPaths, stored.TargetPaths);
            Assert.Equal(project.TargetFrameworks, stored.TargetFrameworks);
            Assert.Equal(project.RunSettings, stored.RunSettings);
        }
    }
}
