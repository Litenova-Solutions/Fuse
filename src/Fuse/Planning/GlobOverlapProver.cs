using Fuse.Paths;
namespace Fuse.Planning;

/// <summary>
///     Proves whether two repository-relative glob pattern sets can match a common path, by intersecting
///     their segment automata. Patterns read as <see cref="PathPattern"/> reads them: segments split on
///     <c>/</c>, <c>*</c> and <c>?</c> match inside one segment, <c>**</c> as a whole segment matches zero or
///     more segments (at least one when it is the last segment), and a pattern with no wildcards also matches
///     everything under it, so a directory subtree pattern is prefix-closed. How two spellings compare is the
///     caller's filesystem case rule: pass <c>caseSensitive: false</c> on a case-insensitive volume. Negation
///     (<c>!</c>) and path traversal (<c>..</c>) are refused explicitly instead of being read as literals,
///     because a pattern that escapes or excludes never names ownership safely.
/// </summary>
internal static class GlobOverlapProver
{
    /// <summary>
    ///     True when <paramref name="pattern"/> is a prover pattern: not blank, at most
    ///     <see cref="PathPattern.MaxLength"/> characters, no control characters, no <c>..</c> segment, no
    ///     segment starting with <c>!</c>, and <c>**</c> only as a whole segment.
    /// </summary>
    /// <param name="pattern">The pattern to validate.</param>
    /// <param name="error">Why the pattern is refused, or null when it is accepted.</param>
    /// <returns>True when the pattern is accepted.</returns>
    public static bool Validate(string? pattern, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "pattern is empty";
            return false;
        }

        if (pattern.Length > PathPattern.MaxLength || pattern.Any(char.IsControl))
        {
            error = $"pattern '{pattern}' is not a valid path pattern";
            return false;
        }

