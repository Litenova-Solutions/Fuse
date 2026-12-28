using Fuse.Identity;
using Fuse.Paths;
namespace Fuse.Engine.Background;

/// <summary>
///     The background re-check of the files each live session wrote: after a generation is published it runs,
///     debounced and one session at a time through the router's background lane, for every session whose files
///     the newest generation holds since its last background check, and the router stores each answer by its
///     content key and as that session's file. A newer generation cancels the run it supersedes, so background
///     work on a stale generation stops instead of storing an answer the tree has already left. A re-check whose
///     kept answer reports no error offers its session to the speculative test warmer, which decides from the
///     memory budget and the host headroom whether affected tests run in the background.
/// </summary>
internal sealed class BackgroundCheck : IDisposable
{
    /// <summary>How long schedules gather before a run starts, so a burst of edits is one re-check per session.</summary>
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);

    /// <summary>Longest sliding window to coalesce sustained bursts (such as a multi-hundred-file sync) into one run.</summary>
    private static readonly TimeSpan MaxBurstCoalesce = TimeSpan.FromMilliseconds(2500);

    /// <summary>The most sessions a run remembers it checked, sourced from <see cref="PlanLimits.MaxBackgroundQueueEntries"/>; past it the session used longest ago is forgotten and a later run checks it again.</summary>
    internal const int MaxCheckedSessions = PlanLimits.MaxBackgroundQueueEntries;

    private readonly Func<IReadOnlyList<SessionFiles>> _sessions;
    private readonly Func<SessionFiles, string?> _keyFor;
    private readonly AnswerStore _answers;
    private readonly Func<SessionFiles, CancellationToken, Task> _check;
    private readonly SpeculativeTestWarmer? _warmer;
    private readonly Action<string> _log;
    private readonly TimeSpan _debounce;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (long Generation, string Files)> _checked = new(StringComparer.Ordinal);
    private readonly List<string> _checkedOrder = [];
    private long _cursor;
    private long _pending = -1;
    private long _running = -1;
    private DateTimeOffset _scheduledAt;
    private DateTimeOffset _firstPendingAt;
    private CancellationToken _shutdown;
    private CancellationTokenSource? _runSource;
    private Task? _runner;
    private bool _disposed;

    /// <param name="sessions">The live sessions and the files each wrote in the newest generation, read without a sync.</param>
    /// <param name="keyFor">The content key a check of one session's files coalesces and is stored by, or null when it keeps none.</param>
    /// <param name="results">The store the router keeps each answer in; a session whose key it already holds is not checked again.</param>
    /// <param name="check">Runs one session's re-check in the background lane and stores its answer; cancelled by a newer generation.</param>
    /// <param name="log">Where a run that fails is written.</param>
    /// <param name="debounce">How long schedules gather before a run starts; tests name a shorter one.</param>
    /// <param name="timeProvider">What time it is, in UTC; tests move it past the debounce.</param>
    /// <param name="warmer">The speculative test warmer a clean re-check answer schedules for its session, or null when no warm follows a re-check.</param>
    public BackgroundCheck(
        Func<IReadOnlyList<SessionFiles>> sessions,
        Func<SessionFiles, string?> keyFor,
        AnswerStore results,
        Func<SessionFiles, CancellationToken, Task> check,
        Action<string> log,
        TimeSpan? debounce = null,
        TimeProvider? timeProvider = null,
        SpeculativeTestWarmer? warmer = null)
    {
        _sessions = sessions;
        _keyFor = keyFor;
        _answers = results;
        _check = check;
        _warmer = warmer;
        _log = log;
        _debounce = debounce ?? DefaultDebounce;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The live sessions a run has re-checked, for a test that waits for a run to cover a session.</summary>
    internal int CheckedCount
    {
        get
        {
            lock (_lock)
                return _checked.Count;
        }
    }

    /// <summary>
    ///     Asks for a re-check after <paramref name="generation"/>: schedules gather for the debounce, and a
    ///     generation newer than the one a run holds cancels that run, whose sessions the new run covers.
    /// </summary>
    /// <param name="shutdown">The engine's shutdown token, which stops every run.</param>
    public void Schedule(long generation, CancellationToken shutdown)
    {
        CancellationTokenSource? cancel = null;
        lock (_lock)
        {
            if (_disposed)
                return;
            _shutdown = shutdown;
            if (generation <= _running && _runner is { IsCompleted: false })
                return;
            if (generation > _pending)
                _pending = generation;
            var now = _timeProvider.GetUtcNow();
            if (_firstPendingAt == default)
                _firstPendingAt = now;
            _scheduledAt = now;
            if (generation > _running && _runSource is not null)
                cancel = _runSource;
            if (_runner is null || _runner.IsCompleted)
                _runner = Task.Run(RunAsync, CancellationToken.None);
        }

        cancel?.Cancel();
        // The warm of the generation this schedule supersedes runs tests for a tree that has already moved.
        if (cancel is not null)
            _warmer?.CancelCurrent();
    }

    /// <summary>Stops the run that is going and drops the one that is scheduled, when the memory budget sheds background work at a request boundary.</summary>
    public void CancelCurrent()
    {
        CancellationTokenSource? cancel = null;
        lock (_lock)
        {
            _pending = -1;
            cancel = _runSource;
        }

        cancel?.Cancel();
        _warmer?.CancelCurrent();
    }

    /// <summary>Waits for the scheduled runs to drain, after the shutdown token has been cancelled, so no run checks into a disposed workspace.</summary>
    public async Task WaitAsync()
    {
        Task? runner;
        lock (_lock)
            runner = _runner;
        if (runner is not null)
            await runner.ConfigureAwait(false);
    }

    public void Dispose()
    {
        CancellationTokenSource? cancel = null;
        lock (_lock)
        {
            _disposed = true;
            _pending = -1;
            cancel = _runSource;
        }

        cancel?.Cancel();
        _warmer?.CancelCurrent();
    }

    private async Task RunAsync()
    {
        while (true)
        {
            long generation;
            CancellationTokenSource source;
            lock (_lock)
            {
                if (_disposed || _pending < 0)
                {
                    _runner = null;
                    return;
                }
            }

            var now = _timeProvider.GetUtcNow();
            var sinceLast = now - _scheduledAt;
            var sinceFirst = _firstPendingAt == default ? TimeSpan.Zero : now - _firstPendingAt;
            if (sinceLast < _debounce && sinceFirst < MaxBurstCoalesce)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(20), _shutdown).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            lock (_lock)
            {
                if (_disposed || _pending < 0)
                {
                    _runner = null;
                    return;
                }

                generation = _pending;
                _pending = -1;
                _firstPendingAt = default;
                _running = generation;
                _runSource = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
                source = _runSource;
            }

            try
            {
                var live = _sessions();
                // Round-robin: a run starts after the session the last run finished on, so a run cancelled
                // partway through still covers every live session over the next runs instead of starving the tail.
                var start = 0;
                lock (_lock)
                {
                    if (live.Count > 0)
                        start = (int)(_cursor % live.Count);
                }

                for (var offset = 0; offset < live.Count; offset++)
                {
                    var index = (start + offset) % live.Count;
                    var session = live[index];
                    source.Token.ThrowIfCancellationRequested();
                    var files = string.Join(",", session.Files.Select(f => f.Relative).Order(StringComparer.Ordinal));
                    lock (_lock)
                    {
                        if (_checked.TryGetValue(session.Session, out var last) && last.Generation >= session.Generation && last.Files == files)
                        {
                            _cursor = index + 1;
                            continue;
                        }
                    }

                    var key = _keyFor(session);
                    if (key is not null && _answers.TryGet(key, out _))
                    {
                        MarkChecked(session, files);
                        lock (_lock)
                            _cursor = index + 1;
                        continue;
                    }

                    await _check(session, source.Token).ConfigureAwait(false);
                    MarkChecked(session, files);
                    lock (_lock)
                        _cursor = index + 1;
                    NotifyWarmer(session);
                }
            }
            catch (OperationCanceledException)
            {
                // A newer generation or foreground preemption cancelled this run; leave the session unchecked so the next schedule covers it.
            }
            catch (Exception e)
            {
                _log($"background check failed: {e.Message}");
            }
            finally
            {
                lock (_lock)
                {
                    if (_running == generation)
                        _running = -1;
                    if (ReferenceEquals(_runSource, source))
                        _runSource = null;
                }

                source.Dispose();
            }
        }
    }

    /// <summary>
    ///     Offers the session to the speculative test warmer when the answer its re-check just kept reports no
    ///     error: the kept answer the router stored is the verdict, so a re-check that stored nothing, or one
    ///     that found errors, warms nothing. The warmer re-reads the memory budget and the host headroom itself.
    /// </summary>
    private void NotifyWarmer(SessionFiles session)
    {
        if (_warmer is null)
            return;
        try
        {
            var key = _keyFor(session);
            if (key is null || !_answers.TryGet(key, out var report) || report.ErrorCount != 0)
                return;
            _warmer.TrySchedule(session, report.ErrorCount, _shutdown);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log($"speculative test warm skipped: {e.Message}");
        }
    }

    private void MarkChecked(SessionFiles session, string files)
    {
        lock (_lock)
        {
            _checkedOrder.Remove(session.Session);
            _checkedOrder.Add(session.Session);
            _checked[session.Session] = (session.Generation, files);
            while (_checked.Count > MaxCheckedSessions)
            {
                var oldest = _checkedOrder[0];
                _checkedOrder.RemoveAt(0);
                _checked.Remove(oldest);
            }
        }
    }

    /// <summary>One live session and the files it wrote in one generation: its name as checks answer to it, that generation, and its files in the order the router checks them.</summary>
    internal sealed record SessionFiles(string Session, long Generation, IReadOnlyList<RepoPath> Files);
}
