using System.Collections.Concurrent;
namespace Fuse.Paths;

/// <summary>
///     A path pattern against repository-relative paths: segments split on <c>/</c>, where <c>**</c> as a whole segment
///     matches zero or more segments and <c>*</c> and <c>?</c> match inside one segment. A pattern with no wildcards names
///     a file or, when a path lies under it, a directory subtree. How two spellings compare is <see cref="RepoPath"/>'s.
///     A pattern is parsed into segments once (<see cref="Compile"/>) and matched by dynamic programming, so a path
///     with many segments under several <c>**</c> segments costs work proportional to the pattern times the path, never
///     exponential in the number of <c>**</c> segments. <see cref="PatternIndex"/> groups compiled patterns by their
///     first segment, so a lookup tests only the patterns whose first segment can match the path's first segment.
/// </summary>
internal static class PathPattern
{
    /// <summary>The longest pattern a registration or a scoped check accepts.</summary>
    public const int MaxLength = 256;

    /// <summary>How many compiled patterns the shared parse cache holds before it clears whole; a clear only costs a re-parse.</summary>
    private const int MaxCachedPatterns = 4096;

    private static readonly ConcurrentDictionary<string, CompiledPattern> Cache = new(StringComparer.Ordinal);

    /// <summary>
    ///     True when <paramref name="pattern"/> is a pattern: not blank, at most <see cref="MaxLength"/> characters, no
    ///     control characters, no <c>..</c> segment, and <c>**</c> only as a whole segment. <paramref name="normalized"/>
    ///     is then the pattern with forward slashes and no empty segments, so <c>Lib/</c> reads as <c>Lib</c>.
    /// </summary>
    public static bool Normalize(string? pattern, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > MaxLength || pattern.Any(char.IsControl))
            return false;
        if (pattern.Contains("..", StringComparison.Ordinal) && pattern.Replace('\\', '/').Split('/').Any(s => s == ".."))
            return false;
        var segments = pattern.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return false;
        foreach (var segment in segments)
        {
            if (segment == ".")
                continue;
            if (segment.Contains("**", StringComparison.Ordinal) && segment != "**")
                return false;
        }

