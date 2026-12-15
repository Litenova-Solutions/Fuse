using System.Diagnostics;
using Fuse.Dotnet.Processes;
using Fuse.Dotnet.Test;
using Fuse.Engine.Scheduling;
using Fuse.Identity;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Testing.Model;
using Fuse.Testing.Model.Caching;
using Fuse.Testing.Planning;
using Fuse.Workspace.Generations;
namespace Fuse.Engine.Background;

/// <summary>
///     Runs affected tests speculatively in the background after a live session's check finishes clean, so the
///     verdict a later test plan needs is already in the slice cache. A warm is scheduled only when the check
///     introduced no error, the memory budget sheds no background work, and the host has roomy headroom: more
///     available memory than twice the reserve and memory pressure below 5 percent. The warm holds one reader
///     of the background lane, plans the tests the session's changed files affect through the test planner (which
///     prepares shadow copies under the state directory, never in the working tree), and executes only the
///     shadow runs that have a slice key, skipping runs that build with MSBuild, runs whose project needs a
///     container runtime, and runs whose verdict is already stored. Each run has a strict 15-second timeout, and
///     a run that times out stores nothing. The warm stops at once when a newer generation publishes, when the
///     memory budget sheds background work, or when a foreground request waits behind the reader pool: a monitor
///     cancels the warm's token, which stops the test process tree it runs. A completed run's verdict, pass or
///     fail, is stored in the slice cache under its key, as the client stores a run it executed itself; a run
///     that ran no test stores nothing. At most one warm runs at a time, and the same session, generation and
///     files are not warmed twice while their first warm is kept.
/// </summary>
internal sealed class SpeculativeTestWarmer : IDisposable
{
    /// <summary>How long one speculative test execution may run before its process tree is killed and nothing is stored.</summary>
    internal static readonly TimeSpan DefaultExecutionTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How often the running warm re-reads the memory shed and the scheduler queue that stop it.</summary>
    private static readonly TimeSpan PressurePollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The most failures one stored verdict carries.</summary>
    private const int MaxStoredFailures = 20;

    /// <summary>The most session fingerprints remembered as warmed, sourced from <see cref="PlanLimits.MaxSpeculativeCacheEntries"/>; past it the fingerprint warmed longest ago is forgotten and may warm again.</summary>
    internal const int MaxWarmedFingerprints = PlanLimits.MaxSpeculativeCacheEntries;

    private readonly Scheduler _scheduler;
    private readonly MemoryBudget _budget;
    private readonly Func<TestScope, CancellationToken, Task<TestPlanResult>> _plan;
    private readonly Func<PlannedRun, CancellationToken, Task<TestRunSummary?>> _execute;
    private readonly Action<SliceCacheResult> _store;
    private readonly Func<RepoPath, bool> _isContainerDependent;
    private readonly Func<IReadOnlyList<RepoPath>> _changedFiles;
    private readonly Func<OsMemorySnapshot> _snapshot;
    private readonly Func<OsMemoryPressure> _pressure;
    private readonly Func<long, long> _reserveBytes;
    private readonly Action<string> _log;
    private readonly TimeSpan _executionTimeout;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _warmed = new(StringComparer.Ordinal);
    private readonly List<string> _warmedOrder = [];
    private Task _running = Task.CompletedTask;
    private CancellationTokenSource? _current;
    private bool _disposed;

    /// <param name="workspace">The workspace whose generation names the changed files and the container-dependent projects.</param>
    /// <param name="planner">The planner that selects the affected tests and prepares their shadow runs; a stored verdict goes to its slice cache.</param>
    /// <param name="scheduler">The scheduler whose background lane the warm holds and whose background token stops it when a newer generation is published.</param>
    /// <param name="budget">The memory budget whose background shed refuses and stops the warm.</param>
    /// <param name="log">Where each skipped, stored and stopped run is written.</param>
    /// <param name="snapshot">Reads one OS memory snapshot, or the live reading when null.</param>
    /// <param name="pressure">Reads the OS memory pressure, or the live reading when null.</param>
    /// <param name="executionTimeout">How long one test execution may run, or <see cref="DefaultExecutionTimeout"/> when null.</param>
    public SpeculativeTestWarmer(
        RepoWorkspace workspace,
        TestPlanner planner,
        Scheduler scheduler,
        MemoryBudget budget,
        Action<string> log,
        Func<OsMemorySnapshot>? snapshot = null,
        Func<OsMemoryPressure>? pressure = null,
        TimeSpan? executionTimeout = null)
        : this(
            scheduler,
            budget,
            (scope, token) => planner.PlanAsync(scope, PhaseTimes.None, token),
            (run, token) => ExecuteShadowRunAsync(workspace.Root, run, token),
            result => planner.SliceCache.Store(result),
            project => IsContainerDependent(workspace, project),
            () => ChangedFilesOf(workspace),
            log,
            snapshot,
            pressure,
            executionTimeout: executionTimeout)
    {
    }

