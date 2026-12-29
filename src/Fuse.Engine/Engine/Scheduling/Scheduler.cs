using System.Diagnostics;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
namespace Fuse.Engine.Scheduling;

/// <summary>
///     Admits requests to a bounded pool of readers instead of one request lock: as many readers as the machine
///     has cores minus one for the writer, ordered by lane. Interactive IDE reads and hooks run before agent commands and MCP calls,
///     which run before background work. Each lane waits in its own linked queue, so enqueue, dequeue and
///     cancellation removal take constant time. At most <see cref="InteractiveBurstCap"/> interactive grants run
///     in a row while a command waits, agent grants rotate fairly across the sessions that wait, and heavy
///     requests (judge, refactor and partition) hold at most half the readers. A request that will not start
///     before its wait ends is refused at once with its queue position and an estimate; an identical check
///     already in flight is shared instead of started again.
/// </summary>
/// <remarks>
///     Status, ping and session registration never enter this queue: status reads the newest generation and a
///     registration is a write <see cref="Fuse.Check.Sessions.SessionEdits"/> applies under its own lock. The writer in
///     <see cref="Fuse.Workspace.Generations.RepoWorkspace"/> still serializes sync and load, so readers pin a generation and
///     bind in parallel while the next sync publishes the generation after it.
/// </remarks>
internal sealed class Scheduler : IDisposable
{
    /// <summary>How many recent durations of one lane the median is taken from.</summary>
    private const int MedianWindow = 20;

    /// <summary>How many interactive grants may run in a row while a command waiter waits before a command grant runs.</summary>
    internal const int InteractiveBurstCap = 4;

    /// <summary>The median an estimate uses for a lane that has finished nothing yet, until real durations replace it.</summary>
    private static readonly Dictionary<SchedulerLane, long> ColdStartMedians = new()
    {
        [SchedulerLane.Interactive] = 250,
        [SchedulerLane.Agent] = 1000,
        [SchedulerLane.Background] = 2000,
    };

    private readonly Lock _lock = new();
    private readonly LinkedList<Waiter> _interactiveWaiters = [];
    private readonly LinkedList<Waiter> _backgroundWaiters = [];
    private readonly Dictionary<string, AgentBucket> _agentBuckets = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _agentSessionOrder = [];
    private readonly HashSet<SchedulerLease> _runningHeavyLeases = [];
    private readonly List<SchedulerLease> _running = [];
    private LinkedListNode<string>? _agentCursor;
    private int _queuedCount;
    private int _queuedAgent;
    private int _runningInteractive;
    private int _runningAgent;
    private int _runningBackground;
    private int _runningHeavy;
    private int _interactiveBurst;
    private readonly Dictionary<SchedulerLane, List<long>> _durations = new()
    {
        [SchedulerLane.Interactive] = [],
        [SchedulerLane.Agent] = [],
        [SchedulerLane.Background] = [],
    };
    private readonly Dictionary<string, Shared> _inflight = new(StringComparer.Ordinal);
    private CancellationTokenSource _background = new();
    private long _backgroundGeneration = -1;
    private bool _disposed;

    public Scheduler(int readerCount)
    {
        ReaderCount = Math.Max(1, readerCount);
    }

    /// <summary>The reader pool: one reader per core, minus one for the writer. At least one reader always runs.</summary>
    public static int DefaultReaderCount => Math.Max(1, Environment.ProcessorCount - 1);

    /// <summary>How many readers the pool holds.</summary>
    public int ReaderCount { get; }

    /// <summary>How many requests wait in the queue.</summary>
    public int QueuedCount
    {
        get
        {
            lock (_lock)
                return _queuedCount;
        }
    }

    /// <summary>How many heavy requests may hold readers at once: half the pool, at least one, so a heavy-only pool still runs.</summary>
    internal int HeavyLimit => Math.Max(1, ReaderCount / 2);

