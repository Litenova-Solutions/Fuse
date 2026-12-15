using Fuse.Protocol.Analysis;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     A named check is never answered from a kept answer for older content: after a file is broken, checked,
///     fixed back to HEAD and folded in by another request, a check naming it binds the fixed tree instead of
///     serving the kept error.
/// </summary>
public class StaleAnswerTests
{
    [Fact]
    public async Task A_named_check_after_the_fix_is_not_answered_from_the_kept_error()
    {
        using var repo = FixtureRepo.CreateStandard();
        await using var engine = await InProcessRequestRouter.StartAsync(repo, InProcessRequestRouter.NeverShedding());
        var file = repo.Full("Lib/Calc.cs");
        var original = File.ReadAllBytes(file);
        repo.Replace("Lib/Calc.cs", "a * b;", "a * smokeMissingLib;");

        var broken = Assert.IsType<EngineResponse.CheckAnswered>(await engine.CheckAsync(file)).Report;
        Assert.Contains(broken.Errors, e => e.Error.Message.Contains("smokeMissingLib", StringComparison.Ordinal));

        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, original);
        File.Move(temp, file, overwrite: true);
        // Fold the fix the way a background re-check does, so the pin holds the fixed tree before the
        // named check's key is taken.
        var folded = Assert.IsType<EngineResponse.CheckAnswered>(await engine.CheckAsync()).Report;
        Assert.Equal(0, folded.ErrorCount);
        Assert.Equal(0, folded.FilesChecked);

        var afterFix = Assert.IsType<EngineResponse.CheckAnswered>(await engine.CheckAsync(file)).Report;

        Assert.Equal(0, afterFix.ErrorCount);
        Assert.DoesNotContain(afterFix.Errors, e => e.Error.Message.Contains("smokeMissingLib", StringComparison.Ordinal));
        Assert.Equal(2, BindingCount(engine));
    }

    /// <summary>How many checks bound anything: a check answered from what was kept binds nothing more.</summary>
    private static int BindingCount(InProcessRequestRouter engine) =>
        engine.Log.Split('\n').Count(l => l.Contains("check: binding ", StringComparison.Ordinal));
}
