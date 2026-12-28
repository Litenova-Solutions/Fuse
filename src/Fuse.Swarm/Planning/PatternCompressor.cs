using Fuse.Identity;
namespace Fuse.Planning;

/// <summary>
///     Compresses the exact owned files of one slice into at most <see cref="PlanLimits.MaxPatternsPerRegistration"/>
///     ownership patterns: a directory whose scoped files are all owned collapses to one
///     <c>directory/**</c> subtree pattern, and every other owned file keeps its exact path. A directory
///     holding any file the slice does not own is never collapsed, so a compressed pattern never claims an
///     unowned sibling. When even the exact files cannot fit the decided maximum, compression refuses
///     instead of claiming files the slice does not own.
/// </summary>
internal static class PatternCompressor
{
    /// <summary>The decided maximum number of patterns one slice carries.</summary>
    internal const int MaxPatterns = PlanLimits.MaxPatternsPerRegistration;

    /// <summary>
    ///     The patterns naming exactly <paramref name="ownedFiles"/> among <paramref name="scopedFiles"/>:
    ///     topmost fully owned directories as <c>directory/**</c>, the rest as exact files, sorted ordinally.
    /// </summary>
    /// <param name="ownedFiles">Repository-relative files the slice owns.</param>
    /// <param name="scopedFiles">Every file in the plan scope; owned files missing here still count as owned.</param>
    /// <returns>At most <see cref="MaxPatterns"/> patterns matching no scoped file outside the slice.</returns>
    /// <exception cref="InvalidOperationException">
    ///     The owned files need more than <see cref="MaxPatterns"/> patterns without claiming an unowned file.
    /// </exception>
    public static string[] Compress(IReadOnlyList<string> ownedFiles, IReadOnlyList<string> scopedFiles)
    {
        ArgumentNullException.ThrowIfNull(ownedFiles);
        ArgumentNullException.ThrowIfNull(scopedFiles);
        var owned = NormalizeAll(ownedFiles);
        if (owned.Count == 0)
            return [];
        var ownedSet = owned.ToHashSet(StringComparer.Ordinal);
        var scoped = NormalizeAll(scopedFiles);
        scoped.UnionWith(owned);

        // Every directory that holds scoped files, shallowest first, so a fully owned ancestor wins whole.
        var directories = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in scoped)
        {
            var slash = file.IndexOf('/');
            while (slash > 0)
            {
                directories.Add(file[..slash]);
                slash = file.IndexOf('/', slash + 1);
            }
        }

        var fullyOwned = directories
            .Where(directory => scoped
                .Where(file => file.StartsWith(directory + "/", StringComparison.Ordinal))
                .All(ownedSet.Contains))
            .ToArray();

        var patterns = new List<string>();
        var covered = new List<string>();
        foreach (var directory in fullyOwned.OrderBy(d => d.Count(c => c == '/')).ThenBy(d => d, StringComparer.Ordinal))
        {
            if (covered.Any(prefix => directory.StartsWith(prefix + "/", StringComparison.Ordinal)))
                continue;
            covered.Add(directory);
            patterns.Add(directory + "/**");
        }

        if (covered.Count == 0 && scoped.SetEquals(owned))
            patterns.Add("**");
        else
        {
            foreach (var file in owned.OrderBy(file => file, StringComparer.Ordinal))
            {
                if (covered.Any(prefix => file.StartsWith(prefix + "/", StringComparison.Ordinal)))
                    continue;
                patterns.Add(file);
            }
        }

        patterns.Sort(StringComparer.Ordinal);
        if (patterns.Count > MaxPatterns)
        {
            throw new InvalidOperationException(
                $"owned files need {patterns.Count} patterns after directory subtree compression, more than the decided maximum of {MaxPatterns}; split the slice or narrow its scope");
        }

        return [.. patterns];
    }

    /// <summary>
    ///     The distinct normalized forms of <paramref name="files"/>: trimmed, on forward slashes, empties dropped.
    /// </summary>
    /// <param name="files">Repository-relative paths as given.</param>
    /// <returns>The normalized distinct paths.</returns>
    private static HashSet<string> NormalizeAll(IEnumerable<string> files)
    {
        var normalized = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file))
                continue;
            var path = file.Trim().Replace('\\', '/');
            if (path.Length > 0)
                normalized.Add(path);
        }

        return normalized;
    }
}
