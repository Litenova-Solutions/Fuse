using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     A check past the whole-project threshold binds whole only the reached projects that own a candidate or a
///     target. A dependent that owns neither, such as App.Tests here, is not bound whole and is not named.
/// </summary>
public class WholeProjectCauseDependentTests
{
    [Fact]
    public async Task A_dependent_that_owns_no_candidate_is_not_bound_whole_or_named()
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
        foreach (var cause in report.WholeProjectCauses)
            Assert.Equal(["Lib/Calc.cs"], cause.ChangedFiles);
    }
}