    /// <summary>How many requests wait in <paramref name="lane"/> now.</summary>
    /// <param name="lane">The lane to count.</param>
    internal int QueuedCountFor(SchedulerLane lane)
    {
        lock (_lock)
        {
            return lane switch
            {
                SchedulerLane.Interactive => _interactiveWaiters.Count,
                SchedulerLane.Background => _backgroundWaiters.Count,
                _ => _queuedAgent,
            };
        }
    }

    /// <summary>How many readers hold a request.</summary>
    public int RunningCount
    {
        get
        {
            lock (_lock)
                return _running.Count;
        }
    }

    /// <summary>
    ///     Adaptive inner degree of parallelism for a running reader: divides logical cores across active readers so
    ///     many concurrent checks do not oversubscribe the thread pool with nested <c>Parallel.ForEachAsync</c> loops.
    /// </summary>
    public int InnerParallelism => Math.Max(1, Environment.ProcessorCount / Math.Max(1, RunningCount));

    /// <summary>What holds a reader, or null when no reader runs. A status answer names it without waiting for it.</summary>
    public string? CurrentHolder
    {
        get
        {
            lock (_lock)
                return _running.Count == 0 ? null : _running[0].Holder;
        }
    }

    /// <summary>
    ///     The lane a request waits in: an inline post-edit check, a stopping check and an IDE navigation read
    ///     on a pinned generation are interactive, and every other request the router queues is an agent
    ///     command. Background work names its lane itself.
    /// </summary>
    public static SchedulerLane LaneFor(EngineRequest request) => request switch
    {
        EngineRequest.CheckFiles { LeaveOutCompilationWide: true } => SchedulerLane.Interactive,
        EngineRequest.CheckChanges { Mode: SessionCheckMode.Stop } => SchedulerLane.Interactive,
        EngineRequest.Outline or EngineRequest.SymbolRefs or EngineRequest.Find or EngineRequest.SymbolPath => SchedulerLane.Interactive,
        EngineRequest.LspSyncDocument
            or EngineRequest.LspLocations
            or EngineRequest.LspHover
            or EngineRequest.LspDocumentSymbol
            or EngineRequest.LspWorkspaceSymbol
            or EngineRequest.LspSemanticTokens
            or EngineRequest.LspInlayHints
            or EngineRequest.LspCodeLens
            or EngineRequest.LspCallHierarchy
            or EngineRequest.LspRename
            or EngineRequest.LspCodeAction => SchedulerLane.Interactive,
        _ => SchedulerLane.Agent,
    };

    /// <summary>True when <paramref name="request"/> is a heavy operation: a judge, a refactor plan or a partition.</summary>
    /// <param name="request">The request to classify.</param>
    public static bool IsHeavy(EngineRequest request) =>
        request is EngineRequest.Judge or EngineRequest.PlanRefactor or EngineRequest.Partition;

    /// <summary>True when a holder named by its request kind is a heavy operation, for callers that pass no explicit heavy flag.</summary>
    /// <param name="holder">What the waiter will hold the reader as.</param>
    internal static bool IsHeavyHolder(string holder) => holder is "Judge" or "PlanRefactor" or "Partition";

    /// <summary>
    ///     The recent median duration of <paramref name="lane"/> in milliseconds, or its cold-start seed when the
    ///     lane has finished nothing yet.
    /// </summary>
    public long MedianMsFor(SchedulerLane lane)
    {
        lock (_lock)
            return MedianLocked(lane);
    }

    /// <summary>Records one finished duration of <paramref name="lane"/>, keeping only the recent window the median reads.</summary>
    public void RecordDuration(SchedulerLane lane, TimeSpan duration)
    {
        lock (_lock)
            RecordLocked(lane, Math.Max(0, (long)Math.Round(duration.TotalMilliseconds)));
    }

    /// <summary>
    ///     The queue position a request of <paramref name="lane"/> would take now, and the wait that position
    ///     implies at the lane's effective concurrency. Position 0 means a reader takes it at once. The estimate
    ///     is recomputed from the queues and running counts on every call, so it follows every grant, release and
    ///     recorded duration while a request ages in the queue.
    /// </summary>
    public (int Position, long EstimatedWaitMs) EstimateFor(SchedulerLane lane)
    {
        lock (_lock)
            return EstimateLocked(lane, "", false);
    }

