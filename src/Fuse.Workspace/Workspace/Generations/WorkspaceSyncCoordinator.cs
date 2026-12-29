using Fuse.Paths;
namespace Fuse.Workspace.Generations;

/// <summary>
///     Runs the primary overlay's writer rounds under one writer gate, and coalesces concurrent sync-and-pin
///     rounds through <see cref="KnownPathSyncCoalescer"/> and <see cref="PathlessSyncCoalescer"/>. A status
///     answer tries the gate for a timeout instead of waiting behind a writer round.
/// </summary>
internal sealed class WorkspaceSyncCoordinator : IDisposable
{
    /// <summary>
    ///     Mirrors the overlay writer every writer round holds: a status answer tries this gate for 100 ms instead of
    ///     waiting on the writer. Every method that holds the overlay writer takes this gate first, in the same
    ///     order, so a held gate means a sync, load, patch, rebuild or shed holds the writer.
    /// </summary>
    private readonly SemaphoreSlim _writerGate = new(1, 1);

    private readonly WorktreeOverlay _primary;
    private readonly KnownPathSyncCoalescer _known;
    private readonly PathlessSyncCoalescer _pathless;

    public WorkspaceSyncCoordinator(WorktreeOverlay primary, CancellationToken lifetimeToken)
    {
        _primary = primary;
        _known = new KnownPathSyncCoalescer(primary, _writerGate, lifetimeToken);
        _pathless = new PathlessSyncCoalescer(primary, _writerGate, lifetimeToken);
    }

    /// <summary>How many pathless sync rounds ran, for a test that sends concurrent pathless syncs.</summary>
    internal long PathlessSyncRounds => _pathless.SyncRounds;

    /// <summary>How many known-path sync rounds ran, for a test that sends concurrent known-path syncs.</summary>
    internal long KnownSyncRounds => _known.SyncRounds;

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
            return _known.SyncAndPinAsync(known, confirmWithDisk, cancellationToken);
        return _pathless.SyncAndPinAsync(confirmWithDisk, cancellationToken);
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
            await _primary.SyncAsync([], cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Runs <paramref name="action"/> holding the writer gate, releasing it when the action completes.</summary>
    internal async Task RunUnderWriterGateAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>Runs <paramref name="action"/> holding the writer gate, releasing it when the action completes.</summary>
    internal async Task<T> RunUnderWriterGateAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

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

    public void Dispose()
    {
        _writerGate.Dispose();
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
}
