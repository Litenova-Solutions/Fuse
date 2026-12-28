using System.Collections.Concurrent;
using System.Globalization;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Fuse.Dotnet.Build;
using Fuse.Dotnet.Processes;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Protocol.Swarm;
using Fuse.Repo.Tracking;
using Fuse.Telemetry;
namespace Fuse.Engine.Build;

/// <summary>
///     Runs the MSBuild builds of the <c>VerifyBuild</c> requests that fall back to real MSBuild, coalesced: requests
///     arriving within one 400 ms window join one batch, packed best-fit to at most 32 distinct <c>.csproj</c>
///     targets, and the batch builds in a single ephemeral traversal invocation under a machine-wide build
///     admission slot and the repository build lock, contained through the shared build containment. Up to two
///     batch pipelines overlap, so a batch collected while an earlier build runs does not wait for it to finish.
///     The diagnostics of that one build are demultiplexed to each waiting caller filtered to its requested
///     project closure, plus the errors no project in the batch owns, and each caller answers with mode
///     <c>coalesced-msbuild</c>. The engine stays read-only: the traversal project and the build log live in the
///     repository state directory, never in the tree, and no restore is run on its own.
/// </summary>
internal sealed class CoalescedBuildCoordinator : IDisposable
{
    /// <summary>The <see cref="BuildVerifyReport.Mode"/> of a report this coordinator verified.</summary>
    internal const string CoalescedMode = "coalesced-msbuild";

    /// <summary>At most this many distinct projects one coalesced build invocation carries.</summary>
    internal const int MaxProjectsPerBatch = 32;

    /// <summary>How many batch pipelines may build at once; a pipeline takes its own machine-wide build admission slot.</summary>
    internal const int MaxConcurrentPipelines = 2;

    /// <summary>At most this many project-reference lists the cache keeps; past it the cache clears.</summary>
    private const int MaxCachedProjectReferences = 512;

    /// <summary>Cached <c>ProjectReference</c> includes by project path, stamped by file write time and length so an edited project file re-reads.</summary>
    private static readonly ConcurrentDictionary<string, (long WriteTicksUtc, long Length, IReadOnlyList<string> References)> ProjectReferenceCache = new(StringComparer.Ordinal);

    /// <summary>How long the first request of a batch waits for more requests to join it.</summary>
    internal static readonly TimeSpan DefaultCoalescingWindow = TimeSpan.FromMilliseconds(400);

    private const string ShutdownReason = "the coalesced build coordinator is shutting down";

    private const int MaxClosureProjects = 512;

    private const long MinChildHeapBytes = 1L * 1024 * 1024 * 1024;
    private const long MaxChildHeapBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxHardBytes = 16L * 1024 * 1024 * 1024;

    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>How long free memory may stay under the reserve before a coalesced build refuses, the same 120 seconds both client gates wait out.</summary>
    private static readonly TimeSpan BuildSlotMemoryWait = TimeSpan.FromSeconds(120);

    /// <summary>At most this many slot files one admission attempt probes for slots in use.</summary>
    private const int MaxSlotsProbed = 8;

    private static readonly TimeSpan MinSlotBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxSlotBackoff = TimeSpan.FromMilliseconds(1000);

    private static readonly string[] QuietArguments = ["-nologo", "-tl:off", "-v:q", "-clp:ErrorsOnly;NoSummary"];

    private static readonly StringComparer PathComparer = PathRules.FileSystemComparer;

    private readonly RepoRoot _root;
    private readonly TimeSpan _window;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<BuildOutcome>> _runBuild;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly List<PendingRequest> _pending = [];
    private readonly HashSet<Task> _pipelines = [];

    /// <summary>Serializes only the launch prefix of overlapping pipelines (closure, stamp and build invocation) so builds start in batch order while still overlapping.</summary>
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _arrived = NewSignal();
    private bool _disposed;

    /// <summary>Optional test override for the machine-wide build slots folder, so tests never lock real production slots.</summary>
    internal static string? BuildSlotsDirectoryOverride { get; set; }

    /// <summary>The folder holding every machine-wide build slot lock file, the same pool the client build gate admits from.</summary>
    private static string BuildSlotsDirectory => BuildSlotsDirectoryOverride ?? Path.Combine(LocalState.BaseDirectory, "build-slots");

