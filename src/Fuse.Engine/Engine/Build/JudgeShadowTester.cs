using System.Diagnostics;
using System.Text;
using Fuse.Dotnet.Processes;
using Fuse.Dotnet.Test;
using Fuse.Graph;
using Fuse.Judge.Model;
using Fuse.Paths;
using Fuse.Testing.Model;
using Fuse.Testing.Shadow;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Engine.Build;

/// <summary>
///     Shadow-tests a clean combined judge verdict: it prepares shadow assemblies from the verdict's combined
///     fork with <see cref="ShadowEmitter"/>, emits the fork's changed projects into the shadow copy, and runs
///     the affected test projects from that copy. It stays in the engine, beside the route that answers judge
///     requests, so <c>Fuse.Judge</c> never reads <c>Fuse.Testing</c> to score a candidate. The working tree and
///     its build output are never written: the shadow copy and the test results live under the state directory.
/// </summary>
internal sealed class JudgeShadowTester
{
    /// <summary>How long one shadow test process may write no output before it is killed and the run reads as failed.</summary>
    private static readonly TimeSpan RunInactivityTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How many affected test projects one shadow-test chunk prepares at a time; later chunks follow until every affected project was reached, so a large repository omits none.</summary>
    private const int MaxTestProjects = 16;

    /// <summary>The most test failures one shadow-test summary names; the counts still hold every failure.</summary>
    private const int MaxReportedFailures = 10;

    /// <summary>At most this many slot files one admission attempt probes for slots in use.</summary>
    private const int MaxSlotsProbed = 8;

    /// <summary>How long a shadow run waits for a machine test slot or for free memory before it runs contained without a slot, the same 120 seconds the client gates wait out.</summary>
    private static readonly TimeSpan TestSlotWaitTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan MinSlotBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxSlotBackoff = TimeSpan.FromMilliseconds(1000);

    /// <summary>Optional test override for the machine-wide test slots folder, so tests never lock real production slots.</summary>
    internal static string? TestSlotsDirectoryOverride { get; set; }

    /// <summary>The folder holding every machine-wide test slot lock file, the same pool the client test gate admits from.</summary>
    private static string TestSlotsDirectory => TestSlotsDirectoryOverride ?? Path.Combine(LocalState.BaseDirectory, "test-slots");

    private readonly RepoWorkspace _workspace;

    /// <param name="workspace">The engine's workspace: its root, its graph inputs and its baseline.</param>
    internal JudgeShadowTester(RepoWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
    }

    /// <summary>What one shadow-test run found over the combined fork.</summary>
    /// <param name="TestOutput">The test summary: passed, failed and skipped counts, the duration, and one line per named failure, or why no test ran.</param>
    /// <param name="TestsPassed">True when every run test passed, false when a test failed, a run produced no results, or a prepared run ran no test, or null when no test ran.</param>
    /// <param name="Passed">How many tests passed.</param>
    /// <param name="Failed">How many tests failed.</param>
    /// <param name="Skipped">How many tests were skipped.</param>
    /// <param name="ElapsedMs">How long the shadow-test run took, in milliseconds.</param>
    /// <param name="Failures">One line per failed test or failed run, naming at most <see cref="MaxReportedFailures"/> test failures.</param>
    /// <param name="OmittedTestProjects">How many affected test projects the run never reached; chunked runs reach every affected project, so this is zero unless a run stops early.</param>
    /// <param name="UnpreparedTestProjects">How many affected test projects no shadow run was prepared for: a skipped container project, a project with no preparable shadow run, or a fork that does not compile.</param>
    internal sealed record Outcome(
        string TestOutput,
        bool? TestsPassed,
        int Passed,
        int Failed,
        int Skipped,
        long ElapsedMs,
        IReadOnlyList<string> Failures,
        int OmittedTestProjects = 0,
        int UnpreparedTestProjects = 0);

