using System.Runtime;
using Fuse.Engine.Routing;
using Fuse.Engine.Scheduling;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Testing.Caching;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
namespace Fuse.Engine.Server;

/// <summary>
///     Watches the idle clock of one engine: it records the working set, releases memory after the idle
///     release, and stops the engine when the repository disappears, when the machine needs memory and this
///     engine has been idle the longest, or when the idle exit time passes.
/// </summary>
internal sealed class EngineIdleWatchdog
{
    private readonly RepoRoot _root;
    private readonly RequestRouter _router;
    private readonly IdleClock _clock;
    private readonly EngineLog _log;

    /// <summary>Creates the watchdog over the engine's router and idle clock.</summary>
    /// <param name="root">The repository the engine serves.</param>
    /// <param name="router">The request router.</param>
    /// <param name="clock">The idle clock.</param>
    /// <param name="log">The engine log.</param>
    public EngineIdleWatchdog(RepoRoot root, RequestRouter router, IdleClock clock, EngineLog log)
    {
        _root = root;
        _router = router;
        _clock = clock;
        _log = log;
    }

    internal async Task WatchAsync(CancellationTokenSource shutdown)
    {
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), shutdown.Token).ConfigureAwait(false);
                _router.Budget.Record(_root.StateDirectory, _clock.IdleDuration);
                if (!Directory.Exists(_root.Path))
                {
                    _log.Write("repository removed; exiting");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (ShouldExitForMachine())
                {
                    _log.Write("memory: machine is short and this engine has been idle the longest; exiting");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (ShouldExitShortenedForMachine())
                {
                    _log.Write("memory: another engine needs memory and this engine has been idle the longest; exiting after shortened idle");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (_clock.ShouldExit)
                {
                    _log.Write("idle; exiting");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (!_router.IsLoading && _clock.TakeRelease())
                {
                    ReleaseMemory();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    ///     True when the machine runs short and this engine is the idlest on it: it records its working set, reads
    ///     every engine's record, and yields only when no busier engine would yield first.
    /// </summary>
    private bool ShouldExitForMachine()
    {
        if (_clock.ActiveCount > 0 || _clock.IdleDuration < IdleClock.ReleaseAfter)
            return false;
        _router.Budget.Record(_root.StateDirectory, _clock.IdleDuration);
        var engines = MemoryBudget.ReadMachine(Fuse.Paths.LocalState.Repositories);
        var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return MemoryBudget.ShouldExitIdlest(engines, Environment.ProcessId, total);
    }

    /// <summary>
    ///     Releases the cheaply rebuilt caches and then collects and compacts the whole heap, returning the free
    ///     memory to the operating system. A check on a large repository allocates gigabytes that the background
    ///     collector frees without returning, so an idle engine would otherwise keep the size it peaked at.
    /// </summary>
    /// <summary>
    ///     An engine leaves after the shortened idle when another engine needs memory; that decision is below.
    /// </summary>

    private void ReleaseMemory()
    {
        var before = Environment.WorkingSet;
        try
        {
            var indexes = SyntaxTokenIndex.ReleaseIdleAll();
            var edgeIndexes = SymbolEdgeIndex.ReleaseIdleAll();
            var assetIndexes = WorkspaceAssetIndex.ReleaseIdleAll();
            var slices = SliceTestCache.ReleaseIdleAll();
            var maps = DynamicTestMap.ReleaseIdleAll();
            RepoWorkspace.ReleaseIdleAll();
            _log.Write($"idle release: dropped {indexes} token index entries, {edgeIndexes} symbol edge entries, {assetIndexes} asset index entries, {slices} slice cache entries and {maps} dynamic map projects");
        }
        catch (Exception e)
        {
            // The release must never stop the idle watch: the collection below still returns what is free.
            _log.Write($"idle release skipped: {e.Message}");
        }

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _log.Write($"released memory: working set {before / (1024 * 1024)} MB before, {Environment.WorkingSet / (1024 * 1024)} MB after");
    }

    /// <summary>
    ///     True when another engine needs memory and this engine has been idle the longest past the shortened
    ///     idle: it leaves after <see cref="IdleClock.ExitAfterShortened"/> instead of
    ///     <see cref="IdleClock.ExitAfter"/>, and comes back fast from the stored graph and the summaries. The
    ///     working set was recorded for this tick in <see cref="WatchAsync"/>, so this only reads.
    /// </summary>
    private bool ShouldExitShortenedForMachine()
    {
        if (_clock.ActiveCount > 0 || !_clock.ShouldExitShortened)
            return false;
        var engines = MemoryBudget.ReadMachine(Fuse.Paths.LocalState.Repositories);
        var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return MemoryBudget.MachineNeedsMemory(engines, total) && MemoryBudget.IsIdlest(engines, Environment.ProcessId);
    }
}