    /// <summary>
    ///     Creates a coordinator for <paramref name="root"/> collecting requests over
    ///     <paramref name="coalescingWindow"/> (400 ms by default). <paramref name="runBuild"/> runs one batch's
    ///     distinct projects and answers its exit code, console output and file log text; null runs the real
    ///     traversal build. <paramref name="log"/> receives the lines that explain a lock taken without holding it
    ///     or a batch that could not run.
    /// </summary>
    /// <param name="root">The repository whose projects the coalesced builds build.</param>
    /// <param name="coalescingWindow">How long a batch collects requests before it builds.</param>
    /// <param name="runBuild">Runs one batch; the real traversal build when null.</param>
    /// <param name="log">Says why a batch or its lock could not run as asked.</param>
    internal CoalescedBuildCoordinator(
        RepoRoot root,
        TimeSpan? coalescingWindow = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<BuildOutcome>>? runBuild = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        _window = coalescingWindow ?? DefaultCoalescingWindow;
        if (_window < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(coalescingWindow), "the coalescing window cannot be negative");
        _root = root;
        _log = log;
        _runBuild = runBuild ?? RunTraversalBuildAsync;
        // The loop answers every failure itself, queued callers included, so nothing observes its task.
        _ = RunLoopAsync();
    }

    /// <summary>One finished coalesced build: its exit code, its console output and its file log text.</summary>
    /// <param name="ExitCode">The build process exit code.</param>
    /// <param name="Output">Standard output and standard error of the build, interleaved in arrival order.</param>
    /// <param name="Log">The build file log text, or empty when the build wrote none.</param>
    internal sealed record BuildOutcome(int ExitCode, string Output, string Log);

    /// <summary>How many callers are queued for a batch that has not built yet.</summary>
    internal int PendingCount
    {
        get
        {
            lock (_gate)
                return _pending.Count;
        }
    }

    /// <summary>
    ///     The route this coordinator gives <paramref name="request"/>: <see cref="BuildRoute.CoalescedMsBuild"/>
    ///     when it names at least one <c>.csproj</c> target, else <see cref="BuildRoute.Fallback"/>. A request the
    ///     virtual build can verify routes there instead; this coordinator only sees the requests that fall back to
    ///     MSBuild or force it.
    /// </summary>
    /// <param name="request">The verification request to route.</param>
    internal static BuildRoute RouteFor(BuildVerifyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Projects.Any(project =>
            !string.IsNullOrWhiteSpace(project) && project.TrimEnd().EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            ? BuildRoute.CoalescedMsBuild
            : BuildRoute.Fallback;
    }

    /// <summary>
    ///     Verifies <paramref name="request"/>'s projects in the next coalesced batch and answers the diagnostics of
    ///     its closure. A request naming more than <see cref="MaxProjectsPerBatch"/> projects splits over successive
    ///     batches and merges their answers. A request naming no <c>.csproj</c>, a disposed coordinator, or a batch
    ///     that cannot run answers ineligible with the reason, so the caller falls back to its own build.
    /// </summary>
    /// <param name="request">The projects to verify, whether warnings are listed, and the caller session.</param>
    /// <param name="cancellationToken">Cancels this caller's wait; the batch it joined still runs for the others.</param>
    internal async Task<BuildVerifyReport> VerifyAsync(BuildVerifyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var started = Environment.TickCount64;
        var projects = NormalizeProjects(request.Projects);
        if (projects.Count == 0)
        {
            var reason = request.Projects.Length == 0
                ? "no target projects were named"
                : "no .csproj target was named";
            return FallbackReport(reason, ElapsedSince(started));
        }

        List<PendingRequest> pendings;
        lock (_gate)
        {
            if (_disposed)
                return FallbackReport(ShutdownReason, ElapsedSince(started));
            pendings = [];
            for (var offset = 0; offset < projects.Count; offset += MaxProjectsPerBatch)
            {
                var pending = new PendingRequest(projects.Skip(offset).Take(MaxProjectsPerBatch).ToList(), request.IncludeWarnings, cancellationToken);
                pendings.Add(pending);
                _pending.Add(pending);
            }

            _arrived.TrySetResult();
        }

        using var registration = cancellationToken.Register(() =>
        {
            foreach (var pending in pendings)
                CancelPending(pending, cancellationToken);
        });
        var reports = await Task.WhenAll(pendings.Select(pending => pending.Completion.Task)).ConfigureAwait(false);
        if (pendings.Count == 1)
            return reports[0];
        if (reports.FirstOrDefault(report => !report.Eligible) is { } refused)
            return refused with { ElapsedMs = ElapsedSince(started) };
        return new BuildVerifyReport(
            Eligible: true,
            Mode: CoalescedMode,
            Succeeded: reports.All(report => report.Succeeded),
            ElapsedMs: ElapsedSince(started),
            TreeHash: reports.Select(report => report.TreeHash).FirstOrDefault(hash => hash is not null),
            TreeFiles: reports.Select(report => report.TreeFiles).FirstOrDefault(count => count > 0),
            WarningCount: reports.Sum(report => report.WarningCount),
            Errors: DistinctItems(reports.SelectMany(report => report.Errors)),
            Warnings: DistinctItems(reports.SelectMany(report => report.Warnings)));
    }

    /// <summary>Stops the collection loop; callers still queued answer ineligible instead of waiting.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _shutdown.Cancel();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static long ElapsedSince(long startedTick) => Math.Max(0, Environment.TickCount64 - startedTick);

    private static BuildVerifyReport FallbackReport(string reason, long elapsedMs) =>
        new(Eligible: false, Mode: "fallback", Succeeded: false, ElapsedMs: elapsedMs, FallbackReason: reason);

    private static BuildVerifyReport.DiagnosticItem[] DistinctItems(IEnumerable<BuildVerifyReport.DiagnosticItem> items) =>
        [.. items.Distinct()];

    /// <summary>The distinct <c>.csproj</c> targets of <paramref name="projects"/>, absolute and in first-seen order.</summary>
    /// <param name="projects">The project paths a request named, absolute or relative to the repository root.</param>
    private List<string> NormalizeProjects(string[]? projects)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        foreach (var raw in projects ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw) || !raw.TrimEnd().EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                continue;
            string normalized;
            try
            {
                var full = Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(_root.Path, raw));
                normalized = full.Replace('\\', '/');
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
            {
                continue;
            }

            if (seen.Add(normalized))
                result.Add(normalized);
        }

