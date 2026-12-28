using Fuse.Judge.Model;
namespace Fuse.Swarm.Abstractions;

/// <summary>Scores candidate unified diffs against the pinned generation and ranks or combines them.</summary>
public interface ICandidateJudge
{
    /// <summary>Scores <paramref name="candidates"/> without bisecting a combine.</summary>
    Task<JudgeVerdict> RunAsync(IReadOnlyList<JudgeCandidate> candidates, JudgeMode mode, JudgeBudget budget, CancellationToken cancellationToken);

    /// <summary>Scores <paramref name="candidates"/>, with <paramref name="bisect"/> splitting a combine into a green subset and failing candidates.</summary>
    Task<JudgeVerdict> RunAsync(IReadOnlyList<JudgeCandidate> candidates, JudgeMode mode, JudgeBudget budget, bool bisect, CancellationToken cancellationToken);
}
