using System.Collections.Concurrent;
using System.Runtime;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Workspace.Blueprints;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Workspace.Generations;

/// <summary>
///     Shared hypervisor workspace for one git repository (<see cref="RepoRoot.GitCommonDirectory"/>). Holds one
///     shared immutable HEAD base layer (<see cref="BlueprintResourceCache"/>, <see cref="SummaryCache"/>,
///     and stored HEAD baselines) and one <see cref="WorktreeOverlay"/> per registered worktree so multiple git
///     worktrees share one process and keep only per-worktree deltas in memory.
/// </summary>
internal sealed class RepoWorkspace : IDisposable
{
    private static readonly Lock _liveLock = new();
    private static readonly List<WeakReference<RepoWorkspace>> _live = [];

    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, WorktreeOverlay> _overlays = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _registerLock = new(1, 1);

    /// <summary>
    ///     Mirrors the overlay writer every writer round holds: a status answer tries this gate for 100 ms instead of
    ///     waiting on the writer. Every method below that holds the overlay writer takes this gate first, in the same
    ///     order, so a held gate means a sync, load, patch, rebuild or shed holds the writer.
    /// </summary>
    private readonly SemaphoreSlim _writerGate = new(1, 1);

    /// <summary>Cancelled when the workspace is disposed, which stops a shared sync no waiter can cancel on its own.</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Guards the coalescing slots below; it is never held while the writer gate is awaited.</summary>
    private readonly Lock _coalesceLock = new();

    private readonly PathlessCoalescer _pathlessPlain = new();
    private readonly PathlessCoalescer _pathlessConfirming = new();
    private readonly KnownCoalescer _knownPlain = new();
    private readonly KnownCoalescer _knownConfirming = new();
    private long _pathlessRounds;
    private long _knownRounds;

    public RepoWorkspace(RepoRoot root, Action<string> log, BlueprintResourceCache? sharedResources = null)
    {
        Root = root;
        _log = log;
        PrimaryOverlay = new WorktreeOverlay(root, log, sharedResources);
        lock (_liveLock)
        {
            for (var i = _live.Count - 1; i >= 0; i--)
            {
                if (!_live[i].TryGetTarget(out _))
                    _live.RemoveAt(i);
            }

            _live.Add(new WeakReference<RepoWorkspace>(this));
        }
    }

    /// <summary>The primary worktree overlay opened when this workspace was created.</summary>
    public WorktreeOverlay PrimaryOverlay { get; }

    /// <summary>Shared immutable metadata references, analyzers, and HEAD texts shared across every worktree overlay.</summary>
    public BlueprintResourceCache ResourceCache => PrimaryOverlay.ResourceCache;

    /// <summary>Snapshot of all worktree overlays registered on this hypervisor, primary first.</summary>
    public IReadOnlyCollection<WorktreeOverlay> Worktrees => [PrimaryOverlay, .. _overlays.Values];

    public ChangeTracker Tracker => PrimaryOverlay.Tracker;

    public RepoGraph Graph => PrimaryOverlay.Graph;

    /// <summary>The loaded projects as they are on disk.</summary>
    public Solution Current => PrimaryOverlay.Current;

    /// <summary>The loaded projects with every changed file at its HEAD content.</summary>
    public Solution Baseline => PrimaryOverlay.Baseline;

    /// <inheritdoc cref="SolutionViews.BaselineGeneration"/>
    public int BaselineGeneration => PrimaryOverlay.BaselineGeneration;

    /// <inheritdoc cref="ProjectLoader.ConfigurationGeneration"/>
    public int ConfigurationGeneration => PrimaryOverlay.ConfigurationGeneration;

    /// <summary>The summaries the views supply references to projects outside the change cone from.</summary>
    public SummaryCache Summaries => PrimaryOverlay.Summaries;

    /// <summary>How many session views the views keep now; none in a single-agent engine, so its syncs maintain none.</summary>
    public int SessionViewCount => PrimaryOverlay.SessionViewCount;

