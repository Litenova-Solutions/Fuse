using System.Diagnostics;
using System.Runtime.CompilerServices;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
namespace Fuse.Engine.Server;

/// <summary>
///     The engine's live watch events and their subscribers: the router publishes each event once, and every
///     subscription the engine serves reads the events published after it subscribed. A subscription either reads
///     every event or only the events of one session, optionally only events from one worktree
///     (<c>WorktreeRoot</c>). Every published event carries the next monotonic <see cref="WatchEvent.Seq"/> the hub
///     assigns, and the hub keeps a bounded replay of recent events so a subscription resuming after a sequence
///     number (<c>ResumeAfter</c>) reads what it missed, preceded by a <see cref="WatchEvent.Gap"/> when some of
///     what it missed has already left the replay. A subscription keeps at most <see cref="KeptEvents"/> unread
///     events: past that the oldest unread event is dropped and the reader is told with a gap event before the next
///     event it reads. At most <see cref="MaxSubscribers"/> subscriptions are live at once and the unread events of
///     all of them together stay under an aggregate byte cap, shed oldest-first from the fullest subscription.
///     Publishing never blocks.
/// </summary>
internal sealed class WatchHub
{
    /// <summary>How many events a subscription keeps while its reader is behind; past this the oldest is dropped.</summary>
    internal const int KeptEvents = PlanLimits.MaxWatchEventsPerSubscriber;

    /// <summary>The most subscriptions live at once, sourced from <see cref="PlanLimits.MaxWatchSubscribers"/>.</summary>
    internal const int MaxSubscribers = PlanLimits.MaxWatchSubscribers;

    /// <summary>The aggregate byte cap across every subscription's unread events, sourced from <see cref="PlanLimits.MaxWatchAggregateBytes"/>.</summary>
    internal const long MaxAggregateBytes = PlanLimits.MaxWatchAggregateBytes;

    /// <summary>How many recent published events the replay keeps for a resuming subscription.</summary>
    internal const int KeptReplayEvents = 1024;

    private readonly int _keptEvents;
    private readonly int _maxSubscribers;
    private readonly long _maxAggregateBytes;
    private readonly int _replayEvents;
    private readonly Lock _lock = new();
    private readonly List<Subscription> _subscriptions = [];
    private readonly Queue<WatchEvent> _replay = new();
    private long _seq;
    private long _queuedBytes;

    /// <summary>A hub at the unified limits: <see cref="KeptEvents"/> events per subscriber, <see cref="MaxSubscribers"/> subscribers, <see cref="MaxAggregateBytes"/> aggregate bytes.</summary>
    public WatchHub()
        : this(KeptEvents, MaxSubscribers, MaxAggregateBytes, KeptReplayEvents)
    {
    }

