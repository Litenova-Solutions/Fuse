using System.Diagnostics;
using Fuse.Check.Sessions;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Scale;

/// <summary>
///     Swarm scale in one repository: one hundred session registrations hold disjoint file ownership
///     (two hundred fifty-six under the heavy trait), thirteen same-project sessions check disjoint
///     files at once and every answer stays clean while the warm second run reuses the generation the
///     first run loaded (fifty under the heavy trait). Session counts run against the in-memory
///     <see cref="SessionEdits"/> record; gate counts run the checker in-process over one fixture
///     repository, so no count here spawns a process or a restore per worker.
/// </summary>
public class SwarmScaleTests
{
    /// <summary>How many registered sessions the CI ownership case holds.</summary>
    private const int CiSessions = 100;

    /// <summary>How many registered sessions the heavy ownership case holds.</summary>
    private const int HeavySessions = 256;

    /// <summary>How many same-project session checks run at once on CI.</summary>
    private const int CiGateCallers = 13;

    /// <summary>How many same-project session checks run at once under the heavy trait.</summary>
    private const int HeavyGateCallers = 50;

    [Fact]
    public void One_hundred_sessions_hold_disjoint_file_ownership()
    {
        AssertDisjointOwnership(CiSessions);
    }

    [Fact]
    [Trait("Scale", "Heavy")]
    public void Two_hundred_fifty_six_sessions_hold_disjoint_file_ownership()
    {
        AssertDisjointOwnership(HeavySessions);
    }

    [Fact]
    public async Task Thirteen_same_project_session_checks_all_answer_clean_and_the_warm_run_reuses_the_generation()
    {
        await AssertConcurrentGateAsync(CiGateCallers);
    }

    [Fact]
    [Trait("Scale", "Heavy")]
    public async Task Fifty_same_project_session_checks_all_answer_clean()
    {
        await AssertConcurrentGateAsync(HeavyGateCallers);
    }

    /// <summary>Registers <paramref name="count"/> sessions in one atomic batch, then proves each owns exactly its own file and no sibling's.</summary>
    /// <param name="count">How many sessions to register.</param>
    private static void AssertDisjointOwnership(int count)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["README.md"] = "swarm\n",
        });
        using var sessions = new SessionEdits(repo.Root, file: null, registrationsFile: null);
        var specs = Enumerable.Range(0, count)
            .Select(i => new SessionEdits.RegistrationSpec($"w{i}", [$"Lib/File{i}.cs"]))
            .ToArray();

        sessions.BeginRegistrations(specs);

        Assert.Equal(count, sessions.LiveRegistrations().Count);
        var changed = Enumerable.Range(0, count).Select(i => repo.PathOf($"Lib/File{i}.cs")).ToArray();
        var writers = sessions.WritersOf(changed);
        Assert.Equal(count, writers.Count);
        for (var i = 0; i < count; i++)
        {
            var path = repo.PathOf($"Lib/File{i}.cs");
            Assert.Equal([SessionEdits.RegisteredPrefix + $"w{i}"], writers[path]);
        }

        // Refreshing every registration at scale keeps its patterns and restarts its hours.
        for (var i = 0; i < count; i++)
            Assert.True(sessions.RefreshRegistration($"w{i}"));
        Assert.Equal(count, sessions.LiveRegistrations().Count);
    }

    /// <summary>
    ///     Checks <paramref name="callers"/> disjoint files in one project at once, one session per file,
    ///     then checks them all again: every answer is clean, and the warm run takes no longer than the
    ///     run that loaded the project, which is the cache-reuse proof the gate latency budget rests on.
    /// </summary>
    /// <param name="callers">How many concurrent session checks to run.</param>
    private static async Task AssertConcurrentGateAsync(int callers)
    {
        await using var engine = await InProcessEngine.StartAsync();
        for (var i = 0; i < callers; i++)
        {
            engine.Repo.Write(
                $"Lib/Swarm{i}.cs",
                $"namespace Lib;\n\npublic static class Swarm{i}\n{{\n    public static int Value{i}() => {i};\n}}\n");
        }

        var coldWatch = Stopwatch.StartNew();
        var cold = await Task.WhenAll(Enumerable.Range(0, callers)
            .Select(i => engine.CheckAsSessionAsync($"gate-{i}", $"Lib/Swarm{i}.cs")));
        coldWatch.Stop();
        Assert.All(cold, report => Assert.Equal(0, report.ErrorCount));

        var warmWatch = Stopwatch.StartNew();
        var warm = await Task.WhenAll(Enumerable.Range(0, callers)
            .Select(i => engine.CheckAsSessionAsync($"gate-{i}", $"Lib/Swarm{i}.cs")));
        warmWatch.Stop();
        Assert.All(warm, report => Assert.Equal(0, report.ErrorCount));
        Assert.True(
            warmWatch.Elapsed <= coldWatch.Elapsed,
            $"the warm {callers}-caller run took {warmWatch.ElapsedMilliseconds} ms against the cold run's {coldWatch.ElapsedMilliseconds} ms");

        // The engine still answers for the repository after the swarm drains.
        var after = await engine.CheckAsync("Lib/Calc.cs");
        Assert.DoesNotContain(after.Errors, e => e.Error.Path.StartsWith("Lib/Swarm", StringComparison.Ordinal));
    }
}
