using Fuse.Check.Sessions;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Refactor.AutoFix;

/// <summary>Resolves the files to fix and the seed paths that load their projects for one auto-fix request.</summary>
internal sealed class AutoFixTargetResolver
{
    private readonly RepoRoot _root;

    private readonly SessionEdits _sessions;

    internal AutoFixTargetResolver(RepoRoot root, SessionEdits sessions)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sessions);
        _root = root;
        _sessions = sessions;
    }

    /// <summary>The files to fix and the seed paths that load their projects for one request.</summary>
    /// <param name="generation">The pinned generation whose changed set the targets come from.</param>
    /// <param name="session">The requesting session, when no path is named.</param>
    /// <param name="paths">The files or directories the caller named.</param>
    internal (List<RepoPath> FixerTargets, List<RepoPath> SeedPaths) ResolveTargets(Generation generation, string? session, IReadOnlyList<RepoPath> paths)
    {
        if (paths.Count > 0)
        {
            var distinct = new List<RepoPath>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                if (seen.Add(path.Absolute))
                    distinct.Add(path);
            }

            return (distinct, ExpandDirectories(distinct));
        }

        var changed = generation.Changed
            .Where(p => p.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (string.IsNullOrWhiteSpace(session))
            return (changed, changed);
        var writers = _sessions.WritersOf(changed);
        var sessionFiles = changed
            .Where(p => writers.TryGetValue(p, out var pathWriters) && pathWriters.Any(w => _sessions.IsOwnEdit(w, session)))
            .ToList();
        var targets = sessionFiles.Count > 0 ? sessionFiles : changed;
        return (targets, targets);
    }

    /// <summary>Expands directory targets to the C# files under them so their projects load for the scope.</summary>
    /// <param name="paths">The named files or directories.</param>
    internal List<RepoPath> ExpandDirectories(IReadOnlyList<RepoPath> paths)
    {
        var result = new List<RepoPath>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!Directory.Exists(path.Absolute))
            {
                if (seen.Add(path.Absolute))
                    result.Add(path);
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(path.Absolute, "*.cs", SearchOption.AllDirectories)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var candidate = _root.PathOf(file);
                if (seen.Add(candidate.Absolute))
                    result.Add(candidate);
            }
        }

        return result;
    }
}
