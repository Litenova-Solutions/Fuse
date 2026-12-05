using Fuse.Paths;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Planning;

/// <summary>
/// The projects a refactoring binds from source: the generation the plan was computed against, the source
/// view with summary substitution removed for the scope, and the scope itself.
/// </summary>
/// <param name="Generation">The pinned generation whose graph and views the plan was computed against.</param>
/// <param name="SourceSolution">The source view with summary references restored for every scoped project, so Roslyn binds from source.</param>
/// <param name="ScopeProjectIds">The owning and dependent projects the plan touches, as the source view holds them.</param>
internal sealed record RefactorScope(
    Generation Generation,
    Solution SourceSolution,
    IReadOnlySet<ProjectId> ScopeProjectIds);

/// <summary>
/// Loads the projects a refactoring touches and restores their source views: the owners of the seed paths
/// and their dependents are pinned loaded, then summary substitution is removed for them so the rename,
/// the reference search, and the fork verification bind from source instead of summary references.
/// </summary>
internal static class RefactorScopeLoader
{
    /// <summary>
    /// Pins the owners of <paramref name="seedPaths"/> and their dependents loaded and returns the scope they
    /// bind from: the pinned generation, its source view with summary references restored for the scope, and
    /// the scoped project ids. A seed with no owner loads nothing and scopes nothing.
    /// </summary>
    /// <param name="workspace">The workspace that pins the owners and their dependents loaded.</param>
    /// <param name="generation">The generation whose graph owns the seed paths.</param>
    /// <param name="seedPaths">The files the refactoring starts from.</param>
    /// <param name="cancellationToken">Cancels waiting for the pin.</param>
    /// <returns>The generation, the unsummarized source view, and the scoped project ids.</returns>
    internal static async Task<RefactorScope> LoadAsync(
        RepoWorkspace workspace,
        Generation generation,
        IReadOnlyList<RepoPath> seedPaths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(seedPaths);

        var owners = seedPaths.SelectMany(generation.Graph.OwnersOf).DistinctBy(n => n.Path).ToList();
        var dependents = owners.SelectMany(generation.Graph.DependentsOf).DistinctBy(n => n.Path).ToList();
        var pinned = owners.Count == 0
            ? generation
            : await workspace.EnsureLoadedAndPinAsync(owners.Concat(dependents), cancellationToken).ConfigureAwait(false);
        var scopeIds = new HashSet<ProjectId>();
        foreach (var node in owners.Concat(dependents))
        {
            foreach (var project in RepoWorkspace.ProjectsFor(pinned.SourceCurrent, node))
            {
                scopeIds.Add(project.Id);
            }
        }

        var sourceSolution = ViewSummaryApplicator.UnsummarizeForProjects(pinned.Current, pinned.SourceCurrent, scopeIds);
        return new RefactorScope(pinned, sourceSolution, scopeIds);
    }
}
