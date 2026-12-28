namespace Fuse.Languages.Model;

/// <summary>Result of running affected or full frontend tests (for example, via warm Vitest or CLI fallback).</summary>
/// <param name="Passed">True when every executed test passed.</param>
/// <param name="PassedCount">Number of passing tests.</param>
/// <param name="FailedCount">Number of failing tests.</param>
/// <param name="SkippedCount">Number of skipped tests.</param>
/// <param name="ElapsedMs">Wall-clock run time in milliseconds.</param>
/// <param name="Failures">Concise per-test failure summaries.</param>
/// <param name="Output">Compact captured test output.</param>
/// <param name="UsedFallbackCli">True when alias ambiguity or runner constraints fell back to CLI execution.</param>
internal sealed record FrontendTestResult(
    bool Passed,
    int PassedCount,
    int FailedCount,
    int SkippedCount,
    long ElapsedMs,
    IReadOnlyList<string> Failures,
    string Output,
    bool UsedFallbackCli = false);
