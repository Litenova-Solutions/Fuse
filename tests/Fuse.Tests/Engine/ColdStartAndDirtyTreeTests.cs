using System.Collections.Concurrent;
using System.Reflection;
using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Check.Sessions;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Blueprints;
using Fuse.Workspace.Generations;
namespace Fuse.Tests.Engine;

/// <summary>
///     Cold-start acceleration and dirty-tree scaling: a repository path caches its relative form, the graph
///     answers its deepest containing project and its closures from precomputed structures, the stored graph
///     and blueprint entries validate per project with no directory walk, the extraction spike measures four
///     strategies over a 24-project fixture and keeps their failure attribution, and a dirty tree of
///     thousands of files syncs by incremental diff and config reload instead of a full reload.
/// </summary>
public class ColdStartAndDirtyTreeTests
{
    [Fact]
    public void A_repository_path_caches_its_relative_form()
    {
        var root = FixtureRepo.CheckoutRoot;
        var path = root.PathOf("Lib/Sub/Calc.cs");

        Assert.Equal("Lib/Sub/Calc.cs", path.Relative);
        Assert.Same(path.Relative, path.Relative);
        Assert.Equal(
            $"../{Path.GetFileName(root.Path)}-outside/outside.cs",
            root.PathOf(root.Path + "-outside/outside.cs").Relative.Replace('\\', '/'));
    }

