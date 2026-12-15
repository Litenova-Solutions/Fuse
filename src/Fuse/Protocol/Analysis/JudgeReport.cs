using Fuse.Protocol.Check;
using Fuse.Protocol.Swarm;
namespace Fuse.Protocol.Analysis;

/// <summary>Result of <c>fuse judge --combine</c> or <c>fuse judge --race</c>.</summary>
/// <param name="Mode">The judge mode that ran (<c>combine</c> or <c>race</c>).</param>
/// <param name="Clean">True when the combined overlay or winning candidate compiled with zero errors.</param>
/// <param name="Summary">One-line verdict summary.</param>
/// <param name="Winner">Name of the winning candidate in race mode, or null.</param>
/// <param name="Verdicts">Ranked per-candidate evaluation results.</param>
/// <param name="Conflicts">Merge conflicts detected when combining overlapping patches.</param>
/// <param name="Bisect">Optional delta-bisect outcome separating the maximal green subset from failing candidates.</param>
/// <param name="TestOutput">Optional shadow test run summary when <c>--test</c> ran on a clean combined fork.</param>
/// <param name="TestsPassed">True when combined shadow tests passed, false when they failed, or null when not run.</param>
/// <param name="OmittedTestProjects">How many affected test projects a shadow test run did not reach; zero when every affected project was reached, as chunked runs reach them all.</param>
/// <param name="UnpreparedTestProjects">How many affected test projects no shadow run could be prepared for.</param>
/// <param name="SubsetLabel">The label of a landed subset, <c>greedy-green</c> when a bisect green subset is what a caller lands, or null when no subset is landed.</param>
/// <param name="UnclassifiedCandidates">The candidates a bisect left unclassified when its evaluation budget ran out, or null when none were left.</param>
internal sealed record JudgeReport(
    string Mode,
    bool Clean,
    string Summary,
    string? Winner = null,
    JudgeReport.CandidateVerdict[]? Verdicts = null,
    string[]? Conflicts = null,
    JudgeBisectReport? Bisect = null,
    string? TestOutput = null,
    bool? TestsPassed = null,
    int OmittedTestProjects = 0,
    int UnpreparedTestProjects = 0,
    string? SubsetLabel = null,
    string[]? UnclassifiedCandidates = null)
{
    /// <summary>Ranked per-candidate evaluation results. Empty when none were evaluated.</summary>
    public CandidateVerdict[] Verdicts { get; init; } = Verdicts ?? [];

    /// <summary>Merge conflicts detected in combine mode. Empty when patches applied cleanly.</summary>
    public string[] Conflicts { get; init; } = Conflicts ?? [];

    /// <summary>Scorecard entry for one candidate or combined overlay.</summary>
    /// <param name="Name">Candidate name.</param>
    /// <param name="Rank">One-based rank (1 is best).</param>
    /// <param name="Compiles">True when zero compiler errors were introduced.</param>
    /// <param name="ErrorCount">Total introduced compiler and analyzer errors.</param>
    /// <param name="AnalyzerErrorCount">Analyzer errors among <paramref name="ErrorCount"/>.</param>
    /// <param name="SurfaceBreaks">Public or cross-project declaration breaks detected.</param>
    /// <param name="ElapsedMs">Evaluation duration in milliseconds.</param>
    /// <param name="Errors">Errors introduced by this candidate.</param>
    /// <param name="ConflictReason">Patch apply failure reason, or null.</param>
    public sealed record CandidateVerdict(
        string Name,
        int Rank,
        bool Compiles,
        int ErrorCount,
        int AnalyzerErrorCount = 0,
        int SurfaceBreaks = 0,
        long ElapsedMs = 0,
        ReportedError[]? Errors = null,
        string? ConflictReason = null)
    {
        /// <summary>Errors introduced by this candidate.</summary>
        public ReportedError[] Errors { get; init; } = Errors ?? [];
    }
}
