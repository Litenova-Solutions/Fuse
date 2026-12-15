namespace Fuse.Judge.Merge;

/// <summary>
///     Splits judge candidates into the maximal subset that compiles cleanly together and the candidates that keep
///     it from compiling, by evaluating subsets of the candidates in memory. The evaluation is the caller's: it
///     forks the shared solution with exactly the named candidates, in the order named, and answers whether that
///     fork introduces no error, with the first error when it does not. The search spends at most twice the
///     candidate count in evaluations. A greedy pass admits each candidate that keeps the growing subset clean; a
///     retry loop then offers each rejected candidate to the finished subset again and again until a whole pass
///     admits nobody, so a candidate a later candidate makes clean still joins it, however long the chain that
///     makes it clean is. What remains rejected is classified while the bound allows: a solo evaluation
///     separates the candidate that fails on its own from the one that only fails with a partner, and a pair
///     evaluation against each subset member names that partner. A candidate the bound leaves unclassified is
///     listed in <see cref="BisectOutcome.UnclassifiedCandidates"/>, never with a reason the evaluations did not earn. Subsets are
///     index sets throughout: the cache, the green subset, and the rejected set hold candidate indexes, never
///     names, so two candidates that share a name stay two candidates.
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

        async Task<(bool Clean, string? FirstError)?> EvaluateAsync(IEnumerable<int> subset)
        {
            var sorted = subset.OrderBy(index => index).ToList();
            if (sorted.Count == 0)
                return (true, null);
            var key = string.Join(",", sorted);
            if (cache.TryGetValue(key, out var known))
                return known;
            if (evaluations >= budget)
                return null;
            cancellationToken.ThrowIfCancellationRequested();
            evaluations++;
            var result = await evaluateSubsetAsync([.. sorted.Select(index => candidateNames[index])], cancellationToken).ConfigureAwait(false);
            cache[key] = result;
            return result;
        }

        var green = new HashSet<int>();
        var rejected = new HashSet<int>();
        var reasons = new Dictionary<int, string>();
        var unclassified = new HashSet<int>();

        void Reject(int index, (bool Clean, string? FirstError)? result, string fallback)
        {
            rejected.Add(index);
            if (result?.FirstError is { Length: > 0 } firstError)
            {
                reasons[index] = firstError;
                unclassified.Remove(index);
            }
            else if (result is null)
            {
                reasons.TryAdd(index, fallback);
                unclassified.Add(index);
            }
            else
            {
                reasons[index] = fallback;
            }
        }

        for (var i = 0; i < candidateNames.Count; i++)
        {
            var trial = new List<int>(green) { i };
            var result = await EvaluateAsync(trial).ConfigureAwait(false);
            if (result is { } evaluated && evaluated.Clean)
            {
                green.Add(i);
                continue;
            }

            Reject(i, result, "introduces errors with the candidates before it");
        }

        // Retry to a fixpoint: a candidate admitted in one pass can make an earlier rejection clean in the next,
        // so passes repeat while the previous pass admitted somebody. The evaluation bound still caps the work:
        // past it, evaluations answer null and the candidate stays unclassified below.
        var progress = true;
        while (progress && rejected.Count > 0)
        {
            progress = false;
            foreach (var i in rejected.OrderBy(index => index).ToArray())
            {
                if (!rejected.Contains(i))
                    continue;
                var trial = new List<int>(green) { i };
                var result = await EvaluateAsync(trial).ConfigureAwait(false);
                if (result is { } evaluated && evaluated.Clean)
                {
                    green.Add(i);
                    rejected.Remove(i);
                    reasons.Remove(i);
                    unclassified.Remove(i);
                    progress = true;
                    continue;
                }

                if (result?.FirstError is { Length: > 0 } retryError)
                {
                    reasons[i] = retryError;
                    unclassified.Remove(i);
                }
                else if (result is null)
                {
                    unclassified.Add(i);
                }
            }
        }

        foreach (var i in rejected.OrderBy(index => index).ToArray())
        {
            if (reasons.TryGetValue(i, out var reason) && NamesAnyOtherCandidate(reason, i, candidateNames))
            {
                unclassified.Remove(i);
                continue;
            }

            var solo = await EvaluateAsync([i]).ConfigureAwait(false);
            if (solo is null)
            {
                unclassified.Add(i);
                continue;
            }

            if (!solo.Value.Clean)
            {
                reasons[i] = solo.Value.FirstError is { Length: > 0 } soloError ? soloError : "introduces errors on its own";
                unclassified.Remove(i);
                continue;
            }

            var classified = false;
            var budgetExhausted = false;
            foreach (var partner in green.OrderBy(index => index))
            {
                var pairResult = await EvaluateAsync([partner, i]).ConfigureAwait(false);
                if (pairResult is null)
                {
                    budgetExhausted = true;
                    break;
                }

                if (pairResult.Value.Clean)
                    continue;
                reasons[i] = PairReason(pairResult.Value.FirstError, partner, candidateNames);
                classified = true;
                break;
            }

            if (classified)
                unclassified.Remove(i);
            else if (budgetExhausted)
                unclassified.Add(i);
        }

        var failureReasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var i in rejected.OrderBy(index => index))
        {
            if (!reasons.TryGetValue(i, out var reason) || string.IsNullOrWhiteSpace(reason))
                reason = "introduces errors with the other candidates";
            failureReasons.TryAdd(candidateNames[i], reason);
        }

        return new BisectOutcome(
            [.. green.OrderBy(index => index).Select(index => candidateNames[index])],
            [.. rejected.OrderBy(index => index).Select(index => candidateNames[index])],
            failureReasons,
            [.. rejected.OrderBy(index => index).Where(unclassified.Contains).Select(index => candidateNames[index])]);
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
