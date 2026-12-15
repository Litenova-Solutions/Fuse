using Fuse.Check.Model;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     A broad change widens a check only to its own cone: the projects that own the changed file and the
///     projects that transitively depend on them. In a batch with a change in an unrelated sibling project, the
///     sibling's files are not broad candidates, past the whole-project threshold only projects owning a
///     candidate or a target are bound whole, and each bound project's forcing causes name only the changes
///     whose reach edge lands in it.
/// </summary>
public class WholeProjectConeIsolationTests
{
    [Fact]
    public async Task A_broad_change_reaches_only_its_own_cone_in_a_mixed_batch()
    {
        await using var engine = await InProcessEngine.StartAsync();
        engine.Repo.Replace("Lib/Calc.cs", "public class Calc", "public sealed class Calc");
        // A body-only edit in the sibling: Multi is in the batch but contributes no declaration change.
        engine.Repo.Replace("Multi/Shape.cs", "=> count;", "=> count + 1;");
        await engine.SyncAsync("Lib/Calc.cs", "Multi/Shape.cs");

        var reach = Assert.IsType<Reach.Broad>(await engine.ReachAsync("Lib/Calc.cs", "Multi/Shape.cs"));

        // Lib's cone is Lib and its dependents; Multi is not among them, so none of Multi's files is a candidate
        // and no broad cause names a Multi file.
        Assert.Contains(engine.Repo.PathOf("Lib/Calc.cs"), reach.Files);
        Assert.Contains(engine.Repo.PathOf("App/Program.cs"), reach.Files);
        Assert.DoesNotContain(engine.Repo.PathOf("Multi/Shape.cs"), reach.Files);
        Assert.Contains(reach.BroadCauses!, b => b.File == engine.Repo.PathOf("Lib/Calc.cs"));
        Assert.DoesNotContain(reach.BroadCauses!, b => b.File == engine.Repo.PathOf("Multi/Shape.cs"));
    }

    [Fact]
    public async Task Past_the_threshold_only_projects_owning_a_candidate_or_target_are_bound_whole()
    {
        await using var engine = await StartWithStrictCallersAsync();
        engine.Repo.Replace("Strict/Thing.cs", "public static class Thing", "public static partial class Thing");
        engine.Repo.Replace("Lib/Calc.cs", "public int Add(", "public int Plus(");

        var report = await engine.CheckAsync("Strict/Thing.cs", "Lib/Calc.cs");

        Assert.True(report.CheckedWholeProjects);
        var named = report.WholeProjectCauses.Select(c => c.Project).ToList();
        // Strict owns the broad candidates, Lib owns its target, App and Lib.Tests own rename candidates.
        Assert.Contains("Strict", named);
        Assert.Contains("Lib", named);
        Assert.Contains("App", named);
        Assert.Contains("Lib.Tests", named);
        // App.Tests owns no candidate and no target, and Multi is not reached at all: neither is bound whole.
        Assert.DoesNotContain("App.Tests", named);
        Assert.DoesNotContain("Multi", named);

        // Forcing causes are filtered by reach edge: Strict names only its own change, App only the rename
        // whose candidate it owns.
        var strict = Assert.Single(report.WholeProjectCauses, c => c.Project == "Strict");
        Assert.Contains("Strict/Thing.cs", strict.ChangedFiles);
        Assert.DoesNotContain("Lib/Calc.cs", strict.ChangedFiles);
        var app = Assert.Single(report.WholeProjectCauses, c => c.Project == "App");
        Assert.Contains("Lib/Calc.cs", app.ChangedFiles);
        Assert.DoesNotContain("Strict/Thing.cs", app.ChangedFiles);
        var lib = Assert.Single(report.WholeProjectCauses, c => c.Project == "Lib");
        Assert.Contains("Lib/Calc.cs", lib.ChangedFiles);
        Assert.DoesNotContain("Strict/Thing.cs", lib.ChangedFiles);
    }

    [Fact]
    public async Task A_precise_change_past_the_threshold_names_only_reach_edges()
    {
        var repo = FixtureRepo.CreateStandard();
        for (var i = 0; i < 510; i++)
            repo.Write($"Lib/Generated/Part{i}.cs", $"namespace Lib;\n\npublic static class Part{i}\n{{\n    public static int Use() => new Calc().Add(1, 2);\n}}\n");
        repo.Commit("fixture files that call Add");
        await using var engine = await InProcessEngine.StartAsync(repo);
        engine.Repo.Replace("Lib/Calc.cs", "public int Add(", "public int Plus(");

        var report = await engine.CheckAsync("Lib/Calc.cs");

        Assert.True(report.CheckedWholeProjects);
        var named = report.WholeProjectCauses.Select(c => c.Project).ToList();
        Assert.Contains("Lib", named);
        Assert.Contains("App", named);
        Assert.Contains("Lib.Tests", named);
        Assert.DoesNotContain("App.Tests", named);
        Assert.DoesNotContain("Multi", named);
        Assert.DoesNotContain("Strict", named);
        foreach (var cause in report.WholeProjectCauses)
            Assert.Equal(["Lib/Calc.cs"], cause.ChangedFiles);
    }

    private static async Task<InProcessEngine> StartWithStrictCallersAsync()
    {
        var repo = FixtureRepo.CreateStandard();
        for (var i = 0; i < 510; i++)
            repo.Write($"Strict/Generated/Part{i}.cs", $"namespace Strict;\n\ninternal static class Part{i}\n{{\n}}\n");
        repo.Commit("fixture files");
        return await InProcessEngine.StartAsync(repo);
    }
}
