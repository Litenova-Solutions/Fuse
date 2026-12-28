using System.Text.Json.Nodes;
using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     Finds the leaf TypeScript configurations that shard a frontend package's checking, expanded through project
///     references, and the workspace globs a package declares in its manifest or the nearest
///     <c>pnpm-workspace.yaml</c>. An <c>extends</c> base is not a shard of its own; the checker resolves it from
///     the leaf.
/// </summary>
internal sealed class FrontendConfigDiscovery
{
    private readonly FrontendManifestReader _manifestReader;
    private readonly FrontendArtifactDiscovery _artifacts;

    public FrontendConfigDiscovery(FrontendManifestReader manifestReader, FrontendArtifactDiscovery artifacts)
    {
        _manifestReader = manifestReader;
        _artifacts = artifacts;
    }

    /// <summary>
    ///     The leaf configurations among <paramref name="candidates"/>, expanded through project references: a
    ///     configuration that references others is visited and dropped when it is an empty solution root
    ///     (<c>"files": []</c>), and every configuration it references is visited the same way, so shards are the
    ///     leaves only. An <c>extends</c> base is not a shard of its own; the checker resolves it from the leaf.
    /// </summary>
    internal List<RepoPath> LeafTsConfigs(RepoRoot root, IReadOnlyList<RepoPath> candidates)
    {
        var leaves = new HashSet<RepoPath>();
        var visited = new HashSet<RepoPath>();
        void Visit(RepoPath configuration)
        {
            if (!visited.Add(configuration) || !File.Exists(configuration.Absolute))
                return;
            var parsed = _manifestReader.ParseJsonObject(configuration.Absolute);
            if (parsed?["files"] is not JsonArray { Count: 0 })
                leaves.Add(configuration);
            foreach (var reference in ReferencedConfigurations(root, configuration, parsed))
                Visit(reference);
        }

        foreach (var candidate in candidates)
            Visit(candidate);
        var sorted = leaves.ToList();
        sorted.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return sorted;
    }

    /// <summary>The configurations <paramref name="configuration"/> references, resolved on disk inside the repository.</summary>
    private List<RepoPath> ReferencedConfigurations(RepoRoot root, RepoPath configuration, JsonObject? parsed)
    {
        var result = new List<RepoPath>();
        if (parsed?["references"] is not JsonArray references)
            return result;
        var directory = Path.GetDirectoryName(configuration.Absolute)!;
        foreach (var reference in references)
        {
            if (_manifestReader.JsonString(reference?["path"]) is not { Length: > 0 } path)
                continue;
            var full = Path.GetFullPath(Path.Combine(directory, path));
            if (Directory.Exists(full))
                full = Path.Combine(full, "tsconfig.json");
            else if (!File.Exists(full) && File.Exists(full + ".json"))
                full += ".json";
            if (root.Contains(full))
                result.Add(root.PathOf(full));
        }

        return result;
    }

    /// <summary>
    ///     The workspace globs a package declares: its manifest <c>workspaces</c>, and the <c>packages</c> list of the
    ///     nearest <c>pnpm-workspace.yaml</c> at or above it.
    /// </summary>
    internal List<RepoPath> WorkspaceGlobsOf(RepoRoot root, RepoPath directory, JsonObject? manifest)
    {
        var globs = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? glob)
        {
            if (glob is null)
                return;
            var cleaned = glob.Trim().Trim('"', '\'').Replace('\\', '/');
            while (cleaned.StartsWith("./", StringComparison.Ordinal))
                cleaned = cleaned[2..];
            if (cleaned.Length > 0)
                globs.Add(cleaned);
        }

        void AddAll(JsonArray? values)
        {
            if (values is null)
                return;
            foreach (var value in values)
                Add(_manifestReader.JsonString(value));
        }

        if (manifest?["workspaces"] is JsonArray declared)
            AddAll(declared);
        else if (manifest?["workspaces"] is JsonObject workspaces)
            AddAll(workspaces["packages"] as JsonArray);

        for (string? current = directory.Absolute; current is not null && root.Contains(current); current = Path.GetDirectoryName(current))
        {
            var workspaceFile = Path.Combine(current, "pnpm-workspace.yaml");
            if (!File.Exists(workspaceFile))
                continue;
            foreach (var glob in PnpmWorkspaceGlobs(_artifacts.ReadTextSafe(workspaceFile)))
                Add(glob);
            break;
        }

        var result = globs.Select(glob => root.PathOf(directory.Relative == "." ? glob : directory.Relative + "/" + glob)).ToList();
        result.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return [.. result.DistinctBy(p => p.Relative, StringComparer.Ordinal)];
    }

    /// <summary>The <c>packages</c> list of one <c>pnpm-workspace.yaml</c> text.</summary>
    private List<string> PnpmWorkspaceGlobs(string text)
    {
        var globs = new List<string>();
        var inPackages = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!inPackages)
            {
                if (line.StartsWith("packages:", StringComparison.Ordinal))
                {
                    inPackages = true;
                    var rest = line["packages:".Length..].Trim();
                    if (rest.StartsWith('[') && rest.EndsWith(']'))
                    {
                        foreach (var part in rest[1..^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                            globs.Add(part);
                    }
                }

                continue;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                globs.Add(trimmed[1..].Trim());
                continue;
            }

            if (line.Length > 0 && line[0] is not (' ' or '\t'))
                break;
        }

        return globs;
    }
}
