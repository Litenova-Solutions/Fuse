using Fuse.Paths;
namespace Fuse.Workspace.Generations;

/// <summary>
///     Coalesces syncs that name known paths, one pair of slots per confirmation kind: while a round of a kind is
///     active, a caller adds its paths to the one queued round and shares that round's generation, so the queued
///     round confirms every accumulated file on disk instead of each caller running its own writer round. Rounds
///     run on the workspace lifetime token, never a waiter's, so one waiter giving up does not cancel the sync the
///     others wait for, and disposing the workspace stops it.
/// </summary>
internal sealed class KnownPathSyncCoalescer
{
    private readonly WorktreeOverlay _primary;
    private readonly SemaphoreSlim _writerGate;
    private readonly CancellationToken _lifetimeToken;
    private readonly Lock _coalesceLock = new();
    private readonly KnownCoalescer _plain = new();
    private readonly KnownCoalescer _confirming = new();
    private long _rounds;

    public KnownPathSyncCoalescer(WorktreeOverlay primary, SemaphoreSlim writerGate, CancellationToken lifetimeToken)
    {
        _primary = primary;
        _writerGate = writerGate;
        _lifetimeToken = lifetimeToken;
    }

    /// <summary>How many known-path sync rounds ran, for a test that sends concurrent known-path syncs.</summary>
    internal long SyncRounds => Interlocked.Read(ref _rounds);

    /// <summary>
    ///     Syncs with known paths through the coalescer of its confirmation kind. The first caller runs its paths
    ///     as the active round. A caller that arrives while a round of its kind is active adds its paths to the
    ///     one queued round under <see cref="_coalesceLock"/> and awaits that round, instead of running its own
    ///     serial writer round. Registration is synchronous, so a batch of callers launched together registers
    ///     before any round runs and runs at most two rounds.
    /// </summary>
    internal Task<Generation> SyncAndPinAsync(IReadOnlyCollection<RepoPath> known, bool confirmWithDisk, CancellationToken cancellationToken)
    {
        var slot = confirmWithDisk ? _confirming : _plain;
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
                    _ = RunQueuedAsync(active, queued, paths, confirmWithDisk);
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
                _ = RunQueuedAsync(running, queued, paths, confirmWithDisk);
            }
            else
            {
                var current = new TaskCompletionSource<Generation>(TaskCreationOptions.RunContinuationsAsynchronously);
                slot.Active = current.Task;
                slot.Next = null;
                slot.NextPaths = null;
                shared = current.Task;
                _ = RunAndCompleteAsync(current, slot, [.. known], confirmWithDisk);
            }
        }

        return WaitSharedAsync(shared, cancellationToken);
    }

    private async Task RunAndCompleteAsync(TaskCompletionSource<Generation> completion, KnownCoalescer slot, IReadOnlyCollection<RepoPath> known, bool confirmWithDisk)
    {
        // The active round starts on the thread pool instead of running with the caller, so every caller that
        // arrives while it runs accumulates into the queued round. The round runs on the workspace lifetime, not
        // any waiter's token: one waiter giving up does not cancel the sync the others wait for, and disposing
        // the workspace stops it.
        await Task.Yield();
        try
        {
            await _writerGate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _rounds);
                var generation = await _primary.SyncAndPinAsync(known, _lifetimeToken, confirmWithDisk).ConfigureAwait(false);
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

    private async Task RunQueuedAsync(Task<Generation> previous, TaskCompletionSource<Generation> completion, HashSet<RepoPath> accumulated, bool confirmWithDisk)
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

            await _writerGate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            try
            {
                // The active round promoted this round before its waiters woke, so no caller adds to the
                // accumulated paths any more. Snapshot them under the lock for the round that runs them.
                HashSet<RepoPath> known;
                lock (_coalesceLock)
                    known = [.. accumulated];
                Interlocked.Increment(ref _rounds);
                var generation = await _primary.SyncAndPinAsync(known, _lifetimeToken, confirmWithDisk).ConfigureAwait(false);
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

    private async Task<Generation> WaitSharedAsync(Task<Generation> shared, CancellationToken cancellationToken)
    {
        return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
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
}
