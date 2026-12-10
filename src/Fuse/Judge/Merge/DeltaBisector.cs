namespace Fuse.Judge.Merge;

/// <summary>
///     Splits judge candidates into the maximal subset that compiles cleanly together and the candidates that keep
///     it from compiling, by evaluating subsets of the candidates in memory. The evaluation is the caller's: it
///     forks the shared solution with exactly the named candidates, in the order named, and answers whether that
///     fork introduces no error, with the first error when it does not. The search spends at most twice the
///     candidate count in evaluations. A greedy pass admits each candidate that keeps the growing subset clean; a
///     retry pass then offers each rejected candidate to the finished subset, so a candidate a later candidate
///     makes clean still joins it. What remains rejected is classified while the bound allows: a solo evaluation
///     separates the candidate that fails on its own from the one that only fails with a partner, and a pair
///     evaluation against each subset member names that partner.
/// </summary>
internal static class DeltaBisector
{
    /// <summary>Bisects the candidates into the maximal green subset and the failing candidates, each with its reason.</summary>
    /// <param name="candidateNames">The candidate names, in the order subsets apply them.</param>
    /// <param name="evaluateSubsetAsync">Evaluates one subset of the named candidates: true with no error when the subset compiles cleanly, else false with the first error or conflict.</param>
    /// <param name="cancellationToken">Cancels the search; no evaluation starts once it is cancelled.</param>
    public static async Task<BisectOutcome> BisectAsync(
        IReadOnlyList<string> candidateNames,
        Func<IReadOnlyList<string>, CancellationToken, Task<(bool Clean, string? FirstError)>> evaluateSubsetAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidateNames);
        ArgumentNullException.ThrowIfNull(evaluateSubsetAsync);
        if (candidateNames.Count == 0)
            return new BisectOutcome([], [], new Dictionary<string, string>(StringComparer.Ordinal));

        var budget = 2 * candidateNames.Count;
        var evaluations = 0;
        var cache = new Dictionary<string, (bool Clean, string? FirstError)>(StringComparer.Ordinal);

        async Task<(bool Clean, string? FirstError)?> EvaluateAsync(IReadOnlyList<int> subset)
        {
            if (subset.Count == 0)
                return (true, null);
            var key = string.Join(",", subset);
            if (cache.TryGetValue(key, out var known))
                return known;
            if (evaluations >= budget)
                return null;
            cancellationToken.ThrowIfCancellationRequested();
            evaluations++;
            var result = await evaluateSubsetAsync([.. subset.Select(index => candidateNames[index])], cancellationToken).ConfigureAwait(false);
            cache[key] = result;
            return result;
        }

        var green = new List<int>();
        var rejected = new List<int>();
        var reasons = new Dictionary<int, string>();
        for (var i = 0; i < candidateNames.Count; i++)
        {
            var result = await EvaluateAsync(new List<int>(green) { i }).ConfigureAwait(false);
            if (result is { } evaluated && evaluated.Clean)
            {
                green.Add(i);
                continue;
            }

            rejected.Add(i);
            reasons[i] = "introduces errors with the candidates before it";
            if (result?.FirstError is { Length: > 0 } firstError)
                reasons[i] = firstError;
        }

        foreach (var i in rejected.ToArray())
        {
            var trial = green.Concat([i]).OrderBy(index => index).ToList();
            var result = await EvaluateAsync(trial).ConfigureAwait(false);
            if (result is { } evaluated && evaluated.Clean)
            {
                green = trial;
                rejected.Remove(i);
                reasons.Remove(i);
                continue;
            }

            if (result?.FirstError is { Length: > 0 } retryError)
                reasons[i] = retryError;
        }

        foreach (var i in rejected.ToArray())
        {
            if (NamesAnyOtherCandidate(reasons[i], i, candidateNames))
                continue;
            var solo = await EvaluateAsync([i]).ConfigureAwait(false);
            if (solo is null)
                continue;
            if (!solo.Value.Clean)
            {
                reasons[i] = solo.Value.FirstError is { Length: > 0 } soloError ? soloError : "introduces errors on its own";
                continue;
            }

            foreach (var partner in green)
            {
                var pair = new[] { partner, i }.OrderBy(index => index).ToList();
                var pairResult = await EvaluateAsync(pair).ConfigureAwait(false);
                if (pairResult is null)
                    break;
                if (pairResult.Value.Clean)
                    continue;
                reasons[i] = PairReason(pairResult.Value.FirstError, partner, candidateNames);
                break;
            }
        }

        var failureReasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var i in rejected)
        {
            if (string.IsNullOrWhiteSpace(reasons[i]))
                reasons[i] = "introduces errors with the other candidates";
            failureReasons.TryAdd(candidateNames[i], reasons[i]);
        }

        return new BisectOutcome(
            [.. green.Select(index => candidateNames[index])],
            [.. rejected.Select(index => candidateNames[index])],
            failureReasons);
    }

    /// <summary>The reason for a candidate that compiles on its own but not with the named partner.</summary>
    private static string PairReason(string? diagnostic, int partner, IReadOnlyList<string> candidateNames)
    {
        if (diagnostic is not { Length: > 0 })
            return $"conflicts with '{candidateNames[partner]}'";
        return NamesCandidate(diagnostic, partner, candidateNames)
            ? diagnostic
            : $"conflicts with '{candidateNames[partner]}': {diagnostic}";
    }

    /// <summary>True when the text names the candidate at <paramref name="candidate"/>.</summary>
    private static bool NamesCandidate(string text, int candidate, IReadOnlyList<string> candidateNames) =>
        candidateNames[candidate].Length > 0 && text.Contains(candidateNames[candidate], StringComparison.Ordinal);

    /// <summary>True when the text names any candidate other than the one at <paramref name="candidate"/>.</summary>
    private static bool NamesAnyOtherCandidate(string text, int candidate, IReadOnlyList<string> candidateNames) =>
        candidateNames.Where((_, index) => index != candidate)
            .Any(name => name.Length > 0 && text.Contains(name, StringComparison.Ordinal));
}
