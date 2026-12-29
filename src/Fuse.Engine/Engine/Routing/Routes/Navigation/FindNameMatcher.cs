using Fuse.Graph;
using Microsoft.CodeAnalysis;
namespace Fuse.Engine.Routing;

/// <summary>
///     The pure name matching of a find request: exact, prefix, substring and glob name matches, base-type
///     pattern matches, and the project filter test.
/// </summary>
internal static class FindNameMatcher
{
    /// <summary>Whether <paramref name="name"/> matches <paramref name="query"/> and how closely.</summary>
    /// <param name="name">The declared name to test.</param>
    /// <param name="query">The query, which may hold <c>*</c> and <c>?</c> wildcards.</param>
    /// <param name="rank">The match rank: 0 exact, 1 prefix or wildcard, 2 substring.</param>
    /// <returns>True when the name matches.</returns>
    internal static bool NameMatches(string name, string query, out int rank)
    {
        if (HasWildcard(query))
        {
            rank = 1;
            return GlobMatches(query, name);
        }

        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 0;
            return true;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 1;
            return true;
        }

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 2;
            return true;
        }

        rank = int.MaxValue;
        return false;
    }

    /// <summary>Whether a declared base type name matches a base-type pattern, by simple name, ignoring case, or by wildcard.</summary>
    /// <param name="baseName">The declared base type simple name.</param>
    /// <param name="pattern">The base type pattern, which may be qualified or hold wildcards.</param>
    /// <returns>True when the base name matches.</returns>
    internal static bool BaseMatches(string baseName, string pattern)
    {
        if (HasWildcard(pattern))
            return GlobMatches(pattern, baseName);
        return string.Equals(baseName, pattern, StringComparison.OrdinalIgnoreCase)
            || string.Equals(baseName, RightmostSegment(pattern), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a base-type pattern holds a <c>*</c> or <c>?</c> wildcard.</summary>
    /// <param name="pattern">The pattern to test.</param>
    /// <returns>True when the pattern has a wildcard.</returns>
    internal static bool HasWildcard(string pattern) => pattern.Contains('*') || pattern.Contains('?');

    /// <summary>The last dot-separated segment of a qualified name, which is its simple name.</summary>
    /// <param name="qualified">The qualified name.</param>
    /// <returns>The segment after the last dot, or the whole name when it has no dot.</returns>
    internal static string RightmostSegment(string qualified) => qualified[(qualified.LastIndexOf('.') + 1)..];

    /// <summary>Matches <paramref name="text"/> against a glob pattern that holds <c>*</c> and <c>?</c>, ignoring case.</summary>
    /// <param name="pattern">The glob pattern.</param>
    /// <param name="text">The text to match.</param>
    /// <returns>True when the whole text matches the whole pattern.</returns>
    internal static bool GlobMatches(string pattern, string text)
    {
        var patternIndex = 0;
        var textIndex = 0;
        var starIndex = -1;
        var starText = 0;
        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '?' || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(text[textIndex])))
            {
                patternIndex++;
                textIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                starText = textIndex;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                textIndex = ++starText;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    /// <summary>The 1-based line number of <paramref name="token"/> in <paramref name="tree"/>.</summary>
    /// <param name="tree">The tree the token comes from.</param>
    /// <param name="token">The token to place.</param>
    /// <returns>The line number, or 1 when the token has no span.</returns>
    internal static int LineOf(SyntaxTree tree, SyntaxToken token) =>
        token.Span.Length == 0 ? 1 : tree.GetLineSpan(token.Span).StartLinePosition.Line + 1;

    /// <summary>Whether <paramref name="project"/> is the one <paramref name="filter"/> names, by name, file name, or path.</summary>
    /// <param name="project">The evaluated project.</param>
    /// <param name="filter">The project name or project file path.</param>
    /// <returns>True when the project matches the filter.</returns>
    internal static bool ProjectMatches(ProjectNode project, string filter)
    {
        var trimmed = filter.Trim();
        if (string.Equals(project.Name, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.Path.Relative, trimmed, StringComparison.OrdinalIgnoreCase))
            return true;
        var fileName = Path.GetFileName(project.Path.Relative);
        return string.Equals(fileName, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(fileName), trimmed, StringComparison.OrdinalIgnoreCase);
    }
}
