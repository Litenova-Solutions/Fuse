using Fuse.Operations;
using Fuse.Operations.Plan;
using Fuse.Planning;
using Fuse.Planning.Model;
using Fuse.Protocol.Requests;
namespace Fuse.Tests.Planning;

/// <summary>
///     Grouped plan compilation (<c>--granularity project|folder</c>): project slices by directory and
///     reference depth, folder slices by feature folder packed across workers, generated-file filtering by
///     suffix, and the <c>--granularity</c> / <c>--include-generated</c> compile options on
///     <see cref="PlanArguments"/> and <see cref="EngineRequest.PlanCompile"/>.
/// </summary>
public class GroupPlanCompilerTests
{
    private static GroupPlanCompiler.ProjectInfo Project(string name, string directory, params string[] references) =>
        new(name, directory, $"{directory}/{name}.csproj", references);

    private static PlannedSlice SliceOwning(CompiledPlan plan, string file) =>
        plan.Slices.Single(slice => slice.OwnedFiles.Contains(file));

    private static void AssertValidGroupedPlan(CompiledPlan plan)
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in plan.Slices)
        {
            foreach (var file in slice.OwnedFiles)
                Assert.True(owned.Add(file), $"file '{file}' is owned twice");
            Assert.True(slice.CompressedPatterns.Count <= PatternCompressor.MaxPatterns);
            Assert.Equal(slice.OwnedFiles.Count, slice.Cost);
        }

        var waveById = plan.Slices.ToDictionary(slice => slice.SliceId, slice => slice.Wave, StringComparer.Ordinal);
        foreach (var slice in plan.Slices)
        {
            foreach (var dependency in slice.Dependencies)
            {
                Assert.True(waveById.TryGetValue(dependency, out var wave), $"dependency '{dependency}' is missing");
                Assert.True(wave < slice.Wave, $"slice '{slice.SliceId}' depends on a later or same wave");
            }
        }

        for (var i = 0; i < plan.Slices.Count; i++)
        {
            for (var j = i + 1; j < plan.Slices.Count; j++)
            {
                Assert.Null(GlobOverlapProver.FindOverlap(
                    plan.Slices[i].CompressedPatterns, plan.Slices[j].CompressedPatterns, caseSensitive: true));
            }
        }
    }

    [Theory]
    [InlineData("Lib/Order.generated.cs", true)]
    [InlineData("Lib/Order.g.cs", true)]
    [InlineData("Lib/Order.g.i.cs", true)]
    [InlineData("web/order.generated.ts", true)]
    [InlineData("Lib/Main.Designer.cs", true)]
    [InlineData("Lib/ORDER.GENERATED.CS", true)]
    [InlineData("Lib/Order.cs", false)]
    [InlineData("Lib/generated.cs", false)]
    [InlineData("Lib/Order.generated.cs.txt", false)]
    [InlineData("", false)]
    public void IsGeneratedPath_matches_generated_suffixes_only(string path, bool expected) =>
        Assert.Equal(expected, GroupPlanCompiler.IsGeneratedPath(path));

    [Fact]
    public void Project_granularity_puts_independent_projects_in_wave_zero()
    {
        string[] scoped =
        [
            "Lib/Lib.csproj", "Lib/A.cs", "Lib/B.cs",
            "App/App.csproj", "App/Program.cs",
            "Core/Core.csproj", "Core/C.cs",
        ];
        var plan = GroupPlanCompiler.CompileProject(
            scoped,
            [Project("Lib", "Lib"), Project("App", "App"), Project("Core", "Core")],
            "base", workers: 4);

        Assert.Equal(3, plan.Slices.Count);
        Assert.All(plan.Slices, slice => Assert.Equal(0, slice.Wave));
        Assert.All(plan.Slices, slice => Assert.Empty(slice.Dependencies));
        Assert.Equal(["Lib/A.cs", "Lib/B.cs", "Lib/Lib.csproj"], SliceOwning(plan, "Lib/A.cs").OwnedFiles);
        Assert.Equal(["App"], SliceOwning(plan, "App/Program.cs").Projects);
        Assert.Equal(
            [.. scoped.OrderBy(path => path, StringComparer.Ordinal)],
            plan.Slices.SelectMany(slice => slice.OwnedFiles).OrderBy(path => path, StringComparer.Ordinal));
        Assert.Empty(plan.UnownedFiles);
        AssertValidGroupedPlan(plan);
    }

    [Fact]
    public void Project_granularity_orders_referenced_projects_into_earlier_waves()
    {
        string[] scoped = ["Lib/Lib.csproj", "Lib/A.cs", "App/App.csproj", "App/Program.cs"];
        var plan = GroupPlanCompiler.CompileProject(
            scoped,
            [Project("Lib", "Lib"), Project("App", "App", "Lib/Lib.csproj")],
            "base", workers: 4);

        var lib = SliceOwning(plan, "Lib/A.cs");
        var app = SliceOwning(plan, "App/Program.cs");
        Assert.Equal(0, lib.Wave);
        Assert.Empty(lib.Dependencies);
        Assert.Equal(1, app.Wave);
        Assert.Equal([lib.SliceId], app.Dependencies);
        AssertValidGroupedPlan(plan);
    }

    [Fact]
    public void Project_granularity_skips_generated_files_unless_included()
    {
        string[] scoped = ["Lib/Lib.csproj", "Lib/A.cs", "Lib/Gen.generated.cs", "Lib/Gen.g.cs"];
        GroupPlanCompiler.ProjectInfo[] projects = [Project("Lib", "Lib")];

        var skipped = GroupPlanCompiler.CompileProject(scoped, projects, "base", workers: 2);
        var skippedSlice = Assert.Single(skipped.Slices);
        Assert.Equal(["Lib/A.cs", "Lib/Lib.csproj"], skippedSlice.OwnedFiles);
        Assert.Empty(skipped.UnownedFiles);

        var included = GroupPlanCompiler.CompileProject(
            scoped, projects, "base", workers: 2, includeGenerated: true);
        var includedSlice = Assert.Single(included.Slices);
        Assert.Equal(
            ["Lib/A.cs", "Lib/Gen.g.cs", "Lib/Gen.generated.cs", "Lib/Lib.csproj"],
            includedSlice.OwnedFiles);
        AssertValidGroupedPlan(included);
    }

    [Fact]
    public void Folder_granularity_splits_feature_folders_into_parallel_slices()
    {
        string[] scoped =
        [
            "src/App/App.csproj", "src/App/Root.cs",
            "src/App/Domain/Orders/A.cs", "src/App/Domain/Orders/B.cs", "src/App/Domain/Orders/C.cs",
            "src/App/Domain/Customers/D.cs", "src/App/Domain/Customers/E.cs",
            "src/App/Infrastructure/Storage/F.cs", "src/App/Infrastructure/Storage/G.cs",
        ];
        var plan = GroupPlanCompiler.CompileFolder(
            scoped, [Project("App", "src/App")], "base", workers: 4);

        Assert.Equal(4, plan.Slices.Count);
        Assert.All(plan.Slices, slice => Assert.Equal(0, slice.Wave));
        Assert.Equal(
            ["src/App/App.csproj", "src/App/Root.cs"],
            SliceOwning(plan, "src/App/App.csproj").OwnedFiles);
        Assert.Equal(3, SliceOwning(plan, "src/App/Domain/Orders/A.cs").OwnedFiles.Count);
        Assert.Equal(2, SliceOwning(plan, "src/App/Domain/Customers/D.cs").OwnedFiles.Count);
        Assert.Equal(2, SliceOwning(plan, "src/App/Infrastructure/Storage/F.cs").OwnedFiles.Count);
        AssertValidGroupedPlan(plan);
    }

    [Fact]
    public void Folder_granularity_packs_more_folders_than_workers_into_balanced_slices()
    {
        string[] scoped =
        [
            "src/App/App.csproj", "src/App/Root.cs",
            "src/App/Domain/Orders/A.cs", "src/App/Domain/Orders/B.cs", "src/App/Domain/Orders/C.cs",
            "src/App/Domain/Customers/D.cs", "src/App/Domain/Customers/E.cs",
            "src/App/Infrastructure/Storage/F.cs", "src/App/Infrastructure/Storage/G.cs",
        ];
        var plan = GroupPlanCompiler.CompileFolder(
            scoped, [Project("App", "src/App")], "base", workers: 2);

        Assert.Equal(2, plan.Slices.Count);
        Assert.Equal([4, 5], plan.Slices.Select(slice => slice.OwnedFiles.Count).OrderBy(count => count));
        Assert.Equal(
            [.. scoped.OrderBy(path => path, StringComparer.Ordinal)],
            plan.Slices.SelectMany(slice => slice.OwnedFiles).OrderBy(path => path, StringComparer.Ordinal));
        AssertValidGroupedPlan(plan);
    }

    [Fact]
    public void Folder_granularity_keeps_project_dependencies_in_earlier_waves()
    {
        string[] scoped =
        [
            "Lib/Lib.csproj", "Lib/A.cs",
            "App/App.csproj", "App/Domain/Orders/A.cs", "App/Domain/Orders/B.cs",
        ];
        var plan = GroupPlanCompiler.CompileFolder(
            scoped,
            [Project("Lib", "Lib"), Project("App", "App", "Lib/Lib.csproj")],
            "base", workers: 4);

        var lib = SliceOwning(plan, "Lib/A.cs");
        var appRoot = SliceOwning(plan, "App/App.csproj");
        var appOrders = SliceOwning(plan, "App/Domain/Orders/A.cs");
        Assert.Equal(0, lib.Wave);
        Assert.Equal(1, appRoot.Wave);
        Assert.Equal(1, appOrders.Wave);
        Assert.Contains(lib.SliceId, appRoot.Dependencies);
        Assert.Contains(lib.SliceId, appOrders.Dependencies);
        AssertValidGroupedPlan(plan);
    }

    [Fact]
    public void Empty_scope_compiles_to_no_slices()
    {
        var plan = GroupPlanCompiler.CompileProject([], null, "base", workers: 4);
        Assert.Empty(plan.Slices);
        Assert.Empty(plan.UnownedFiles);
        Assert.False(string.IsNullOrWhiteSpace(plan.PlanId));
    }

    [Fact]
    public void Compile_request_defaults_to_file_granularity_without_generated_files()
    {
        var defaults = new EngineRequest.PlanCompile();
        Assert.Equal("file", defaults.Granularity);
        Assert.False(defaults.IncludeGenerated);
        Assert.Equal("project", new EngineRequest.PlanCompile(Granularity: " PROJECT ").Granularity);
        Assert.Equal("file", new EngineRequest.PlanCompile(Granularity: " ").Granularity);
    }

    [Fact]
    public void Plan_arguments_parse_granularity_and_include_generated()
    {
        var bare = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["compile"])).Value;
        Assert.Equal("file", bare.Granularity);
        Assert.False(bare.IncludeGenerated);

        var grouped = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(
            ["compile", "plan-1", "--granularity", "project", "--include-generated"])).Value;
        Assert.Equal("project", grouped.Granularity);
        Assert.True(grouped.IncludeGenerated);

        var named = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(
            ["compile", "--granularity=folder"])).Value;
        Assert.Equal("folder", named.Granularity);
        Assert.False(named.IncludeGenerated);
    }

    [Theory]
    [InlineData("compile --granularity bogus", "--granularity takes file, project or folder")]
    [InlineData("compile --granularity", "--granularity takes file, project or folder")]
    [InlineData("validate plan-1 --granularity project", "--granularity is a fuse plan compile option")]
    [InlineData("status plan-1 --include-generated", "--include-generated is a fuse plan compile option")]
    [InlineData("next plan-1 --granularity folder", "--granularity is a fuse plan compile option")]
    public void Plan_argument_refusals_name_granularity_problems(string joinedArgs, string expected)
    {
        var refused = Assert.IsType<ParseResult<PlanArguments>.Refused>(
            PlanArguments.Parse(joinedArgs.Split(' ')));
        Assert.Contains(expected, refused.Message);
    }
}