    /// <summary>
    ///     Waits for a reader in <paramref name="lane"/> and holds it under <paramref name="holder"/>. The wait and
    ///     the analyzer budget start when this returns, not when the request arrived.
    /// </summary>
    /// <param name="lane">The lane the request waits in.</param>
    /// <param name="holder">What is about to hold the reader, as the next waiter's phase line names it.</param>
    /// <param name="waitMs">How long the caller waits for the answer, or 0 when it named none; a request that will not start before it ends is refused.</param>
    /// <param name="cancellationToken">Stops waiting; the reader is then not held.</param>
    /// <param name="session">The session the request belongs to, for round-robin fairness in the agent lane, or null when it carries none.</param>
    /// <param name="heavy">Whether the request is a heavy operation subject to the heavy cap, or null to read it from <paramref name="holder"/>.</param>
    /// <exception cref="SchedulerBusyException">The requests ahead, at the lane's recent median, will not start this request before its wait ends.</exception>
    public async Task<SchedulerLease> EnterAsync(SchedulerLane lane, string holder, long waitMs, CancellationToken cancellationToken, string? session = null, bool? heavy = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sessionKey = string.IsNullOrEmpty(session) ? "" : session;
        var isHeavy = heavy ?? IsHeavyHolder(holder);
        var waiter = new Waiter(lane, holder, sessionKey, isHeavy, Stopwatch.GetTimestamp());
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var (position, estimate) = EstimateLocked(lane, sessionKey, isHeavy);
            // A seeded cold-start median informs the estimate but never refuses on its own: only a lane with a
            // real recorded duration may refuse, so the first requests on a cold engine queue instead.
            if (waitMs > 0 && position > 0 && estimate > waitMs && _durations[lane].Count > 0)
                throw new SchedulerBusyException(position, estimate);
            EnqueueLocked(waiter);
            GrantLocked();
            if (waiter.Completion.Task.IsCompletedSuccessfully)
                return waiter.Completion.Task.Result;
        }

        try
        {
            return await waiter.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock)
            {
                if (waiter.Completion.Task.IsCompletedSuccessfully)
                    return waiter.Completion.Task.Result;
                RemoveWaiterLocked(waiter);
            }

