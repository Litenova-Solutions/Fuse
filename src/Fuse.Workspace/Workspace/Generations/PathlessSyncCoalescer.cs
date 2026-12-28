namespace Fuse.Workspace.Generations;

/// <summary>
///     Coalesces pathless syncs, one pair of slots per confirmation kind: waiters share the running sync, and the
///     first waiter that arrives while it runs starts one queued round, so a batch of syncs that starts together
///     runs at most two rounds. Rounds run on the workspace lifetime token, never a waiter's, so one waiter giving
///     up does not cancel the sync the others wait for, and disposing the workspace stops it.
/// </summary>
internal sealed class PathlessSyncCoalescer
{
    private readonly WorktreeOverlay _primary;
    private readonly SemaphoreSlim _writerGate;
    private readonly CancellationToken _lifetimeToken;
    private readonly Lock _coalesceLock = new();
    private readonly PathlessCoalescer _plain = new();
    private readonly PathlessCoalescer _confirming = new();
    private long _rounds;

    public PathlessSyncCoalescer(WorktreeOverlay primary, SemaphoreSlim writerGate, CancellationToken lifetimeToken)
    {
        _primary = primary;
        _writerGate = writerGate;
        _lifetimeToken = lifetimeToken;
    }

    /// <summary>How many pathless sync rounds ran, for a test that sends concurrent pathless syncs.</summary>
    internal long SyncRounds => Interlocked.Read(ref _rounds);

    internal Task<Generation> SyncAndPinAsync(bool confirmWithDisk, CancellationToken cancellationToken)
    {
        var slot = confirmWithDisk ? _confirming : _plain;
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
                    _ = RunQueuedAsync(active, queued, confirmWithDisk);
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
                _ = RunAndCompleteAsync(current, slot, confirmWithDisk);
            }
        }

        return WaitSharedAsync(shared, cancellationToken);
    }

    private async Task RunQueuedAsync(Task<Generation> previous, TaskCompletionSource<Generation> completion, bool confirmWithDisk)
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

            await _writerGate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _rounds);
                var generation = await _primary.SyncAndPinAsync([], _lifetimeToken, confirmWithDisk).ConfigureAwait(false);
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

    private async Task RunAndCompleteAsync(TaskCompletionSource<Generation> completion, PathlessCoalescer slot, bool confirmWithDisk)
    {
        // The shared round starts on the thread pool instead of running with the caller: every caller that
        // arrives while this round runs shares it, and the first waiter that arrives while it runs starts one
        // queued round, so a batch of syncs that starts together runs at most two rounds. The round runs on the
        // workspace lifetime, not any waiter's token: one waiter giving up does not cancel the sync the others wait
        // for, and disposing the workspace stops it.
        await Task.Yield();
        try
        {
            await _writerGate.WaitAsync(_lifetimeToken).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _rounds);
                var generation = await _primary.SyncAndPinAsync([], _lifetimeToken, confirmWithDisk).ConfigureAwait(false);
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

    private async Task<Generation> WaitSharedAsync(Task<Generation> shared, CancellationToken cancellationToken)
    {
        return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The running and the queued pathless sync of one confirmation kind: waiters share the running sync, and the first waiter starts the queued one. Either is null when no round of its kind runs.</summary>
    private sealed class PathlessCoalescer
    {
        public Task<Generation>? Active;

        public Task<Generation>? Next;
    }
}
