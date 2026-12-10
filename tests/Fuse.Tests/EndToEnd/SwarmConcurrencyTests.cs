using Fuse.Operations.Build.Admission;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.EndToEnd;

/// <summary>
///     Many workers building at once in one repository: thirty-five isolated builds answer without a file
///     collision or a crash, isolated builds and checks at once all answer, and a build that finds every
///     machine-wide admission slot taken waits, says so once, and builds when a slot frees. These cases run
///     the real executable, because the admission slot is a file the operating system arbitrates between
///     processes, which an in-process test could not show.
/// </summary>
[Collection("BuildLocks")]
public class SwarmConcurrencyTests
{
    private static readonly string[] Collisions = ["MSB3021", "MSB3026", "MSB3027", "CS2012"];

    /// <summary>How many isolated builds run at once in the thirty-five worker case.</summary>
    private const int Workers = 35;

    [Fact]
    public async Task Thirty_five_parallel_artifacts_builds_all_succeed_without_collisions()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            // Every worker starts its client before any answer is awaited, so the builds overlap instead of
            // queueing behind the test. Each build is isolated under its own artifacts path, admitted
            // machine-wide, and verified or built without taking another worker's output files.
            var clients = Enumerable.Range(0, Workers)
                .Select(_ => FuseProcess.Start(repo.Path, "build", "Lib/Lib.csproj", "--parallel-artifacts"))
                .ToList();
            var results = await Task.WhenAll(clients.Select(c => c.WaitAsync(TimeSpan.FromMinutes(10))));

            Assert.Equal(Workers, results.Length);
            Assert.All(results, r => Assert.Equal(0, r.ExitCode));
            Assert.All(results, r => Assert.Contains("build succeeded", r.Stdout, StringComparison.Ordinal));
            foreach (var (_, stdout, stderr) in results)
            {
                AssertNoCollisions(stdout + stderr);
                // Waiting for admission is announced once per client process, never per retry.
                var waits = stderr.Split('\n').Count(line => line.Contains(BuildAdmissionGate.WaitingLine, StringComparison.Ordinal));
                Assert.True(waits <= 1, $"one client printed the admission waiting line {waits} times");
            }

            // The engine that verified or coordinated the swarm still answers for the repository.
            var after = await FuseProcess.RunAsync(repo.Path, null, "check");
            Assert.Equal(0, after.ExitCode);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task Parallel_artifacts_builds_and_checks_at_once_all_answer()
    {
        using var repo = FixtureRepo.CreateStandard();
        try
        {
            var builds = Enumerable.Range(0, 8)
                .Select(_ => FuseProcess.Start(repo.Path, "build", "Lib/Lib.csproj", "--parallel-artifacts"))
                .ToList();
            var checks = Enumerable.Range(0, 8)
                .Select(_ => FuseProcess.Start(repo.Path, "check"))
                .ToList();

            var buildResults = await Task.WhenAll(builds.Select(c => c.WaitAsync(TimeSpan.FromMinutes(10))));
            var checkResults = await Task.WhenAll(checks.Select(c => c.WaitAsync(TimeSpan.FromMinutes(5))));

            Assert.All(buildResults, r => Assert.Equal(0, r.ExitCode));
            Assert.All(buildResults, r => Assert.Contains("build succeeded", r.Stdout, StringComparison.Ordinal));
            Assert.All(checkResults, r => Assert.Equal(0, r.ExitCode));
            foreach (var (_, stdout, stderr) in buildResults.Concat(checkResults))
                AssertNoCollisions(stdout + stderr);
        }
        finally
        {
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    [Fact]
    public async Task A_build_waits_for_a_machine_wide_admission_slot_and_says_so_once()
    {
        using var repo = FixtureRepo.CreateStandard();
        var held = new List<FileStream>();
        try
        {
            // Admission holds at most eight machine-wide slots, so holding every slot file leaves the build
            // client nothing to take. A slot another process already holds cannot be opened here either, and
            // either way the client is refused the slot it probes for.
            Directory.CreateDirectory(BuildAdmissionGate.SlotsDirectory);
            for (var slot = 0; slot < 8; slot++)
            {
                try
                {
                    held.Add(new FileStream(
                        Path.Combine(BuildAdmissionGate.SlotsDirectory, $"slot-{slot}.lock"),
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None));
                }
                catch (IOException)
                {
                    // Held by another client; the gate counts it among the taken slots all the same.
                }
            }

            // A solution build with isolated artifacts takes the admission path: it names no single project,
            // so warm verification does not answer for it and the client admits its own build first.
            await using var waiting = FuseProcess.Start(repo.Path, "build", "--parallel-artifacts");
            var announced = await WaitForAsync(
                () => waiting.StderrSoFar.Contains(BuildAdmissionGate.WaitingLine, StringComparison.Ordinal),
                TimeSpan.FromMinutes(2));
            Assert.True(announced, $"a client that waited for admission said nothing; its stderr was: {waiting.StderrSoFar}");

            // Saying it waits is not enough: while every slot is held the client must not build.
            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(waiting.HasExited, "the client stopped waiting and built while every admission slot was held");

            foreach (var handle in held)
                handle.Dispose();
            held.Clear();

            var result = await waiting.WaitAsync(TimeSpan.FromMinutes(5));
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("build succeeded", result.Stdout, StringComparison.Ordinal);
            Assert.Equal(1, result.Stderr.Split('\n').Count(l => l.Contains(BuildAdmissionGate.WaitingLine, StringComparison.Ordinal)));
            AssertNoCollisions(result.Stdout + result.Stderr);
        }
        finally
        {
            foreach (var handle in held)
                handle.Dispose();
            await FuseProcess.StopEngineAsync(repo.Root);
        }
    }

    private static void AssertNoCollisions(string output)
    {
        foreach (var id in Collisions)
            Assert.DoesNotContain(id, output, StringComparison.Ordinal);
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(100);
        }

        return condition();
    }
}
