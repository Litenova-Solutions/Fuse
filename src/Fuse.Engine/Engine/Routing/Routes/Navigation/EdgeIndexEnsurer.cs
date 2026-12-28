using Fuse.Failures;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Engine.Routing;

/// <summary>
///     Loads C# projects into the symbol edge index and falls back to syntax edges for files of projects
///     that cannot load, so a symbol path answer covers the whole repository.
/// </summary>
internal sealed class EdgeIndexEnsurer
{
    private readonly RepoWorkspace _workspace;
    private readonly SymbolEdgeIndex _edgeIndex;

    /// <summary>Creates the ensurer over one workspace and its edge index.</summary>
    /// <param name="workspace">The warm workspace.</param>
    /// <param name="edgeIndex">The symbol edge index.</param>
    public EdgeIndexEnsurer(RepoWorkspace workspace, SymbolEdgeIndex edgeIndex)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(edgeIndex);
        _workspace = workspace;
        _edgeIndex = edgeIndex;
    }

    /// <summary>Loads C# projects into the edge index and falls back to syntax edges for any unloaded files.</summary>
    internal async Task<Generation> EnsureReadyAsync(
        Generation generation,
        CancellationToken cancellationToken)
    {
        var unloaded = generation.Graph.Projects
            .Where(project => !_workspace.IsLoaded(project))
            .ToList();
        if (unloaded.Count > 0)
        {
            try
            {
                generation = await _workspace.EnsureLoadedAndPinAsync(unloaded, cancellationToken).ConfigureAwait(false);
            }
            catch (FuseException)
            {
                // Fall back to whatever projects are loaded plus syntax-only candidate edges for the rest.
            }
        }

        var working = ViewSummaryApplicator.UnsummarizeForProjects(
            generation.Current,
            generation.SourceCurrent,
            generation.SourceCurrent.Projects.Select(p => p.Id).ToHashSet());
        var key = generation.Head is { Length: >= 12 } head ? head[..12] : "workspace";
        await _edgeIndex.EnsureIndexedAsync(working.Projects, key, cancellationToken).ConfigureAwait(false);

        var loadedFiles = new HashSet<RepoPath>(
            working.Projects.SelectMany(p => p.Documents)
                .Where(d => !string.IsNullOrWhiteSpace(d.FilePath) && _workspace.Root.Contains(d.FilePath))
                .Select(d => _workspace.Root.PathOf(d.FilePath ?? string.Empty)));
        var fallbackFiles = new List<(RepoPath Path, string ProjectName)>();
        foreach (var project in generation.Graph.Projects)
        {
            foreach (var source in project.Sources)
            {
                if (source.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !loadedFiles.Contains(source))
                    fallbackFiles.Add((source, project.Name));
            }
        }

        if (fallbackFiles.Count > 0)
            await _edgeIndex.IndexSyntaxFallbackAsync(fallbackFiles, key, cancellationToken).ConfigureAwait(false);
        return generation;
    }
}
