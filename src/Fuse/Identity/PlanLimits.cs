namespace Fuse.Identity;

/// <summary>
///     Single source of truth for v8 swarm, session, guard, watch, and cache bounds. All scaling formulas derive from
///     an engine memory ceiling in bytes with zero Fuse-specific configuration knobs.
/// </summary>
internal static class PlanLimits
{
    /// <summary>Maximum concurrent workers planned or coordinated in one swarm.</summary>
    public const int MaxWorkers = 256;

    /// <summary>Maximum live session registrations held concurrently by one engine.</summary>
    public const int MaxLiveRegistrations = 512;

    /// <summary>Maximum path patterns carried by one session registration.</summary>
    public const int MaxPatternsPerRegistration = 256;

    /// <summary>Maximum frozen surface guards held concurrently by one engine.</summary>
    public const int MaxGuards = 256;

    /// <summary>Maximum path patterns carried by one frozen surface guard.</summary>
    public const int MaxPatternsPerGuard = 256;

    /// <summary>Maximum concurrent watch subscribers connected to one engine.</summary>
    public const int MaxWatchSubscribers = 256;

    /// <summary>Maximum queued watch events retained per subscriber before dropping oldest entries with a gap event.</summary>
    public const int MaxWatchEventsPerSubscriber = 512;

    /// <summary>Aggregate byte cap across all watch subscriber buffers before shedding oldest events: 64 MB.</summary>
    public const long MaxWatchAggregateBytes = 64L * 1024 * 1024;

    /// <summary>Maximum entries retained in the background check queue.</summary>
    public const int MaxBackgroundQueueEntries = 512;

    /// <summary>Maximum entries retained in the speculative test warmer cache.</summary>
    public const int MaxSpeculativeCacheEntries = 1024;

    /// <summary>Maximum per-file entries retained in the diagnostic cache.</summary>
    public const int MaxDiagnosticFileEntries = 4096;

    /// <summary>Maximum per-project entries retained in the diagnostic cache.</summary>
    public const int MaxDiagnosticProjectEntries = 2048;

    /// <summary>Maximum baseline keys kept on disk per repository.</summary>
    public const int MaxBaselineStoreKeys = 16;

    /// <summary>Minimum kept session views for any engine ceiling.</summary>
    public const int MinSessionViews = 16;

    /// <summary>Maximum kept session views for any engine ceiling.</summary>
    public const int MaxSessionViews = 256;

    /// <summary>Minimum kept check answers for any engine ceiling.</summary>
    public const int MinKeptAnswers = 64;

    /// <summary>Maximum kept check answers for any engine ceiling.</summary>
    public const int MaxKeptAnswers = 512;

    /// <summary>Minimum slice test cache entries for any engine ceiling.</summary>
    public const int MinSliceTestCacheEntries = 512;

    /// <summary>Maximum slice test cache entries for any engine ceiling.</summary>
    public const int MaxSliceTestCacheEntries = 4096;

    /// <summary>Computes the session-view cache bound: <c>clamp(ceiling / 128 MB, 16, 256)</c>.</summary>
    public static int SessionViewsCap(long ceilingBytes)
    {
        if (ceilingBytes <= 0)
            return MinSessionViews;
        return (int)Math.Clamp(ceilingBytes / (128L * 1024 * 1024), MinSessionViews, MaxSessionViews);
    }

    /// <summary>Computes the kept-answer cache bound: <c>clamp(ceiling / 32 MB, 64, 512)</c>.</summary>
    public static int KeptAnswersCap(long ceilingBytes)
    {
        if (ceilingBytes <= 0)
            return MinKeptAnswers;
        return (int)Math.Clamp(ceilingBytes / (32L * 1024 * 1024), MinKeptAnswers, MaxKeptAnswers);
    }

    /// <summary>Computes the slice test cache bound: <c>clamp(ceiling / 16 MB, 512, 4096)</c>.</summary>
    public static int SliceTestCacheCap(long ceilingBytes)
    {
        if (ceilingBytes <= 0)
            return MinSliceTestCacheEntries;
        return (int)Math.Clamp(ceilingBytes / (16L * 1024 * 1024), MinSliceTestCacheEntries, MaxSliceTestCacheEntries);
    }

