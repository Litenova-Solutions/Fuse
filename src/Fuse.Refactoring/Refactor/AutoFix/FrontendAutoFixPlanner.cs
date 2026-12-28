using Fuse.Check.Sessions;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Workspace.Generations;
namespace Fuse.Refactor.AutoFix;

/// <summary>Plans the verified whole-file edits the frontend backend returns for the frontend targets.</summary>
internal sealed class FrontendAutoFixPlanner
{
    private readonly RepoRoot _root;

    private readonly SessionEdits _sessions;

    private readonly IFrontendBackend? _frontend;

    internal FrontendAutoFixPlanner(RepoRoot root, SessionEdits sessions, IFrontendBackend? frontend)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sessions);
        _root = root;
        _sessions = sessions;
        _frontend = frontend;
    }

    /// <summary>
    ///     The verified whole-file edits the frontend backend plans for the frontend targets: only a result the
    ///     backend verified with strictly fewer errors than the file held becomes an edit, guarded by the SHA-256
    ///     of the text on disk it replaces, exactly as a C# edit guards its base text.
    /// </summary>
    /// <param name="generation">The pinned generation whose graph names the frontend roots and whose non-sources hold the changed frontend files.</param>
    /// <param name="session">The session whose files to fix when <paramref name="paths"/> is empty, or null for every changed frontend file.</param>
    /// <param name="paths">Files or directories to fix; empty means the session's changed frontend files, or every changed frontend file.</param>
    /// <param name="cancellationToken">Cancels the backend call.</param>
    /// <returns>The verified edits with their before and after texts for diffing.</returns>
    internal async Task<List<(PlannedFileEdit Edit, (string? Before, string? After) Change)>> FrontendEditsAsync(
        Generation generation,
        string? session,
        IReadOnlyList<RepoPath> paths,
        CancellationToken cancellationToken)
    {
        if (_frontend is null || generation.Graph.FrontendRoots.Count == 0)
            return [];

        var files = FrontendTargetFiles(generation, session, paths);
        if (files.Count == 0)
            return [];

        var results = await _frontend.PlanAutoFixAsync(_root, generation.Graph, files, cancellationToken).ConfigureAwait(false);
        var byAbsolute = files.ToDictionary(file => file.Absolute, StringComparer.Ordinal);
        var edits = new List<(PlannedFileEdit, (string?, string?))>();
        foreach (var result in results)
        {
            if (!result.Verified || result.ErrorsAfter >= result.ErrorsBefore)
                continue;
            RepoPath path;
            try
            {
                path = _root.PathOf(result.Path);
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                continue;
            }

            if (!byAbsolute.TryGetValue(path.Absolute, out var target))
                continue;
            string current;
            try
            {
                current = await File.ReadAllTextAsync(target.Absolute, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                continue;
            }

            var currentNorm = current.Replace("\r\n", "\n", StringComparison.Ordinal);
            var fixedNorm = result.FixedContent.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (string.Equals(currentNorm, fixedNorm, StringComparison.Ordinal))
                continue;
            edits.Add((
                new PlannedFileEdit(target, BaseSha256(currentNorm), [new RefactorSpanEdit(0, currentNorm.Length, fixedNorm)]),
                (currentNorm, fixedNorm)));
        }

        return edits;
    }

    /// <summary>The frontend files to fix, with another session's files left out when <paramref name="session"/> is named.</summary>
    /// <param name="generation">The pinned generation whose non-sources hold the changed frontend files.</param>
    /// <param name="session">The requesting session, when no path is named.</param>
    /// <param name="paths">The files or directories the caller named.</param>
    /// <returns>The distinct frontend target files in path order.</returns>
    private List<RepoPath> FrontendTargetFiles(Generation generation, string? session, IReadOnlyList<RepoPath> paths)
    {
        var files = new List<RepoPath>();
        if (paths.Count > 0)
        {
            foreach (var path in paths)
            {
                if (PathRules.IsFrontendSource(path.Absolute) && File.Exists(path.Absolute))
                    files.Add(path);
                else if (Directory.Exists(path.Absolute))
                    files.AddRange(FrontendFilesUnder(path.Absolute));
            }
        }
        else
        {
            files = [.. generation.NonSources.Where(path => PathRules.IsFrontendSource(path.Absolute))];
            if (!string.IsNullOrWhiteSpace(session))
            {
                var writers = _sessions.WritersOf(files);
                var own = files
                    .Where(path => writers.TryGetValue(path, out var pathWriters) && pathWriters.Any(w => _sessions.IsOwnEdit(w, session)))
                    .ToList();
                if (own.Count > 0)
                    files = own;
            }
        }

        var distinct = files.DistinctBy(path => path.Absolute).OrderBy(path => path.Relative, StringComparer.Ordinal).ToList();
        if (!string.IsNullOrWhiteSpace(session) && paths.Count > 0)
        {
            var writers = _sessions.WritersOf(distinct);
            distinct = [.. distinct.Where(path => !writers.TryGetValue(path, out var pathWriters) || pathWriters.Any(w => _sessions.IsOwnEdit(w, session)))];
        }

        return distinct;
    }

    /// <summary>The frontend files under one directory, pruning dependency and build-output directories.</summary>
    /// <param name="directory">The absolute directory to walk.</param>
    /// <returns>The frontend files found, as repository paths under the root.</returns>
    private List<RepoPath> FrontendFilesUnder(string directory)
    {
        var files = new List<RepoPath>();
        var stack = new Stack<string>();
        stack.Push(directory);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly))
                {
                    if (PathRules.IsFrontendSource(file) && _root.Contains(file))
                        files.Add(_root.PathOf(file));
                }

                foreach (var sub in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                        || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                        || name.Equals(".svelte-kit", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stack.Push(sub);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return files;
    }

    /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="normalizedText"/>.</summary>
    /// <param name="normalizedText">Text with LF line endings.</param>
    /// <returns>The lowercase hex digest.</returns>
    private string BaseSha256(string normalizedText) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalizedText)));
}
