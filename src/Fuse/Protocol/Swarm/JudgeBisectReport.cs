namespace Fuse.Protocol.Swarm;

/// <summary>
///     In-memory delta-bisect result attached to <see cref="Fuse.Protocol.Analysis.JudgeReport"/> when
///     <c>fuse judge --combine</c> encounters errors across multiple candidates.
/// </summary>
/// <param name="GreenSubset">Maximal subset of candidate names that compile cleanly together with zero introduced errors.</param>
/// <param name="FailingCandidates">Minimal list of candidate names responsible for introduced errors or conflicts.</param>
/// <param name="FailureReasons">First diagnostic or conflict reason keyed by each failing candidate name.</param>
internal sealed record JudgeBisectReport(
    string[]? GreenSubset = null,
    string[]? FailingCandidates = null,
    Dictionary<string, string>? FailureReasons = null)
{
    /// <summary>Maximal clean candidate subset.</summary>
    public string[] GreenSubset { get; init; } = GreenSubset ?? [];

    /// <summary>Minimal failing candidate set.</summary>
    public string[] FailingCandidates { get; init; } = FailingCandidates ?? [];

    /// <summary>Diagnostic or conflict reason per failing candidate.</summary>
    public Dictionary<string, string> FailureReasons { get; init; } = FailureReasons ?? [];
}