    /// <param name="scheduler">The scheduler whose background lane the warm holds and whose background token stops it.</param>
    /// <param name="budget">The memory budget whose background shed refuses and stops the warm.</param>
    /// <param name="plan">Plans the affected tests for one session's scope and answers the runs to consider.</param>
    /// <param name="execute">Executes one shadow run and answers its summary, or null when it ran no test to a verdict.</param>
    /// <param name="store">Stores one finished run's verdict in the slice cache.</param>
    /// <param name="isContainerDependent">True when the named test project needs a container runtime and must not run speculatively.</param>
    /// <param name="changedFiles">The changed files of the newest generation, read when the warm starts.</param>
    /// <param name="log">Where each skipped, stored and stopped run is written.</param>
    /// <param name="snapshot">Reads one OS memory snapshot, or the live reading when null.</param>
    /// <param name="pressure">Reads the OS memory pressure, or the live reading when null.</param>
    /// <param name="reserveBytes">Computes the host memory reserve from total memory, or the live reserve when null.</param>
    /// <param name="executionTimeout">How long one test execution may run, or <see cref="DefaultExecutionTimeout"/> when null.</param>
    internal SpeculativeTestWarmer(
        Scheduler scheduler,
        MemoryBudget budget,
        Func<TestScope, CancellationToken, Task<TestPlanResult>> plan,
        Func<PlannedRun, CancellationToken, Task<TestRunSummary?>> execute,
        Action<SliceCacheResult> store,
        Func<RepoPath, bool> isContainerDependent,
        Func<IReadOnlyList<RepoPath>> changedFiles,
        Action<string> log,
        Func<OsMemorySnapshot>? snapshot = null,
        Func<OsMemoryPressure>? pressure = null,
        Func<long, long>? reserveBytes = null,
        TimeSpan? executionTimeout = null)
    {
        _scheduler = scheduler;
        _budget = budget;
        _plan = plan;
        _execute = execute;
        _store = store;
        _isContainerDependent = isContainerDependent;
        _changedFiles = changedFiles;
        _snapshot = snapshot ?? OsMemoryReader.Read;
        _pressure = pressure ?? OsMemoryReader.ReadPressure;
        _reserveBytes = reserveBytes ?? OsMemoryReader.ComputeReserveBytes;
        _log = log;
        _executionTimeout = executionTimeout ?? DefaultExecutionTimeout;
    }

    /// <summary>True while a speculative warm runs.</summary>
    public bool IsRunning => !_running.IsCompleted;

    /// <summary>How many session fingerprints are remembered as warmed now.</summary>
    internal int WarmedCount
    {
        get
        {
            lock (_lock)
                return _warmed.Count;
        }
    }

    /// <summary>
    ///     Starts a speculative warm for <paramref name="session"/> when its finished check introduced no error
    ///     (<paramref name="errorCount"/> is 0), the memory budget sheds no background work, and the host memory
    ///     headroom is roomy. Returns false, and starts nothing, when any gate refuses, when a warm already runs,
    ///     or when this session, generation and files were already warmed and kept. The warm runs on its own, so
    ///     the caller never waits for it.
    /// </summary>
    /// <param name="session">The live session whose clean check finished, with the files it wrote in its generation.</param>
    /// <param name="errorCount">How many errors the finished check introduced; only 0 warms.</param>
    /// <param name="shutdown">The engine's shutdown token, which stops the warm.</param>
    /// <returns>True when a warm was started.</returns>
    public bool TrySchedule(BackgroundCheck.SessionFiles session, int errorCount, CancellationToken shutdown)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (errorCount != 0 || session.Files.Count == 0 || shutdown.IsCancellationRequested)
            return false;
        if (SkipReasonNow() is { } reason)
        {
            _log($"speculative test warm: skipped, {reason}");
            return false;
        }

