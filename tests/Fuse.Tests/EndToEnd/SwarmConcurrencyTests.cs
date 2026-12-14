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
        using var isolation = new SlotIsolation();
        try
        {
            // Every worker starts its client before any answer is awaited, so the builds overlap instead of
            // queueing behind the test. Each build is isolated under its own artifacts path, admitted
            // machine-wide through the isolated slots folder, and verified or built without taking another
            // worker's output files.
            var clients = Enumerable.Range(0, Workers)
                .Select(_ => isolation.Start(repo.Path, "build", "Lib/Lib.csproj", "--parallel-artifacts"))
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
        using var isolation = new SlotIsolation();
        try
        {
            var builds = Enumerable.Range(0, 8)
                .Select(_ => isolation.Start(repo.Path, "build", "Lib/Lib.csproj", "--parallel-artifacts"))
                .ToList();
            var checks = Enumerable.Range(0, 8)
                .Select(_ => isolation.Start(repo.Path, "check"))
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
        using var isolation = new SlotIsolation();
        var held = new List<FileStream>();
        try
        {
            // Admission holds at most eight slots, so holding every slot file in the isolated folder leaves
            // the build client nothing to take there, without ever locking the machine's real build slots.
            Directory.CreateDirectory(isolation.SlotsDirectory);
            for (var slot = 0; slot < 8; slot++)
            {
                try
                {
                    held.Add(new FileStream(
                        Path.Combine(isolation.SlotsDirectory, $"slot-{slot}.lock"),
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
            await using var waiting = isolation.Start(repo.Path, "build", "--parallel-artifacts");
            try
            {
                await WaitFor.WaitForAsync(
                    () => waiting.StderrSoFar.Contains(BuildAdmissionGate.WaitingLine, StringComparison.Ordinal),
                    TimeSpan.FromMinutes(2),
                    TestContext.Current.CancellationToken);
            }
            catch (TimeoutException e)
            {
                throw new InvalidOperationException($"a client that waited for admission said nothing; its stderr was: {waiting.StderrSoFar}", e);
            }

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

    /// <summary>
    ///     Points build admission at a throwaway slots folder for one test, so no test here ever locks the
    ///     machine's real build slots. This process goes through <see cref="BuildAdmissionGate.SlotsDirectoryOverride"/>;
    ///     every fuse client the test spawns goes through the environment it inherits, redirected only for the
    ///     moment of the start and restored as soon as the client is running, so no other test running alongside
    ///     sees the redirect. The folder named is the one a spawned client computes as its slots folder from the
    ///     redirected local application data folder, on each operating system.
    /// </summary>
    private sealed class SlotIsolation : IDisposable
    {
        private readonly Dictionary<string, string?> _savedEnvironment = [];
        private readonly string? _savedOverride = BuildAdmissionGate.SlotsDirectoryOverride;
        private bool _disposed;

        public SlotIsolation()
        {
            Root = Path.Combine(Path.GetTempPath(), "fuse-build-slots-" + Guid.NewGuid().ToString("N"));
            SlotsDirectory = OperatingSystem.IsMacOS()
                ? Path.Combine(Root, "Library", "Application Support", "fuse", "build-slots")
                : Path.Combine(Root, "fuse", "build-slots");
            BuildAdmissionGate.SlotsDirectoryOverride = SlotsDirectory;
            // The variables that move a spawned client's local application data folder to Root, per operating system.
            string[] variables = OperatingSystem.IsMacOS() ? ["HOME", "DOTNET_CLI_HOME", "NUGET_PACKAGES", "XDG_DATA_HOME"]
                : OperatingSystem.IsWindows() ? ["LOCALAPPDATA"]
                : ["XDG_DATA_HOME"];
            foreach (var variable in variables)
                _savedEnvironment[variable] = Environment.GetEnvironmentVariable(variable);
        }

        /// <summary>The throwaway local application data folder every spawned client runs its state under.</summary>
        public string Root { get; }

        /// <summary>The slots folder a spawned client probes, under <see cref="Root"/>.</summary>
        public string SlotsDirectory { get; }

        /// <summary>Starts a fuse client with the redirected environment, restored as soon as it is running.</summary>
        public FuseProcess.Client Start(string workingDirectory, params string[] arguments)
        {
            ApplyEnvironment();
            try
            {
                return FuseProcess.Start(workingDirectory, arguments);
            }
            finally
            {
                RestoreEnvironment();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            BuildAdmissionGate.SlotsDirectoryOverride = _savedOverride;
            RestoreEnvironment();
            WorktreeHarness.DeleteWithRetries(Root);
        }

        private void ApplyEnvironment()
        {
            foreach (var variable in _savedEnvironment.Keys)
                Environment.SetEnvironmentVariable(variable, ValueFor(variable));
        }

        private void RestoreEnvironment()
        {
            foreach (var (variable, value) in _savedEnvironment)
                Environment.SetEnvironmentVariable(variable, value);
        }

        /// <summary>The redirected value of <paramref name="variable"/>: the throwaway folder, or, where a variable only follows the real home folder, that folder itself.</summary>
        private string? ValueFor(string variable) => variable switch
        {
            "DOTNET_CLI_HOME" => _savedEnvironment.GetValueOrDefault(variable) ?? OriginalHome(),
            "NUGET_PACKAGES" => _savedEnvironment.GetValueOrDefault(variable) ?? OriginalNugetPackages(),
            _ => Root,
        };

        private string? OriginalHome() =>
            _savedEnvironment.GetValueOrDefault("HOME") is { Length: > 0 } home
                ? home
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? profile : null;

        private string? OriginalNugetPackages() =>
            OriginalHome() is { } home ? Path.Combine(home, ".nuget", "packages") : null;
    }
}
