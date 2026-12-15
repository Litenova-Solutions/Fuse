using Fuse.Graph;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     Zero-knob frontend discovery: which files are frontend sources and project files, which packages a repository
///     holds and how they are sharded by leaf configuration, what the stored graph keeps, and how the tracker
///     answers for a frontend edit without evaluating any Roslyn project again.
/// </summary>
public class FrontendDiscoveryTests
{
    [Theory]
    [InlineData("src/state.svelte.ts", true)]
    [InlineData("src/state.svelte.js", true)]
    [InlineData("src/state.svelte.mts", true)]
    [InlineData("src/state.svelte.mjs", true)]
    [InlineData("src/state.ts", false)]
    [InlineData("src/App.svelte", false)]
    [InlineData("src/Calc.cs", false)]
    public void Svelte_module_paths_are_named(string path, bool expected) =>
        Assert.Equal(expected, PathRules.IsSvelteModule(path));

    [Theory]
    [InlineData("src/index.ts", true)]
    [InlineData("src/App.tsx", true)]
    [InlineData("src/index.mts", true)]
    [InlineData("src/index.cts", true)]
    [InlineData("src/index.js", true)]
    [InlineData("src/App.jsx", true)]
    [InlineData("src/index.mjs", true)]
    [InlineData("src/index.cjs", true)]
    [InlineData("src/App.svelte", true)]
    [InlineData("src/state.svelte.ts", true)]
    [InlineData("src/types.d.ts", true)]
    [InlineData("src/Calc.cs", false)]
    [InlineData("src/App.razor", false)]
    [InlineData("src/data.json", false)]
    [InlineData("src/site.css", false)]
    public void Frontend_source_paths_are_named(string path, bool expected) =>
        Assert.Equal(expected, PathRules.IsFrontendSource(path));

    [Theory]
    [InlineData("package.json", true)]
    [InlineData("web/package.json", true)]
    [InlineData("tsconfig.json", true)]
    [InlineData("tsconfig.app.json", true)]
    [InlineData("tsconfig.base.json", true)]
    [InlineData("jsconfig.json", true)]
    [InlineData("svelte.config.js", true)]
    [InlineData("svelte.config.ts", true)]
    [InlineData("pnpm-workspace.yaml", true)]
    [InlineData("package-lock.json", true)]
    [InlineData("pnpm-lock.yaml", true)]
    [InlineData("yarn.lock", true)]
    [InlineData("bun.lockb", true)]
    [InlineData("bun.lock", true)]
    [InlineData("eslint.config.mjs", true)]
    [InlineData("vitest.config.ts", true)]
    [InlineData("vite.config.js", true)]
    [InlineData("tsconfig.tsbuildinfo", false)]
    [InlineData("package.json.bak", false)]
    [InlineData("src/index.ts", false)]
    [InlineData("mytsconfig.json", false)]
    public void Frontend_project_file_paths_are_named(string path, bool expected) =>
        Assert.Equal(expected, PathRules.IsFrontendProjectFile(path));

    [Fact]
    public void CSharp_source_rules_stay_unchanged_beside_the_frontend_ones()
    {
        Assert.True(PathRules.IsSource("src/Calc.cs"));
        Assert.True(PathRules.IsSource("src/App.razor"));
        Assert.False(PathRules.IsSource("src/index.ts"));
        Assert.False(PathRules.IsSource("src/state.svelte.ts"));
        Assert.True(PathRules.IsAnySource("src/Calc.cs"));
        Assert.True(PathRules.IsAnySource("src/index.ts"));
        Assert.True(PathRules.IsAnySource("src/state.svelte.mjs"));
        Assert.False(PathRules.IsAnySource("README.md"));
    }

