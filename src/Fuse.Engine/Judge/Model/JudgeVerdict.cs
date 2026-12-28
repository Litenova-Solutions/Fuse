using Fuse.Judge.Merge;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Judge.Model;

/// <summary>What scoring the candidates found: the ranked scores and the one-line verdict over them.</summary>
/// <param name="Mode">The judge mode that ran, <c>combine</c> or <c>race</c>.</param>
/// <param name="Clean">True when the combined overlay or winning candidate compiled with no errors introduced.</param>
/// <param name="Summary">One-line verdict summary.</param>
/// <param name="Winner">The winning candidate in race mode, or null.</param>
/// <param name="Verdicts">The ranked per-candidate scores.</param>
/// <param name="Conflicts">Merge conflicts found when combining overlapping patches.</param>
/// <param name="Bisect">The delta-bisect outcome separating the maximal green subset from the failing candidates, or null when no bisect ran.</param>
/// <param name="CombinedSolution">The combined in-memory solution a combine run checked, held for shadow testing in the engine and never serialized.</param>
/// <param name="CombinedTouched">The paths the combined solution holds changed, beside the combined solution and never serialized.</param>
/// <param name="GreenSubsetTouched">The paths the bisect green subset's fork holds changed, beside that fork and never serialized, or null when no proper green subset was split off.</param>
/// <remarks>
///     The generation a verdict was judged against and the green subset's fork solution stay in the judge's
///     conditional weak table (<c>CandidateJudge.JudgedExtrasOf</c>), not here: a generation lives in
///     <c>Fuse.Workspace</c>, which the <c>Fuse.Judge.Model</c> row of the dependency table may not use (it may use
///     <c>Fuse.Changes.Model</c>, <c>Fuse.Judge.Merge</c> and the foundation namespaces). <see cref="GreenSubsetTouched"/>
///     names only <c>Fuse.Paths</c> values, so it is safe to hold here beside <see cref="CombinedTouched"/>.
/// </remarks>
internal sealed record JudgeVerdict(
    string Mode,
    bool Clean,
    string Summary,
    string? Winner = null,
    IReadOnlyList<CandidateScore>? Verdicts = null,
    IReadOnlyList<string>? Conflicts = null,
    BisectOutcome? Bisect = null,
    Solution? CombinedSolution = null,
    IReadOnlyList<RepoPath>? CombinedTouched = null,
    IReadOnlyList<RepoPath>? GreenSubsetTouched = null)
{
    /// <summary>The ranked per-candidate scores.</summary>
    public IReadOnlyList<CandidateScore> Verdicts { get; init; } = Verdicts ?? [];

    /// <summary>Merge conflicts found when combining overlapping patches.</summary>
    public IReadOnlyList<string> Conflicts { get; init; } = Conflicts ?? [];
}