    /// <summary>Minimum changed sources before a sync reloads projects.</summary>
    public const int MinReloadAt = 300;

    /// <summary>Minimum changed files before a check skips its kept answer.</summary>
    public const int MinKeptAnswerAt = 500;

    /// <summary>Minimum files in reach before a check binds whole projects.</summary>
    public const int MinWholeProjectAt = 500;

    /// <summary>Minimum touched paths before a sync re-evaluates projects.</summary>
    public const int MinTouchedLimit = 2000;

    /// <summary>Computes the changed-source reload cutoff from host memory ceiling and workspace C# source count.</summary>
    public static int ReloadAt(long ceilingBytes, int totalCsFiles)
    {
        var ceilingGb = ceilingBytes > 0 ? ceilingBytes / (1024L * 1024 * 1024) : 0;
        var cap = ceilingGb >= 30 ? 2500 : 800;
        var scaled = Math.Max(MinReloadAt, Math.Max(0, totalCsFiles) / 15);
        return Math.Clamp(scaled, MinReloadAt, cap);
    }

    /// <summary>Computes the kept-answer changed-file cutoff from host memory ceiling and workspace C# source count.</summary>
    public static int KeptAnswerAt(long ceilingBytes, int totalCsFiles)
    {
        var ceilingGb = ceilingBytes > 0 ? ceilingBytes / (1024L * 1024 * 1024) : 0;
        var cap = ceilingGb >= 30 ? 3000 : 1000;
        var scaled = Math.Max(MinKeptAnswerAt, Math.Max(0, totalCsFiles) / 10);
        return Math.Clamp(scaled, MinKeptAnswerAt, cap);
    }

    /// <summary>Computes the whole-project binding cutoff from host memory ceiling and workspace C# source count.</summary>
    public static int WholeProjectAt(long ceilingBytes, int totalCsFiles)
    {
        var ceilingGb = ceilingBytes > 0 ? ceilingBytes / (1024L * 1024 * 1024) : 0;
        var cap = ceilingGb >= 30 ? 2000 : 1000;
        var scaled = Math.Max(MinWholeProjectAt, Math.Max(0, totalCsFiles) / 15);
        return Math.Clamp(scaled, MinWholeProjectAt, cap);
    }

    /// <summary>Computes the touched-path re-evaluation cutoff from host memory ceiling and workspace C# source count.</summary>
    public static int TouchedLimit(long ceilingBytes, int totalCsFiles)
    {
        var ceilingGb = ceilingBytes > 0 ? ceilingBytes / (1024L * 1024 * 1024) : 0;
        var cap = ceilingGb >= 30 ? 12000 : 4000;
        var scaled = Math.Max(MinTouchedLimit, Math.Max(0, totalCsFiles) / 4);
        return Math.Clamp(scaled, MinTouchedLimit, cap);
    }

    /// <summary>Computes the file-hash cache entry cap proportional to the kept-answer cutoff.</summary>
    public static int FileHashEntriesCap(int keptAnswerAt) =>
        Math.Max(2048, Math.Max(MinKeptAnswerAt, keptAnswerAt) * 4);

    /// <summary>Scales idle engine exit duration proportionally to cold workspace load cost, between 30 minutes and 2 hours.</summary>
    public static TimeSpan IdleExitAfter(TimeSpan coldLoadDuration)
    {
        var baseExit = TimeSpan.FromMinutes(30);
        var maxExit = TimeSpan.FromHours(2);
        if (coldLoadDuration <= TimeSpan.FromSeconds(10))
            return baseExit;
        var extraMinutes = (coldLoadDuration.TotalSeconds - 10) * 3.0;
        var scaled = baseExit + TimeSpan.FromMinutes(extraMinutes);
        return scaled > maxExit ? maxExit : scaled;
    }
}
