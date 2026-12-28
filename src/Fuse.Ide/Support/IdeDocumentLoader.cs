using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Abstractions;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Ide.Support;

/// <summary>
///     Resolves a repository file path to a pinned <see cref="Generation"/>, ensures its owning C# projects
///     (and optionally their dependents) are loaded in <see cref="RepoWorkspace"/>, and overlays the caller's
///     unsaved buffers via <see cref="IOpenDocumentOverlay"/> without ever touching disk.
/// </summary>
internal sealed class IdeDocumentLoader
{
    private readonly RepoWorkspace _workspace;
    private readonly IOpenDocumentOverlay _overlay;

    public IdeDocumentLoader(RepoWorkspace workspace, IOpenDocumentOverlay overlay)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(overlay);
        _workspace = workspace;
        _overlay = overlay;
    }

    internal RepoRoot Root => _workspace.Root;

    internal Generation PinGeneration() => _workspace.PinGeneration();

    internal bool TryResolvePath(string rawPath, out RepoPath path)
    {
        path = default;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;
        try
        {
            var full = Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(_workspace.Root.Path, rawPath));
            if (!_workspace.Root.Contains(full))
                return false;
            path = _workspace.Root.PathOf(full);
            return true;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal async Task<(Generation Generation, Solution Solution, Document? Document, RepoPath? Path)> LoadDocumentAsync(
        string clientId,
        string rawPath,
        bool includeDependents,
        CancellationToken cancellationToken)
    {
        var generation = _workspace.PinGeneration();
        if (!TryResolvePath(rawPath, out var repoPath))
        {
            var overlaidFallback = _overlay.ApplyTo(generation.SourceCurrent, _workspace.Root, clientId);
            return (generation, overlaidFallback, FindDocumentByPath(overlaidFallback, rawPath), null);
        }

        var owners = generation.Graph.OwnersOf(repoPath).ToList();
        var toLoad = new List<ProjectNode>();
        if (owners.Count > 0)
        {
            if (includeDependents)
            {
                var seen = new HashSet<RepoPath>();
                foreach (var owner in owners)
                {
                    if (seen.Add(owner.Path) && !_workspace.IsLoaded(owner))
                        toLoad.Add(owner);
                }

                // On small/medium repositories (<= 48 projects), synchronously load unloaded dependents so
                // cross-project derived types, implementations, and references are immediately complete. On huge
                // monorepos (for example 80+ projects), avoid stalling interactive clicks on cold MSBuild loads
                // and query the owning project plus every already-loaded project in the warm solution.
                if (generation.Graph.Projects.Count <= 48)
                {
                    foreach (var owner in owners)
                    {
                        foreach (var node in generation.Graph.DependentsOf(owner))
                        {
                            if (seen.Add(node.Path) && !_workspace.IsLoaded(node))
                                toLoad.Add(node);
                        }
                    }
                }
            }
            else
            {
                foreach (var node in owners)
                {
                    if (!_workspace.IsLoaded(node))
                        toLoad.Add(node);
                }
            }
        }

        if (toLoad.Count > 0)
        {
            try
            {
                await _workspace.EnsureLoadedAsync(toLoad, cancellationToken).ConfigureAwait(false);
                generation = _workspace.PinGeneration();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _workspace.Log($"ide: could not load projects for {repoPath.Relative}: {e.Message}");
            }
        }

        var solution = _overlay.ApplyTo(generation.SourceCurrent, _workspace.Root, clientId);
        var document = FindDocument(solution, repoPath);
        return (generation, solution, document, repoPath);
    }

    internal async Task<Generation> EnsureAllProjectsLoadedAsync(CancellationToken cancellationToken)
    {
        var generation = _workspace.PinGeneration();
        var unloaded = generation.Graph.Projects.Where(p => !_workspace.IsLoaded(p)).ToList();
        if (unloaded.Count > 0)
        {
            try
            {
                await _workspace.EnsureLoadedAsync(unloaded, cancellationToken).ConfigureAwait(false);
                generation = _workspace.PinGeneration();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _workspace.Log($"ide: could not load all projects: {e.Message}");
            }
        }

        return generation;
    }

    internal static Document? FindDocument(Solution solution, RepoPath path)
    {
        var ids = solution.GetDocumentIdsWithFilePath(path.Absolute);
        if (!ids.IsDefaultOrEmpty)
        {
            foreach (var id in ids)
            {
                if (solution.GetDocument(id) is { Project.Language: LanguageNames.CSharp } doc)
                    return doc;
            }
        }

        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            foreach (var doc in project.Documents)
            {
                if (doc.FilePath is not null && path.Matches(doc.FilePath))
                    return doc;
            }
        }

        return null;
    }

    private static Document? FindDocumentByPath(Solution solution, string filePath)
    {
        var ids = solution.GetDocumentIdsWithFilePath(filePath);
        if (!ids.IsDefaultOrEmpty && solution.GetDocument(ids[0]) is { } direct)
            return direct;
        return null;
    }
}
