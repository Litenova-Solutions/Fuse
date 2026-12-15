namespace Fuse.Judge.Merge;

/// <summary>What a delta-bisect found: the candidates that compile cleanly together, and the ones responsible for the introduced errors, each with its reason.</summary>
/// <param name="GreenSubset">The maximal subset of candidate names that compiles cleanly together, in candidate order.</param>
/// <param name="FailingCandidates">The candidate names responsible for the introduced errors, in candidate order: each fails on its own, or only with a partner its reason names.</param>
/// <param name="FailureReasons">The first diagnostic or conflict reason of each failing candidate, keyed by candidate name.</param>
/// <param name="UnclassifiedCandidates">The failing candidates the evaluation budget ran out before they could be classified, in candidate order.</param>
internal sealed record BisectOutcome(
    IReadOnlyList<string> GreenSubset,
    IReadOnlyList<string> FailingCandidates,
    IReadOnlyDictionary<string, string> FailureReasons,
    IReadOnlyList<string>? UnclassifiedCandidates = null)
{
    /// <summary>The failing candidates the evaluation budget ran out before they could be classified.</summary>
    public IReadOnlyList<string> UnclassifiedCandidates { get; init; } = UnclassifiedCandidates ?? [];
}
