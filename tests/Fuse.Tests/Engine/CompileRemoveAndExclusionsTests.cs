using System.Text.Json.Nodes;
using Fuse.Graph;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     MSBuild exclusion fidelity: a source an evaluation leaves out, by a <c>Compile Remove</c>, by
///     <c>EnableDefaultCompileItems</c> set false, or by naming it only as a copy-free <c>None</c> item, belongs to
///     no project, and the stored graph in version 4 carries that exclusion, its analyzer configuration files and
///     its target paths in repository-relative form to the next engine.
/// </summary>
public class CompileRemoveAndExclusionsTests
{
    [Fact]
    public async Task A_compile_remove_source_has_no_owner_and_is_recorded_excluded()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Lib.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Remove="Excluded.cs" />
                  </ItemGroup>
                </Project>
                """,
            ["Lib/Included.cs"] = "namespace Lib;\n\npublic class Included { }\n",
            ["Lib/Excluded.cs"] = "namespace Lib;\n\npublic class Excluded { broken }\n",
        });
        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var lib = Assert.IsType<ProjectNode>(graph.Find(repo.PathOf("Lib/Lib.csproj")));

        Assert.True(lib.EnableDefaultCompileItems);
        Assert.Contains(repo.PathOf("Lib/Included.cs"), lib.Sources);
        Assert.DoesNotContain(repo.PathOf("Lib/Excluded.cs"), lib.Sources);
        Assert.Contains(repo.PathOf("Lib/Excluded.cs"), lib.ExcludedSources);
        Assert.Empty(graph.OwnersOf(repo.PathOf("Lib/Excluded.cs")));
        Assert.True(graph.IsExcludedSource(repo.PathOf("Lib/Excluded.cs")));
        Assert.Equal(["Lib"], graph.OwnersOf(repo.PathOf("Lib/Included.cs")).Select(p => p.Name));
    }

    [Fact]
    public async Task Default_compile_items_off_keeps_unnamed_and_none_only_sources_out()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Lib.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Included.cs" />
                    <None Include="Kept.cs" />
                  </ItemGroup>
                </Project>
                """,
            ["Lib/Included.cs"] = "namespace Lib;\n\npublic class Included { }\n",
            ["Lib/Other.cs"] = "namespace Lib;\n\npublic class Other { broken }\n",
            ["Lib/Kept.cs"] = "namespace Lib;\n\npublic class Kept { broken }\n",
        });
        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var lib = Assert.IsType<ProjectNode>(graph.Find(repo.PathOf("Lib/Lib.csproj")));

        Assert.False(lib.EnableDefaultCompileItems);
        Assert.Equal([repo.PathOf("Lib/Included.cs")], lib.Sources.OrderBy(p => p.Relative, StringComparer.Ordinal).ToList());
        Assert.Contains(repo.PathOf("Lib/Other.cs"), lib.ExcludedSources);
        Assert.Contains(repo.PathOf("Lib/Kept.cs"), lib.NonSources);
        Assert.Empty(graph.OwnersOf(repo.PathOf("Lib/Other.cs")));
        Assert.Empty(graph.OwnersOf(repo.PathOf("Lib/Kept.cs")));
        Assert.Equal(["Lib"], graph.OwnersOf(repo.PathOf("Lib/Included.cs")).Select(p => p.Name));

        // A file created after the evaluation is not picked up by default either.
        repo.Write("Lib/BrandNew.cs", "namespace Lib;\n\npublic class BrandNew { }\n");
        Assert.Empty(graph.OwnersOf(repo.PathOf("Lib/BrandNew.cs")));
    }

    [Fact]
    public async Task A_new_file_in_a_default_items_project_falls_back_to_its_directory_project()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Lib.csproj"] = ProjectFile(),
            ["Lib/Included.cs"] = "namespace Lib;\n\npublic class Included { }\n",
        });
        var graph = await RepoGraph.EvaluateAsync(repo.Root, TestContext.Current.CancellationToken);
        var lib = Assert.IsType<ProjectNode>(graph.Find(repo.PathOf("Lib/Lib.csproj")));
        Assert.True(lib.EnableDefaultCompileItems);

        repo.Write("Lib/BrandNew.cs", "namespace Lib;\n\npublic class BrandNew { }\n");

        Assert.Equal(["Lib"], graph.OwnersOf(repo.PathOf("Lib/BrandNew.cs")).Select(p => p.Name));
    }

    [Fact]
    public async Task The_stored_graph_round_trips_exclusions_configs_and_relative_targets()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".editorconfig"] = "root = true\n",
            ["Lib/.editorconfig"] = "[*.cs]\n",
            ["Lib/packages.lock.json"] = "{}\n",
            ["Lib/test.runsettings"] = "<RunSettings />\n",
            ["Lib/Lib.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <RunSettingsFilePath>test.runsettings</RunSettingsFilePath>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Remove="Excluded.cs" />
                  </ItemGroup>
                </Project>
                """,
            ["Lib/Included.cs"] = "namespace Lib;\n\npublic class Included { }\n",
            ["Lib/Excluded.cs"] = "namespace Lib;\n\npublic class Excluded { }\n",
        });
        var cancellationToken = TestContext.Current.CancellationToken;
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var evaluatedLib = Assert.IsType<ProjectNode>(evaluated.Find(repo.PathOf("Lib/Lib.csproj")));
        Assert.Equal(
            [".editorconfig", "Lib/.editorconfig"],
            evaluatedLib.AnalyzerConfigFiles.Select(p => p.Relative).Order(StringComparer.Ordinal).ToList());
        Assert.Contains(repo.PathOf("Lib/Excluded.cs"), evaluatedLib.ExcludedSources);
        Assert.NotEmpty(evaluatedLib.TargetPaths);
        Assert.Equal(repo.Full("Lib/test.runsettings"), evaluatedLib.RunSettings);

        var storedJson = JsonNode.Parse(File.ReadAllText(StoredGraphFile(repo)))!;
        Assert.Equal(GraphStore.FormatVersion, storedJson["Version"]!.GetValue<int>());
        var storedLib = storedJson["Projects"]!.AsArray().Single()!;
        Assert.Equal(evaluatedLib.EnableDefaultCompileItems, storedLib["EnableDefaultCompileItems"]!.GetValue<bool>());
        var storedTargets = storedLib["TargetPaths"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
        Assert.All(storedTargets, t => Assert.False(Path.IsPathRooted(t)));
        Assert.Equal("Lib/test.runsettings", storedLib["RunSettings"]!.GetValue<string>());
        var storedInputs = storedJson["Inputs"]!.AsObject();
        Assert.Contains(GraphStore.SdkInputKey, storedInputs.Select(i => i.Key));
        Assert.Contains("Lib/packages.lock.json", storedInputs.Select(i => i.Key));

        var stored = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var storedNode = Assert.IsType<ProjectNode>(stored.Find(repo.PathOf("Lib/Lib.csproj")));
        Assert.Equal(evaluatedLib.EnableDefaultCompileItems, storedNode.EnableDefaultCompileItems);
        Assert.Equal(
            evaluatedLib.ExcludedSources.Select(p => p.Relative).Order(StringComparer.Ordinal).ToList(),
            storedNode.ExcludedSources.Select(p => p.Relative).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(
            evaluatedLib.AnalyzerConfigFiles.Select(p => p.Relative).Order(StringComparer.Ordinal).ToList(),
            storedNode.AnalyzerConfigFiles.Select(p => p.Relative).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(evaluatedLib.TargetPaths, storedNode.TargetPaths);
        Assert.Equal(evaluatedLib.RunSettings, storedNode.RunSettings);
        Assert.Empty(stored.OwnersOf(repo.PathOf("Lib/Excluded.cs")));
    }

    [Fact]
    public async Task A_changed_or_appearing_nuget_config_evaluates_again()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Lib.csproj"] = ProjectFile(),
            ["Lib/Included.cs"] = "namespace Lib;\n\npublic class Included { }\n",
        });
        var cancellationToken = TestContext.Current.CancellationToken;
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var paths = evaluated.Projects.Select(p => p.Path).ToList();
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));

        repo.Write("nuget.config", "<configuration />\n");
        Assert.Null(GraphStore.TryLoad(repo.Root, paths));

        await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));

        repo.Write("nuget.config", "<configuration><!-- changed --></configuration>\n");
        Assert.Null(GraphStore.TryLoad(repo.Root, paths));
    }

    [Fact]
    public async Task A_changed_lock_file_evaluates_again()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Lib.csproj"] = ProjectFile(),
            ["Lib/packages.lock.json"] = "{}\n",
            ["Lib/Included.cs"] = "namespace Lib;\n\npublic class Included { }\n",
        });
        var cancellationToken = TestContext.Current.CancellationToken;
        var evaluated = await RepoGraph.EvaluateAsync(repo.Root, cancellationToken);
        var paths = evaluated.Projects.Select(p => p.Path).ToList();
        Assert.NotNull(GraphStore.TryLoad(repo.Root, paths));

        repo.Write("Lib/packages.lock.json", "{\"version\":2}\n");

        Assert.Null(GraphStore.TryLoad(repo.Root, paths));
    }

    private static string ProjectFile() => """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private static string StoredGraphFile(FixtureRepo repo) =>
        Assert.Single(Directory.EnumerateFiles(GraphStore.DirectoryFor(repo.Root.SharedStateDirectory), "graph.json", SearchOption.AllDirectories));
}