    /// <inheritdoc cref="SolutionViews.EmitSummaryAsync"/>
    /// <remarks>It takes no writer lock and changes neither view, so the background warm runs it after a request, never inside one.</remarks>
    public Task<bool> EmitSummaryAsync(ProjectNode node, CancellationToken cancellationToken) =>
        PrimaryOverlay.EmitSummaryAsync(node, cancellationToken);

    /// <inheritdoc cref="SolutionViews.UseSummaries"/>
    public bool UseSummaries
    {
        get => PrimaryOverlay.UseSummaries;
        set => PrimaryOverlay.UseSummaries = value;
    }

    public RepoRoot Root { get; }

    public void Log(string message) => _log(message);

    /// <summary>
    ///     Registers or retrieves the <see cref="WorktreeOverlay"/> for <paramref name="worktreeRoot"/>, sharing this
    ///     hypervisor's immutable HEAD resources. Rejects roots from a different repository.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="worktreeRoot"/> belongs to a different repository pipe.</exception>
    public async Task<WorktreeOverlay> RegisterWorktreeAsync(RepoRoot worktreeRoot, CancellationToken cancellationToken)
    {
        if (!string.Equals(worktreeRoot.PipeName, Root.PipeName, StringComparison.Ordinal))
            throw new ArgumentException($"Worktree '{worktreeRoot.Path}' belongs to engine '{worktreeRoot.PipeName}', expected '{Root.PipeName}'.", nameof(worktreeRoot));

        if (string.Equals(worktreeRoot.StateDirectory, Root.StateDirectory, StringComparison.Ordinal))
            return PrimaryOverlay;

        if (_overlays.TryGetValue(worktreeRoot.StateDirectory, out var existing))
            return existing;

        await _registerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_overlays.TryGetValue(worktreeRoot.StateDirectory, out existing))
                return existing;