    /// <param name="keptEvents">Events kept per subscriber before the oldest is dropped.</param>
    /// <param name="maxSubscribers">Subscriptions live at once before a new one is refused.</param>
    /// <param name="maxAggregateBytes">Aggregate byte cap across every subscription's unread events.</param>
    /// <param name="replayEvents">Recent published events kept for a resuming subscription.</param>
    internal WatchHub(int keptEvents, int maxSubscribers, long maxAggregateBytes, int replayEvents)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keptEvents);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSubscribers);
        ArgumentOutOfRangeException.ThrowIfNegative(maxAggregateBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(replayEvents);
        _keptEvents = keptEvents;
        _maxSubscribers = maxSubscribers;
        _maxAggregateBytes = maxAggregateBytes;
        _replayEvents = replayEvents;
    }

    /// <summary>True when at least one live watch stream is subscribed to events.</summary>
    public bool HasSubscribers
    {
        get
        {
            lock (_lock)
                return _subscriptions.Count > 0;
        }
    }

    /// <summary>How many subscriptions are live now.</summary>
    internal int SubscriberCount
    {
        get
        {
            lock (_lock)
                return _subscriptions.Count;
        }
    }

    /// <summary>The sequence number the next published event will carry.</summary>
    internal long NextSeq
    {
        get
        {
            lock (_lock)
                return _seq + 1;
        }
    }

    /// <summary>
    ///     Hands <paramref name="watchEvent"/> to every matching subscription with the next hub sequence number
    ///     stamped on it. Never blocks: a full subscription drops its oldest unread event, and the aggregate byte
    ///     cap sheds oldest-first from the fullest subscription.
    /// </summary>
    public void Publish(WatchEvent watchEvent)
    {
        ArgumentNullException.ThrowIfNull(watchEvent);
        lock (_lock)
        {
            var seq = ++_seq;
            var stamped = watchEvent.Seq == seq ? watchEvent : watchEvent with { Seq = seq };
            _replay.Enqueue(stamped);
            while (_replay.Count > _replayEvents)
                _replay.Dequeue();
            foreach (var subscription in _subscriptions)
            {
                if (subscription.Matches(stamped))
                    EnqueueLocked(subscription, stamped);
            }

            TrimAggregateLocked();
        }
    }

    /// <summary>
    ///     Reads the events <paramref name="scope"/> names published after this call. The subscription is registered
    ///     before this returns, so events published before the caller starts enumerating are kept. Ends when
    ///     <paramref name="cancellationToken"/> is cancelled, which removes the subscription.
    /// </summary>
    public IAsyncEnumerable<WatchEvent> SubscribeAsync(WatchScope scope, CancellationToken cancellationToken) => scope switch
    {
        WatchScope.AllSessions => SubscribeCore(session: null, all: true, resumeAfter: 0, worktreeRootFilter: null, heartbeat: false, cancellationToken),
        WatchScope.OneSession one => SubscribeCore(one.Session, all: false, resumeAfter: 0, worktreeRootFilter: null, heartbeat: false, cancellationToken),
        _ => throw new UnreachableException($"a watch scope is all sessions or one session, not {scope.GetType().Name}"),
    };

    /// <summary>
    ///     Reads the events published after this call: every event when <paramref name="all"/> holds, else only
    ///     the events of <paramref name="session"/>. The subscription is
    ///     registered before this returns, so events published before the caller starts enumerating are kept. Ends
    ///     when <paramref name="cancellationToken"/> is cancelled, which removes the subscription.
    /// </summary>
    public IAsyncEnumerable<WatchEvent> SubscribeAsync(string? session, bool all, CancellationToken cancellationToken) =>
        SubscribeCore(session, all, resumeAfter: 0, worktreeRootFilter: null, heartbeat: false, cancellationToken);

    /// <summary>
    ///     Reads the events <paramref name="scope"/> names, starting with a heartbeat that says the stream is up:
    ///     the retained events after <paramref name="resumeAfter"/> first (preceded by a gap when the replay no
    ///     longer holds everything after it), then every event published from now on. When
    ///     <paramref name="worktreeRootFilter"/> is given, only events from that worktree are read; an event that
    ///     names no worktree is read by every filter, since it cannot be told apart from this worktree's own.
    ///     </summary>
    /// <param name="scope">Which sessions' events to read.</param>
    /// <param name="resumeAfter">The last sequence number the subscriber already read, or 0 for a fresh stream.</param>
    /// <param name="worktreeRootFilter">The one worktree root to read events from, or null for every worktree.</param>
    /// <param name="cancellationToken">Ends the subscription when cancelled, which removes it.</param>
    /// <exception cref="FuseException">Too many subscriptions are already live.</exception>
    public IAsyncEnumerable<WatchEvent> SubscribeAsync(WatchScope scope, long resumeAfter, string? worktreeRootFilter, CancellationToken cancellationToken) => scope switch
    {
        WatchScope.AllSessions => SubscribeCore(session: null, all: true, resumeAfter, worktreeRootFilter, heartbeat: true, cancellationToken),
        WatchScope.OneSession one => SubscribeCore(one.Session, all: false, resumeAfter, worktreeRootFilter, heartbeat: true, cancellationToken),
        _ => throw new UnreachableException($"a watch scope is all sessions or one session, not {scope.GetType().Name}"),
    };

    /// <summary>Registers one subscription, queues its heartbeat and replay when it asks for them, and refuses it past the subscriber cap.</summary>
    private IAsyncEnumerable<WatchEvent> SubscribeCore(string? session, bool all, long resumeAfter, string? worktreeRootFilter, bool heartbeat, CancellationToken cancellationToken)
    {
        var subscription = new Subscription(session, all, worktreeRootFilter);
        lock (_lock)
        {
            if (_subscriptions.Count >= _maxSubscribers)
                throw new FuseException(ErrorCode.Busy, $"at most {_maxSubscribers} watch subscribers can stream at once; close one watch first");
            _subscriptions.Add(subscription);
            if (heartbeat)
            {
                EnqueueLocked(subscription, new WatchEvent.Heartbeat
                {
                    Seq = resumeAfter > 0 ? resumeAfter : _seq,
                    Session = all ? null : DisplayOf(session),
                    WorktreeRoot = worktreeRootFilter,
                    Message = "watching",
                });
            }

            if (resumeAfter > 0)
            {
                var missed = _replay.Where(e => e.Seq > resumeAfter && subscription.Matches(e)).ToList();
                if (missed.Count > 0)
                {
                    var first = missed[0].Seq;
                    if (first > resumeAfter + 1)
                    {
                        EnqueueLocked(subscription, new WatchEvent.Gap
                        {
                            Seq = resumeAfter + 1,
                            Session = all ? null : DisplayOf(session),
                            DroppedCount = (int)(first - resumeAfter - 1),
                            Message = $"{first - resumeAfter - 1} watch event(s) dropped before resuming; reading from sequence {first}",
                        });
                    }

                    foreach (var missedEvent in missed)
                        EnqueueLocked(subscription, missedEvent);
                }
            }

            TrimAggregateLocked();
        }

        // A subscription nobody enumerates would otherwise stay registered after its token is cancelled.
        var registration = cancellationToken.Register(() => Unregister(subscription));
        return ReadAsync(subscription, registration, cancellationToken);
    }

    /// <summary>
    ///     Reads one subscription's queue until its token is cancelled, then removes the subscription. Events
    ///     dropped while its reader was behind are reported as one gap event before the next event read; drops
    ///     before the first read are the baseline, which a reader that subscribes late has never seen.
    /// </summary>
    private async IAsyncEnumerable<WatchEvent> ReadAsync(
        Subscription subscription,
        CancellationTokenRegistration registration,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await subscription.Signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                WatchEvent? gap = null;
                WatchEvent? next = null;
                lock (_lock)
                {
                    if (subscription.Dropped > 0)
                    {
                        if (subscription.DeliveredAny)
                        {
                            gap = new WatchEvent.Gap
                            {
                                Seq = subscription.LastDeliveredSeq + 1,
                                Session = subscription.Session,
                                DroppedCount = subscription.Dropped,
                                Message = $"{subscription.Dropped} watch event(s) dropped; reading from the next published event",
                            };
                        }

                        subscription.Dropped = 0;
                    }

                    if (subscription.Queue.Count > 0)
                    {
                        next = subscription.Queue.Dequeue();
                        var bytes = EstimateBytes(next);
                        subscription.Bytes -= bytes;
                        _queuedBytes -= bytes;
                        subscription.DeliveredAny = true;
                        subscription.LastDeliveredSeq = next.Seq;
                    }
                }

                if (gap is not null)
                    yield return gap;
                if (next is not null)
                    yield return next;
            }
        }
        finally
        {
            registration.Dispose();
            Unregister(subscription);
        }
    }

    /// <summary>Removes a subscription so it receives no more events and can be collected.</summary>
    private void Unregister(Subscription subscription)
    {
        lock (_lock)
        {
            if (_subscriptions.Remove(subscription))
            {
                _queuedBytes -= subscription.Bytes;
                subscription.Bytes = 0;
                subscription.Queue.Clear();
            }
        }
    }

    /// <summary>Queues <paramref name="watchEvent"/> for one subscription, dropping its oldest unread events past the per-subscriber cap. The caller holds the lock.</summary>
    private void EnqueueLocked(Subscription subscription, WatchEvent watchEvent)
    {
        var bytes = EstimateBytes(watchEvent);
        while (subscription.Queue.Count >= _keptEvents)
        {
            var dropped = subscription.Queue.Dequeue();
            var droppedBytes = EstimateBytes(dropped);
            subscription.Bytes -= droppedBytes;
            _queuedBytes -= droppedBytes;
            subscription.Dropped++;
        }

        subscription.Queue.Enqueue(watchEvent);
        subscription.Bytes += bytes;
        _queuedBytes += bytes;
        subscription.Signal.Release();
    }

    /// <summary>Sheds oldest unread events from the fullest subscription while the aggregate byte cap is past. The caller holds the lock.</summary>
    private void TrimAggregateLocked()
    {
        while (_queuedBytes > _maxAggregateBytes)
        {
            Subscription? fullest = null;
            foreach (var subscription in _subscriptions)
            {
                if (subscription.Queue.Count > 0 && (fullest is null || subscription.Bytes > fullest.Bytes))
                    fullest = subscription;
            }

            if (fullest is null)
                return;
            var dropped = fullest.Queue.Dequeue();
            var droppedBytes = EstimateBytes(dropped);
            fullest.Bytes -= droppedBytes;
            _queuedBytes -= droppedBytes;
            fullest.Dropped++;
        }
    }

    /// <summary>An estimate of the bytes one event holds in a subscriber's queue, for the aggregate cap.</summary>
    internal static long EstimateBytes(WatchEvent watchEvent)
    {
        long bytes = 256;
        bytes += TextBytes(watchEvent.Message);
        switch (watchEvent)
        {
            case WatchEvent.CheckUpdated updated:
                bytes += TextBytes(updated.WorktreeRoot) + TextBytes(updated.Tree);
                foreach (var error in updated.Errors)
                    bytes += ErrorBytes(error);
                break;
            case WatchEvent.SessionUpdated updated:
                bytes += TextBytes(updated.Tree);
                foreach (var error in updated.Errors)
                    bytes += ErrorBytes(error);
                break;
            case WatchEvent.GuardViolated violated:
                bytes += TextBytes(violated.WorktreeRoot) + TextBytes(violated.Tree) + TextBytes(violated.GuardName)
                    + TextBytes(violated.ViolatedPattern) + TextBytes(violated.Declaration);
                break;
            case WatchEvent.Reloaded reloaded:
                bytes += TextBytes(reloaded.WorktreeRoot);
                break;
            case WatchEvent.Heartbeat heartbeat:
                bytes += TextBytes(heartbeat.WorktreeRoot);
                break;
            case WatchEvent.SessionBegan began:
                bytes += TextBytes(began.WorktreeRoot);
                foreach (var pattern in began.Patterns)
                    bytes += TextBytes(pattern);
                break;
            case WatchEvent.SessionEnded ended:
                bytes += TextBytes(ended.WorktreeRoot) + TextBytes(ended.Reason);
                break;
        }

        return bytes;
    }

    private static long ErrorBytes(Fuse.Protocol.Check.ReportedError error) =>
        128 + TextBytes(error.Error.Path) + TextBytes(error.Error.Id) + TextBytes(error.Error.Message);

    private static long TextBytes(string? text) => text is null ? 0 : (long)text.Length * 2;

    /// <summary>The display name <paramref name="session"/> is read by, or null when it names none.</summary>
    private static string? DisplayOf(string? session) => session is null ? null : SessionId.DisplayNameOf(session);

    /// <summary>The worktree root <paramref name="watchEvent"/> names, or null when its kind carries none.</summary>
    private static string? WorktreeRootOf(WatchEvent watchEvent) => watchEvent switch
    {
        WatchEvent.CheckUpdated updated => updated.WorktreeRoot,
        WatchEvent.GuardViolated violated => violated.WorktreeRoot,
        WatchEvent.Reloaded reloaded => reloaded.WorktreeRoot,
        WatchEvent.Heartbeat heartbeat => heartbeat.WorktreeRoot,
        WatchEvent.SessionBegan began => began.WorktreeRoot,
        WatchEvent.SessionEnded ended => ended.WorktreeRoot,
        _ => null,
    };

    /// <summary>One subscriber: its session and worktree filter and the bounded queue of events it has not read yet.</summary>
    private sealed class Subscription(string? session, bool all, string? worktreeRootFilter)
    {
        private readonly string? _session = session is null ? null : SessionId.DisplayNameOf(session);

        /// <summary>The session the subscriber reads, as a display name, or null when it reads every session.</summary>
        public string? Session => _session;

        /// <summary>Events the subscriber has not read yet. Guarded by the hub lock.</summary>
        public Queue<WatchEvent> Queue { get; } = new();

        /// <summary>Counts queued events so the reader wakes per event. Guarded by the hub lock on release.</summary>
        public SemaphoreSlim Signal { get; } = new(0);

        /// <summary>Estimated bytes of the queued events. Guarded by the hub lock.</summary>
        public long Bytes { get; set; }

        /// <summary>Events dropped from this queue since the reader was last told. Guarded by the hub lock.</summary>
        public int Dropped { get; set; }

        /// <summary>True once the reader has read one event. Guarded by the hub lock.</summary>
        public bool DeliveredAny { get; set; }

        /// <summary>The sequence number of the last event the reader read. Guarded by the hub lock.</summary>
        public long LastDeliveredSeq { get; set; }

        /// <summary>
        ///     True when this subscriber reads <paramref name="watchEvent"/>: its session matches (every session when
        ///     it reads all, both names read as display names) and its worktree filter, when it has one, names the
        ///     event's worktree or the event names none.
        /// </summary>
        public bool Matches(WatchEvent watchEvent)
        {
            if (!all && !string.Equals(DisplayOf(watchEvent.Session), _session, StringComparison.Ordinal))
                return false;
            if (worktreeRootFilter is not null && WorktreeRootOf(watchEvent) is { } root
                && !string.Equals(root, worktreeRootFilter, StringComparison.Ordinal))
                return false;
            return true;
        }
    }
}