        return result;
    }

    private void CancelPending(PendingRequest pending, CancellationToken cancellationToken)
    {
        lock (_gate)
            _pending.Remove(pending);
        pending.Completion.TrySetCanceled(cancellationToken);
    }

    /// <summary>How many project-reference lists the cache keeps now.</summary>
    internal static int CachedProjectReferences => ProjectReferenceCache.Count;

    /// <summary>Drops every cached project-reference list.</summary>
    internal static void ClearProjectReferencesCache() => ProjectReferenceCache.Clear();

    /// <summary>
    ///     The collection loop: wait for the first caller, collect its window, pack one batch best-fit, and launch
    ///     its pipeline without waiting for it, so the next batch collects while up to
    ///     <see cref="MaxConcurrentPipelines"/> builds overlap. A batch whose callers all cancelled before launch
    ///     never builds.
    /// </summary>
    private async Task RunLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                Task waitForArrival;
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        _arrived = NewSignal();
                        waitForArrival = _arrived.Task;
                    }
                    else
                    {
                        waitForArrival = Task.CompletedTask;
                    }
                }

                await waitForArrival.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                await Task.Delay(_window, _shutdown.Token).ConfigureAwait(false);
                var batch = DrainBatch();
                if (batch.Count == 0)
                    continue;
                await WaitForPipelineSlotAsync(_shutdown.Token).ConfigureAwait(false);
                if (AllCallersCancelled(batch))
                    continue;
                LaunchPipeline(batch);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Shutdown: the queued callers are answered ineligible in the finally below.
        }
        catch (Exception e)
        {
            _log?.Invoke($"fuse: the coalesced build coordinator stopped: {e.Message}");
        }
        finally
        {
            FailPending(ShutdownReason);
        }
    }

    /// <summary>Waits until fewer than <see cref="MaxConcurrentPipelines"/> pipelines run, pruning finished ones.</summary>
    /// <param name="cancellationToken">Cancels the wait, at shutdown.</param>
    private async Task WaitForPipelineSlotAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task[] active;
            lock (_gate)
            {
                _pipelines.RemoveWhere(pipeline => pipeline.IsCompleted);
                active = [.. _pipelines];
            }

            if (active.Length < MaxConcurrentPipelines)
                return;
            await Task.WhenAny(active).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>True when every caller of <paramref name="batch"/> cancelled its wait before the batch launches.</summary>
    /// <param name="batch">The callers packed for one batch.</param>
    private static bool AllCallersCancelled(IReadOnlyList<PendingRequest> batch) =>
        batch.All(pending => pending.CancellationToken.IsCancellationRequested || pending.Completion.Task.IsCanceled);

    /// <summary>Starts one batch pipeline and tracks it until it finishes; the pipeline answers its own callers.</summary>
    /// <param name="batch">The callers whose distinct projects build together.</param>
    private void LaunchPipeline(List<PendingRequest> batch)
    {
        var pipeline = RunBatchAsync(batch);
        lock (_gate)
            _pipelines.Add(pipeline);
        _ = pipeline.ContinueWith(
            static (finished, state) =>
            {
                var coordinator = (CoalescedBuildCoordinator)state!;
                lock (coordinator._gate)
                    coordinator._pipelines.Remove(finished);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Answers every queued caller ineligible, as shutdown does.</summary>
    /// <param name="reason">Why no queued caller will be verified.</param>
    private void FailPending(string reason)
    {
        List<PendingRequest> queued;
        lock (_gate)
        {
            queued = [.. _pending];
            _pending.Clear();
        }

        foreach (var pending in queued)
            pending.Completion.TrySetResult(FallbackReport(reason, ElapsedSince(pending.EnqueuedTick)));
    }

    /// <summary>
    ///     Packs one batch best-fit: the earliest queued caller always joins, then repeatedly the caller whose
    ///     new distinct projects best fill the room left within <see cref="MaxProjectsPerBatch"/> (the largest
    ///     marginal count that fits, earliest on a tie), so a caller that fits is not held behind an earlier
    ///     caller that does not. A caller that fits nowhere waits for the next batch, where it is earliest.
    /// </summary>
    private List<PendingRequest> DrainBatch()
    {
        var batch = new List<PendingRequest>();
        var projects = new HashSet<string>(PathComparer);
        lock (_gate)
        {
            if (_pending.Count == 0)
                return batch;
            var first = _pending[0];
            _pending.RemoveAt(0);
            batch.Add(first);
            projects.UnionWith(first.Projects);
            while (_pending.Count > 0 && projects.Count < MaxProjectsPerBatch)
            {
                var bestIndex = -1;
                var bestMarginal = -1;
                for (var i = 0; i < _pending.Count; i++)
                {
                    var marginal = 0;
                    foreach (var project in _pending[i].Projects)
                    {
                        if (!projects.Contains(project))
                            marginal++;
                    }

                    if (projects.Count + marginal <= MaxProjectsPerBatch && marginal > bestMarginal)
                    {
                        bestIndex = i;
                        bestMarginal = marginal;
                    }
                }

                if (bestIndex < 0)
                    break;
                var next = _pending[bestIndex];
                _pending.RemoveAt(bestIndex);
                batch.Add(next);
                projects.UnionWith(next.Projects);
            }
        }

        return batch;
    }

    /// <summary>Runs one batch and answers its callers; a batch that cannot run answers them ineligible.</summary>
    /// <param name="batch">The callers whose distinct projects build together.</param>
    private async Task RunBatchAsync(List<PendingRequest> batch)
    {
        try
        {
            await RunBatchCoreAsync(batch).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            DeliverFallback(batch, ShutdownReason);
        }
        catch (Exception e)
        {
            _log?.Invoke($"fuse: the coalesced build could not run: {e.Message}");
            DeliverFallback(batch, $"the coalesced build could not run: {e.Message}");
        }
    }

    /// <summary>Answers every caller of a batch that will not build ineligible with <paramref name="reason"/>.</summary>
    /// <param name="batch">The callers to answer.</param>
    /// <param name="reason">Why their batch will not build.</param>
    private static void DeliverFallback(List<PendingRequest> batch, string reason)
    {
        foreach (var pending in batch)
            pending.Completion.TrySetResult(FallbackReport(reason, ElapsedSince(pending.EnqueuedTick)));
    }

    /// <summary>Builds the batch's distinct projects once and demultiplexes the diagnostics to its callers.</summary>
    /// <param name="batch">The callers whose distinct projects build together.</param>
    private async Task RunBatchCoreAsync(List<PendingRequest> batch)
    {
        if (AllCallersCancelled(batch))
            return;

        // The launch prefix runs under the launch gate in batch order; the build itself then overlaps the next
        // pipeline, which stamps and launches only after this build has started.
        await _launchGate.WaitAsync(_shutdown.Token).ConfigureAwait(false);
        List<HashSet<string>> closures;
        List<string> universe;
        Task<BuildOutcome> buildTask;
        string? treeHash;
        int treeFiles;
        try
        {
            closures = batch.Select(pending => ClosureOf(pending.Projects)).ToList();
            universe = closures.SelectMany(closure => closure).Distinct(PathComparer).ToList();
            var targets = batch.SelectMany(pending => pending.Projects)
                .Distinct(PathComparer)
                .OrderBy(project => project, PathComparer)
                .ToList();
            (treeHash, treeFiles) = await TryStampAsync(_shutdown.Token).ConfigureAwait(false);

            // Every caller cancelled while the batch was stamped: cancelling before launch leaves nothing to
            // build, so the build does not start for nobody.
            if (AllCallersCancelled(batch))
                return;
            buildTask = _runBuild(targets, _shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            DeliverFallback(batch, ShutdownReason);
            return;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log?.Invoke($"fuse: the coalesced build could not run: {e.Message}");
            DeliverFallback(batch, $"the coalesced build could not run: {e.Message}");
            return;
        }
        finally
        {
            _launchGate.Release();
        }

        BuildOutcome outcome;
        try
        {
            outcome = await buildTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            DeliverFallback(batch, ShutdownReason);
            return;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log?.Invoke($"fuse: the coalesced build could not run: {e.Message}");
            DeliverFallback(batch, $"the coalesced build could not run: {e.Message}");
            return;
        }

        var errors = BuildOutputParser.Diagnostics(outcome.Output, _root.Path);
        var warnings = outcome.Log.Length == 0 ? new List<BuildWarning>() : BuildLog.WarningsList(outcome.Log, _root.Path);
        var errorOwners = errors.Select(error => OwningProject(error.File, universe)).ToList();
        var warningOwners = warnings.Select(warning => OwningProject(warning.File, universe)).ToList();

        var attributedErrors = errors.Zip(errorOwners).ToList();
        var attributedWarnings = warnings.Zip(warningOwners).ToList();
        var unattributed = errorOwners.Any(owner => owner is null);
        for (var i = 0; i < batch.Count; i++)
        {
            var pending = batch[i];
            var closure = closures[i];
            var ownErrors = attributedErrors
                .Where(item => item.Second is null || closure.Contains(item.Second))
                .ToList();
            var ownWarnings = attributedWarnings
                .Where(item => item.Second is null || closure.Contains(item.Second))
                .ToList();
            var succeeded = ownErrors.Count == 0
                && !unattributed
                && (outcome.ExitCode == 0 || errors.Count > 0);
            var report = new BuildVerifyReport(
                Eligible: true,
                Mode: CoalescedMode,
                Succeeded: succeeded,
                ElapsedMs: ElapsedSince(pending.EnqueuedTick),
                TreeHash: treeHash,
                TreeFiles: treeFiles,
                WarningCount: ownWarnings.Count,
                Errors: [.. ownErrors.Select(item => ToItem(item.First, item.Second))],
                Warnings: pending.IncludeWarnings
                    ? [.. ownWarnings.Select(item => ToItem(item.First, item.Second))]
                    : []);
            pending.Completion.TrySetResult(report);
        }
    }

    /// <summary>One parsed error as the report carries it, naming its owning project or no project when shared.</summary>
    /// <param name="error">The parsed build error.</param>
    /// <param name="owner">The project owning the error's file, or null when no batch project owns it.</param>
    private static BuildVerifyReport.DiagnosticItem ToItem(BuildDiagnostic error, string? owner) =>
        new(error.File, error.Line ?? 0, error.Column ?? 0, error.Code, error.Message, ProjectName(owner));

    /// <summary>One parsed warning as the report carries it, naming its owning project or no project when shared.</summary>
    /// <param name="warning">The parsed build warning.</param>
    /// <param name="owner">The project owning the warning's file, or null when no batch project owns it.</param>
    private static BuildVerifyReport.DiagnosticItem ToItem(BuildWarning warning, string? owner) =>
        new(warning.File, warning.Line, warning.Column, warning.Code, warning.Message, ProjectName(owner));

    /// <summary>A project's name without its folder or extension, or empty for a shared diagnostic.</summary>
    /// <param name="project">The owning project path, or null.</param>
    private static string ProjectName(string? project) =>
        project is null ? "" : Path.GetFileNameWithoutExtension(project) ?? "";

    /// <summary>The working tree stamp of the batch, or no stamp when git cannot say what the tree holds.</summary>
    /// <param name="cancellationToken">Cancels the stamp.</param>
    private async Task<(string? Hash, int Files)> TryStampAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (hash, count) = await TreeStamp.ForWorkingTreeAsync(_root, cancellationToken).ConfigureAwait(false);
            return (hash, count);
        }
        catch (FuseException)
        {
            return (null, 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, 0);
        }
    }

    /// <summary>The requested projects with every project they reference, transitively, bounded.</summary>
    /// <param name="projects">The absolute normalized targets of one caller.</param>
    private static HashSet<string> ClosureOf(IReadOnlyList<string> projects)
    {
        var closure = new HashSet<string>(PathComparer);
        var queue = new Queue<string>(projects);
        while (queue.Count > 0 && closure.Count < MaxClosureProjects)
        {
            var project = queue.Dequeue();
            if (!closure.Add(project))
                continue;
            foreach (var reference in ProjectReferencesOf(project))
            {
                var resolved = ResolveReference(project, reference);
                if (resolved is not null && !closure.Contains(resolved))
                    queue.Enqueue(resolved);
            }
        }

        return closure;
    }

    /// <summary>One <c>ProjectReference</c> include resolved against its project, or null when it cannot be resolved statically.</summary>
    /// <param name="project">The project naming the reference.</param>
    /// <param name="include">The include attribute text.</param>
    private static string? ResolveReference(string project, string include)
    {
        if (include.Contains('$') || include.Contains('*'))
            return null;
        if (!include.TrimEnd().EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var combined = Path.IsPathRooted(include)
                ? include
                : (Path.GetDirectoryName(project) ?? "") + "/" + include.Replace('\\', '/');
            return Path.GetFullPath(combined).Replace('\\', '/');
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The <c>ProjectReference</c> includes of the project at <paramref name="projectPath"/>, or none when it
    ///     cannot be read. Successful reads are cached by path and stamped by the file's write time and length, so
    ///     a batch repeated over unchanged projects does not re-read them and an edited project file re-reads on
    ///     the next batch.
    /// </summary>
    /// <param name="projectPath">The absolute normalized project path.</param>
    private static IReadOnlyList<string> ProjectReferencesOf(string projectPath)
    {
        long writeTicks = 0;
        long length = 0;
        var stamped = false;
        try
        {
            var info = new FileInfo(projectPath);
            if (info.Exists)
            {
                writeTicks = info.LastWriteTimeUtc.Ticks;
                length = info.Length;
                stamped = true;
                if (ProjectReferenceCache.TryGetValue(projectPath, out var cached)
                    && cached.WriteTicksUtc == writeTicks && cached.Length == length)
                    return cached.References;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Unstamped: the read below answers what it can and nothing is cached.
        }

        var references = ReadProjectReferences(projectPath);
        if (stamped && references is not null)
        {
            if (ProjectReferenceCache.Count >= MaxCachedProjectReferences)
                ProjectReferenceCache.Clear();
            ProjectReferenceCache[projectPath] = (writeTicks, length, references);
        }

        return references ?? [];
    }

    /// <summary>The <c>ProjectReference</c> includes of one project file, or null when it cannot be read.</summary>
    /// <param name="projectPath">The absolute normalized project path.</param>
    private static IReadOnlyList<string>? ReadProjectReferences(string projectPath)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var stream = File.OpenRead(projectPath);
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader);
            return [.. document.Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)
                .OfType<string>()
                .Where(include => !string.IsNullOrWhiteSpace(include))
                .Select(include => include.Trim())];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The project of <paramref name="universe"/> owning <paramref name="file"/>: the longest project folder that
    ///     holds it. Null when no batch project holds it, which makes the diagnostic shared by every caller.
    /// </summary>
    /// <param name="file">The diagnostic file, repository-relative as the parsers leave it.</param>
    /// <param name="universe">Every requested project and reference of the batch.</param>
    private string? OwningProject(string file, IReadOnlyList<string> universe)
    {
        string absolute;
        try
        {
            var full = Path.IsPathRooted(file) ? Path.GetFullPath(file) : Path.GetFullPath(Path.Combine(_root.Path, file));
            absolute = full.Replace('\\', '/');
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }

        string? owner = null;
        var ownerDirectoryLength = -1;
        foreach (var project in universe)
        {
            var directory = Path.GetDirectoryName(project) ?? "";
            if (directory.Length == 0)
                continue;
            if ((PathComparer.Equals(absolute, project) || PathRules.UnderRoot(directory, absolute) is not null)
                && directory.Length > ownerDirectoryLength)
            {
                owner = project;
                ownerDirectoryLength = directory.Length;
            }
        }

        return owner;
    }

    /// <summary>
    ///     The node arguments of one coalesced build: <c>-graph</c> with <c>-mt</c> when the SDK multithreads, else
    ///     <c>-graph</c> with the processor budget as <c>-m:</c>.
    /// </summary>
    /// <param name="supportsMultithreadedBuild">True when the SDK is .NET 11 or later.</param>
    /// <param name="nodeBudget">The MSBuild worker nodes the budget allows; below one counts as one.</param>
    internal static string[] NodeArguments(bool supportsMultithreadedBuild, int nodeBudget) =>
        supportsMultithreadedBuild ? ["-graph", "-mt"] : ["-graph", $"-m:{Math.Max(1, nodeBudget)}"];

    /// <summary>One coalesced build's worker nodes: one while free memory is at or under the reserve, else every processor.</summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static int NodeBudget(OsMemorySnapshot mem) =>
        mem.AvailableBytes <= OsMemoryReader.ComputeReserveBytes(mem.TotalBytes) ? 1 : Math.Max(1, Environment.ProcessorCount);

    /// <summary>One child build tree's heap hard limit from <paramref name="mem"/>, between 1 and 8 GB.</summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static long ChildHeapHardLimitBytes(OsMemorySnapshot mem)
    {
        var reserve = OsMemoryReader.ComputeReserveBytes(mem.TotalBytes);
        var heap = Math.Max(0, mem.TotalBytes - reserve) / 2;
        return Math.Clamp(heap, MinChildHeapBytes, MaxChildHeapBytes);
    }

    /// <summary>
    ///     The launch options of the real coalesced build: no build server or node reuse, with the heap and
    ///     memory bounds of the budget, built through the one shared <see cref="BuildContainment"/> the client
    ///     builds and test hosts use, so on Linux the build tree runs in its systemd scope and on Windows in
    ///     its Job Object instead of relying on the heap limit alone.
    /// </summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static ProcessLaunchOptions LaunchOptions(OsMemorySnapshot mem)
    {
        var heapBytes = ChildHeapHardLimitBytes(mem);
        var hardBytes = Math.Min(MaxHardBytes, heapBytes * 2);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_GCHeapHardLimit"] = heapBytes.ToString(CultureInfo.InvariantCulture),
        };
        return BuildContainment.CreateLaunchOptions(hardBytes * 85 / 100, hardBytes, environment);
    }

    /// <summary>
    ///     Creates the SDK-free inline MSBuild traversal project referencing <paramref name="projects"/>, continuing
    ///     past a failing project so every target of the batch builds and its diagnostics can be demultiplexed. The
    ///     engine layer cannot reference the operations traversal of the same shape, so it is stated here.
    /// </summary>
    /// <param name="projects">The absolute normalized project paths of the batch.</param>
    internal static string TraversalProjectXml(IReadOnlyList<string> projects)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");
        sb.AppendLine("  <ItemGroup>");
        foreach (var project in projects)
            sb.Append("    <ProjectReference Include=\"").Append(SecurityElement.Escape(project)).AppendLine("\" />");
        sb.AppendLine("  </ItemGroup>");
        foreach (var target in new[] { "Build", "Rebuild", "Clean", "Restore" })
        {
            sb.AppendLine($"  <Target Name=\"{target}\">");
            sb.AppendLine($"    <MSBuild Projects=\"@(ProjectReference)\" BuildInParallel=\"true\" Targets=\"{target}\" ContinueOnError=\"ErrorAndContinue\" />");
            sb.AppendLine("  </Target>");
        }

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>
    ///     Runs the one real build of a batch: the ephemeral traversal project under the build lock, one
    ///     <c>dotnet build</c> with the graph and node arguments of the SDK, and the file log the warnings are read
    ///     from. The traversal project and log are deleted afterward; nothing is written to the working tree besides
    ///     the build's own outputs.
    /// </summary>
    /// <param name="projects">The batch's distinct absolute project paths.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    private async Task<BuildOutcome> RunTraversalBuildAsync(IReadOnlyList<string> projects, CancellationToken cancellationToken)
    {
        // The machine-wide build slot comes before the per-repository lock, as on every client build path: the
        // wait for a slot can take the whole refusal deadline, and holding this repository's lock through it
        // would block client builds behind an engine that has not built anything yet.
        using var buildSlot = await AcquireBuildSlotAsync(cancellationToken).ConfigureAwait(false);
        using var buildLock = await AcquireBuildLockAsync(cancellationToken).ConfigureAwait(false);
        var logDirectory = _root.StateDirectory;
        Directory.CreateDirectory(logDirectory);
        var traversalPath = Path.Combine(logDirectory, $"coalesced-{Guid.NewGuid():N}.proj");
        var logPath = Path.Combine(logDirectory, $"coalesced-{Guid.NewGuid():N}.log");
        try
        {
            await File.WriteAllTextAsync(traversalPath, TraversalProjectXml(projects), cancellationToken).ConfigureAwait(false);
            var capabilities = await SdkCapabilities.DetectAsync(_root.Path, cancellationToken).ConfigureAwait(false);
            var mem = OsMemoryReader.Read();
            var arguments = new List<string> { "build", traversalPath };
            arguments.AddRange(NodeArguments(capabilities.SupportsMultithreadedBuild, NodeBudget(mem)));
            arguments.AddRange(QuietArguments);
            arguments.AddRange(BuildLog.Arguments(logPath));
            var result = await ProcessRunner.RunAsync("dotnet", arguments, _root.Path, null, LaunchOptions(mem), cancellationToken).ConfigureAwait(false);
            return new BuildOutcome(result.ExitCode, result.Output, ReadLog(logPath));
        }
        finally
        {
            DeleteQuietly(traversalPath);
            DeleteQuietly(logPath);
        }
    }

    /// <summary>
    ///     Takes the repository build lock file exclusively until the build ends, waiting while another build holds
    ///     it, so the coalesced build never runs beside a client build over the same outputs. A state directory that
    ///     cannot be used answers null and the build runs without the lock, saying so.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    private async Task<FileStream?> AcquireBuildLockAsync(CancellationToken cancellationToken)
    {
        var lockPath = Path.Combine(_root.StateDirectory, "build.lock");
        try
        {
            Directory.CreateDirectory(_root.StateDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"fuse: running the coalesced build without the per-repository build lock: the state directory {_root.StateDirectory} could not be created: {e.Message}");
            return null;
        }

        if (Directory.Exists(lockPath))
        {
            _log?.Invoke($"fuse: running the coalesced build without the per-repository build lock: the lock file {lockPath} is a directory");
            return null;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // FileShare.None: the operating system releases the lock when its holder exits, killed or not.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(lockPath))
            {
                await Task.Delay(LockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"fuse: running the coalesced build without the per-repository build lock: {e.Message}");
                return null;
            }
        }
    }

    /// <summary>
    ///     Takes one machine-wide build slot from the same <c>FileShare.None</c> pool the client build gate
    ///     admits from, waiting with jittered backoff while every slot is held or free memory is under the
    ///     reserve. The budget is recomputed from live OS memory on every attempt, so the slot count follows
    ///     the same <see cref="BuildProcessBudget"/> rule as client builds. Free memory that stays under the
    ///     reserve for <see cref="BuildSlotMemoryWait"/> throws, which the batch answers as ineligible so the
    ///     caller falls back to its own gated build. A slots folder that cannot be used logs and answers null:
    ///     the build still runs, contained, without a slot.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait for a slot or for free memory.</param>
    private async Task<FileStream?> AcquireBuildSlotAsync(CancellationToken cancellationToken)
    {
        var slotsDirectory = BuildSlotsDirectory;
        try
        {
            Directory.CreateDirectory(slotsDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _log?.Invoke($"fuse: running the coalesced build without a machine-wide build admission slot: the build slots folder {slotsDirectory} could not be created: {e.Message}");
            return null;
        }

        long? belowReserveSince = null;
        var round = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mem = OsMemoryReader.Read();
            var pressure = OsMemoryReader.ReadPressure();
            var budget = BuildProcessBudget.Compute(mem, pressure, Environment.ProcessorCount, CountActiveBuildSlots(slotsDirectory));
            var now = Environment.TickCount64;
            if (mem.AvailableBytes < budget.ReserveBytes)
            {
                belowReserveSince ??= now;
                if (now - belowReserveSince.Value >= (long)BuildSlotMemoryWait.TotalMilliseconds)
                    throw new InvalidOperationException($"fuse: not enough free memory to start a build: {mem.AvailableBytes} bytes available and {budget.ReserveBytes} bytes must stay free; wait for other builds to finish and try again");
            }
            else
            {
                belowReserveSince = null;
            }

            if (mem.AvailableBytes >= budget.ReserveBytes && pressure.FullAvg10 < 5.0)
            {
                var startSlot = round == 0 ? 0 : Random.Shared.Next(budget.MaxConcurrentBuilds);
                for (var probe = 0; probe < budget.MaxConcurrentBuilds; probe++)
                {
                    var slot = (startSlot + probe) % budget.MaxConcurrentBuilds;
                    try
                    {
                        // FileShare.None: the operating system releases the slot the moment its holder exits, killed or not.
                        return new FileStream(BuildSlotPath(slotsDirectory, slot), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Held by another build, or refused by the file system: probe the next slot.
                    }
                }
            }

            round++;
            await Task.Delay(SlotBackoff(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>How many of the first <see cref="MaxSlotsProbed"/> slot files another process currently holds.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    private static int CountActiveBuildSlots(string slotsDirectory)
    {
        var active = 0;
        for (var slot = 0; slot < MaxSlotsProbed; slot++)
        {
            var lockPath = BuildSlotPath(slotsDirectory, slot);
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

    /// <summary>The lock file path of build slot <paramref name="slot"/> in <paramref name="slotsDirectory"/>.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    /// <param name="slot">The slot index.</param>
    private static string BuildSlotPath(string slotsDirectory, int slot) => Path.Combine(slotsDirectory, $"slot-{slot}.lock");

    /// <summary>One jittered wait between slot attempts, between 250 ms and 1000 ms.</summary>
    private static TimeSpan SlotBackoff() =>
        MinSlotBackoff + TimeSpan.FromMilliseconds(Random.Shared.Next((int)(MaxSlotBackoff - MinSlotBackoff).TotalMilliseconds + 1));

    /// <summary>The file log text at <paramref name="path"/>, or empty when the build wrote none.</summary>
    /// <param name="path">The build log path.</param>
    private static string ReadLog(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>Deletes <paramref name="path"/> when it can be deleted; cleanup never fails a finished build.</summary>
    /// <param name="path">The ephemeral file to delete.</param>
    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>One caller waiting for its batch: its projects, its warnings choice, its cancellation token, and where its answer goes.</summary>
    private sealed class PendingRequest
    {
        /// <summary>Creates a waiting caller.</summary>
        /// <param name="projects">The caller's absolute normalized targets, at most one batch.</param>
        /// <param name="includeWarnings">Whether the caller asked for warnings alongside errors.</param>
        /// <param name="cancellationToken">The caller's token, cancelled when its wait ends.</param>
        public PendingRequest(IReadOnlyList<string> projects, bool includeWarnings, CancellationToken cancellationToken)
        {
            Projects = projects;
            IncludeWarnings = includeWarnings;
            CancellationToken = cancellationToken;
        }

        /// <summary>The caller's targets.</summary>
        public IReadOnlyList<string> Projects { get; }

        /// <summary>Whether the caller asked for warnings.</summary>
        public bool IncludeWarnings { get; }

        /// <summary>The caller's cancellation token.</summary>
        public CancellationToken CancellationToken { get; }

        /// <summary>Where the caller's report is delivered.</summary>
        public TaskCompletionSource<BuildVerifyReport> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When the caller queued, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
        public long EnqueuedTick { get; } = Environment.TickCount64;
    }
}