    [Fact]
    public async Task A_frontend_only_repository_is_detected_without_an_engine()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"web\" }\n",
            ["src/index.ts"] = "export const a = 1;\n",
        });
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.True(await RepoProbe.HasFrontendProjectsAsync(repo.Root, cancellationToken));
        Assert.False(await RepoProbe.HasCSharpProjectsAsync(repo.Root, cancellationToken));
        Assert.True(await RepoProbe.HasAnyProjectsAsync(repo.Root, cancellationToken));
    }

    [Fact]
    public async Task A_repository_without_a_package_is_not_a_frontend_repository()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["index.js"] = "export const a = 1;\n",
        });
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.False(await RepoProbe.HasFrontendProjectsAsync(repo.Root, cancellationToken));
        Assert.False(await RepoProbe.HasAnyProjectsAsync(repo.Root, cancellationToken));
    }

    [Fact]
    public async Task A_package_under_generated_or_ignored_folders_is_not_a_frontend_repository()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["node_modules/left-pad/package.json"] = "{ }\n",
        });
        Assert.False(await RepoProbe.HasFrontendProjectsAsync(repo.Root, TestContext.Current.CancellationToken));

        using var ignored = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".fuseignore"] = "web/package.json\n",
            ["web/package.json"] = "{ }\n",
        });
        Assert.False(await RepoProbe.HasFrontendProjectsAsync(ignored.Root, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_untracked_package_is_a_frontend_repository()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["README.md"] = "notes\n",
        });
        repo.Write("web/package.json", "{ }\n");

        Assert.True(await RepoProbe.HasFrontendProjectsAsync(repo.Root, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_frontend_package_is_discovered_with_its_tools_and_scripts()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = """
                {
                  "name": "web",
                  "scripts": { "typecheck": "tsc --noEmit", "test": "vitest run", "lint": "eslint ." },
                  "devDependencies": { "typescript": "^5.0.0", "svelte": "^5.0.0", "vitest": "^3.0.0" }
                }
                """,
            ["tsconfig.json"] = "{ \"compilerOptions\": {} }\n",
            ["src/index.ts"] = "export const a = 1;\n",
            ["src/App.svelte"] = "<p>hi</p>\n",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        Assert.Empty(graph.Projects);
        var root = Assert.Single(graph.FrontendRoots);
        Assert.Equal("web", root.Name);
        Assert.Equal("unknown", root.PackageManager);
        Assert.Equal("package.json", root.PackageJsonPath.Relative);
        Assert.True(root.HasTypeScript);
        Assert.True(root.HasSvelte);
        Assert.False(root.HasSvelteKit);
        Assert.False(root.HasEslint);
        Assert.Equal("vitest", root.TestRunner);
        Assert.Equal("typecheck", root.TypeCheckScript);
        Assert.Equal("test", root.TestScript);
        Assert.Equal("lint", root.LintScript);
        Assert.Equal(["tsconfig.json"], root.TsConfigPaths.Select(p => p.Relative).ToList());
        Assert.Contains(root, graph.FrontendOwnersOf(repo.PathOf("src/index.ts")));
    }

    [Fact]
    public async Task A_solution_root_expands_to_its_leaf_configurations()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"mono\" }\n",
            ["tsconfig.json"] = """
                {
                  // The solution root only names its shards.
                  "files": [],
                  "references": [{ "path": "./app" }, { "path": "./lib/tsconfig.json" }],
                }
                """,
            ["tsconfig.base.json"] = "{ \"compilerOptions\": { \"strict\": true } }\n",
            ["app/tsconfig.json"] = """
                {
                  /* inherited */
                  "extends": "../tsconfig.base.json",
                  "include": ["src"],
                }
                """,
            ["app/src/index.ts"] = "export const a = 1;\n",
            ["lib/tsconfig.json"] = "{ }\n",
            ["lib/src/index.ts"] = "export const b = 2;\n",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        var root = Assert.Single(graph.FrontendRoots);
        Assert.Contains(repo.PathOf("app/tsconfig.json"), root.TsConfigPaths);
        Assert.Contains(repo.PathOf("lib/tsconfig.json"), root.TsConfigPaths);
        Assert.DoesNotContain(repo.PathOf("tsconfig.json"), root.TsConfigPaths);
    }

    [Fact]
    public async Task A_pnpm_workspace_names_its_packages_and_manager()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"mono\" }\n",
            ["pnpm-workspace.yaml"] = "packages:\n  - 'apps/*'\n",
            ["pnpm-lock.yaml"] = "",
            ["apps/web/package.json"] = "{ \"name\": \"web\" }\n",
            ["apps/web/src/index.ts"] = "export const a = 1;\n",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        Assert.Equal(2, graph.FrontendRoots.Count);
        var mono = graph.FrontendRoots.Single(r => r.Name == "mono");
        Assert.Equal("pnpm", mono.PackageManager);
        Assert.Contains("apps/*", mono.WorkspaceGlobs.Select(p => p.Relative));
        var web = graph.FrontendRoots.Single(r => r.Name == "web");
        Assert.Equal("pnpm", web.PackageManager);
        Assert.Contains("apps/*", web.WorkspaceGlobs.Select(p => p.Relative.Replace("apps/web/", "", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_declared_package_manager_wins_over_a_lockfile()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"web\", \"packageManager\": \"npm@10.0.0\" }\n",
            ["yarn.lock"] = "",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        Assert.Equal("npm", Assert.Single(graph.FrontendRoots).PackageManager);
    }

    [Fact]
    public async Task Svelte_and_svelte_kit_are_detected_with_the_generated_configuration()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = """
                { "name": "kit", "devDependencies": { "svelte": "^5.0.0", "@sveltejs/kit": "^2.0.0" } }
                """,
            ["svelte.config.js"] = "import adapter from '@sveltejs/kit';\n",
            ["src/routes/+page.svelte"] = "<p>hi</p>\n",
        });
        repo.Write(".svelte-kit/tsconfig.json", "{ }\n");

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        var root = Assert.Single(graph.FrontendRoots);
        Assert.True(root.HasSvelte);
        Assert.True(root.HasSvelteKit);
        Assert.Contains(repo.PathOf(".svelte-kit/tsconfig.json"), root.TsConfigPaths);
    }

    [Fact]
    public async Task Eslint_and_jest_are_detected()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = """
                { "name": "web", "devDependencies": { "eslint": "^9.0.0", "jest": "^29.0.0" } }
                """,
            ["eslint.config.mjs"] = "export default [];\n",
            ["src/index.ts"] = "export const a = 1;\n",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        var root = Assert.Single(graph.FrontendRoots);
        Assert.True(root.HasEslint);
        Assert.Equal("jest", root.TestRunner);
    }

    [Fact]
    public async Task Openapi_documents_are_named_by_name_and_by_text()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"web\" }\n",
            ["openapi.json"] = "{ \"openapi\": \"3.1.0\", \"paths\": {} }\n",
            ["docs/api.yaml"] = "openapi: 3.0.0\ninfo: {}\n",
            ["docs/notes.json"] = "{ \"hello\": 1 }\n",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        var root = Assert.Single(graph.FrontendRoots);
        Assert.Equal(
            ["docs/api.yaml", "openapi.json"],
            root.OpenApiArtifacts.Select(p => p.Relative).Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task A_malformed_manifest_still_discovers_its_package()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "not json\n",
            ["src/index.ts"] = "export const a = 1;\n",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        var root = Assert.Single(graph.FrontendRoots);
        Assert.False(string.IsNullOrEmpty(root.Name));
        Assert.Equal("unknown", root.PackageManager);
        Assert.Equal("none", root.TestRunner);
    }

    [Fact]
    public async Task A_mixed_repository_keeps_projects_and_frontend_packages()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["App/App.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n</Project>\n",
            ["App/Program.cs"] = "public static class Program { }\n",
            ["package.json"] = "{ \"name\": \"web\" }\n",
            ["src/index.ts"] = "export const a = 1;\n",
        });

        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);

        Assert.Single(graph.Projects);
        Assert.Single(graph.FrontendRoots);
    }

    [Fact]
    public async Task The_stored_graph_keeps_frontend_roots_and_a_changed_manifest_evaluates_again()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"web\", \"devDependencies\": { \"typescript\": \"^5.0.0\" } }\n",
            ["tsconfig.json"] = "{ }\n",
            ["src/index.ts"] = "export const a = 1;\n",
        });
        var cancellationToken = TestContext.Current.CancellationToken;

        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.NotNull(GraphStore.TryLoad(repo.Root, []));

        var stored = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var storedRoot = Assert.Single(stored.FrontendRoots);
        Assert.Equal("web", storedRoot.Name);
        Assert.Equal(
            evaluated.FrontendRoots.Single().TsConfigPaths.Select(p => p.Relative).ToList(),
            storedRoot.TsConfigPaths.Select(p => p.Relative).ToList());

        repo.Write("package.json", "{ \"name\": \"renamed\" }\n");
        var again = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.Equal("renamed", Assert.Single(again.FrontendRoots).Name);
    }

    [Fact]
    public void Generated_frontend_folders_are_ignored_by_the_watcher()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ }\n",
        });
        using var watched = new WatchedPaths(repo.Root);

        foreach (var relative in new[] { ".svelte-kit/tsconfig.json", ".next/out.ts", "dist/app.ts", "node_modules/pkg/index.ts" })
        {
            Assert.True(watched.IsIgnored(repo.PathOf(relative)), relative);
            watched.Record(repo.Full(relative), appearedOrVanished: true);
        }

        var drained = watched.Drain();
        Assert.Empty(drained.Sources);
        Assert.Empty(drained.ProjectFiles);
        Assert.Empty(watched.DrainNonSources());
    }

    [Fact]
    public void Frontend_files_reach_the_watcher_channels_the_tracker_reads()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ }\n",
            ["tsconfig.json"] = "{ }\n",
            ["src/index.ts"] = "export const a = 1;\n",
        });
        using var watched = new WatchedPaths(repo.Root);
        watched.Record(repo.Full("tsconfig.json"), appearedOrVanished: false);
        watched.Record(repo.Full("src/index.ts"), appearedOrVanished: false);

        var drained = watched.Drain();

        Assert.Contains(repo.PathOf("tsconfig.json"), drained.ProjectFiles);
        Assert.Contains(repo.PathOf("src/index.ts"), watched.DrainNonSources());
    }

    [Fact]
    public void A_new_directory_contributes_its_frontend_files()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ }\n",
        });
        repo.Write("feature/index.ts", "export const a = 1;\n");
        repo.Write("feature/tsconfig.json", "{ }\n");
        using var watched = new WatchedPaths(repo.Root);
        watched.Record(repo.Full("feature"), appearedOrVanished: true);

        var drained = watched.Drain();

        Assert.Contains(repo.PathOf("feature/tsconfig.json"), drained.ProjectFiles);
        Assert.Contains(repo.PathOf("feature/index.ts"), watched.DrainNonSources());
    }

    [Fact]
    public async Task An_edited_frontend_source_is_a_frontend_reevaluation()
    {
        using var repo = FrontendRepo();
        using var tracker = await StartAsync(repo);
        repo.Replace("src/index.ts", "export const a = 1;", "export const a = 2;");
        tracker.ReportWritten([repo.PathOf("src/index.ts")]);

        var result = await tracker.SyncAsync([], TestContext.Current.CancellationToken);

        var frontend = Assert.IsType<SyncResult.FrontendReevaluate>(result);
        Assert.Contains(repo.PathOf("src/index.ts"), frontend.FrontendPaths);
        Assert.DoesNotContain(repo.PathOf("src/index.ts"), frontend.Paths);
        Assert.Contains(repo.PathOf("src/index.ts"), tracker.FrontendChanged);
        Assert.DoesNotContain(repo.PathOf("src/index.ts"), tracker.Changed);
    }

    [Fact]
    public async Task An_edited_tsconfig_is_a_frontend_reevaluation_not_a_project_reevaluation()
    {
        using var repo = FrontendRepo();
        using var tracker = await StartAsync(repo);
        repo.Replace("tsconfig.json", "\"strict\": true", "\"strict\": false");
        tracker.ReportWritten([repo.PathOf("tsconfig.json")]);

        var result = await tracker.SyncAsync([], TestContext.Current.CancellationToken);

        var frontend = Assert.IsType<SyncResult.FrontendReevaluate>(result);
        Assert.Contains(repo.PathOf("tsconfig.json"), frontend.FrontendPaths);
    }

    [Fact]
    public async Task An_edited_package_manifest_is_a_frontend_reevaluation()
    {
        using var repo = FrontendRepo();
        using var tracker = await StartAsync(repo);
        repo.Replace("package.json", "\"web\"", "\"site\"");
        tracker.ReportWritten([repo.PathOf("package.json")]);

        var result = await tracker.SyncAsync([], TestContext.Current.CancellationToken);

        var frontend = Assert.IsType<SyncResult.FrontendReevaluate>(result);
        Assert.Contains(repo.PathOf("package.json"), frontend.FrontendPaths);
    }

    [Fact]
    public async Task An_edited_markdown_file_stays_a_patch()
    {
        using var repo = FrontendRepo();
        using var tracker = await StartAsync(repo);
        repo.Replace("notes.md", "one", "two");
        tracker.ReportWritten([repo.PathOf("notes.md")]);

        var result = await tracker.SyncAsync([], TestContext.Current.CancellationToken);

        Assert.IsType<SyncResult.Patch>(result);
        Assert.Empty(tracker.FrontendChanged);
    }

    [Fact]
    public async Task Frontend_and_csharp_edits_together_patch_and_reload_shards()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ \"name\": \"web\" }\n",
            ["src/index.ts"] = "export const a = 1;\n",
            ["Lib/Calc.cs"] = "public class Calc {}\n",
        });
        using var tracker = await StartAsync(repo);
        repo.Replace("src/index.ts", "export const a = 1;", "export const a = 2;");
        repo.Replace("Lib/Calc.cs", "public class Calc {}", "public class Calc { public int A => 1; }");
        tracker.ReportWritten([repo.PathOf("src/index.ts"), repo.PathOf("Lib/Calc.cs")]);

        var result = await tracker.SyncAsync([], TestContext.Current.CancellationToken);

        var frontend = Assert.IsType<SyncResult.FrontendReevaluate>(result);
        Assert.Contains(repo.PathOf("src/index.ts"), frontend.FrontendPaths);
        Assert.Contains(repo.PathOf("Lib/Calc.cs"), frontend.Paths);
        Assert.Contains(repo.PathOf("Lib/Calc.cs"), tracker.Changed);
    }

    [Fact]
    public void A_frontend_result_combines_with_the_results_beside_it()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["package.json"] = "{ }\n",
            ["src/index.ts"] = "export const a = 1;\n",
            ["src/other.ts"] = "export const b = 2;\n",
            ["Lib/Calc.cs"] = "public class Calc {}\n",
        });
        var source = repo.PathOf("src/index.ts");
        var other = repo.PathOf("src/other.ts");
        var csharp = repo.PathOf("Lib/Calc.cs");
        var frontend = new SyncResult.FrontendReevaluate([], [source], source.Absolute);
        var patch = new SyncResult.Patch([csharp], []);
        var reload = new SyncResult.Reload([csharp], "many files");
        var reevaluate = new SyncResult.Reevaluate([], "HEAD moved");

        var withPatch = Assert.IsType<SyncResult.FrontendReevaluate>(frontend.Then(patch));
        Assert.Contains(csharp, withPatch.Paths);
        Assert.Contains(source, withPatch.FrontendPaths);
        Assert.IsType<SyncResult.FrontendReevaluate>(patch.Then(frontend));
        Assert.IsType<SyncResult.FrontendReevaluate>(frontend.Then(reload));

        var both = Assert.IsType<SyncResult.FrontendReevaluate>(
            frontend.Then(new SyncResult.FrontendReevaluate([], [other], other.Absolute)));
        Assert.Contains(source, both.FrontendPaths);
        Assert.Contains(other, both.FrontendPaths);

        Assert.IsType<SyncResult.Reevaluate>(frontend.Then(reevaluate));
        Assert.IsType<SyncResult.Reevaluate>(reevaluate.Then(frontend));
    }

    private static FixtureRepo FrontendRepo() => FixtureRepo.CreateEmpty(new Dictionary<string, string>
    {
        ["package.json"] = "{ \"name\": \"web\" }\n",
        ["tsconfig.json"] = "{ \"compilerOptions\": { \"strict\": true } }\n",
        ["src/index.ts"] = "export const a = 1;\n",
        ["notes.md"] = "one\n",
    });

    private static async Task<ChangeTracker> StartAsync(FixtureRepo repo)
    {
        var tracker = new ChangeTracker(repo.Root, new WatchedPaths(repo.Root));
        await tracker.InitializeAsync(TestContext.Current.CancellationToken);
        return tracker;
    }
}