        var kept = segments.Where(s => s != ".").ToArray();
        if (kept.Length == 0)
            return false;
        normalized = string.Join("/", kept);
        return true;
    }

    /// <summary>
    ///     True when <paramref name="repoRelativePath"/> is under <paramref name="pattern"/>: equal to it, under it when it
    ///     holds no wildcards, or matched by it. Both use forward slashes, as <see cref="RepoPath.Relative"/> writes them.
    ///     The pattern's segments are parsed once and kept in a bounded shared cache, so a caller matching one pattern
    ///     against many paths pays the parse once.
    /// </summary>
    public static bool Matches(string pattern, string repoRelativePath) => Compile(pattern).Matches(repoRelativePath);

    /// <summary>
    ///     <paramref name="pattern"/> parsed into segments, from the shared cache when it was parsed before. The pattern
    ///     reads as <see cref="Normalize"/> writes it; an un-normalized spelling parses the same way, so a trailing
    ///     slash or a backslash reads as it always did.
    /// </summary>
    public static CompiledPattern Compile(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (Cache.TryGetValue(pattern, out var cached))
            return cached;
        if (Cache.Count >= MaxCachedPatterns)
            Cache.Clear();
        return Cache.GetOrAdd(pattern, static key => new CompiledPattern(key, SplitSegments(key)));
    }

    /// <summary>
    ///     The patterns <paramref name="normalizedPatterns"/> name, with every pattern removed that another pattern in
    ///     the list already covers whole, in the order the covering patterns first appear. A directory subtree pattern
    ///     (<c>src/**</c>, or a bare <c>src</c>) covers every pattern under it, and <c>**</c> covers every pattern, so a
    ///     registration naming a folder and files under it holds the folder alone. Only coverage that holds for every
    ///     path is removed; a pattern that covers another only in part stays.
    /// </summary>
    /// <param name="normalizedPatterns">Patterns in normalized form, as <see cref="Normalize"/> writes them.</param>
    public static string[] Compress(IReadOnlyList<string> normalizedPatterns)
    {
        ArgumentNullException.ThrowIfNull(normalizedPatterns);
        var kept = new List<string>(normalizedPatterns.Count);
        foreach (var pattern in normalizedPatterns)
        {
            if (kept.Contains(pattern, StringComparer.Ordinal))
                continue;
            if (kept.Any(covering => Subsumes(covering, pattern)))
                continue;
            kept.RemoveAll(covering => Subsumes(pattern, covering));
            kept.Add(pattern);
        }

        return [.. kept];
    }

    /// <summary>True when every path <paramref name="covered"/> matches is also matched by <paramref name="covering"/>.</summary>
    private static bool Subsumes(string covering, string covered)
    {
        if (string.Equals(covering, covered, StringComparison.Ordinal))
            return true;
        if (covering == "**")
            return true;
        var comparison = RepoPath.Comparison;
        if (covering.EndsWith("/**", StringComparison.Ordinal))
        {
            var prefix = covering[..^3];
            // src/** matches what lies under src, at least one segment down; it does not match src itself.
            return covered.StartsWith(prefix + "/", comparison);
        }

        if (!covering.Contains('*') && !covering.Contains('?'))
            return covered.StartsWith(covering + "/", comparison);
        return false;
    }

    /// <summary>The segments <paramref name="split"/> names, on forward slashes, with empty segments dropped.</summary>
    private static string[] SplitSegments(string split) =>
        split.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>True when <paramref name="segment"/> matches <paramref name="name"/>: <c>*</c> holds any run, <c>?</c> one character.</summary>
    private static bool MatchesSegment(string segment, string name)
    {
        var s = 0;
        var n = 0;
        var star = -1;
        var mark = 0;
        while (n < name.Length)
        {
            if (s < segment.Length && (segment[s] == '?' || SegmentEquals(segment[s], name[n])))
            {
                s++;
                n++;
            }
            else if (s < segment.Length && segment[s] == '*')
            {
                star = s++;
                mark = n;
            }
            else if (star >= 0)
            {
                s = star + 1;
                n = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (s < segment.Length && segment[s] == '*')
            s++;
        return s == segment.Length;
    }

    private static bool SegmentEquals(char a, char b) =>
        RepoPath.Comparison == StringComparison.Ordinal ? a == b : char.ToUpperInvariant(a) == char.ToUpperInvariant(b);

    /// <summary>
    ///     One pattern parsed into its segments. Matching a path is a dynamic-programming table over (pattern
    ///     segment, path segment) pairs with two rows kept, so several <c>**</c> segments against a deep path stay
    ///     proportional to their product. A last <c>**</c> takes at least one segment, as it always did: it names what
    ///     lies under a directory, not the directory itself.
    /// </summary>
    internal sealed class CompiledPattern
    {
        private readonly string[] _segments;

        internal CompiledPattern(string pattern, string[] segments)
        {
            Pattern = pattern;
            _segments = segments;
            HasWildcards = segments.Any(s => s.Contains('*') || s.Contains('?'));
            FirstSegment = segments.Length > 0 ? segments[0] : "";
            FirstSegmentIsLiteral = segments.Length > 0 && FirstSegment != "**" && !FirstSegment.Contains('*') && !FirstSegment.Contains('?');
        }

        /// <summary>The pattern as it was given, in normalized form when the caller normalized it.</summary>
        public string Pattern { get; }

        /// <summary>The pattern's segments, on forward slashes.</summary>
        public IReadOnlyList<string> Segments => _segments;

        /// <summary>True when any segment holds a <c>*</c> or a <c>?</c>.</summary>
        public bool HasWildcards { get; }

        /// <summary>The first segment, or empty when the pattern names no segment.</summary>
        public string FirstSegment { get; }

        /// <summary>True when the first segment is a literal name a first-segment index can bucket by.</summary>
        public bool FirstSegmentIsLiteral { get; }

        /// <summary>The first segment index key: the literal first segment, or null when it cannot bucket.</summary>
        internal string? FirstSegmentKey => FirstSegmentIsLiteral ? FirstSegment : null;

        /// <summary>True when <paramref name="repoRelativePath"/> is matched by this pattern, as <see cref="PathPattern.Matches"/> reads it.</summary>
        public bool Matches(string repoRelativePath)
        {
            var actual = SplitSegments(repoRelativePath);
            if (_segments.Length == 0 || actual.Length == 0)
                return false;
            if (!HasWildcards)
            {
                if (actual.Length < _segments.Length)
                    return false;
                for (var i = 0; i < _segments.Length; i++)
                {
                    if (!string.Equals(_segments[i], actual[i], RepoPath.Comparison))
                        return false;
                }

                return true;
            }

            return MatchesByDynamicProgramming(actual);
        }

        /// <summary>True when this pattern matches <paramref name="actual"/>, by a two-row dynamic-programming table.</summary>
        private bool MatchesByDynamicProgramming(string[] actual)
        {
            var wanted = _segments.Length;
            var have = actual.Length;
            // next[j] says pattern segments after the current one match actual segments from j on.
            var next = new bool[have + 1];
            var current = new bool[have + 1];
            next[have] = true;
            for (var i = wanted - 1; i >= 0; i--)
            {
                if (_segments[i] == "**")
                {
                    if (i == wanted - 1)
                    {
                        // A last ** names what is under a directory, so it takes at least one segment.
                        for (var j = 0; j <= have; j++)
                            current[j] = j < have;
                    }
                    else
                    {
                        // ** takes zero segments (next[j]) or one more segment (current[j + 1], computed first).
                        current[have] = next[have];
                        for (var j = have - 1; j >= 0; j--)
                            current[j] = next[j] || current[j + 1];
                    }
                }
                else
                {
                    current[have] = false;
                    for (var j = have - 1; j >= 0; j--)
                        current[j] = MatchesSegment(_segments[i], actual[j]) && next[j + 1];
                }

                (next, current) = (current, next);
            }

            return next[0];
        }
    }

    /// <summary>
    ///     A set of patterns grouped by their first segment, so testing one path against many patterns skips every
    ///     pattern whose literal first segment is not the path's first segment. Patterns whose first segment holds a
    ///     wildcard are tested against every path. Results keep the order the patterns were given in.
    /// </summary>
    internal sealed class PatternIndex
    {
        private readonly CompiledPattern[] _all;
        private readonly Dictionary<string, List<CompiledPattern>> _byFirstSegment;
        private readonly List<CompiledPattern> _wildcardFirst = [];

        /// <param name="normalizedPatterns">Patterns in normalized form, as <see cref="PathPattern.Normalize"/> writes them.</param>
        public PatternIndex(IEnumerable<string> normalizedPatterns)
        {
            ArgumentNullException.ThrowIfNull(normalizedPatterns);
            _byFirstSegment = new Dictionary<string, List<CompiledPattern>>(
                RepoPath.Comparison == StringComparison.OrdinalIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var patterns = normalizedPatterns.Select(Compile).ToArray();
            _all = patterns;
            foreach (var pattern in patterns)
            {
                if (pattern.FirstSegmentKey is { } key)
                {
                    if (!_byFirstSegment.TryGetValue(key, out var bucket))
                        _byFirstSegment[key] = bucket = [];
                    bucket.Add(pattern);
                }
                else
                {
                    _wildcardFirst.Add(pattern);
                }
            }
        }

        /// <summary>How many patterns the index holds.</summary>
        public int Count => _all.Length;

        /// <summary>True when at least one pattern in the index matches <paramref name="repoRelativePath"/>.</summary>
        public bool MatchesAny(string repoRelativePath)
        {
            foreach (var pattern in CandidatesOf(repoRelativePath))
            {
                if (pattern.Matches(repoRelativePath))
                    return true;
            }

            return false;
        }

        /// <summary>Every pattern in the index that matches <paramref name="repoRelativePath"/>, in the order they were given.</summary>
        public IReadOnlyList<string> MatchingPatterns(string repoRelativePath)
        {
            var candidates = CandidatesOf(repoRelativePath);
            if (candidates.Count == 0)
                return [];
            var matched = new HashSet<CompiledPattern>();
            foreach (var pattern in candidates)
            {
                if (pattern.Matches(repoRelativePath))
                    matched.Add(pattern);
            }

            if (matched.Count == 0)
                return [];
            return [.. _all.Where(matched.Contains).Select(p => p.Pattern)];
        }

        /// <summary>The patterns whose first segment can match <paramref name="repoRelativePath"/>'s first segment.</summary>
        private List<CompiledPattern> CandidatesOf(string repoRelativePath)
        {
            var actual = SplitSegments(repoRelativePath);
            if (actual.Length == 0 || _all.Length == 0)
                return [];
            var candidates = new List<CompiledPattern>(_wildcardFirst);
            if (_byFirstSegment.TryGetValue(actual[0], out var bucket))
                candidates.AddRange(bucket);
            return candidates;
        }
    }
}
