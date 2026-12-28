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
///     repository state directory, never in the tree, and no restore is run on its own. Route classification,
///     node planning, traversal writing, diagnostic mapping, the reference cache, slot admission, and the build
///     run itself live in their own collaborators; this coordinator owns batching and demultiplexing.
/// </summary>
internal sealed class CoalescedBuildCoordinator : IDisposable
{
    /// <summary>The <see cref="BuildVerifyReport.Mode"/> of a report this coordinator verified.</summary>
    internal const string CoalescedMode = "coalesced-msbuild";

    /// <summary>At most this many distinct projects one coalesced build invocation carries.</summary>
    internal const int MaxProjectsPerBatch = 32;

    /// <summary>How many batch pipelines may build at once; a pipeline takes its own machine-wide build admission slot.</summary>
    internal const int MaxConcurrentPipelines = 2;

    /// <summary>How long the first request of a batch waits for more requests to join it.</summary>
    internal static readonly TimeSpan DefaultCoalescingWindow = TimeSpan.FromMilliseconds(400);

    private const string ShutdownReason = "the coalesced build coordinator is shutting down";

    private static readonly StringComparer PathComparer = PathRules.FileSystemComparer;

    /// <summary>The project-reference cache every coordinator instance shares, as the earlier static cache did.</summary>
    private static readonly ProjectReferenceCache SharedReferences = new();

    private readonly RepoRoot _root;
    private readonly TimeSpan _window;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<BuildOutcome>> _runBuild;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly List<PendingBuildRequest> _pending = [];
    private readonly HashSet<Task> _pipelines = [];

    /// <summary>Serializes only the launch prefix of overlapping pipelines (closure, stamp and build invocation) so builds start in batch order while still overlapping.</summary>
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _arrived = NewSignal();
    private bool _disposed;

    /// <summary>Optional test override for the machine-wide build slots folder, so tests never lock real production slots.</summary>
    internal static string? BuildSlotsDirectoryOverride { get; set; }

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
        var runner = new MsBuildTraversalRunner(root, new BuildSlotManager(log));
        _runBuild = runBuild ?? ((projects, cancellationToken) => runner.RunAsync(projects, cancellationToken));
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
    ///     The route this coordinator gives <paramref name="request"/> through the route classifier:
    ///     <see cref="BuildRoute.CoalescedMsBuild"/> when it names at least one <c>.csproj</c> target, else
    ///     <see cref="BuildRoute.Fallback"/>.
    /// </summary>
    /// <param name="request">The verification request to route.</param>
    internal static BuildRoute RouteFor(BuildVerifyRequest request) => BuildRouteClassifier.RouteFor(request);

    /// <summary>The node arguments of one coalesced build through the node planner.</summary>
    /// <param name="supportsMultithreadedBuild">True when the SDK is .NET 11 or later.</param>
    /// <param name="nodeBudget">The MSBuild worker nodes the budget allows; below one counts as one.</param>
    internal static string[] NodeArguments(bool supportsMultithreadedBuild, int nodeBudget) =>
        BuildNodePlanner.NodeArguments(supportsMultithreadedBuild, nodeBudget);

    /// <summary>One coalesced build's worker node budget through the node planner.</summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static int NodeBudget(OsMemorySnapshot mem) => BuildNodePlanner.NodeBudget(mem);

    /// <summary>One child build tree's heap hard limit through the node planner.</summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static long ChildHeapHardLimitBytes(OsMemorySnapshot mem) => BuildNodePlanner.ChildHeapHardLimitBytes(mem);

    /// <summary>The launch options of the real coalesced build through the node planner.</summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static ProcessLaunchOptions LaunchOptions(OsMemorySnapshot mem) => BuildNodePlanner.LaunchOptions(mem);

    /// <summary>
    ///     Creates the SDK-free inline MSBuild traversal project referencing <paramref name="projects"/>
    ///     through the traversal writer.
    /// </summary>
    /// <param name="projects">The absolute normalized project paths of the batch.</param>
    internal static string TraversalProjectXml(IReadOnlyList<string> projects) =>
        TraversalProjectWriter.TraversalProjectXml(projects);

    /// <summary>How many project-reference lists the shared cache keeps now.</summary>
    internal static int CachedProjectReferences => SharedReferences.Count;

    /// <summary>Drops every cached project-reference list.</summary>
    internal static void ClearProjectReferencesCache() => SharedReferences.Clear();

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

        List<PendingBuildRequest> pendings;
        lock (_gate)
        {
            if (_disposed)
                return FallbackReport(ShutdownReason, ElapsedSince(started));
            pendings = [];
            for (var offset = 0; offset < projects.Count; offset += MaxProjectsPerBatch)
            {
                var pending = new PendingBuildRequest(projects.Skip(offset).Take(MaxProjectsPerBatch).ToList(), request.IncludeWarnings, cancellationToken);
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

    private void CancelPending(PendingBuildRequest pending, CancellationToken cancellationToken)
    {
        lock (_gate)
            _pending.Remove(pending);
        pending.Completion.TrySetCanceled(cancellationToken);
    }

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
    private static bool AllCallersCancelled(IReadOnlyList<PendingBuildRequest> batch) =>
        batch.All(pending => pending.CancellationToken.IsCancellationRequested || pending.Completion.Task.IsCanceled);

    /// <summary>Starts one batch pipeline and tracks it until it finishes; the pipeline answers its own callers.</summary>
    /// <param name="batch">The callers whose distinct projects build together.</param>
    private void LaunchPipeline(List<PendingBuildRequest> batch)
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
        List<PendingBuildRequest> queued;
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
    private List<PendingBuildRequest> DrainBatch()
    {
        var batch = new List<PendingBuildRequest>();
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
    private async Task RunBatchAsync(List<PendingBuildRequest> batch)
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
    private static void DeliverFallback(List<PendingBuildRequest> batch, string reason)
    {
        foreach (var pending in batch)
            pending.Completion.TrySetResult(FallbackReport(reason, ElapsedSince(pending.EnqueuedTick)));
    }

    /// <summary>Builds the batch's distinct projects once and demultiplexes the diagnostics to its callers.</summary>
    /// <param name="batch">The callers whose distinct projects build together.</param>
    private async Task RunBatchCoreAsync(List<PendingBuildRequest> batch)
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
            closures = batch.Select(pending => SharedReferences.ClosureOf(pending.Projects)).ToList();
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
                Errors: [.. ownErrors.Select(item => BuildDiagnosticMapper.ToItem(item.First, item.Second))],
                Warnings: pending.IncludeWarnings
                    ? [.. ownWarnings.Select(item => BuildDiagnosticMapper.ToItem(item.First, item.Second))]
                    : []);
            pending.Completion.TrySetResult(report);
        }
    }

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
}