        var segments = pattern.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment != ".").ToArray();
        if (segments.Length == 0)
        {
            error = $"pattern '{pattern}' is not a valid path pattern";
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment == "..")
            {
                error = $"pattern '{pattern}' contains a '..' segment, which path traversal refuses";
                return false;
            }

            if (segment.StartsWith('!'))
            {
                error = $"pattern '{pattern}' uses '!' negation, which ownership patterns refuse";
                return false;
            }

            if (segment.Contains("**", StringComparison.Ordinal) && segment != "**")
            {
                error = $"pattern '{pattern}' is not a valid path pattern: '**' must be a whole segment";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     True when some repository-relative path matches both patterns.
    /// </summary>
    /// <param name="first">The first pattern.</param>
    /// <param name="second">The second pattern.</param>
    /// <param name="caseSensitive">True when the filesystem compares path spellings ordinally.</param>
    /// <returns>True when the patterns overlap.</returns>
    /// <exception cref="ArgumentException">A pattern is refused by <see cref="Validate"/>.</exception>
    public static bool Overlaps(string first, string second, bool caseSensitive)
    {
        if (!Validate(first, out var firstError))
            throw new ArgumentException(firstError);
        if (!Validate(second, out var secondError))
            throw new ArgumentException(secondError);
        return SegmentsOverlap(SegmentsOf(first), SegmentsOf(second), caseSensitive);
    }

    /// <summary>
    ///     True when any pattern of <paramref name="first"/> overlaps any pattern of <paramref name="second"/>.
    /// </summary>
    /// <param name="first">The first pattern set.</param>
    /// <param name="second">The second pattern set.</param>
    /// <param name="caseSensitive">True when the filesystem compares path spellings ordinally.</param>
    /// <returns>True when the sets overlap.</returns>
    /// <exception cref="ArgumentException">A pattern is refused by <see cref="Validate"/>.</exception>
    public static bool AnyOverlap(
        IReadOnlyList<string> first,
        IReadOnlyList<string> second,
        bool caseSensitive) => FindOverlap(first, second, caseSensitive) is not null;

    /// <summary>
    ///     The first overlapping pair, in the order the patterns are given, or null when the sets are disjoint.
    /// </summary>
    /// <param name="first">The first pattern set.</param>
    /// <param name="second">The second pattern set.</param>
    /// <param name="caseSensitive">True when the filesystem compares path spellings ordinally.</param>
    /// <returns>The overlapping pair, or null.</returns>
    /// <exception cref="ArgumentException">A pattern is refused by <see cref="Validate"/>.</exception>
    public static (string First, string Second)? FindOverlap(
        IReadOnlyList<string> first,
        IReadOnlyList<string> second,
        bool caseSensitive)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        foreach (var pattern in first)
        {
            if (!Validate(pattern, out var error))
                throw new ArgumentException(error);
        }

        foreach (var pattern in second)
        {
            if (!Validate(pattern, out var error))
                throw new ArgumentException(error);
        }

        foreach (var firstPattern in first)
        {
            var firstSegments = SegmentsOf(firstPattern);
            foreach (var secondPattern in second)
            {
                if (SegmentsOverlap(firstSegments, SegmentsOf(secondPattern), caseSensitive))
                    return (firstPattern, secondPattern);
            }
        }

        return null;
    }

    /// <summary>The segments <paramref name="pattern"/> names, on forward slashes, with empty and <c>.</c> segments dropped.</summary>
    /// <param name="pattern">A validated pattern.</param>
    /// <returns>Its segments.</returns>
    private static string[] SegmentsOf(string pattern) =>
        [.. pattern.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".")];

    /// <summary>True when no segment of <paramref name="segments"/> holds a wildcard.</summary>
    /// <param name="segments">Pattern segments.</param>
    /// <returns>True for a literal pattern, which matches everything under it as well.</returns>
    private static bool IsLiteral(string[] segments) =>
        segments.All(segment => !segment.Contains('*') && !segment.Contains('?'));

    /// <summary>
    ///     True when a path matches both segment lists. The search walks pairs of segment positions with a
    ///     breadth-first automaton: a <c>**</c> segment may skip (except a last one, which must consume at
    ///     least one segment), stay while consuming segments, or be consumed against the other side, and a
    ///     literal pattern that has consumed all its segments stays open for any suffix.
    /// </summary>
    /// <param name="first">The first pattern's segments.</param>
    /// <param name="second">The second pattern's segments.</param>
    /// <param name="caseSensitive">True when segment spellings compare ordinally.</param>
    /// <returns>True when a common path exists.</returns>
    private static bool SegmentsOverlap(string[] first, string[] second, bool caseSensitive)
    {
        var firstLiteral = IsLiteral(first);
        var secondLiteral = IsLiteral(second);
        var start = new State(0, 0, false, false);
        var seen = new HashSet<State> { start };
        var queue = new Queue<State>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            if (CanFinish(state, first, second))
                return true;
            foreach (var next in Successors(state, first, second, firstLiteral, secondLiteral, caseSensitive))
            {
                if (seen.Add(next))
                    queue.Enqueue(next);
            }
        }

        return false;
    }

    /// <summary>True when the path built so far can end here under both patterns.</summary>
    /// <param name="state">The automaton state.</param>
    /// <param name="first">The first pattern's segments.</param>
    /// <param name="second">The second pattern's segments.</param>
    /// <returns>True when both patterns accept an ending here.</returns>
    private static bool CanFinish(State state, string[] first, string[] second) =>
        CanFinishOne(state.First, state.FirstFed, first)
        && CanFinishOne(state.Second, state.SecondFed, second);

    /// <summary>True when one pattern accepts an ending at segment <paramref name="index"/>.</summary>
    /// <param name="index">The next unconsumed segment.</param>
    /// <param name="fed">True when a last <c>**</c> segment already consumed at least one segment.</param>
    /// <param name="segments">The pattern's segments.</param>
    /// <returns>True when the pattern may end here.</returns>
    private static bool CanFinishOne(int index, bool fed, string[] segments) =>
        index >= segments.Length
        || (index == segments.Length - 1 && segments[index] == "**" && fed);

    /// <summary>Every state reachable by skipping a <c>**</c> or by consuming one common segment.</summary>
    /// <param name="state">The automaton state.</param>
    /// <param name="first">The first pattern's segments.</param>
    /// <param name="second">The second pattern's segments.</param>
    /// <param name="firstLiteral">True when the first pattern holds no wildcard.</param>
    /// <param name="secondLiteral">True when the second pattern holds no wildcard.</param>
    /// <param name="caseSensitive">True when segment spellings compare ordinally.</param>
    /// <returns>The successor states.</returns>
    private static IEnumerable<State> Successors(
        State state,
        string[] first,
        string[] second,
        bool firstLiteral,
        bool secondLiteral,
        bool caseSensitive)
    {
        if (state.First < first.Length - 1 && first[state.First] == "**")
            yield return state with { First = state.First + 1, FirstFed = false };
        if (state.Second < second.Length - 1 && second[state.Second] == "**")
            yield return state with { Second = state.Second + 1, SecondFed = false };

        foreach (var firstMove in Moves(state.First, first, firstLiteral))
        {
            foreach (var secondMove in Moves(state.Second, second, secondLiteral))
            {
                if (firstMove.Constraint is { } firstConstraint
                    && secondMove.Constraint is { } secondConstraint
                    && !SegmentOverlaps(firstConstraint, secondConstraint, caseSensitive))
                    continue;
                yield return new State(firstMove.Next, secondMove.Next, firstMove.Fed, secondMove.Fed);
            }
        }
    }

    /// <summary>The ways one pattern consumes exactly one more path segment from <paramref name="index"/>.</summary>
    /// <param name="index">The next unconsumed segment.</param>
    /// <param name="segments">The pattern's segments.</param>
    /// <param name="literal">True when the pattern holds no wildcard.</param>
    /// <returns>The consuming moves; a null constraint matches any segment.</returns>
    private static IEnumerable<Move> Moves(int index, string[] segments, bool literal)
    {
        if (index >= segments.Length)
        {
            // A literal pattern that consumed its segments stays open for any suffix.
            if (literal)
                yield return new Move(index, false, null);
            yield break;
        }

        var segment = segments[index];
        if (segment == "**")
            yield return new Move(index, index == segments.Length - 1, null);
        else
            yield return new Move(index + 1, false, segment);
    }

    /// <summary>True when one path segment can match both segment patterns.</summary>
    /// <param name="first">The first segment pattern.</param>
    /// <param name="second">The second segment pattern.</param>
    /// <param name="caseSensitive">True when spellings compare ordinally.</param>
    /// <returns>True when the segment patterns share a string.</returns>
    private static bool SegmentOverlaps(string first, string second, bool caseSensitive)
    {
        var seen = new HashSet<(int, int)> { (0, 0) };
        var queue = new Queue<(int First, int Second)>();
        queue.Enqueue((0, 0));
        while (queue.Count > 0)
        {
            var (i, j) = queue.Dequeue();
            if (i == first.Length && j == second.Length)
                return true;
            // A '*' may skip without consuming.
            if (i < first.Length && first[i] == '*')
            {
                if (seen.Add((i + 1, j)))
                    queue.Enqueue((i + 1, j));
            }

            if (j < second.Length && second[j] == '*')
            {
                if (seen.Add((i, j + 1)))
                    queue.Enqueue((i, j + 1));
            }

            foreach (var (nextI, firstLiteral) in Consumes(first, i))
            {
                foreach (var (nextJ, secondLiteral) in Consumes(second, j))
                {
                    if (firstLiteral is { } a && secondLiteral is { } b && !CharsOverlap(a, b, caseSensitive))
                        continue;
                    if (seen.Add((nextI, nextJ)))
                        queue.Enqueue((nextI, nextJ));
                }
            }
        }

        return false;
    }

    /// <summary>The ways a segment pattern consumes one character at <paramref name="index"/>.</summary>
    /// <param name="segment">The segment pattern.</param>
    /// <param name="index">The next unconsumed character.</param>
    /// <returns>The next positions with the literal consumed, or null for any character.</returns>
    private static IEnumerable<(int Next, char? Literal)> Consumes(string segment, int index)
    {
        if (index >= segment.Length)
            yield break;
        char current = segment[index];
        if (current == '*')
            yield return (index, null);
        else if (current == '?')
            yield return (index + 1, null);
        else
            yield return (index + 1, current);
    }

    /// <summary>True when two literal characters can both match one character.</summary>
    /// <param name="first">The first literal character.</param>
    /// <param name="second">The second literal character.</param>
    /// <param name="caseSensitive">True when spellings compare ordinally.</param>
    /// <returns>True when the characters agree.</returns>
    private static bool CharsOverlap(char first, char second, bool caseSensitive) =>
        caseSensitive
            ? first == second
            : char.ToUpperInvariant(first) == char.ToUpperInvariant(second);

    /// <summary>One pair-automaton state: both segment positions and whether each last <c>**</c> consumed a segment.</summary>
    /// <param name="First">Next unconsumed segment of the first pattern.</param>
    /// <param name="Second">Next unconsumed segment of the second pattern.</param>
    /// <param name="FirstFed">True when the first pattern's last <c>**</c> consumed a segment.</param>
    /// <param name="SecondFed">True when the second pattern's last <c>**</c> consumed a segment.</param>
    private sealed record State(int First, int Second, bool FirstFed, bool SecondFed);

    /// <summary>One way a pattern consumes a segment: its next position, its <c>**</c> fed flag, and its segment constraint.</summary>
    /// <param name="Next">Next unconsumed segment.</param>
    /// <param name="Fed">True when a last <c>**</c> consumed this segment.</param>
    /// <param name="Constraint">The segment pattern this move requires, or null for any segment.</param>
    private sealed record Move(int Next, bool Fed, string? Constraint);
}
