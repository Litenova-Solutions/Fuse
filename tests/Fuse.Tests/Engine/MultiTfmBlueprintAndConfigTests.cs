using Fuse.Graph;
using Fuse.Paths;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Blueprints;
using Fuse.Workspace.Blueprints.Projects;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Engine;

/// <summary>
///     Multi-targeted blueprint variants, option-file blueprint inputs, custom analyzer config patching, and
///     the worktree overlay generation and delta rules: an extraction that captures one target framework
///     never drops the others, a new option file changes the blueprint key, an edited custom analyzer config
///     reaches both views, a pinned generation reads HEAD content at its own HEAD, and a pathless sync
///     refreshes only the deltas that entered or left the changed set.
/// </summary>
public class MultiTfmBlueprintAndConfigTests
{
    [Fact]
    public void Merge_keeps_the_other_target_framework_variant_and_its_known_sources()
    {
        var blueprint = new CompilationBlueprint(
            CompilationBlueprint.FormatVersion,
            CompilationBlueprint.CurrentBuild,
            "KEY",
            "/repo",
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            [Variant("net8.0", "Old8"), Variant("net10.0", "Old10")],
            new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                [CompilationBlueprint.VariantKey("Lib/Lib.csproj", "net8.0")] = ["Lib/A.cs"],
                [CompilationBlueprint.VariantKey("Lib/Lib.csproj", "net10.0")] = ["Lib/B.cs"],
                ["Lib/Lib.csproj"] = ["Lib/Legacy.cs"],
            });