    [Fact]
    public async Task The_graph_answers_the_deepest_containing_project_and_precomputed_reachability()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Outer/Outer.csproj"] = ChainProject("Inner/Inner.csproj"),
            ["Outer/Top.cs"] = "namespace Outer;\npublic class Top {}\n",
            ["Outer/Inner/Inner.csproj"] = ChainProject(null),
            ["Outer/Inner/Leaf.cs"] = "namespace Outer.Inner;\npublic class Leaf {}\n",
        });
        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var outer = graph.Find(repo.PathOf("Outer/Outer.csproj"))!;
        var inner = graph.Find(repo.PathOf("Outer/Inner/Inner.csproj"))!;

        Assert.Equal(inner, graph.ContainingProject(repo.PathOf("Outer/Inner/Sub/New.cs")));
        Assert.Equal(outer, graph.ContainingProject(repo.PathOf("Outer/New.cs")));
        Assert.Equal([inner], graph.OwnersOf(repo.PathOf("Outer/Inner/Sub/New.cs")));
        Assert.Equal(
            graph.Projects.Select(p => p.Path).OrderBy(p => p.Relative, StringComparer.Ordinal),
            graph.ClosureOf(outer).Select(p => p.Path).OrderBy(p => p.Relative, StringComparer.Ordinal));
        Assert.Equal([inner], graph.ClosureOf(inner));
        Assert.Equal([outer], graph.DependentsOf(inner));
        Assert.Empty(graph.DependentsOf(outer));

        var projects = graph.Projects.ToList();
        Assert.True(graph.ClosureReaches(projects.IndexOf(outer), projects.IndexOf(inner)));
        Assert.False(graph.ClosureReaches(projects.IndexOf(inner), projects.IndexOf(outer)));
        Assert.True(graph.DependentsReach(projects.IndexOf(inner), projects.IndexOf(outer)));
        Assert.False(graph.DependentsReach(projects.IndexOf(outer), projects.IndexOf(inner)));
    }

    [Fact]
    public async Task A_compile_remove_source_stays_excluded_from_the_one_listing_graph()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".gitignore"] = "bin/\nobj/\n",
            ["Lib/Lib.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Remove="Excluded.cs" /></ItemGroup>
                </Project>
                """,
            ["Lib/Calc.cs"] = "namespace Lib;\npublic class Calc {}\n",
            ["Lib/Excluded.cs"] = "namespace Lib;\npublic class Excluded {}\n",
        });
        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var excluded = repo.PathOf("Lib/Excluded.cs");

        Assert.True(graph.IsExcludedSource(excluded));
        Assert.Empty(graph.OwnersOf(excluded));
        Assert.Equal("Lib", graph.ContainingProject(excluded)!.Name);
    }

    [Fact]
    public async Task An_ignored_auto_import_still_keys_the_stored_graph_without_a_walk()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".gitignore"] = "bin/\nobj/\nDirectory.Build.props\n",
            ["Directory.Build.props"] = "<Project></Project>\n",
            ["Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n",
            ["Lib/Calc.cs"] = "namespace Lib;\npublic class Calc {}\n",
        });
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var paths = evaluated.Projects.Select(p => p.Path).ToList();
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));

        repo.Write("Directory.Build.props", "<Project><!-- changed --></Project>\n");

        Assert.Null(GraphStore.TryLoad(repo.Root, paths));
    }

    [Fact]
    public async Task An_entry_hash_invalidates_with_its_references_but_not_with_unrelated_edits()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".gitignore"] = "bin/\nobj/\n",
            ["A/A.csproj"] = ChainProject("../B/B.csproj"),
            ["A/One.cs"] = "namespace A;\npublic class One {}\n",
            ["B/B.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n",
            ["B/Two.cs"] = "namespace B;\npublic class Two {}\n",
            ["C/C.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n",
            ["C/Three.cs"] = "namespace C;\npublic class Three {}\n",
        });
        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var a = graph.Find(repo.PathOf("A/A.csproj"))!;
        var c = graph.Find(repo.PathOf("C/C.csproj"))!;
        var hashA = CompilationBlueprint.EntryHash(repo.Root, graph, a, null, inputs: null);
        var hashC = CompilationBlueprint.EntryHash(repo.Root, graph, c, null, inputs: null);

        repo.Write("A/One.cs", "namespace A;\npublic class One { public int X => 1; }\n");
        Assert.Equal(hashA, CompilationBlueprint.EntryHash(repo.Root, graph, a, null, inputs: null));

        repo.Write("B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- changed --></Project>\n");
        Assert.NotEqual(hashA, CompilationBlueprint.EntryHash(repo.Root, graph, a, null, inputs: null));
        Assert.Equal(hashC, CompilationBlueprint.EntryHash(repo.Root, graph, c, null, inputs: null));
    }

    [Fact]
    public async Task Editing_one_project_file_reevaluates_only_its_entry()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        var graph = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var log = new ConcurrentQueue<string>();
        var lib = graph.Find(repo.PathOf("Lib/Lib.csproj"))!;
        var app = graph.Find(repo.PathOf("App/App.csproj"))!;

        var first = await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, graph.Projects, log.Enqueue, cancellationToken);
        Assert.Empty(first.Failures);
        Assert.NotEmpty(first.Blueprint!.EntryHashes);
        Assert.Equal(
            first.Blueprint.Projects.Select(p => CompilationBlueprint.VariantKey(p.Identity.ProjectPath, p.Identity.TargetFramework)).Order(StringComparer.Ordinal),
            first.Blueprint.EntryHashes.Keys.Order(StringComparer.Ordinal));

        repo.Write("App/App.csproj", repo.Read("App/App.csproj") + "<!-- entry test -->\n");
        log.Clear();
        await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, [lib], log.Enqueue, cancellationToken);
        Assert.Contains(log, line => line.Contains("evaluated 0 project(s)", StringComparison.Ordinal));

        repo.Write("Lib/Lib.csproj", repo.Read("Lib/Lib.csproj") + "<!-- entry test -->\n");
        log.Clear();
        var edited = await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, [lib], log.Enqueue, cancellationToken);
        Assert.Empty(edited.Failures);
        Assert.Contains(log, line => line.Contains("evaluated 1 project(s)", StringComparison.Ordinal));
        Assert.NotNull(CompilationBlueprint.TryLoad(repo.Root, graph));

        // App was not re-evaluated by the Lib edit serving above, but its own entry is stale now, so serving
        // App re-evaluates it alone: the salvage merge kept every other entry.
        log.Clear();
        await BlueprintEvaluator.EnsureProjectsAsync(repo.Root, graph, [app], log.Enqueue, cancellationToken);
        Assert.Contains(log, line => line.Contains("evaluated 1 project(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_extraction_spike_measures_four_strategies_with_the_same_attribution()
    {
        using var repo = SpikeRepo();
        var cancellationToken = TestContext.Current.CancellationToken;
        var graph = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Equal(24, graph.Projects.Count);
        var projects = graph.Projects.OrderBy(p => p.Path.Relative, StringComparer.Ordinal).ToList();

        var measurements = await BlueprintEvaluator.MeasureExtractionStrategiesAsync(repo.Root, graph, projects, cancellationToken);

        Assert.Equal(
            ["sequential opens", "solution-level open", "roots-only open", "bounded parallel workspaces"],
            measurements.Select(m => m.Strategy));
        Assert.All(measurements, m => Assert.True(m.ElapsedMs >= 0, m.Strategy));
        var sequential = measurements[0];
        Assert.Equal(24, sequential.CapturedVariants.Count);
        Assert.Equal(sequential.CapturedVariants, measurements[1].CapturedVariants);
        Assert.Equal(sequential.CapturedVariants, measurements[3].CapturedVariants);
        Assert.Subset(sequential.CapturedVariants.ToHashSet(), measurements[2].CapturedVariants.ToHashSet());
        Assert.All(measurements, m => Assert.Empty(m.Failures));

        // Failure attribution is the same fact in every strategy that opens the failing project: the chain
        // root. A fault thrown before a workspace opens it is attributed to it, never to a neighbour.
        var subset = projects.Take(4).ToList();
        var root = subset[^1];
        try
        {
            BlueprintEvaluator.TestOpenFault = path => path.Equals(root.Path.Absolute, StringComparison.Ordinal)
                ? new InvalidOperationException("spike fault at the chain root")
                : null;
            var attributed = await BlueprintEvaluator.MeasureExtractionStrategiesAsync(repo.Root, graph, subset, cancellationToken);
            Assert.All(attributed, m => Assert.Equal([root.Path], m.Failures.Keys));
        }
        finally
        {
            BlueprintEvaluator.TestOpenFault = null;
        }
    }

    [Fact]
    public void The_watcher_buffer_holds_256_kilobytes_and_symlinked_folders_resolve()
    {
        using var repo = LibRepo();
        var watched = new WatchedPaths(repo.Root);
        watched.Start();
        try
        {
            var field = typeof(WatchedPaths).GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var watcher = (FileSystemWatcher)field.GetValue(watched)!;
            Assert.Equal(256 * 1024, watcher.InternalBufferSize);
        }
        finally
        {
            watched.Dispose();
        }

        var real = Path.Combine(repo.Root.Path, "Real");
        var link = Path.Combine(repo.Root.Path, "Linked");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "Calc.cs"), "namespace Real;\npublic class Calc {}\n");
        try
        {
            Directory.CreateSymbolicLink(link, real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        Assert.Equal(
            Path.Combine(real, "Calc.cs"),
            WatchedPaths.ResolveSymlinks(Path.Combine(link, "Calc.cs")));
    }

    [Fact]
    public async Task An_editorconfig_edit_is_a_config_reload_and_a_project_edit_still_reevaluates()
    {
        using var repo = LibRepo();
        var watched = new WatchedPaths(repo.Root);
        using var tracker = new ChangeTracker(repo.Root, watched);
        await tracker.InitializeAsync(TestContext.Current.CancellationToken);
        repo.Write("Lib/.editorconfig", "[*.cs]\nindent_size = 2\n");
        var config = repo.PathOf("Lib/.editorconfig");
        watched.Record(config.Absolute, appearedOrVanished: false);

        var configReload = Assert.IsType<SyncResult.ConfigReload>(await tracker.SyncAsync([], TestContext.Current.CancellationToken));

        Assert.Equal(config.Absolute, configReload.Trigger);
        Assert.Contains(config, configReload.Paths);
        Assert.Contains(config, tracker.NonSources);
        Assert.DoesNotContain(config, tracker.Changed);

        repo.Write("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- changed --></Project>\n");
        watched.Record(repo.Full("Lib/Lib.csproj"), appearedOrVanished: false);
        var reevaluate = Assert.IsType<SyncResult.Reevaluate>(await tracker.SyncAsync([], TestContext.Current.CancellationToken));
        Assert.Equal(repo.Full("Lib/Lib.csproj"), reevaluate.Trigger);
    }

    [Fact]
    public void ConfigReload_combines_by_how_much_it_does()
    {
        var root = FixtureRepo.CheckoutRoot;
        var calc = root.PathOf("Lib/Calc.cs");
        var config = root.PathOf("Lib/.editorconfig");

        Assert.IsType<SyncResult.ConfigReload>(
            new SyncResult.Patch([calc], []).Then(new SyncResult.ConfigReload([config], config.Absolute)));
        Assert.IsType<SyncResult.ConfigReload>(
            new SyncResult.ConfigReload([config], config.Absolute).Then(new SyncResult.Patch([calc], [])));
        Assert.IsType<SyncResult.Reevaluate>(
            new SyncResult.ConfigReload([config], config.Absolute).Then(new SyncResult.Reevaluate([], "Lib/Lib.csproj")));
        var both = Assert.IsType<SyncResult.ConfigReload>(
            new SyncResult.ConfigReload([config], "first").Then(new SyncResult.ConfigReload([calc], "second")));
        Assert.Equal("second", both.Trigger);
        Assert.Equal(2, both.Paths.Count);
    }

    [Fact]
    public async Task A_3500_file_dirty_tree_syncs_by_incremental_diff_after_a_watcher_overflow()
    {
        using var repo = LibRepo();
        var watched = new WatchedPaths(repo.Root);
        using var tracker = new ChangeTracker(repo.Root, watched);
        await tracker.InitializeAsync(TestContext.Current.CancellationToken);
        var reported = new List<RepoPath>();
        for (var i = 0; i < 3500; i++)
        {
            var relative = $"Lib/Generated/G{i:D4}.cs";
            repo.Write(relative, $"namespace Lib.Generated;\npublic class G{i} {{}}\n");
            reported.Add(repo.PathOf(relative));
        }

        var reload = Assert.IsType<SyncResult.Reload>(
            await tracker.SyncAsync(reported, TestContext.Current.CancellationToken));
        Assert.Contains("3500 changed files", reload.Trigger, StringComparison.Ordinal);
        Assert.Equal(3500, tracker.Changed.Count);

        // The watcher loses events while one dirty file is deleted and another is edited: the reseed diff
        // is those two paths, not the whole dirty tree.
        var deleted = repo.PathOf("Lib/Generated/G0000.cs");
        repo.Delete("Lib/Generated/G0000.cs");
        repo.Write("Lib/Generated/G0001.cs", "namespace Lib.Generated;\npublic class G1 { public int X => 1; }\n");
        watched.RecordError("buffer overflow");

        var diff = Assert.IsType<SyncResult.Reload>(await tracker.SyncAsync([], TestContext.Current.CancellationToken));

        Assert.StartsWith("watcher error:", diff.Trigger, StringComparison.Ordinal);
        Assert.True(diff.Paths.Count <= 2, $"diff was {diff.Paths.Count} paths");
        Assert.Contains(deleted, diff.Paths);
        Assert.Equal(3499, tracker.Changed.Count);
    }

    [Fact]
    public async Task A_large_binary_non_source_is_counted_by_length_and_a_settled_stamp_shortcuts()
    {
        using var repo = LibRepo();
        var data = repo.PathOf("Lib/data.bin");
        var content = new byte[4 * 1024 * 1024 + 100];
        content[0] = 0;
        Array.Fill(content, (byte)'x', 1, content.Length - 1);
        File.WriteAllBytes(data.Absolute, content);
        repo.Commit("add binary data");

        // The tracker starts after the commit, so the syncs below compare each edit with HEAD by length
        // instead of reseeding from git status after a moved HEAD, which counts the file by its content hash.
        var watched = new WatchedPaths(repo.Root);
        using var tracker = new ChangeTracker(repo.Root, watched);
        await tracker.InitializeAsync(TestContext.Current.CancellationToken);

        var edited = (byte[])content.Clone();
        edited[^1] = (byte)'y';
        File.WriteAllBytes(data.Absolute, edited);
        await tracker.SyncAsync([data], TestContext.Current.CancellationToken);
        Assert.DoesNotContain(data, tracker.NonSources);

        File.WriteAllBytes(data.Absolute, [.. edited, (byte)'z']);
        await tracker.SyncAsync([data], TestContext.Current.CancellationToken);
        Assert.Contains(data, tracker.NonSources);

        // A settled source keeps its answer across syncs, and a rewrite back to HEAD content (a new stamp)
        // is compared in full and leaves the changed set.
        var calc = repo.PathOf("Lib/Calc.cs");
        repo.Replace("Lib/Calc.cs", "public class Calc {}", "public class Calc { public int A => 1; }");
        File.SetLastWriteTimeUtc(calc.Absolute, DateTime.UtcNow.AddMinutes(-5));
        await tracker.SyncAsync([calc], TestContext.Current.CancellationToken);
        Assert.Contains(calc, tracker.Changed);
        await tracker.SyncAsync([calc], TestContext.Current.CancellationToken);
        Assert.Contains(calc, tracker.Changed);
        repo.Write("Lib/Calc.cs", "namespace Lib;\n\npublic class Calc {}\n");
        await tracker.SyncAsync([calc], TestContext.Current.CancellationToken);
        Assert.DoesNotContain(calc, tracker.Changed);
    }

    [Fact]
    public async Task A_known_sync_past_32_paths_refreshes_only_its_deltas()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var overlay = workspace.PrimaryOverlay;
        var refreshesBefore = overlay.IncrementalDeltaRefreshes;
        var paths = new List<RepoPath>();
        for (var i = 0; i < 40; i++)
        {
            var relative = $"Lib/Generated/G{i}.cs";
            repo.Write(relative, $"namespace Lib.Generated;\npublic class G{i} {{}}\n");
            paths.Add(repo.PathOf(relative));
        }

        await overlay.SyncAndPinAsync(paths, TestContext.Current.CancellationToken);

        Assert.Equal(refreshesBefore + 1, overlay.IncrementalDeltaRefreshes);
        Assert.Equal(40, overlay.DeltaCount);
    }

    [Fact]
    public async Task More_than_300_paths_patch_without_reloading_the_projects()
    {
        using var repo = FixtureRepo.CreateStandard();
        var log = new ConcurrentQueue<string>();
        using var workspace = new RepoWorkspace(repo.Root, log.Enqueue);
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var checker = new Checker(workspace, new SessionEdits(workspace.Root, null));
        Assert.Empty((await checker.CheckAsync(new CheckScope.Files([repo.PathOf("Lib/Calc.cs")]), Fuse.Telemetry.PhaseTimes.None, TestContext.Current.CancellationToken)).Errors);
        var generation = workspace.ConfigurationGeneration;

        repo.Replace("Lib/Calc.cs", "a * b;", "a * undefinedValue;");
        var reported = Enumerable.Range(0, 301).Select(i => repo.PathOf($"Lib/Generated/G{i}.cs")).Append(repo.PathOf("Lib/Calc.cs")).ToList();
        await workspace.SyncAsync(reported, TestContext.Current.CancellationToken);

        Assert.Contains(log, line => line.Contains("incremental patch: Reload trigger=302 changed files", StringComparison.Ordinal));
        Assert.Equal(generation, workspace.ConfigurationGeneration);
        var report = await checker.CheckAsync(new CheckScope.Files([repo.PathOf("Lib/Calc.cs")]), Fuse.Telemetry.PhaseTimes.None, TestContext.Current.CancellationToken);
        Assert.Equal("CS0103", Assert.Single(report.Errors).Error.Id);
    }

    [Fact]
    public async Task An_editorconfig_edit_patches_the_views_without_reevaluating()
    {
        using var repo = FixtureRepo.CreateStandard();
        var log = new ConcurrentQueue<string>();
        using var workspace = new RepoWorkspace(repo.Root, log.Enqueue);
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var generation = workspace.ConfigurationGeneration;
        repo.Write("Lib/.editorconfig", "[*.cs]\nindent_size = 2\n");

        await workspace.SyncAsync([repo.PathOf("Lib/.editorconfig")], TestContext.Current.CancellationToken);

        Assert.Equal(generation, workspace.ConfigurationGeneration);
        Assert.Contains(log, line => line.StartsWith("config reload:", StringComparison.Ordinal));
    }

    private static FixtureRepo LibRepo() => FixtureRepo.CreateEmpty(new Dictionary<string, string>
    {
        ["Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n",
        ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc {}\n",
    });

    private static FixtureRepo SpikeRepo()
    {
        var files = new Dictionary<string, string> { [".gitignore"] = "bin/\nobj/\n" };
        for (var i = 1; i <= 24; i++)
        {
            var name = $"P{i:D2}";
            files[$"{name}/{name}.csproj"] = ChainProject(i == 1 ? null : $"../P{i - 1:D2}/P{i - 1:D2}.csproj");
            files[$"{name}/Class{name}.cs"] = $"namespace {name};\npublic class Class{name} {{}}\n";
        }

        var repo = FixtureRepo.CreateEmpty(files);
        // Restoring the top of the 24-project chain transitively restores every project in one pass.
        FixtureRepo.Run(repo.Root.Path, "dotnet", "restore", "P24/P24.csproj", "-nologo", "-v:q", "-m:1", "-nr:false");
        return repo;
    }

    private static string ChainProject(string? reference) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n"
        + (reference is null ? "" : $"  <ItemGroup><ProjectReference Include=\"{reference}\" /></ItemGroup>\n")
        + "</Project>\n";
}