            var overlay = new WorktreeOverlay(worktreeRoot, _log, PrimaryOverlay.ResourceCache)
            {
                UseSummaries = UseSummaries,
            };
            await overlay.InitializeAsync(cancellationToken).ConfigureAwait(false);
            _overlays[worktreeRoot.StateDirectory] = overlay;
            _log($"registered worktree overlay: {worktreeRoot.Path}");
            return overlay;
        }
        finally
        {
            _registerLock.Release();
        }
    }

    /// <summary>Returns the registered <see cref="WorktreeOverlay"/> for <paramref name="worktreeRoot"/>, or null when unregistered.</summary>
    public WorktreeOverlay? GetWorktree(RepoRoot worktreeRoot)
    {
        if (string.Equals(worktreeRoot.StateDirectory, Root.StateDirectory, StringComparison.Ordinal))
            return PrimaryOverlay;
        return _overlays.TryGetValue(worktreeRoot.StateDirectory, out var overlay) ? overlay : null;
    }

    /// <summary>Attempts to retrieve the registered overlay for <paramref name="worktreeRoot"/>.</summary>
    public bool TryGetWorktree(RepoRoot worktreeRoot, out WorktreeOverlay? overlay)
    {
        overlay = GetWorktree(worktreeRoot);
        return overlay is not null;
    }

    /// <summary>Unregisters and disposes a secondary worktree overlay when its session ends or worktree is deleted.</summary>
    /// <returns>True when a secondary overlay was removed; false for the primary overlay or unknown roots.</returns>
    public bool UnregisterWorktree(RepoRoot worktreeRoot)
    {
        if (string.Equals(worktreeRoot.StateDirectory, Root.StateDirectory, StringComparison.Ordinal))
            return false;
        if (!_overlays.TryRemove(worktreeRoot.StateDirectory, out var overlay))
            return false;
        overlay.Dispose();
        return true;
    }

    /// <summary>
    ///     The newest published generation. A check pins it when it starts work and holds it to the end, so the
    ///     views, graph and changed set it reads belong at one instant.
    /// </summary>
    public Generation PinGeneration() => PrimaryOverlay.PinGeneration();

    /// <summary>How many pathless sync rounds ran, for a test that sends concurrent pathless syncs.</summary>
    internal long PathlessSyncRounds => Interlocked.Read(ref _pathlessRounds);

    /// <summary>How many known-path sync rounds ran, for a test that sends concurrent known-path syncs.</summary>
    internal long KnownSyncRounds => Interlocked.Read(ref _knownRounds);

    /// <summary>
    ///     Holds the writer gate until the returned value is disposed, for a test that answers status while the
    ///     writer is held. The overlay writer itself stays free; every writer round takes this gate first, so holding
    ///     it holds every writer round the same way.
    /// </summary>
    internal async Task<IDisposable> HoldWriterForTestAsync(CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new WriterHold(_writerGate);
    }

    /// <summary>Evaluates the project graph and starts tracking changes. Compiles nothing.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PrimaryOverlay.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <inheritdoc cref="WorkspaceSync.SyncAsync"/>
    public async Task SyncAsync(IEnumerable<RepoPath> knownPaths, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PrimaryOverlay.SyncAsync(knownPaths, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Syncs the workspace under the writer lock and pins the generation that sync published.</summary>
    /// <param name="knownPaths">Files just written by the agent, checked even before their watcher event arrives.</param>
    /// <param name="cancellationToken">Cancels re-evaluation.</param>
    /// <param name="confirmWithDisk">True to confirm the changed set against disk when the watcher reported nothing, for a check of every change.</param>
    /// <remarks>
    ///     A pathless sync (no known paths) coalesces with the pathless sync that runs now: a caller that arrives
    ///     while one runs waits for that sync, or for one queued next sync, instead of running its own. A sync with
    ///     known paths coalesces by confirmation kind the same way: while one such sync runs, a caller adds its
    ///     paths to the one queued sync and waits for that sync, so the queued round confirms every accumulated
    ///     file on disk.
    /// </remarks>
    public Task<Generation> SyncAndPinAsync(IEnumerable<RepoPath> knownPaths, CancellationToken cancellationToken, bool confirmWithDisk = false)
    {
        var known = knownPaths as IReadOnlyCollection<RepoPath> ?? [.. knownPaths];
        if (known.Count > 0)
            return SyncKnownAndPinAsync(known, confirmWithDisk, cancellationToken);
        return SyncPathlessAndPinAsync(confirmWithDisk, cancellationToken);
    }

    /// <summary>
    ///     Syncs under the writer gate when it is free within <paramref name="timeout"/>, for a status answer that
    ///     must not wait behind a sync. False when the writer is held; the caller then answers from the current
    ///     generation instead.
    /// </summary>
    internal async Task<bool> TrySyncAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!await _writerGate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
            return false;
        try
        {
            await PrimaryOverlay.SyncAsync([], cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>
    ///     Syncs with known paths through the coalescer of its confirmation kind. The first caller runs its paths
    ///     as the active round. A caller that arrives while a round of its kind is active adds its paths to the
    ///     one queued round under <see cref="_coalesceLock"/> and awaits that round, instead of running its own
    ///     serial writer round. Registration is synchronous, so a batch of callers launched together registers
    ///     before any round runs and runs at most two rounds.
    /// </summary>
    private Task<Generation> SyncKnownAndPinAsync(IReadOnlyCollection<RepoPath> known, bool confirmWithDisk, CancellationToken cancellationToken)
    {
        var slot = confirmWithDisk ? _knownConfirming : _knownPlain;
        Task<Generation> shared;
        lock (_coalesceLock)
        {
            if (slot.Active is { IsCompleted: false } active)
            {
                if (slot.Next is { IsCompleted: false } next && slot.NextPaths is { } accumulated)
                {
                    accumulated.UnionWith(known);
                    shared = next;
                }
                else
                {
                    var queued = new TaskCompletionSource<Generation>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var paths = new HashSet<RepoPath>(known);
                    slot.Next = queued.Task;
                    slot.NextPaths = paths;
                    shared = queued.Task;
                    _ = RunQueuedKnownAsync(active, queued, paths, confirmWithDisk);
                }
            }
            else if (slot.Next is { IsCompleted: false } running)
            {
                // The active round finished while the queued round still runs: the queued round becomes the
                // active one, and this caller queues behind it with its own paths instead of joining a round
                // that may already have read the disk without them.
                slot.Active = running;
                var queued = new TaskCompletionSource<Generation>(TaskCreationOptions.RunContinuationsAsynchronously);
                var paths = new HashSet<RepoPath>(known);
                slot.Next = queued.Task;
                slot.NextPaths = paths;
                shared = queued.Task;
                _ = RunQueuedKnownAsync(running, queued, paths, confirmWithDisk);
            }
            else
            {
                var current = new TaskCompletionSource<Generation>(TaskCreationOptions.RunContinuationsAsynchronously);
                slot.Active = current.Task;
                slot.Next = null;
                slot.NextPaths = null;
                shared = current.Task;
                _ = RunKnownAndCompleteAsync(current, slot, [.. known], confirmWithDisk);
            }
        }

        return WaitSharedAsync(shared, cancellationToken);
    }

    private async Task RunKnownAndCompleteAsync(TaskCompletionSource<Generation> completion, KnownCoalescer slot, IReadOnlyCollection<RepoPath> known, bool confirmWithDisk)
    {
        // The active round starts on the thread pool instead of running with the caller, so every caller that
        // arrives while it runs accumulates into the queued round. The round runs on the workspace lifetime, not
        // any waiter's token: one waiter giving up does not cancel the sync the others wait for, and disposing
        // the workspace stops it.
        await Task.Yield();
        try
        {
            await _writerGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _knownRounds);
                var generation = await PrimaryOverlay.SyncAndPinAsync(known, _lifetime.Token, confirmWithDisk).ConfigureAwait(false);
                lock (_coalesceLock)
                {
                    if (ReferenceEquals(slot.Active, completion.Task))
                    {
                        slot.Active = slot.Next;
                        slot.Next = null;
                        slot.NextPaths = null;
                    }

                    completion.SetResult(generation);
                }
            }
            finally
            {
                _writerGate.Release();
            }
        }
        catch (Exception e)
        {
            lock (_coalesceLock)
            {
                if (ReferenceEquals(slot.Active, completion.Task))
                {
                    slot.Active = slot.Next;
                    slot.Next = null;
                    slot.NextPaths = null;
                }

                completion.TrySetException(e);
            }
        }
    }

    private async Task RunQueuedKnownAsync(Task<Generation> previous, TaskCompletionSource<Generation> completion, HashSet<RepoPath> accumulated, bool confirmWithDisk)
    {
        try
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The active sync failed; the queued sync still runs so its waiters see the tree.
            }

            await _writerGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                // The active round promoted this round before its waiters woke, so no caller adds to the
                // accumulated paths any more. Snapshot them under the lock for the round that runs them.
                HashSet<RepoPath> known;
                lock (_coalesceLock)
                    known = [.. accumulated];
                Interlocked.Increment(ref _knownRounds);
                var generation = await PrimaryOverlay.SyncAndPinAsync(known, _lifetime.Token, confirmWithDisk).ConfigureAwait(false);
                completion.SetResult(generation);
            }
            finally
            {
                _writerGate.Release();
            }
        }
        catch (Exception e)
        {
            completion.TrySetException(e);
        }
    }

    private Task<Generation> SyncPathlessAndPinAsync(bool confirmWithDisk, CancellationToken cancellationToken)
    {
        var slot = confirmWithDisk ? _pathlessConfirming : _pathlessPlain;
        Task<Generation> shared;
        lock (_coalesceLock)
        {
            if (slot.Active is { IsCompleted: false } active)
            {
                if (slot.Next is { IsCompleted: false } next)
                {
                    shared = next;
                }
                else
                {
                    var queued = new TaskCompletionSource<Generation>(TaskCreationOptions.RunContinuationsAsynchronously);
                    slot.Next = queued.Task;
                    shared = queued.Task;
                    _ = RunQueuedPathlessAsync(active, queued, confirmWithDisk);
                }
            }
            else if (slot.Next is { IsCompleted: false } running)
            {
                // The running round finished while the queued one still runs: waiters share the queued
                // round, which becomes the running one, instead of starting a third round.
                slot.Active = running;
                slot.Next = null;
                shared = running;
            }
            else
            {
                var current = new TaskCompletionSource<Generation>(TaskCreationOptions.RunContinuationsAsynchronously);
                slot.Active = current.Task;
                slot.Next = null;
                shared = current.Task;
                _ = RunPathlessAndCompleteAsync(current, slot, confirmWithDisk);
            }
        }

        return WaitSharedAsync(shared, cancellationToken);
    }

    private async Task RunQueuedPathlessAsync(Task<Generation> previous, TaskCompletionSource<Generation> completion, bool confirmWithDisk)
    {
        try
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The running sync failed; the queued sync still runs so its waiters see the tree.
            }

            await _writerGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _pathlessRounds);
                var generation = await PrimaryOverlay.SyncAndPinAsync([], _lifetime.Token, confirmWithDisk).ConfigureAwait(false);
                completion.SetResult(generation);
            }
            finally
            {
                _writerGate.Release();
            }
        }
        catch (Exception e)
        {
            completion.TrySetException(e);
        }
    }

    private async Task RunPathlessAndCompleteAsync(TaskCompletionSource<Generation> completion, PathlessCoalescer slot, bool confirmWithDisk)
    {
        // The shared round starts on the thread pool instead of running with the caller: every caller that
        // arrives while this round runs shares it, and the first waiter that arrives while it runs starts one
        // queued round, so a batch of syncs that starts together runs at most two rounds. The round runs on the
        // workspace lifetime, not any waiter's token: one waiter giving up does not cancel the sync the others wait
        // for, and disposing the workspace stops it.
        await Task.Yield();
        try
        {
            await _writerGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _pathlessRounds);
                var generation = await PrimaryOverlay.SyncAndPinAsync([], _lifetime.Token, confirmWithDisk).ConfigureAwait(false);
                lock (_coalesceLock)
                {
                    if (ReferenceEquals(slot.Active, completion.Task))
                    {
                        slot.Active = slot.Next;
                        slot.Next = null;
                    }

                    completion.SetResult(generation);
                }
            }
            finally
            {
                _writerGate.Release();
            }
        }
        catch (Exception e)
        {
            lock (_coalesceLock)
            {
                if (ReferenceEquals(slot.Active, completion.Task))
                {
                    slot.Active = slot.Next;
                    slot.Next = null;
                }

                completion.TrySetException(e);
            }
        }
    }

    private static async Task<Generation> WaitSharedAsync(Task<Generation> shared, CancellationToken cancellationToken)
    {
        return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads <paramref name="projects"/> and everything they reference, and makes them part of both views.</summary>
    /// <exception cref="FuseException">A project has not been restored or failed to load.</exception>
    public async Task EnsureLoadedAsync(IEnumerable<ProjectNode> projects, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PrimaryOverlay.EnsureLoadedAsync(projects, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Loads <paramref name="projects"/> under the writer lock and pins the generation that load published.</summary>
    /// <exception cref="FuseException">A project has not been restored or failed to load.</exception>
    public async Task<Generation> EnsureLoadedAndPinAsync(IEnumerable<ProjectNode> projects, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PrimaryOverlay.EnsureLoadedAndPinAsync(projects, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Applies each of <paramref name="paths"/> to both views again: its disk content to <see cref="Current"/> and its HEAD content to <see cref="Baseline"/>.</summary>
    /// <param name="paths">The files to apply; each is also touched.</param>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public async Task PatchViewsAsync(IReadOnlyCollection<RepoPath> paths, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PrimaryOverlay.PatchViewsAsync(paths, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Applies each of <paramref name="paths"/> under the writer lock and pins the generation it published.</summary>
    /// <param name="paths">The files to apply; each is also touched.</param>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public async Task<Generation> PatchAndPinAsync(IReadOnlyCollection<RepoPath> paths, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PrimaryOverlay.PatchAndPinAsync(paths, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Derives both views from the loader's solution again, re-applying every touched and every changed file.</summary>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public async Task RebuildViewsAsync(CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PrimaryOverlay.RebuildViewsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Derives both views again under the writer lock and pins the generation it published, for a reader whose pinned generation lacks a reached project.</summary>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public async Task<Generation> RebuildAndPinAsync(CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PrimaryOverlay.RebuildAndPinAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>
    ///     Loads <paramref name="project"/> into the loader without touching <see cref="Current"/> or
    ///     <see cref="Baseline"/>, so it can run while requests are served; the next writer round folds it into both
    ///     views.
    /// </summary>
    /// <exception cref="FuseException">The project has not been restored or failed to load.</exception>
    public Task PreloadAsync(ProjectNode project, CancellationToken cancellationToken) =>
        PrimaryOverlay.PreloadAsync(project, cancellationToken);

    /// <summary>
    ///     Loads <paramref name="projects"/> into the loader (see <see cref="PreloadAsync(ProjectNode, CancellationToken)"/>),
    ///     in one batch under one hold of the load lock.
    /// </summary>
    /// <exception cref="FuseException">A project has not been restored or failed to load.</exception>
    public Task PreloadAsync(IReadOnlyCollection<ProjectNode> projects, CancellationToken cancellationToken) =>
        PrimaryOverlay.PreloadAsync(projects, cancellationToken);

    /// <summary>
    ///     Extracts the blueprints covering <paramref name="projects"/> and their closures into the shared cache,
    ///     without opening anything, so a later load opens from the cache without extracting again.
    /// </summary>
    /// <exception cref="FuseException">A project has not been restored and no worktree blueprint covers it.</exception>
    public Task EnsureExtractedAsync(IEnumerable<ProjectNode> projects, CancellationToken cancellationToken) =>
        PrimaryOverlay.EnsureExtractedAsync(projects, cancellationToken);

    public bool IsLoaded(ProjectNode node) => PrimaryOverlay.IsLoaded(node);

    /// <summary>Why <paramref name="node"/> did not load, or null when no load of it has failed.</summary>
    public string? LoadFailureOf(ProjectNode node) => PrimaryOverlay.LoadFailureOf(node);

    /// <summary>The loaded Roslyn projects (one per target framework) built from <paramref name="node"/>.</summary>
    /// <remarks>
    ///     A Roslyn project keeps the path MSBuild evaluated, which is the node's own spelling, so the paths are compared
    ///     as spelled; this runs once per project of the solution for each reached project, on every check.
    /// </remarks>
    public static IEnumerable<Project> ProjectsFor(Solution solution, ProjectNode node) =>
        solution.Projects.Where(p => node.Path.Matches(p.FilePath));

    /// <summary>Sheds the session views under the writer lock across every registered overlay.</summary>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    public async Task ClearSessionViewsAsync(CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var overlay in Worktrees)
                await overlay.ClearSessionViewsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Sheds the HEAD compilations under the writer lock across every registered overlay.</summary>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    public async Task ClearHeadCompilationsAsync(CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var overlay in Worktrees)
                await overlay.ClearHeadCompilationsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Sheds idle cone projects under the writer lock across every registered overlay.</summary>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    public async Task ClearIdleConeProjectsAsync(CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var overlay in Worktrees)
                await overlay.ClearIdleConeProjectsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>
    ///     Builds a transient HEAD compilation view for <paramref name="projects"/> and their dependencies directly from
    ///     git HEAD blobs so BaselineStore misses release 100% of baseline Roslyn compilations on disposal.
    /// </summary>
    public Task<TransientBaseline> BuildTransientBaselineAsync(IReadOnlyCollection<ProjectNode> projects, CancellationToken cancellationToken) =>
        PrimaryOverlay.BuildTransientBaselineAsync(projects, cancellationToken);

    /// <summary>
    ///     Drops transient caches across every worktree overlay, requests large-object-heap compaction, and runs
    ///     blocking compacting Gen2 garbage collection to immediately return unused managed heap back to the OS.
    /// </summary>
    public void YieldMemory(bool clearSessionViews = true, bool dropCompiledBaseline = true)
    {
        foreach (var overlay in Worktrees)
            overlay.TrimTransientCaches(clearSessionViews, dropCompiledBaseline);

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>
    ///     Sheds optional resident views across all worktrees under their writer locks and then runs
    ///     <see cref="YieldMemory"/> to compact heaps back to the OS (for <c>fuse slim</c> and pressure relief).
    /// </summary>
    public async Task YieldMemoryAsync(bool shedHeadCompilations = true, bool shedIdleConeProjects = true, CancellationToken cancellationToken = default)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var overlay in Worktrees)
            {
                await overlay.ClearSessionViewsAsync(cancellationToken).ConfigureAwait(false);
                if (shedHeadCompilations)
                    await overlay.ClearHeadCompilationsAsync(cancellationToken).ConfigureAwait(false);
                if (shedIdleConeProjects)
                    await overlay.ClearIdleConeProjectsAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writerGate.Release();
        }

        YieldMemory(clearSessionViews: true, dropCompiledBaseline: true);
    }

    /// <summary>
    ///     Drops the cheaply rebuilt caches of every overlay of this workspace, the shared HEAD texts and the
    ///     metadata references no live project holds, so an idle engine returns that memory; the views and their
    ///     compilations stay warm for the next request.
    /// </summary>
    public void ReleaseIdle()
    {
        foreach (var overlay in Worktrees)
            overlay.ReleaseIdle();
    }

    /// <summary>Releases every live workspace's cheaply rebuilt caches, so an idle engine returns that memory.</summary>
    public static void ReleaseIdleAll()
    {
        List<RepoWorkspace> targets;
        lock (_liveLock)
        {
            targets = [];
            for (var i = _live.Count - 1; i >= 0; i--)
            {
                if (_live[i].TryGetTarget(out var target))
                    targets.Add(target);
                else
                    _live.RemoveAt(i);
            }
        }

        foreach (var target in targets)
            target.ReleaseIdle();
    }

    /// <inheritdoc cref="SolutionViews.HeadText"/>
    public SourceText? HeadText(RepoPath path) => PrimaryOverlay.HeadText(path);

    /// <inheritdoc cref="SolutionViews.CurrentWithHeadContentAsync(IEnumerable{RepoPath}, CancellationToken)"/>
    public Task<Solution> CurrentWithHeadContentAsync(IEnumerable<RepoPath> paths, CancellationToken cancellationToken) =>
        PrimaryOverlay.CurrentWithHeadContentAsync(paths, cancellationToken);

    /// <summary>
    ///     <paramref name="generation"/>'s current view with each of <paramref name="paths"/> at its HEAD content, for a
    ///     reader that pinned that generation. Neither published view changes.
    /// </summary>
    public Task<Solution> CurrentWithHeadContentAsync(Generation generation, IEnumerable<RepoPath> paths, CancellationToken cancellationToken) =>
        PrimaryOverlay.CurrentWithHeadContentAsync(generation, paths, cancellationToken);

    /// <summary>The running and the queued pathless sync of one confirmation kind: waiters share the running sync, and the first waiter starts the queued one. Either is null when no round of its kind runs.</summary>
    private sealed class PathlessCoalescer
    {
        public Task<Generation>? Active;

        public Task<Generation>? Next;
    }

    /// <summary>
    ///     The running and the queued known-path sync of one confirmation kind, with the paths callers accumulate
    ///     into the queued round. Either task is null when no round of its kind runs, and the paths are null
    ///     exactly when the queued task is.
    /// </summary>
    private sealed class KnownCoalescer
    {
        public Task<Generation>? Active;

        public Task<Generation>? Next;

        public HashSet<RepoPath>? NextPaths;
    }

    private sealed class WriterHold : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private int _disposed;

        public WriterHold(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _gate.Release();
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        PrimaryOverlay.Dispose();
        foreach (var overlay in _overlays.Values)
            overlay.Dispose();
        _overlays.Clear();
        _registerLock.Dispose();
        _writerGate.Dispose();
        _lifetime.Dispose();
        lock (_liveLock)
        {
            for (var i = _live.Count - 1; i >= 0; i--)
            {
                if (!_live[i].TryGetTarget(out var target) || ReferenceEquals(target, this))
                    _live.RemoveAt(i);
            }
        }
    }
}