    /// <summary>
    ///     Runs the tests the combined fork affects, when <paramref name="verdict"/> is a clean combine verdict
    ///     that kept its fork. A verdict that is not clean, a race verdict, a verdict without a fork, and a fork
    ///     no test project is affected by each answer why no test ran, with <see cref="Outcome.TestsPassed"/>
    ///     null. A test project with no shadow run answers the same for that project, without stopping the rest.
    /// </summary>
    /// <param name="verdict">The judge verdict over the candidates, with its combined fork when the judge kept one.</param>
    /// <param name="generation">The generation whose graph names each project's tests and references.</param>
    /// <param name="cancellationToken">Cancels preparing and running the shadow tests.</param>
    public async Task<Outcome> RunAsync(JudgeVerdict verdict, Generation generation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        ArgumentNullException.ThrowIfNull(generation);
        var started = Stopwatch.StartNew();

        if (!string.Equals(verdict.Mode, "combine", StringComparison.Ordinal))
            return NotRun(started, "shadow tests were not run: they apply to a combined fork, not to a race verdict");
        if (!verdict.Clean)
            return NotRun(started, "shadow tests were not run: the combined fork does not compile cleanly");
        var combined = verdict.CombinedSolution;
        if (combined is null)
            return NotRun(started, "shadow tests were not run: the combined fork was not kept for shadow testing");

        IReadOnlyList<RepoPath> touched = verdict.CombinedTouched ?? [];
        var affected = AffectedTestProjects(generation.Graph, touched);
        if (affected.Count == 0)
            return NotRun(started, "shadow tests were not run: no test project is affected by the combined fork");
        var containerRunning = affected.Any(p => p.RequiresContainerRuntime) && ContainerRuntime.IsRunning();

        var root = _workspace.Root;
        var aggregate = TestRunSummary.Empty;
        var failureLines = new List<string>();
        var notes = new List<string>();
        var runFailures = 0;
        var prepared = 0;
        var reached = new HashSet<RepoPath>();
        var ran = new HashSet<RepoPath>();
        // Chunked runs: each chunk prepares at most MaxTestProjects projects on one emitter and releases its
        // copies before the next chunk, so a repository with more affected projects than one chunk still runs
        // every one of them instead of omitting the rest.
        foreach (var chunk in affected.Chunk(MaxTestProjects))
        {
            var emitter = new ShadowEmitter(_workspace);
            var emitCache = new EmitCache();
            var emitting = new Stopwatch();
            try
            {
                foreach (var node in chunk)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    reached.Add(node.Path);
                    if (node.RequiresContainerRuntime && !containerRunning)
                    {
                        notes.Add($"{node.Name}: skipped (needs a container runtime)");
                        continue;
                    }

                    foreach (var variant in RepoWorkspace.ProjectsFor(combined, node))
                    {
                        var refusals = new List<string>();
                        var preparation = await emitter.PrepareDetailedAsync(variant, generation.Graph, refusals.Add, emitting, cancellationToken).ConfigureAwait(false);
                        if (preparation.Mode is not RunMode.Shadow shadow)
                        {
                            notes.Add(refusals.Count == 0
                                ? $"{variant.Name}: no shadow run could be prepared"
                                : $"{variant.Name}: {string.Join("; ", refusals.Take(3))}");
                            continue;
                        }

                        var shadowDirectory = Path.GetDirectoryName(shadow.Assembly) ?? root.Path;
                        if (!await EmitForkAssembliesAsync(preparation, generation.Graph, touched, emitCache, shadowDirectory, notes, cancellationToken).ConfigureAwait(false))
                            continue;

                        prepared++;
                        ran.Add(node.Path);
                        var (summary, note) = await RunShadowAssemblyAsync(root, node, shadow.Assembly, cancellationToken).ConfigureAwait(false);
                        if (summary is null)
                        {
                            runFailures++;
                            failureLines.Add(note ?? $"{node.Name}: the shadow test run produced no results");
                            continue;
                        }

                        aggregate = aggregate.Add(summary);
                    }
                }
            }
            finally
            {
                emitter.ReleaseCopies();
            }
        }

        var omitted = affected.Count(p => !reached.Contains(p.Path));
        var unprepared = affected.Count(p => !ran.Contains(p.Path));
        started.Stop();
        var named = new List<string>(failureLines);
        foreach (var failure in aggregate.Failures.Take(MaxReportedFailures))
            named.Add($"{failure.Name}: {FirstLine(failure.Message)}");

        if (prepared == 0)
        {
            var reason = notes.Count == 0 ? "no shadow run could be prepared" : string.Join("; ", notes);
            return new Outcome($"shadow tests were not run: {reason}", null, aggregate.Passed, aggregate.Failed, aggregate.Skipped, started.ElapsedMilliseconds, named, omitted, unprepared);
        }

