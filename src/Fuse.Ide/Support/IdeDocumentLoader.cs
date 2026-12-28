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
    private const int MaxSyncDependentProjects = 6;
    private const int MaxSyncDependentSources = 1500;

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

    internal Task<Generation> SyncDiskPathsAsync(IEnumerable<RepoPath> paths, CancellationToken cancellationToken) =>
        _workspace.SyncAndPinAsync(paths, cancellationToken);

    internal async Task<(Generation Generation, Solution Solution, Document? Document, RepoPath? Path)> LoadBaseDocumentAsync(
        string rawPath,
        CancellationToken cancellationToken)
    {
        var generation = _workspace.PinGeneration();
        if (!TryResolvePath(rawPath, out var repoPath))
            return (generation, generation.SourceCurrent, FindDocumentByPath(generation.SourceCurrent, rawPath), null);

        var owners = generation.Graph.OwnersOf(repoPath).ToList();
        var toLoad = new List<ProjectNode>();
        foreach (var node in owners)
        {
            if (!_workspace.IsLoaded(node))
                toLoad.Add(node);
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

        var document = FindDocument(generation.SourceCurrent, repoPath);
        return (generation, generation.SourceCurrent, document, repoPath);
    }

    internal async Task<(Generation Generation, Solution Solution, Document? Document, RepoPath? Path)> LoadDocumentAsync(
        string clientId,
        string rawPath,
        bool includeDependents,
        CancellationToken cancellationToken,
        bool useSummaries = false)
    {
        var generation = _workspace.PinGeneration();
        if (!TryResolvePath(rawPath, out var repoPath))
        {
            var fallbackBase = useSummaries ? generation.Current : generation.SourceCurrent;
            var overlaidFallback = _overlay.ApplyTo(fallbackBase, _workspace.Root, clientId);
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

                // Synchronously load unloaded dependents when either the repository is small/medium (<= 48 projects)
                // or the specific project has a small direct/transitive dependent cone (<= 6 dependents, and each
                // accepted dependent's unloaded transitive dependency closure fits within <= 6 projects and <= 1500
                // sources). That pulls in companion test projects (e.g. Billing.Verification) while skipping giant
                // composition roots (e.g. WebApi referencing 70+ modules) and relying on WorkspaceTypeIndex for
                // repo-wide inheritance.
                var unloadedDependents = new List<ProjectNode>();
                foreach (var owner in owners)
                {
                    foreach (var node in generation.Graph.DependentsOf(owner))
                    {
                        if (seen.Add(node.Path) && !_workspace.IsLoaded(node))
                            unloadedDependents.Add(node);
                    }
                }

                if (unloadedDependents.Count > 0)
                {
                    if (generation.Graph.Projects.Count <= 48)
                    {
                        toLoad.AddRange(unloadedDependents);
                    }
                    else if (unloadedDependents.Count <= MaxSyncDependentProjects)
                    {
                        var planned = new HashSet<RepoPath>(toLoad.Select(static p => p.Path));
                        foreach (var owner in owners)
                            AddUnloadedTransitiveReferences(generation.Graph, owner, planned);

                        var addedProjects = 0;
                        var addedSources = 0;
                        foreach (var dependent in unloadedDependents
                            .OrderByDescending(static p => p.IsTest || p.Name.EndsWith(".Verification", StringComparison.OrdinalIgnoreCase))
                            .ThenBy(static p => p.Sources.Count))
                        {
                            var candidateClosure = CollectUnloadedClosure(generation.Graph, dependent, planned);
                            var candidateSources = candidateClosure.Sum(static p => p.Sources.Count);
                            if (addedProjects + candidateClosure.Count > MaxSyncDependentProjects
                                || addedSources + candidateSources > MaxSyncDependentSources)
                                continue;

                            toLoad.Add(dependent);
                            foreach (var item in candidateClosure)
                                planned.Add(item.Path);
                            addedProjects += candidateClosure.Count;
                            addedSources += candidateSources;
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

        var baseSolution = useSummaries ? generation.Current : generation.SourceCurrent;
        var solution = _overlay.ApplyTo(baseSolution, _workspace.Root, clientId);
        var document = FindDocument(solution, repoPath);
        return (generation, solution, document, repoPath);
    }

    private void AddUnloadedTransitiveReferences(RepoGraph graph, ProjectNode start, HashSet<RepoPath> planned)
    {
        var queue = new Queue<ProjectNode>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var reference in current.References)
            {
                if (graph.Find(reference) is not { } target || _workspace.IsLoaded(target))
                    continue;
                if (planned.Add(target.Path))
                    queue.Enqueue(target);
            }
        }
    }

    private List<ProjectNode> CollectUnloadedClosure(RepoGraph graph, ProjectNode start, HashSet<RepoPath> alreadyPlanned)
    {
        var added = new List<ProjectNode>();
        var localSeen = new HashSet<RepoPath>();
        var queue = new Queue<ProjectNode>();
        if (!_workspace.IsLoaded(start) && !alreadyPlanned.Contains(start.Path) && localSeen.Add(start.Path))
        {
            added.Add(start);
            queue.Enqueue(start);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var reference in current.References)
            {
                if (graph.Find(reference) is not { } target || _workspace.IsLoaded(target) || alreadyPlanned.Contains(target.Path))
                    continue;
                if (localSeen.Add(target.Path))
                {
                    added.Add(target);
                    queue.Enqueue(target);
                }
            }
        }

        return added;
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