        var merged = blueprint.Merge(
            "/repo",
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            [Variant("net8.0", "New8")],
            new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                [CompilationBlueprint.VariantKey("Lib/Lib.csproj", "net8.0")] = ["Lib/C.cs"],
            });

        Assert.Equal(2, merged.Projects.Count);
        Assert.Equal("Lib/New8.cs", merged.Projects.Single(p => p.Identity.TargetFramework == "net8.0").Paths.Compile[0].Path);
        Assert.Equal("Lib/Old10.cs", merged.Projects.Single(p => p.Identity.TargetFramework == "net10.0").Paths.Compile[0].Path);
        Assert.Equal(["Lib/C.cs"], merged.KnownSources[CompilationBlueprint.VariantKey("Lib/Lib.csproj", "net8.0")]);
        Assert.Equal(["Lib/B.cs"], merged.KnownSources[CompilationBlueprint.VariantKey("Lib/Lib.csproj", "net10.0")]);
        Assert.False(merged.KnownSources.ContainsKey("Lib/Lib.csproj"));
    }

    [Fact]
    public void Covers_requires_every_expected_variant()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n",
            ["Lib/Calc.cs"] = "namespace Lib;\npublic class Calc;\n",
            ["Lib/obj/project.assets.json"] = "{}\n",
        });
        var root = repo.Root;
        var node = new ProjectNode
        {
            Path = root.PathOf("Lib/Lib.csproj"),
            Directory = root.PathOf("Lib"),
            Name = "Lib",
            References = [],
            Sources = new HashSet<RepoPath> { root.PathOf("Lib/Calc.cs") },
            EvaluationInputs = new HashSet<RepoPath> { root.PathOf("Lib/Lib.csproj") },
            AssetsFile = root.PathOf("Lib/obj/project.assets.json"),
            IsTest = false,
            IsExecutable = false,
            UsesTestingPlatform = false,
            Framework = TestFramework.Unknown,
            RequiresContainerRuntime = false,
            TargetPaths = [],
        };
        var assetsHash = CompilationBlueprint.HashAssets(root, node.AssetsFile.Absolute);
        Assert.NotNull(assetsHash);
        var oneVariant = new CompilationBlueprint(
            CompilationBlueprint.FormatVersion,
            CompilationBlueprint.CurrentBuild,
            "KEY",
            root.Path,
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal) { [node.AssetsFile.Relative] = assetsHash! },
            [Variant("net8.0", "Only8")]);

        Assert.True(oneVariant.Covers(root, [node], allowZeroRestore: false, expectedVariants: [("Lib/Lib.csproj", "net8.0")]));
        Assert.False(oneVariant.Covers(root, [node], allowZeroRestore: false, expectedVariants: [("Lib/Lib.csproj", "net8.0"), ("Lib/Lib.csproj", "net10.0")]));
        Assert.True(oneVariant.Covers(root, [node], allowZeroRestore: false));
    }

    [Fact]
    public async Task ComputeInputs_includes_a_newly_created_editorconfig()
    {
        using var repo = FixtureRepo.CreateStandard();
        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var before = CompilationBlueprint.ComputeInputs(repo.Root, graph);
        Assert.NotNull(before);
        Assert.False(before!.Value.InputHashes.ContainsKey("Lib/.editorconfig"));

        repo.Write("Lib/.editorconfig", "[*.cs]\nindent_size = 2\n");
        var afterCreate = CompilationBlueprint.ComputeInputs(repo.Root, graph);
        Assert.NotNull(afterCreate);
        Assert.True(afterCreate!.Value.InputHashes.ContainsKey("Lib/.editorconfig"));
        Assert.NotEqual(before.Value.Key, afterCreate.Value.Key);

        repo.Write("Lib/.editorconfig", "[*.cs]\nindent_size = 4\n");
        var afterEdit = CompilationBlueprint.ComputeInputs(repo.Root, graph);
        Assert.NotNull(afterEdit);
        Assert.NotEqual(afterCreate.Value.Key, afterEdit!.Value.Key);
    }

    [Fact]
    public async Task Editing_a_custom_analyzer_config_reaches_the_current_view_and_the_baseline_keeps_HEAD()
    {
        using var repo = FixtureRepo.CreateEmpty(AnalyzerConfigFiles());
        FixtureRepo.Run(repo.Path, "dotnet", "restore", "Lib/Lib.csproj", "-nologo", "-v:q", "-m:1", "-nr:false");
        await using var engine = await InProcessEngine.StartAsync(repo);

        Assert.Empty((await engine.CheckAsync("Lib/Calc.cs")).Errors);
        Assert.Contains("severity = none", await AnalyzerConfigTextOfAsync(engine, baseline: false));

        repo.Write("Lib/StyleRules.editorconfig", "is_global = true\ndotnet_diagnostic.CS0618.severity = error\n");
        var broken = await engine.CheckAsync("Lib/Calc.cs");
        Assert.Contains(broken.Errors, error => error.Error.Id == "CS0618");
        Assert.Contains("severity = error", await AnalyzerConfigTextOfAsync(engine, baseline: false));
        Assert.Contains("severity = none", await AnalyzerConfigTextOfAsync(engine, baseline: true));

        repo.Write("Lib/StyleRules.editorconfig", "is_global = true\ndotnet_diagnostic.CS0618.severity = none\n");
        Assert.Empty((await engine.CheckAsync("Lib/Calc.cs")).Errors);
        Assert.Contains("severity = none", await AnalyzerConfigTextOfAsync(engine, baseline: false));
    }

    [Fact]
    public async Task A_pinned_generation_reads_HEAD_content_at_its_own_HEAD()
    {
        await using var engine = await InProcessEngine.StartAsync();
        await engine.CheckAsync("Lib/Calc.cs");
        var pinned = engine.Workspace.PinGeneration();
        var path = engine.Repo.PathOf("Lib/Calc.cs");

        engine.Repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        engine.Repo.Commit("head moves");
        await engine.Workspace.SyncAndPinAsync([], TestContext.Current.CancellationToken, confirmWithDisk: true);
        Assert.NotEqual(pinned.Head, engine.Workspace.PinGeneration().Head);

        var derived = await engine.Workspace.PrimaryOverlay.CurrentWithHeadContentAsync(pinned, [path], TestContext.Current.CancellationToken);
        var text = await TextOfAsync(derived, engine.Repo.Full("Lib/Calc.cs"));
        Assert.Contains("a + b", text, StringComparison.Ordinal);
        Assert.DoesNotContain("a - b", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pathless_sync_refreshes_only_the_deltas_that_entered_or_left()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var overlay = workspace.PrimaryOverlay;
        var path = repo.PathOf("Lib/Calc.cs");
        repo.Replace("Lib/Calc.cs", "a + b", "a - b");

        var refreshesBefore = overlay.IncrementalDeltaRefreshes;
        await overlay.SyncAndPinAsync([], TestContext.Current.CancellationToken, confirmWithDisk: true);

        Assert.Equal(refreshesBefore + 1, overlay.IncrementalDeltaRefreshes);
        Assert.Equal(1, overlay.DeltaCount);
        Assert.True(overlay.TryGetDelta(path, out var text));
        Assert.Contains("a - b", text!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generation_numbers_increase_across_publishes_and_idle_release_keeps_the_overlay_working()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var overlay = workspace.PrimaryOverlay;
        var path = repo.PathOf("Lib/Calc.cs");
        // A generation is published only when the views, the graph or the changed set move, so load
        // Lib first: each edit below then patches the current view and publishes the next generation.
        var lib = overlay.Graph.Find(repo.PathOf("Lib/Lib.csproj"))!;
        await overlay.EnsureLoadedAndPinAsync([lib], TestContext.Current.CancellationToken);
        var numbers = new List<long> { overlay.PinGeneration().Number };

        repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        numbers.Add((await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken)).Number);
        repo.Replace("Lib/Calc.cs", "a - b", "a * b");
        numbers.Add((await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken)).Number);

        Assert.Equal(3, numbers.Distinct().Count());
        Assert.True(numbers[0] < numbers[1] && numbers[1] < numbers[2]);

        overlay.TrimTransientCaches();
        overlay.ReleaseIdle();
        repo.Replace("Lib/Calc.cs", "a * b", "a / b");
        await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken);
        Assert.True(overlay.TryGetDelta(path, out var text));
        Assert.Contains("a / b", text!.ToString(), StringComparison.Ordinal);
    }

    /// <summary>One blueprint variant of Lib/Lib.csproj whose single compile document names <paramref name="marker"/>.</summary>
    private static CompilationBlueprint.BlueprintProject Variant(string targetFramework, string marker) =>
        new(
            new ProjectIdentity("Lib/Lib.csproj", "Lib", "Lib", targetFramework, false, default),
            new CompilerSettings(
                ["TRACE", "DEBUG"],
                "Preview",
                nameof(OutputKind.ConsoleApplication),
                nameof(NullableContextOptions.Enable),
                true,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["CS1591"] = nameof(ReportDiagnostic.Suppress) },
                "Default",
                4,
                false,
                true,
                "AnyCpu",
                "Debug",
                "Public",
                "Parse",
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null),
            new ProjectPaths(
                [new CompilationBlueprint.BlueprintDocument("Lib/" + marker + ".cs", [])],
                [],
                [],
                [],
                [],
                null,
                null,
                null),
            new ProjectReferences([]));

    [Fact]
    public async Task Single_targeted_netstandard_dependent_captures_target_framework_variant_in_blueprint()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".gitignore"] = "bin/\nobj/\n",
            ["Core/Core.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks>
                  </PropertyGroup>
                </Project>
                """,
            ["Core/Clock.cs"] = "namespace Core;\npublic class Clock { public int Now() => 1; }\n",
            ["Compat/Compat.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>netstandard2.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Core\Core.csproj" />
                  </ItemGroup>
                </Project>
                """,
            ["Compat/Reader.cs"] = "using Core;\nnamespace Compat;\npublic class Reader { public int Read(Clock c) => c.Now(); }\n",
            ["App/App.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Core\Core.csproj" />
                  </ItemGroup>
                </Project>
                """,
            ["App/Runner.cs"] = "using Core;\nnamespace App;\npublic class Runner { public int Run(Clock c) => c.Now(); }\n",
        });
        FixtureRepo.Run(repo.Path, "dotnet", "restore", "Compat/Compat.csproj", "-nologo", "-v:q", "-m:1", "-nr:false");
        FixtureRepo.Run(repo.Path, "dotnet", "restore", "App/App.csproj", "-nologo", "-v:q", "-m:1", "-nr:false");

        await using var engine = await InProcessEngine.StartAsync(repo);
        // Load App first so Core and App are loaded before Compat is reached as a dependent.
        Assert.Empty((await engine.CheckAsync("App/Runner.cs")).Errors);

        // Break Core.Clock.Now() so both Compat (single-targeted netstandard2.0) and App are reached.
        repo.Replace("Core/Clock.cs", "public int Now() => 1;", "public int Today() => 1;");
        var result = await engine.CheckAsync("Core/Clock.cs");

        Assert.Contains(result.Errors, e => e.Error.Id == "CS1061" && e.Error.Path.EndsWith("Reader.cs", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Error.Id == "CS1061" && e.Error.Path.EndsWith("Runner.cs", StringComparison.Ordinal));
        var blueprint = engine.Workspace.PrimaryOverlay.Projects.ActiveBlueprint;
        Assert.NotNull(blueprint);
        var compatEntry = blueprint!.Projects.Single(p => p.Identity.ProjectPath == "Compat/Compat.csproj");
        Assert.Equal("netstandard2.0", compatEntry.Identity.TargetFramework);
    }

    /// <summary>The text of the Lib project's custom analyzer config document in the pinned generation's chosen view.</summary>
    private static async Task<string> AnalyzerConfigTextOfAsync(InProcessEngine engine, bool baseline)
    {
        var generation = engine.Workspace.PinGeneration();
        var lib = generation.Graph.Find(engine.Repo.PathOf("Lib/Lib.csproj"))!;
        var solution = baseline ? generation.Baseline : generation.Current;
        var project = RepoWorkspace.ProjectsFor(solution, lib).FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"no Lib project in {(baseline ? "baseline" : "current")} view; projects: {string.Join(", ", solution.Projects.Select(p => $"{p.Name}|{p.FilePath}|configs={p.AnalyzerConfigDocuments.Count()}|docs={p.Documents.Count()}").ToArray())}; changed: {string.Join(", ", generation.Changed.Select(c => c.Relative).ToArray())}; nonSources: {string.Join(", ", generation.NonSources.Select(c => c.Relative).ToArray())}");
        var doc = project.AnalyzerConfigDocuments.Single(d => d.FilePath == engine.Repo.Full("Lib/StyleRules.editorconfig"));
        return (await doc.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
    }

    /// <summary>The text of the document at <paramref name="absolute"/> in <paramref name="solution"/>.</summary>
    private static async Task<string> TextOfAsync(Solution solution, string absolute)
    {
        var ids = solution.GetDocumentIdsWithFilePath(absolute);
        var document = solution.GetDocument(ids[0])!;
        return (await document.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
    }

    /// <summary>A library whose obsolete-member use is silenced by a custom analyzer config file.</summary>
    private static Dictionary<string, string> AnalyzerConfigFiles() => new Dictionary<string, string>
    {
        [".gitignore"] = "bin/\nobj/\n",
        ["Lib/Lib.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <EditorConfigFiles Include="StyleRules.editorconfig" />
              </ItemGroup>
            </Project>
            """,
        ["Lib/Calc.cs"] = """
            namespace Lib;

            public static class Legacy
            {
                [System.Obsolete("Use Calc instead.")]
                public static int Triple(int value) => value * 3;
            }

            public class Calc
            {
                public int Use() => Legacy.Triple(1);
            }
            """,
        ["Lib/StyleRules.editorconfig"] = "is_global = true\ndotnet_diagnostic.CS0618.severity = none\n",
    };
}
