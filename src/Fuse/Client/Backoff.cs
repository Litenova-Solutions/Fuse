namespace Fuse.Client;

/// <summary>
///     Jittered retry delays for the engine client, so clients that fail together do not retry together. Attempt delays
///     use full jitter: the wait is drawn uniformly between zero and a cap that doubles per attempt, bounded by
///     <see cref="MaxDelay"/>. Busy delays stagger by queue position, so a client deeper in the engine's queue waits
///     longer than the one ahead of it instead of every queued client waking at the same estimate.
/// </summary>
internal static class Backoff
{
    /// <summary>The cap of the first attempt's delay: 50 ms.</summary>
    public static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>The longest delay any attempt waits: 5 s.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    /// <summary>The cap of the first Busy stagger step, scaled by queue position and the jitter draw.</summary>
    private static readonly TimeSpan BusyStaggerStep = TimeSpan.FromMilliseconds(50);

    /// <summary>
    ///     The delay before the next attempt after <paramref name="attempt"/> failures (0 for the first failure), drawn
    ///     with full jitter from <paramref name="random"/>. The cap doubles from <see cref="BaseDelay"/> per attempt and
    ///     never exceeds <see cref="MaxDelay"/>.
    /// </summary>
    /// <param name="attempt">How many attempts have already failed, at least 0.</param>
    /// <param name="random">The draw source; <see cref="Random.Shared"/> in production.</param>
    public static TimeSpan ForAttempt(int attempt, Random random) => Compute(attempt, Draw(random));

    /// <summary>The delay before the next attempt after <paramref name="attempt"/> failures, drawn with full jitter.</summary>
    /// <param name="attempt">How many attempts have already failed, at least 0.</param>
    public static TimeSpan ForAttempt(int attempt) => ForAttempt(attempt, Random.Shared);

    /// <summary>
    ///     The pure full-jitter delay for <paramref name="attempt"/> at jitter draw <paramref name="jitter01"/> in
    ///     [0, 1): the attempt cap scaled by the draw. A draw of 0 waits nothing; draws near 1 wait almost the whole cap.
    /// </summary>
    /// <param name="attempt">How many attempts have already failed, at least 0.</param>
    /// <param name="jitter01">The jitter draw, clamped to [0, 1).</param>
    internal static TimeSpan Compute(int attempt, double jitter01)
    {
        var draw = Math.Clamp(jitter01, 0.0, 0.999_999);
        return TimeSpan.FromTicks((long)(CapForAttempt(attempt).Ticks * draw));
    }

    /// <summary>
    ///     The delay after a <see cref="Fuse.Protocol.Analysis.EngineResponse.Busy"/> answer: the engine's estimate,
    ///     clamped to [50 ms, <see cref="MaxDelay"/>], plus a stagger of <see cref="BusyStaggerStep"/> per queue
    ///     position ahead, scaled by the jitter draw and clamped to <see cref="MaxDelay"/> in total.
    /// </summary>
    /// <param name="busy">The Busy answer carrying the queue position and the wait estimate.</param>
    /// <param name="random">The draw source; <see cref="Random.Shared"/> in production.</param>
    public static TimeSpan ForBusy(Fuse.Protocol.Analysis.EngineResponse.Busy busy, Random random) =>
        ComputeBusy(busy.Position, busy.EstimatedWaitMs, Draw(random));

    /// <summary>The pure Busy stagger for <paramref name="position"/> and <paramref name="estimatedWaitMs"/> at jitter draw <paramref name="jitter01"/>.</summary>
    /// <param name="position">How many requests start before this one, counting the next reader as 1.</param>
    /// <param name="estimatedWaitMs">The engine's estimated wait before a reader takes the request, in milliseconds.</param>
    /// <param name="jitter01">The stagger draw, clamped to [0, 1).</param>
    internal static TimeSpan ComputeBusy(int position, long estimatedWaitMs, double jitter01)
    {
        var draw = Math.Clamp(jitter01, 0.0, 0.999_999);
        var estimate = TimeSpan.FromMilliseconds(Math.Clamp(estimatedWaitMs, 50, (long)MaxDelay.TotalMilliseconds));
        var stagger = TimeSpan.FromTicks((long)(BusyStaggerStep.Ticks * Math.Max(0, position) * draw));
        var total = estimate + stagger;
        return total > MaxDelay ? MaxDelay : total;
    }

    /// <summary>
    ///     The delay after the <paramref name="restarts"/>-th Restart answer in a row, while a matching engine takes the
    ///     draining one's place: full jitter under a cap that doubles from 300 ms to <see cref="MaxDelay"/>. The drained
    ///     engine finishes its requests before it exits, so the first wait is already hundreds of milliseconds.
    /// </summary>
    /// <param name="restarts">How many Restart answers have arrived in a row, at least 1.</param>
    /// <param name="random">The draw source; <see cref="Random.Shared"/> in production.</param>
    public static TimeSpan ForRestart(int restarts, Random random) => ComputeRestart(restarts, Draw(random));

    /// <summary>The pure Restart delay for <paramref name="restarts"/> at jitter draw <paramref name="jitter01"/>.</summary>
    /// <param name="restarts">How many Restart answers have arrived in a row, at least 1.</param>
    /// <param name="jitter01">The jitter draw, clamped to [0, 1).</param>
    internal static TimeSpan ComputeRestart(int restarts, double jitter01)
    {
        var draw = Math.Clamp(jitter01, 0.0, 0.999_999);
        var cap = CapForAttempt(Math.Max(0, restarts - 1), TimeSpan.FromMilliseconds(300));
        return TimeSpan.FromTicks((long)(cap.Ticks * draw));
    }

    /// <summary>The attempt cap: <paramref name="baseDelay"/> doubled per attempt, at most <see cref="MaxDelay"/>.</summary>
    private static TimeSpan CapForAttempt(int attempt, TimeSpan? baseDelay = null)
    {
        var cap = baseDelay ?? BaseDelay;
        for (var i = 0; i < attempt && cap < MaxDelay; i++)
            cap = TimeSpan.FromTicks(Math.Min(MaxDelay.Ticks, cap.Ticks * 2));
        return cap;
    }

    private static double Draw(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        return random.NextDouble();
    }
}