        var testsPassed = aggregate.Failed == 0 && runFailures == 0 && aggregate.Total > 0;
        var output = new StringBuilder();
        output.Append($"{aggregate.Passed} passed, {aggregate.Failed} failed, {aggregate.Skipped} skipped ({started.ElapsedMilliseconds} ms)");
        foreach (var note in notes)
            output.Append($"\nnot run: {note}");
        if (omitted > 0)
            output.Append($"\nnot run: {omitted} affected test project(s) were not reached");
        foreach (var line in named)
            output.Append($"\nfailed: {line}");
        return new Outcome(output.ToString(), testsPassed, aggregate.Passed, aggregate.Failed, aggregate.Skipped, started.ElapsedMilliseconds, named, omitted, unprepared);
    }

    /// <summary>The test projects a touched file reaches: the owners of <paramref name="touched"/> that hold tests, and every test project that depends on an owner.</summary>
    private static List<ProjectNode> AffectedTestProjects(RepoGraph graph, IReadOnlyList<RepoPath> touched)
    {
        var affected = new HashSet<RepoPath>();
        foreach (var owner in touched.SelectMany(graph.OwnersOf).DistinctBy(n => n.Path))
        {
            if (owner.IsTest)
                affected.Add(owner.Path);
            foreach (var dependent in graph.DependentsOf(owner))
            {
                if (dependent.IsTest)
                    affected.Add(dependent.Path);
            }
        }

        return [.. graph.Projects.Where(p => p.IsTest && affected.Contains(p.Path)).OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    ///     Emits the combined fork's projects into a prepared shadow copy. The emitter above decides staleness
    ///     from disk timestamps, which a fork does not move, so a project the fork changed would keep its build
    ///     output image without this: every closure project that owns a touched file, or references one that
    ///     does, is emitted from the fork and moved over its shadow file. False, with the reason in
    ///     <paramref name="notes"/>, when two variants would write one shadow file or a forced project does not compile.
    /// </summary>
    private async Task<bool> EmitForkAssembliesAsync(
        ShadowEmitter.PreparationResult preparation,
        RepoGraph graph,
        IReadOnlyList<RepoPath> touched,
        EmitCache emitCache,
        string shadowDirectory,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var owners = new HashSet<RepoPath>(touched.SelectMany(graph.OwnersOf).Select(p => p.Path));
        var forced = new List<Project>();
        foreach (var project in preparation.Closure)
        {
            if (project.FilePath is null || graph.Find(_workspace.Root.PathOf(project.FilePath)) is not { } node)
                continue;
            if (graph.ClosureOf(node).Any(p => owners.Contains(p.Path)))
                forced.Add(project);
        }

        if (forced.GroupBy(p => p.OutputFilePath is { } output ? Path.GetFileName(output) ?? p.Name : p.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } collision)
        {
            notes.Add($"{collision.Key}: two variants would write the same shadow file");
            return false;
        }

        foreach (var project in forced)
        {
            var image = await emitCache.GetAsync(project, cancellationToken).ConfigureAwait(false);
            if (image is null)
            {
                notes.Add($"{project.Name}: the combined fork does not compile");
                return false;
            }

            var target = Path.Combine(shadowDirectory, Path.GetFileName(project.OutputFilePath ?? throw new InvalidOperationException("project has no build output path.")));
            await WriteOverAsync(target, image.Pe, cancellationToken).ConfigureAwait(false);
            await WriteOverAsync(Path.ChangeExtension(target, ".pdb"), image.Pdb, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Runs one prepared shadow assembly and reads its counts: through <c>dotnet test</c> for a VSTest project, standing in the shadow folder so no MSBuild build writes the working tree.</summary>
    private static async Task<(TestRunSummary? Summary, string? Note)> RunShadowAssemblyAsync(RepoRoot root, ProjectNode node, string assembly, CancellationToken cancellationToken)
    {
        var shadowDirectory = Path.GetDirectoryName(assembly) ?? root.Path;
        if (node.UsesTestingPlatform)
            return await RunPlatformShadowAsync(root, node, assembly, shadowDirectory, cancellationToken).ConfigureAwait(false);

        var results = Path.Combine(root.StateDirectory, "results", Guid.NewGuid().ToString("N"));
        using var slot = await AcquireTestSlotAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var process = await ProcessRunner.RunAsync(
                "dotnet",
                ["test", assembly, "--logger", "trx;LogFilePrefix=fuse", "--results-directory", results],
                shadowDirectory,
                RunInactivityTimeout,
                slot.LaunchOptions,
                cancellationToken).ConfigureAwait(false);
            var summary = TrxReader.ReadDirectory(results, root.Path);
            return summary is not null
                ? (summary, null)
                : (null, $"{node.Name}: the shadow test run produced no results (exit {process.ExitCode})");
        }
        finally
        {
            try
            {
                if (Directory.Exists(results))
                    Directory.Delete(results, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Runs one prepared Microsoft.Testing.Platform shadow assembly directly, as a test host runs it, and reads the counts it prints.</summary>
    private static async Task<(TestRunSummary? Summary, string? Note)> RunPlatformShadowAsync(RepoRoot root, ProjectNode node, string assembly, string shadowDirectory, CancellationToken cancellationToken)
    {
        if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !File.Exists(Path.ChangeExtension(assembly, ".runtimeconfig.json")))
            return (null, $"{node.Name}: the shadow test application has no runtimeconfig.json");

        var arguments = new List<string>();
        string file;
        var apphost = AppHostPath(assembly, shadowDirectory);
        if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(apphost))
        {
            file = apphost;
        }
        else if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            file = "dotnet";
            arguments.Add("exec");
            arguments.Add(assembly);
        }
        else
        {
            file = assembly;
        }

        using var slot = await AcquireTestSlotAsync(cancellationToken).ConfigureAwait(false);
        var process = await ProcessRunner.RunAsync(file, arguments, shadowDirectory, RunInactivityTimeout, slot.LaunchOptions, cancellationToken).ConfigureAwait(false);
        var summary = TestingPlatformOutput.Read(process.Output, root.Path) ?? XUnitOutput.Read(process.Output, root.Path);
        if (summary is null || (summary is { Failed: 0 } && process.ExitCode != 0))
            return (null, $"{node.Name}: the shadow test run produced no results (exit {process.ExitCode})");
        return (summary, null);
    }

    /// <summary>
    ///     Takes one machine test slot from the shared <c>test-slots</c> pool for one shadow assembly process,
    ///     the way <see cref="CoalescedBuildCoordinator"/> takes a build slot from <c>build-slots</c>: the slot
    ///     counts are recomputed from live OS memory through <see cref="BuildProcessBudget"/> on every attempt,
    ///     the process runs under that budget's soft and hard containment bytes, and the slot is held only for
    ///     the run. A pool that cannot be opened, and a wait past <see cref="TestSlotWaitTimeout"/> with every
    ///     slot held or memory under the reserve, answer a lease holding no slot: the shadow run still runs,
    ///     contained, without a slot rather than not at all.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait for a slot.</param>
    private static async Task<TestSlotLease> AcquireTestSlotAsync(CancellationToken cancellationToken)
    {
        var slotsDirectory = TestSlotsDirectory;
        try
        {
            Directory.CreateDirectory(slotsDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new TestSlotLease(null, ContainedLaunchOptions(activeSlots: 0));
        }

        var started = Environment.TickCount64;
        var round = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mem = OsMemoryReader.Read();
            var pressure = OsMemoryReader.ReadPressure();
            var budget = BuildProcessBudget.Compute(mem, pressure, Environment.ProcessorCount, CountActiveTestSlots(slotsDirectory));
            var launchOptions = ContainedLaunchOptions(budget);
            if (mem.AvailableBytes >= budget.ReserveBytes && pressure.FullAvg10 < 5.0)
            {
                var cap = Math.Max(1, budget.MaxConcurrentBuilds);
                var startSlot = round == 0 ? 0 : Random.Shared.Next(cap);
                for (var probe = 0; probe < cap; probe++)
                {
                    var slot = (startSlot + probe) % cap;
                    try
                    {
                        // FileShare.None: the operating system releases the slot the moment its holder exits, killed or not.
                        return new TestSlotLease(
                            new FileStream(TestSlotPath(slotsDirectory, slot), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
                            launchOptions);
                    }
                    catch (IOException) when (File.Exists(TestSlotPath(slotsDirectory, slot)))
                    {
                        // Held by another test host: probe the next slot.
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        return new TestSlotLease(null, launchOptions);
                    }
                }
            }

            if (Environment.TickCount64 - started >= (long)TestSlotWaitTimeout.TotalMilliseconds)
                return new TestSlotLease(null, launchOptions);
            round++;
            await Task.Delay(SlotBackoff(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The containment launch options of one admitted budget: eighty-five percent of its hard ceiling as the soft throttle.</summary>
    /// <param name="budget">The build budget the slot was admitted under.</param>
    private static ProcessLaunchOptions ContainedLaunchOptions(BuildProcessBudget budget)
    {
        var hardBytes = budget.HardContainmentBytes;
        return BuildContainment.CreateLaunchOptions((long)(hardBytes * 0.85), hardBytes, null);
    }

    /// <summary>The containment launch options of a fresh build budget counted at <paramref name="activeSlots"/> held slots, for a run whose pool could not be opened.</summary>
    /// <param name="activeSlots">Slots other processes already hold when the budget is computed.</param>
    private static ProcessLaunchOptions ContainedLaunchOptions(int activeSlots)
    {
        var budget = BuildProcessBudget.Compute(OsMemoryReader.Read(), OsMemoryReader.ReadPressure(), Environment.ProcessorCount, activeSlots);
        return ContainedLaunchOptions(budget);
    }

    /// <summary>How many of the first <see cref="MaxSlotsProbed"/> slot files another process currently holds.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    private static int CountActiveTestSlots(string slotsDirectory)
    {
        var active = 0;
        for (var slot = 0; slot < MaxSlotsProbed; slot++)
        {
            var lockPath = TestSlotPath(slotsDirectory, slot);
            if (!File.Exists(lockPath))
                continue;
            try
            {
                using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                active++;
            }
        }

        return active;
    }

    /// <summary>The lock file path of test slot <paramref name="slot"/> in <paramref name="slotsDirectory"/>.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    /// <param name="slot">The slot index.</param>
    private static string TestSlotPath(string slotsDirectory, int slot) => Path.Combine(slotsDirectory, $"slot-{slot}.lock");

    /// <summary>One jittered wait between slot attempts, between 250 ms and 1000 ms.</summary>
    private static TimeSpan SlotBackoff() =>
        MinSlotBackoff + TimeSpan.FromMilliseconds(Random.Shared.Next((int)(MaxSlotBackoff - MinSlotBackoff).TotalMilliseconds + 1));

    /// <summary>One shadow run's place in the test slot pool, held until disposed. Disposing releases the slot file.</summary>
    private sealed class TestSlotLease : IDisposable
    {
        private FileStream? _handle;

        /// <param name="handle">The held slot file, or null when the run holds no slot.</param>
        /// <param name="launchOptions">The containment launch options the shadow process runs under.</param>
        public TestSlotLease(FileStream? handle, ProcessLaunchOptions launchOptions)
        {
            _handle = handle;
            LaunchOptions = launchOptions;
        }

        /// <summary>The containment launch options the shadow process runs under.</summary>
        public ProcessLaunchOptions LaunchOptions { get; }

        /// <summary>Releases the slot file, so the next waiter can take the slot.</summary>
        public void Dispose()
        {
            _handle?.Dispose();
            _handle = null;
        }
    }

    private static string AppHostPath(string assembly, string shadowDirectory) =>
        OperatingSystem.IsWindows()
            ? Path.ChangeExtension(assembly, ".exe")
            : Path.Combine(shadowDirectory, Path.GetFileNameWithoutExtension(assembly));

    /// <summary>
    ///     Writes <paramref name="bytes"/> over a shadow file through a temporary file moved into place, so a
    ///     hardlink into build output is replaced instead of written through.
    /// </summary>
    private static async Task WriteOverAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("shadow file path has no directory."));
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            File.Move(temp, path);
        }
        finally
        {
            ShadowCopyAllocator.TryDelete(temp);
        }
    }

    /// <summary>The first line of a test failure's message, or a plain stand-in when it holds none.</summary>
    private static string FirstLine(string message)
    {
        var trimmed = message.Trim();
        var end = trimmed.IndexOf('\n');
        var line = end < 0 ? trimmed : trimmed[..end].TrimEnd();
        return line.Length == 0 ? "no message" : line;
    }

    /// <summary>The answer for a verdict no shadow test ran over, naming why.</summary>
    private static Outcome NotRun(Stopwatch started, string testOutput)
    {
        started.Stop();
        return new Outcome(testOutput, null, 0, 0, 0, started.ElapsedMilliseconds, []);
    }
}