        var fingerprint = FingerprintOf(session);
        lock (_lock)
        {
            if (_disposed || !_running.IsCompleted || !_warmed.Add(fingerprint))
                return false;
            _warmedOrder.Add(fingerprint);
            while (_warmed.Count > MaxWarmedFingerprints)
            {
                var oldest = _warmedOrder[0];
                _warmedOrder.RemoveAt(0);
                _warmed.Remove(oldest);
            }

            // RunAsync checks the token between runs, so Task.Run is not given it.
            _running = Task.Run(() => RunAsync(session, fingerprint, shutdown), CancellationToken.None);
        }

        return true;
    }

    /// <summary>Stops the warm that is running, when the memory budget sheds background work at a request boundary.</summary>
    public void CancelCurrent()
    {
        lock (_lock)
        {
            _current?.Cancel();
        }
    }

    /// <summary>
    ///     Waits for a background warm to stop, after the shutdown token has been cancelled, so no warm runs a
    ///     test process into a disposed workspace.
    /// </summary>
    public async Task WaitAsync()
    {
        try
        {
            await _running.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        {
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _current?.Cancel();
        }
    }

    /// <summary>
    ///     True when <paramref name="snapshot"/> leaves more available memory than twice <paramref name="reserveBytes"/>
    ///     and <paramref name="pressure"/> stalls less than 5 percent of the last 10 seconds on memory. A reserve
    ///     of none is never roomy.
    /// </summary>
    internal static bool HasRoomyHeadroom(OsMemorySnapshot snapshot, OsMemoryPressure pressure, long reserveBytes) =>
        reserveBytes > 0
        && reserveBytes <= long.MaxValue / 2
        && snapshot.AvailableBytes > reserveBytes * 2
        && pressure.SomeAvg10 < 5.0;

    /// <summary>Why a warm may not start or continue now, or null when it may: a memory shed, or headroom that is not roomy.</summary>
    private string? SkipReasonNow()
    {
        if (_budget.Assess().Shed.Contains(MemoryBudget.ShedStep.Background))
            return "memory shed";
        var snapshot = _snapshot();
        if (!HasRoomyHeadroom(snapshot, _pressure(), _reserveBytes(snapshot.TotalBytes)))
            return "host memory headroom is not roomy";
        return null;
    }

    /// <summary>True when a foreground request waits for a reader, so the warm yields its reader and stops.</summary>
    private bool HasForegroundPressure() => _scheduler.QueuedCount > 0;

    /// <summary>The session, generation and files a warm is remembered by, so the same clean check does not warm twice.</summary>
    private static string FingerprintOf(BackgroundCheck.SessionFiles session) =>
        string.Concat(
            session.Session,
            "|",
            session.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "|",
            string.Join(",", session.Files.Select(f => f.Relative).Order(StringComparer.Ordinal)));

    /// <summary>
    ///     Cancels <paramref name="warmSource"/> as soon as the memory budget sheds background work or a foreground
    ///     request waits for a reader, until <paramref name="monitorToken"/> stops the monitor or the warm ends.
    /// </summary>
    private async Task MonitorAsync(CancellationTokenSource warmSource, CancellationToken monitorToken)
    {
        try
        {
            while (!monitorToken.IsCancellationRequested && !warmSource.IsCancellationRequested)
            {
                if (SkipReasonNow() is not null || HasForegroundPressure())
                {
                    warmSource.Cancel();
                    return;
                }

                await Task.Delay(PressurePollInterval, monitorToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (monitorToken.IsCancellationRequested)
        {
            // The warm ended and stopped its monitor.
        }
        catch (Exception e)
        {
            _log($"speculative test warm monitor failed: {e.Message}");
        }
    }

    private async Task RunAsync(BackgroundCheck.SessionFiles session, string fingerprint, CancellationToken shutdown)
    {
        using var warmSource = CancellationTokenSource.CreateLinkedTokenSource(shutdown, _scheduler.BackgroundToken);
        lock (_lock)
        {
            _current = warmSource;
        }

        var stored = 0;
        var keepFingerprint = false;
        try
        {
            if (SkipReasonNow() is { } reason)
            {
                _log($"speculative test warm: skipped, {reason}");
                return;
            }

            SchedulerLease lease;
            try
            {
                lease = await _scheduler.EnterAsync(SchedulerLane.Background, "speculative test warm", waitMs: 0, warmSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _log("speculative test warm: cancelled");
                return;
            }

            using (lease)
            {
                using var monitorStop = new CancellationTokenSource();
                var monitor = MonitorAsync(warmSource, monitorStop.Token);
                try
                {
                    var leftOut = new HashSet<RepoPath>(_changedFiles());
                    leftOut.ExceptWith(session.Files);
                    var scope = new TestScope.Affected { LeftOut = leftOut };
                    var plan = await _plan(scope, warmSource.Token).ConfigureAwait(false);
                    var eligible = new List<(PlannedRun Run, string Key)>();
                    foreach (var run in plan.Runs)
                    {
                        if (run.Mode is not RunMode.Shadow)
                        {
                            _log($"speculative test warm: skipped {run.Name}, it builds with MSBuild");
                            continue;
                        }

                        if (_isContainerDependent(run.Project))
                        {
                            _log($"speculative test warm: skipped {run.Name}, it needs a container runtime");
                            continue;
                        }

                        switch (run.Cache)
                        {
                            case SliceCacheState.Cached:
                                _log($"speculative test warm: skipped {run.Name}, its verdict is already stored");
                                break;
                            case SliceCacheState.Pending pending:
                                eligible.Add((run, pending.Key));
                                break;
                            default:
                                _log($"speculative test warm: skipped {run.Name}, it has no slice key");
                                break;
                        }
                    }

                    if (eligible.Count == 0)
                        keepFingerprint = true;
                    foreach (var (run, key) in eligible)
                    {
                        if (warmSource.IsCancellationRequested)
                            break;
                        if (SkipReasonNow() is { } skip)
                        {
                            _log($"speculative test warm: skipped {run.Name}, {skip}");
                            warmSource.Cancel();
                            break;
                        }

                        using var runSource = CancellationTokenSource.CreateLinkedTokenSource(warmSource.Token);
                        runSource.CancelAfter(_executionTimeout);
                        var timer = Stopwatch.StartNew();
                        TestRunSummary? outcome;
                        try
                        {
                            outcome = await _execute(run, runSource.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (runSource.IsCancellationRequested && !warmSource.IsCancellationRequested)
                        {
                            _log($"speculative test warm: {run.Name} timed out after {(long)_executionTimeout.TotalMilliseconds} ms");
                            break;
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            _log($"speculative test warm: {run.Name} failed: {e.Message}");
                            continue;
                        }

                        timer.Stop();
                        if (runSource.IsCancellationRequested && !warmSource.IsCancellationRequested)
                        {
                            _log($"speculative test warm: {run.Name} timed out after {(long)_executionTimeout.TotalMilliseconds} ms");
                            break;
                        }

                        if (warmSource.IsCancellationRequested)
                            break;
                        if (outcome is null || outcome.Total == 0)
                        {
                            _log($"speculative test warm: {run.Name} ran no test, nothing stored");
                            continue;
                        }

                        _store(new SliceCacheResult(
                            key,
                            run.Project.Relative,
                            run.Name,
                            "",
                            outcome.Passed,
                            outcome.Failed,
                            outcome.Skipped,
                            timer.Elapsed.TotalMilliseconds,
                            DateTime.UtcNow,
                            [.. outcome.Failures.Take(MaxStoredFailures).Select(f => new SliceTestFailure(f.Name, f.Message, [.. f.Frames]))]));
                        stored++;
                        _log($"speculative test warm: stored {run.Name} ({outcome.Passed} passed, {outcome.Failed} failed, {outcome.Skipped} skipped)");
                    }

                    if (warmSource.IsCancellationRequested)
                        _log("speculative test warm: cancelled");
                    else if (stored > 0)
                        keepFingerprint = true;
                }
                finally
                {
                    await monitorStop.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await monitor.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // The monitor stops with the warm it watches.
                    }
                }
            }
        }
        catch (OperationCanceledException) when (warmSource.IsCancellationRequested)
        {
            _log("speculative test warm: cancelled");
        }
        catch (Exception e)
        {
            _log($"speculative test warm failed: {e}");
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_current, warmSource))
                    _current = null;
                if (!keepFingerprint && stored == 0)
                {
                    _warmed.Remove(fingerprint);
                    _warmedOrder.Remove(fingerprint);
                }
            }
        }
    }

    /// <summary>
    ///     The full 32-character GUID naming one run's results folder, unique per run so two speculative runs never
    ///     write results into one folder.
    /// </summary>
    internal static string NewResultsDirectoryName() => Guid.NewGuid().ToString("N");

    /// <summary>True when the graph needs a container runtime for <paramref name="project"/>, or when the workspace is gone and no run may start.</summary>
    private static bool IsContainerDependent(RepoWorkspace workspace, RepoPath project)
    {
        try
        {
            return workspace.PinGeneration().Graph.Find(project)?.RequiresContainerRuntime ?? false;
        }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>The changed files of the newest generation, or none when the workspace is gone.</summary>
    private static IReadOnlyList<RepoPath> ChangedFilesOf(RepoWorkspace workspace)
    {
        try
        {
            return [.. workspace.PinGeneration().Changed];
        }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
        {
            return [];
        }
    }

    /// <summary>
    ///     Executes one shadow run without MSBuild and answers its summary, or null when the run reached no
    ///     verdict: a missing shadow assembly, a platform assembly with no runtimeconfig, output with no results,
    ///     or a filtered run that ran no test. A VSTest shadow run goes through <c>dotnet test</c> on the assembly
    ///     with its TRX written under the state directory; a Microsoft.Testing.Platform shadow run starts the
    ///     shadow application itself from its shadow folder. The shadow copy is held while it runs, so no later
    ///     plan changes it underneath the run, and cancelling <paramref name="cancellationToken"/> kills the
    ///     process tree.
    /// </summary>
    /// <param name="root">The repository root, for the results folder under its state directory and for frame paths.</param>
    /// <param name="run">The planned shadow run to execute.</param>
    /// <param name="cancellationToken">Cancels the run and kills its process tree.</param>
    private static async Task<TestRunSummary?> ExecuteShadowRunAsync(RepoRoot root, PlannedRun run, CancellationToken cancellationToken)
    {
        if (run.Mode is not RunMode.Shadow shadow || !File.Exists(shadow.Assembly))
            return null;
        var shadowDirectory = Path.GetDirectoryName(shadow.Assembly) ?? root.StateDirectory;
        IDisposable? hold = null;
        try
        {
            hold = LocalState.HoldTestCopy(shadowDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A copy that cannot be held still runs; only a later plan could change it under the run.
        }

        using var held = hold;
        var results = Path.Combine(root.StateDirectory, "results", NewResultsDirectoryName());
        try
        {
            Directory.CreateDirectory(results);
            if (run.Runner is TestRunnerPlan.TestingPlatform platform)
            {
                if (shadow.Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(Path.ChangeExtension(shadow.Assembly, ".runtimeconfig.json")))
                    return null;
                var arguments = new List<string>();
                string file;
                var apphost = OperatingSystem.IsWindows()
                    ? Path.ChangeExtension(shadow.Assembly, ".exe")
                    : Path.Combine(shadowDirectory, Path.GetFileNameWithoutExtension(shadow.Assembly));
                if (shadow.Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(apphost))
                    {
                        file = apphost;
                    }
                    else
                    {
                        file = "dotnet";
                        arguments.Add("exec");
                        arguments.Add(shadow.Assembly);
                    }
                }
                else
                {
                    file = shadow.Assembly;
                }

                arguments.AddRange(platform.FilterArguments);
                if (run.Filter is not null || platform.RunSettings is not null)
                    arguments.AddRange(["--settings", RunSettingsFile.Write(results, run.Filter, platform.RunSettings)]);
                var process = await ProcessRunner.RunAsync(file, arguments, shadowDirectory, cancellationToken).ConfigureAwait(false);
                if (process.TimedOut)
                    return null;
                var outcome = TestingPlatformOutput.Read(process.Output, root.Path)
                    ?? XUnitOutput.Read(process.Output, root.Path)
                    ?? TrxReader.ReadDirectory(results, root.Path);
                if (outcome is { Failed: 0 } && process.ExitCode != 0)
                    return null;
                if (outcome is null || (outcome.Total == 0 && (run.Filter is not null || platform.FilterArguments.Length > 0)))
                    return null;
                return outcome;
            }

            if (run.Runner is not TestRunnerPlan.VsTest vsTest)
                return null;
            var command = new List<string> { "test", shadow.Assembly };
            if (run.Filter is not null || vsTest.RunSettings is not null)
                command.AddRange(["--settings", RunSettingsFile.Write(results, run.Filter, vsTest.RunSettings)]);
            command.AddRange(["--logger", "trx;LogFilePrefix=fuse", "--results-directory", results]);
            var testProcess = await ProcessRunner.RunAsync("dotnet", command, shadowDirectory, cancellationToken).ConfigureAwait(false);
            if (testProcess.TimedOut)
                return null;
            var summary = TrxReader.ReadDirectory(results, root.Path);
            if (summary is null || (summary.Total == 0 && run.Filter is not null))
                return null;
            return summary;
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
                // The results folder is under the state directory, which the system cleans.
            }
        }
    }
}