            throw;
        }
    }

    /// <summary>
    ///     Runs <paramref name="work"/> once for <paramref name="key"/> and shares its answer with every waiter
    ///     whose key matches while it runs. One waiter giving up does not cancel the work the others wait for:
    ///     the shared work is cancelled only when its last waiter leaves before it finishes.
    /// </summary>
    /// <param name="key">The content key: scope, session, analyzer mode and generation content hash, as the router builds it.</param>
    /// <param name="work">The one computation, which runs with a token cancelled when no waiter waits for it.</param>
    /// <param name="cancellationToken">This waiter's own cancellation; it ends only this wait.</param>
    public async Task<EngineResponse> RunCoalescedAsync(string key, Func<CancellationToken, Task<EngineResponse>> work, CancellationToken cancellationToken)
    {
        Shared shared;
        var created = false;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A check its last waiter gave up on, or whose work already ended in a cancellation or a failure, is
            // not joined: a waiter that arrives after the giving up starts the work again instead of inheriting
            // the cancellation the work it never waited for is about to answer with.
            if (!_inflight.TryGetValue(key, out var existing) || existing.Abandoned
                || existing.Source.IsCancellationRequested
                || existing.Completion.Task.IsCanceled || existing.Completion.Task.IsFaulted)
            {
                existing = new Shared(key);
                _inflight[key] = existing;
                created = true;
            }

            existing.Waiters++;
            shared = existing;
        }

        if (created)
            shared.Runner = RunSharedAsync(shared, work);
        try
        {
            return await shared.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            var cancel = false;
            lock (_lock)
            {
                shared.Waiters--;
                if (shared.Waiters == 0 && !shared.Completion.Task.IsCompleted)
                {
                    // Retired under the lock, so a waiter that arrives before the cancellation lands starts
                    // the work again (above) instead of joining this check.
                    shared.Abandoned = true;
                    if (_inflight.TryGetValue(key, out var registered) && ReferenceEquals(registered, shared))
                        _inflight.Remove(key);
                    cancel = true;
                }

                if (shared.Completion.Task.IsCompleted && _inflight.TryGetValue(key, out var current) && ReferenceEquals(current, shared))
                    _inflight.Remove(key);
            }

            if (cancel)
                await shared.Source.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The token background work of the newest generation runs with, cancelled when a newer generation is published.</summary>
    public CancellationToken BackgroundToken
    {
        get
        {
            lock (_lock)
                return _background.Token;
        }
    }

    /// <summary>
    ///     Publishes <paramref name="generation"/> for background work: the token of every older generation is
    ///     cancelled, so background work on a stale generation stops and work on the newest runs.
    /// </summary>
    public void PublishGeneration(long generation)
    {
        CancellationTokenSource? older = null;
        lock (_lock)
        {
            if (generation <= _backgroundGeneration)
                return;
            _backgroundGeneration = generation;
            older = _background;
            _background = new CancellationTokenSource();
        }

        older.Cancel();
        older.Dispose();
    }

    /// <summary>Releases one reader, records its duration for its lane's median, and admits the next waiter.</summary>
    internal void Release(SchedulerLease lease)
    {
        lock (_lock)
        {
            _running.Remove(lease);
            switch (lease.Lane)
            {
                case SchedulerLane.Interactive:
                    _runningInteractive--;
                    break;
                case SchedulerLane.Background:
                    _runningBackground--;
                    break;
                default:
                    _runningAgent--;
                    break;
            }

            if (_runningHeavyLeases.Remove(lease))
                _runningHeavy--;
            RecordLocked(lease.Lane, Math.Max(0, (Stopwatch.GetTimestamp() - lease.DequeuedAt) * 1000 / Stopwatch.Frequency));
            if (!_disposed)
                GrantLocked(lease.Holder);
        }
    }

    public void Dispose()
    {
        List<Waiter> waiting;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            waiting = [.. _interactiveWaiters, .. _backgroundWaiters];
            foreach (var bucket in _agentBuckets.Values)
                waiting.AddRange(bucket.Waiters);
            _interactiveWaiters.Clear();
            _backgroundWaiters.Clear();
            _agentBuckets.Clear();
            _agentSessionOrder.Clear();
            _agentCursor = null;
            _queuedCount = 0;
            _queuedAgent = 0;
            _interactiveBurst = 0;
        }

        foreach (var waiter in waiting)
        {
            waiter.Node = null;
            waiter.Completion.TrySetCanceled();
        }

        _background.Cancel();
        _background.Dispose();
    }

    private async Task RunSharedAsync(Shared shared, Func<CancellationToken, Task<EngineResponse>> work)
    {
        try
        {
            var result = await work(shared.Source.Token).ConfigureAwait(false);
            shared.Completion.TrySetResult(result);
        }
        catch (Exception e)
        {
            shared.Completion.TrySetException(e);
        }
        finally
        {
            lock (_lock)
            {
                if (_inflight.TryGetValue(shared.Key, out var current) && ReferenceEquals(current, shared))
                    _inflight.Remove(shared.Key);
            }
        }
    }

    /// <summary>Appends <paramref name="waiter"/> to its lane queue: the tail for interactive and background, its session bucket for commands.</summary>
    /// <param name="waiter">The waiter to queue.</param>
    private void EnqueueLocked(Waiter waiter)
    {
        _queuedCount++;
        switch (waiter.Lane)
        {
            case SchedulerLane.Interactive:
                waiter.Node = _interactiveWaiters.AddLast(waiter);
                break;
            case SchedulerLane.Background:
                waiter.Node = _backgroundWaiters.AddLast(waiter);
                break;
            default:
                if (!_agentBuckets.TryGetValue(waiter.Session, out var bucket))
                {
                    bucket = new AgentBucket(_agentSessionOrder.AddLast(waiter.Session));
                    _agentBuckets[waiter.Session] = bucket;
                }

                waiter.Node = bucket.Waiters.AddLast(waiter);
                _queuedAgent++;
                break;
        }
    }

    /// <summary>Removes a cancelled <paramref name="waiter"/> from its queue in constant time; a waiter already granted is left alone.</summary>
    /// <param name="waiter">The waiter to remove.</param>
    private void RemoveWaiterLocked(Waiter waiter)
    {
        var node = waiter.Node;
        if (node?.List is null)
            return;
        waiter.Node = null;
        _queuedCount--;
        switch (waiter.Lane)
        {
            case SchedulerLane.Interactive:
                _interactiveWaiters.Remove(node);
                break;
            case SchedulerLane.Background:
                _backgroundWaiters.Remove(node);
                break;
            default:
                _queuedAgent--;
                var bucket = _agentBuckets[waiter.Session];
                bucket.Waiters.Remove(node);
                if (bucket.Waiters.Count == 0)
                    RemoveAgentBucketLocked(waiter.Session, bucket);
                break;
        }
    }

    /// <summary>Removes an empty command bucket and its session from the rotation. When the cursor pointed at this session it moves to the one before it, so the next peek, which starts after the cursor, takes the session that followed this one.</summary>
    /// <param name="session">The session whose bucket emptied.</param>
    /// <param name="bucket">The empty bucket.</param>
    private void RemoveAgentBucketLocked(string session, AgentBucket bucket)
    {
        if (ReferenceEquals(_agentCursor, bucket.OrderNode))
            _agentCursor = bucket.OrderNode.Previous;
        _agentSessionOrder.Remove(bucket.OrderNode);
        _agentBuckets.Remove(session);
    }

    /// <summary>
    ///     The next command waiter in round-robin session order: the session after the one served last, wrapping
    ///     around, skipping a session whose head is heavy while the heavy cap is full. Null when no session waits
    ///     or every waiting head is heavy-blocked.
    /// </summary>
    private Waiter? PeekAgentLocked()
    {
        if (_agentBuckets.Count == 0)
            return null;
        var node = _agentCursor?.Next ?? _agentSessionOrder.First;
        for (var i = 0; i < _agentSessionOrder.Count; i++)
        {
            var head = _agentBuckets[node!.Value].Waiters.First!.Value;
            if (!head.Heavy || _runningHeavy < HeavyLimit)
                return head;
            node = node.Next ?? _agentSessionOrder.First;
        }

        return null;
    }

    /// <summary>
    ///     Admits waiters while a reader is free: interactive first, but at most <see cref="InteractiveBurstCap"/>
    ///     interactive grants in a row while an eligible command waits, then the next command in round-robin
    ///     session order, then background. The waiter a release admits names what held a reader while it waited:
    ///     the longest-running reader still running, or, when that release emptied the pool, the holder it
    ///     released, whose reader is the one the waiter waited for.
    /// </summary>
    /// <param name="releasedHolder">What the release that admits the next waiter held, or null when a new arrival admits it.</param>
    private void GrantLocked(string? releasedHolder = null)
    {
        while (_running.Count < ReaderCount && _queuedCount > 0)
        {
            // One reader stays free for interactive requests, so an agent's post-edit or stop never waits behind long
            // command checks and test plans; background work takes at most one reader, and heavy work at most the
            // heavy cap even while readers stand free for lighter commands.
            var nonInteractive = _runningAgent + _runningBackground;
            var agentLimit = Math.Max(1, ReaderCount - 1);
            var agentCandidate = nonInteractive < agentLimit ? PeekAgentLocked() : null;
            var interactiveCandidate = _interactiveWaiters.First?.Value;
            Waiter? next;
            if (interactiveCandidate is not null && agentCandidate is not null && _interactiveBurst >= InteractiveBurstCap)
                next = agentCandidate;
            else if (interactiveCandidate is not null)
                next = interactiveCandidate;
            else if (agentCandidate is not null)
                next = agentCandidate;
            else if (nonInteractive < agentLimit && _runningBackground == 0)
                next = _backgroundWaiters.First?.Value;
            else
                next = null;
            if (next is null)
                break;

            DequeueLocked(next);
            if (next.Lane == SchedulerLane.Interactive)
            {
                _interactiveBurst++;
                if (_interactiveWaiters.Count == 0)
                    _interactiveBurst = 0;
            }
            else if (next.Lane == SchedulerLane.Agent)
            {
                _interactiveBurst = 0;
            }

            var now = Stopwatch.GetTimestamp();
            var longest = _running.Count == 0 ? null : _running.MaxBy(r => now - r.DequeuedAt);
            var gateHolder = longest is { } running ? running.Holder : releasedHolder;
            releasedHolder = null;
            var lease = new SchedulerLease(this, next.Lane, next.Holder, TimeSpan.FromTicks((now - next.Since) * TimeSpan.TicksPerSecond / Stopwatch.Frequency), gateHolder, now);
            _running.Add(lease);
            switch (next.Lane)
            {
                case SchedulerLane.Interactive:
                    _runningInteractive++;
                    break;
                case SchedulerLane.Background:
                    _runningBackground++;
                    break;
                default:
                    _runningAgent++;
                    break;
            }

            if (next.Heavy)
            {
                _runningHeavyLeases.Add(lease);
                _runningHeavy++;
            }

            next.Completion.TrySetResult(lease);
        }
    }

    /// <summary>Removes a granted <paramref name="waiter"/> from its queue and counts, advancing the command cursor past its session.</summary>
    /// <param name="waiter">The waiter a reader takes.</param>
    private void DequeueLocked(Waiter waiter)
    {
        var node = waiter.Node!;
        waiter.Node = null;
        _queuedCount--;
        switch (waiter.Lane)
        {
            case SchedulerLane.Interactive:
                _interactiveWaiters.Remove(node);
                break;
            case SchedulerLane.Background:
                _backgroundWaiters.Remove(node);
                break;
            default:
                _queuedAgent--;
                var bucket = _agentBuckets[waiter.Session];
                bucket.Waiters.Remove(node);
                _agentCursor = bucket.OrderNode;
                if (bucket.Waiters.Count == 0)
                    RemoveAgentBucketLocked(waiter.Session, bucket);
                break;
        }
    }

    /// <summary>
    ///     The position a new waiter of <paramref name="lane"/> for <paramref name="session"/> would take and its
    ///     wait at that lane's effective concurrency: the whole pool for interactive, the pool minus the reserved
    ///     reader (and the heavy cap for heavy work) for command, and one for background. Position 0 only when a
    ///     reader and the lane's cap would take it at once, so a capped lane reports a wait even while readers
    ///     stand free for other lanes.
    /// </summary>
    /// <param name="lane">The lane to estimate for.</param>
    /// <param name="session">The session a new command waiter would carry, or empty for an unspecified one.</param>
    /// <param name="heavy">Whether the new waiter is heavy.</param>
    private (int Position, long EstimatedWaitMs) EstimateLocked(SchedulerLane lane, string session, bool heavy)
    {
        var agentLimit = Math.Max(1, ReaderCount - 1);
        var nonInteractive = _runningAgent + _runningBackground;
        var effectiveConcurrency = lane switch
        {
            SchedulerLane.Interactive => ReaderCount,
            SchedulerLane.Background => 1,
            _ => heavy ? Math.Min(agentLimit, HeavyLimit) : agentLimit,
        };
        var ahead = lane switch
        {
            SchedulerLane.Interactive => _interactiveWaiters.Count,
            SchedulerLane.Background => _queuedCount,
            _ => AgentAheadLocked(session),
        };
        var canTakeNow = ahead == 0 && _running.Count < ReaderCount && lane switch
        {
            SchedulerLane.Interactive => true,
            SchedulerLane.Background => _runningBackground == 0 && nonInteractive < agentLimit,
            _ => nonInteractive < agentLimit && (!heavy || _runningHeavy < HeavyLimit),
        };
        if (canTakeNow)
            return (0, 0);
        var position = ahead + 1;
        var median = MedianLocked(lane);
        var rounds = (position + effectiveConcurrency - 1) / effectiveConcurrency;
        return (position, rounds * median);
    }

    /// <summary>
    ///     How many grants run before a new command waiter of <paramref name="session"/>: the interactive grants
    ///     the burst cap still allows ahead of it, then one round-robin grant per session ahead of it in the
    ///     rotation plus the waiters queued ahead of it in its own session. An unspecified session counts every
    ///     queued command.
    /// </summary>
    /// <param name="session">The session a new command waiter would carry, or empty for an unspecified one.</param>
    private int AgentAheadLocked(string session)
    {
        var allowance = Math.Clamp(InteractiveBurstCap - _interactiveBurst, 0, InteractiveBurstCap);
        var ahead = Math.Min(_interactiveWaiters.Count, allowance);
        if (_agentBuckets.Count == 0)
            return ahead;
        if (session.Length == 0)
            return ahead + _queuedAgent;
        if (!_agentBuckets.TryGetValue(session, out var own))
            return ahead + _agentSessionOrder.Count;
        ahead += own.Waiters.Count;
        var node = _agentCursor?.Next ?? _agentSessionOrder.First;
        while (node is not null && node != own.OrderNode)
        {
            ahead++;
            node = node.Next;
        }

        return ahead;
    }

    private long MedianLocked(SchedulerLane lane)
    {
        var values = _durations[lane];
        if (values.Count == 0)
            return ColdStartMedians[lane];
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    private void RecordLocked(SchedulerLane lane, long ms)
    {
        var values = _durations[lane];
        values.Add(ms);
        if (values.Count > MedianWindow)
            values.RemoveRange(0, values.Count - MedianWindow);
    }

    /// <summary>One session bucket of the agent lane: its waiting requests in arrival order and its place in the rotation.</summary>
    private sealed class AgentBucket
    {
        public AgentBucket(LinkedListNode<string> orderNode)
        {
            OrderNode = orderNode;
        }

        /// <summary>The bucket's requests in arrival order.</summary>
        public LinkedList<Waiter> Waiters { get; } = [];

        /// <summary>The bucket's session in the rotation order.</summary>
        public LinkedListNode<string> OrderNode { get; }
    }

    /// <summary>
    ///     One request waiting for a reader: its lane, what it will hold the reader as, its session, whether it is
    ///     heavy and when it arrived. Its queue node makes cancellation removal constant time.
    /// </summary>
    private sealed class Waiter
    {
        private readonly SchedulerLane _lane;
        private readonly string _holder;
        private readonly string _session;
        private readonly bool _heavy;
        private readonly long _since;

        public Waiter(SchedulerLane lane, string holder, string session, bool heavy, long since)
        {
            _lane = lane;
            _holder = holder;
            _session = session;
            _heavy = heavy;
            _since = since;
        }

        public SchedulerLane Lane => _lane;

        public string Holder => _holder;

        /// <summary>The session the request belongs to, or empty when it carries none.</summary>
        public string Session => _session;

        /// <summary>True when the request is a heavy operation subject to the heavy cap.</summary>
        public bool Heavy => _heavy;

        public long Since => _since;

        /// <summary>Its node in its lane queue, or null once granted, removed or disposed.</summary>
        public LinkedListNode<Waiter>? Node { get; set; }

        public TaskCompletionSource<SchedulerLease> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>One check in flight, shared by the waiters of its key: its answer, its cancellation and how many waiters hold it.</summary>
    private sealed class Shared
    {
        private readonly string _key;

        public Shared(string key)
        {
            _key = key;
        }

        public string Key => _key;

        public int Waiters;

        /// <summary>True once the last waiter gave up before the answer, so no later waiter joins this check.</summary>
        public bool Abandoned;

        public CancellationTokenSource Source { get; } = new();

        public TaskCompletionSource<EngineResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task? Runner;
    }
}
