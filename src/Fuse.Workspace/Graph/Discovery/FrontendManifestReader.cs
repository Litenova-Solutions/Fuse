using System.Text.Json;
using System.Text.Json.Nodes;
using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     Reads one frontend package manifest (<c>package.json</c>) as JSONC: the dependency names, scripts and test
///     runner it declares, and the package manager its declaration or nearest lockfile names. A manifest that does
///     not read leaves the package with the defaults this reader can still prove.
/// </summary>
internal sealed class FrontendManifestReader
{
    /// <summary>A JSONC document: comments and trailing commas are tolerated, as editors write them in configurations.</summary>
    internal JsonObject? ParseJsonObject(string absolute)
    {
        try
        {
            var text = System.Text.Encoding.UTF8.GetString(SharedRead.AllBytes(absolute));
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            return JsonNode.Parse(text, new JsonNodeOptions(), options) as JsonObject;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal string? JsonString(JsonNode? node)
    {
        try
        {
            return node?.GetValue<string>();
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Every package name the manifest's dependency groups declare, compared ignoring case.</summary>
    internal HashSet<string> DependencyNames(JsonObject? manifest)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in new[] { "dependencies", "devDependencies", "peerDependencies", "optionalDependencies" })
        {
            if (manifest?[group] is JsonObject declared)
                names.UnionWith(declared.Select(pair => pair.Key));
        }

        return names;
    }

    /// <summary>The manifest's script names and their commands.</summary>
    internal Dictionary<string, string> ScriptsOf(JsonObject? manifest)
    {
        var scripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (manifest?["scripts"] is JsonObject declared)
        {
            foreach (var pair in declared)
            {
                if (JsonString(pair.Value) is { } command)
                    scripts[pair.Key] = command;
            }
        }

        return scripts;
    }

    internal string? FirstScript(Dictionary<string, string> scripts, params string[] names)
    {
        foreach (var name in names)
        {
            if (scripts.ContainsKey(name))
                return name;
        }

        return null;
    }

    /// <summary>The test runner the dependencies name, or the one the <c>test</c> script runs when they name none.</summary>
    internal string TestRunnerOf(HashSet<string> dependencies, Dictionary<string, string> scripts)
    {
        if (dependencies.Contains("vitest"))
            return "vitest";
        if (dependencies.Contains("jest") || dependencies.Contains("babel-jest") || dependencies.Contains("jest-cli")
            || dependencies.Any(d => d.StartsWith("@jest/", StringComparison.OrdinalIgnoreCase)))
            return "jest";
        if (dependencies.Contains("@playwright/test") || dependencies.Contains("playwright"))
            return "playwright";
        var test = scripts.GetValueOrDefault("test", "");
        if (test.Contains("vitest", StringComparison.OrdinalIgnoreCase))
            return "vitest";
        if (test.Contains("jest", StringComparison.OrdinalIgnoreCase))
            return "jest";
        return test.Contains("playwright", StringComparison.OrdinalIgnoreCase) ? "playwright" : "none";
    }

    /// <summary>
    ///     The package manager: the manifest's <c>packageManager</c> declaration when it names one, else the lockfile
    ///     in the package directory or the nearest one above it, which is the workspace root's.
    /// </summary>
    internal string PackageManagerOf(RepoRoot root, RepoPath directory, JsonObject? manifest)
    {
        var declared = JsonString(manifest?["packageManager"]);
        if (declared is not null)
        {
            var name = declared.Split('@')[0].Trim().ToLowerInvariant();
            if (name is "pnpm" or "npm" or "yarn" or "bun")
                return name;
        }

        for (string? current = directory.Absolute; current is not null && root.Contains(current); current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "pnpm-lock.yaml")))
                return "pnpm";
            if (File.Exists(Path.Combine(current, "package-lock.json")))
                return "npm";
            if (File.Exists(Path.Combine(current, "yarn.lock")))
                return "yarn";
            if (File.Exists(Path.Combine(current, "bun.lockb")) || File.Exists(Path.Combine(current, "bun.lock")))
                return "bun";
            if (string.Equals(current, root.Path, StringComparison.Ordinal))
                break;
        }

        return "unknown";
    }
}
