using System.Text.Json;
using Fuse.Paths;
using Fuse.Planning;
namespace Fuse.Engine.Routing;

/// <summary>
///     Filters a plan's tracked files to its named scopes and parses authored slice JSON. The scope test is
///     the repository's own because it reads paths through the root; the authored parsing is pure.
/// </summary>
internal sealed class PlanScopeFilter
{
    private readonly RepoRoot _root;

    /// <summary>Creates the filter for one repository.</summary>
    /// <param name="root">The repository.</param>
    public PlanScopeFilter(RepoRoot root)
    {
        _root = root;
    }

    /// <summary>The scoped tracked files, refusing a scope that names no tracked file.</summary>
    /// <param name="tracked">Every tracked repository-relative file.</param>
    /// <param name="scopes">The named scopes, or empty for the whole repository.</param>
    /// <param name="error">Why a scope refused, or null.</param>
    /// <returns>The scoped files.</returns>
    internal string[] ScopedTracked(string[] tracked, string[] scopes, out string? error)
    {
        error = null;
        if (scopes.Length == 0)
            return tracked;
        var scoped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in scopes)
        {
            var matches = tracked.Where(path => MatchesTracked(_root, path, scope)).ToArray();
            if (matches.Length == 0)
            {
                error = $"scope '{scope}' matches no files in this repository";
                return [];
            }

            scoped.UnionWith(matches);
        }

        return [.. scoped.OrderBy(path => path, StringComparer.Ordinal)];
    }

    /// <summary>True when <paramref name="spec"/> names the tracked file <paramref name="relative"/>.</summary>
    /// <param name="root">The repository root, for rooted specifications.</param>
    /// <param name="relative">The tracked repository-relative path.</param>
    /// <param name="spec">The path specification as named.</param>
    /// <returns>True when the specification covers the file.</returns>
    private static bool MatchesTracked(RepoRoot root, string relative, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return false;
        var text = spec.Trim().Replace('\\', '/');
        if (text is "." or "./")
            return true;
        var rooted = text.StartsWith('/') || (text.Length > 1 && char.IsLetter(text[0]) && text[1] == ':');
        if (rooted)
        {
            var wanted = text.TrimEnd('/');
            var full = Path.GetFullPath(Path.Combine(root.Path, relative)).Replace('\\', '/');
            return string.Equals(full, wanted, root.PathComparison)
                   || full.StartsWith(wanted + "/", root.PathComparison);
        }

        return PathPattern.Matches(text.TrimEnd('/'), relative);
    }

    /// <summary>
    ///     Parses authored slice JSON objects: <c>sliceId</c> and <c>ownedFiles</c> required, <c>wave</c>,
    ///     <c>role</c>, and <c>dependencies</c> optional with wave 0 and role <c>backend</c> as defaults.
    /// </summary>
    /// <param name="authoredJson">One JSON object per authored slice.</param>
    /// <param name="error">Why parsing refused, or null.</param>
    /// <returns>The authored slices, or null with <paramref name="error"/>.</returns>
    internal static PlanCompiler.AuthoredSlice[]? ParseAuthored(string[] authoredJson, out string? error)
    {
        error = null;
        var slices = new List<PlanCompiler.AuthoredSlice>();
        for (var i = 0; i < authoredJson.Length; i++)
        {
            try
            {
                using var document = JsonDocument.Parse(authoredJson[i]);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = $"authored slice {i + 1} is not a JSON object";
                    return null;
                }

                var sliceId = GetString(root, "sliceId") ?? "";
                var wave = root.TryGetProperty("wave", out var waveElement) && waveElement.ValueKind == JsonValueKind.Number
                    ? waveElement.GetInt32()
                    : 0;
                var role = GetString(root, "role") ?? "backend";
                var owned = GetStringArray(root, "ownedFiles");
                if (owned is null)
                {
                    error = $"authored slice {i + 1} needs an ownedFiles array";
                    return null;
                }

                slices.Add(new PlanCompiler.AuthoredSlice(
                    sliceId, wave, role, owned, GetStringArray(root, "dependencies") ?? []));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                error = $"authored slice {i + 1} does not read: {e.Message}";
                return null;
            }
        }

        return [.. slices];
    }

    /// <summary>One string property of <paramref name="element"/>, or null.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The string value, or null.</returns>
    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>One string array property of <paramref name="element"/>, or null when absent or not strings.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The strings, or null.</returns>
    private static string[]? GetStringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return null;
        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return null;
            items.Add(item.GetString() ?? "");
        }

        return [.. items];
    }
}
