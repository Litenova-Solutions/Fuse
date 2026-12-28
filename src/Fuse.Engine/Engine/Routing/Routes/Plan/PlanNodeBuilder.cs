using Fuse.Languages;
using Fuse.Paths;
using Fuse.Planning;
using Fuse.Workspace.Generations;
namespace Fuse.Engine.Routing;

/// <summary>
///     Builds the graph nodes of a plan's scoped files: C# extraction and the frontend scan run in parallel
///     and union, one node per scoped file.
/// </summary>
internal sealed class PlanNodeBuilder
{
    private readonly RepoRoot _root;
    private readonly IFrontendBackend? _frontend;
    private readonly Action<string>? _log;

    /// <summary>Creates the builder for one repository.</summary>
    /// <param name="root">The repository.</param>
    /// <param name="frontend">The optional frontend backend whose scan unions frontend edges.</param>
    /// <param name="log">The engine log sink, or null.</param>
    public PlanNodeBuilder(RepoRoot root, IFrontendBackend? frontend, Action<string>? log)
    {
        _root = root;
        _frontend = frontend;
        _log = log;
    }

    /// <summary>The graph nodes of the scoped files: C# extraction and the frontend scan run in parallel and union.</summary>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="scoped">The scoped tracked files, relative.</param>
    /// <param name="cancellationToken">Cancels the extraction.</param>
    /// <returns>The unioned nodes.</returns>
    internal async Task<IReadOnlyList<WavePartitioner.FileNode>> PlanNodesAsync(
        Generation generation,
        string[] scoped,
        CancellationToken cancellationToken)
    {
        var relative = scoped.Select(path => WavePartitioner.NormalizePath(path)).ToHashSet(StringComparer.Ordinal);
        var csFiles = scoped
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(_root.PathOf)
            .Distinct()
            .OrderBy(path => path.Relative, StringComparer.Ordinal)
            .ToArray();
        var csTask = WavePartitioner.FileNodesAsync(generation.SourceCurrent, csFiles, generation.Graph, cancellationToken);
        var frontendTask = _frontend is null || generation.Graph.FrontendRoots.Count == 0
            ? null
            : FrontendPlanNodesAsync(generation, relative, cancellationToken);
        var nodes = await csTask.ConfigureAwait(false);
        if (frontendTask is not null)
        {
            try
            {
                var frontendNodes = await frontendTask.ConfigureAwait(false);
                var merged = new Dictionary<string, WavePartitioner.FileNode>(StringComparer.Ordinal);
                foreach (var node in nodes.Concat(frontendNodes))
                {
                    var path = WavePartitioner.NormalizePath(node.Path);
                    if (!merged.TryGetValue(path, out var existing))
                    {
                        merged[path] = node with { Path = path };
                        continue;
                    }

                    merged[path] = existing with
                    {
                        Project = existing.Project ?? node.Project,
                        DeclaresContract = existing.DeclaresContract || node.DeclaresContract,
                        References = [.. existing.References.Concat(node.References).Distinct(StringComparer.Ordinal)],
                        Lines = Math.Max(existing.Lines, node.Lines),
                        SyntaxOnlyReferences = [.. existing.SyntaxOnlyReferences.Concat(node.SyntaxOnlyReferences).Distinct(StringComparer.Ordinal)],
                    };
                }

                nodes = [.. merged.Values.OrderBy(node => node.Path, StringComparer.Ordinal)];
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log?.Invoke($"plan compile frontend scan skipped: {e.Message}");
            }
        }

        return nodes;
    }

    /// <summary>The frontend nodes of the scoped frontend files under the generation's frontend roots.</summary>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="scopedRelative">The scoped tracked files, relative.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The frontend nodes.</returns>
    internal async Task<IReadOnlyList<WavePartitioner.FileNode>> FrontendPlanNodesAsync(
        Generation generation,
        HashSet<string> scopedRelative,
        CancellationToken cancellationToken)
    {
        string[] extensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte"];
        var files = new List<RepoPath>();
        foreach (var package in generation.Graph.FrontendRoots)
        {
            var prefix = package.RootDirectory.Relative.TrimEnd('/') + "/";
            foreach (var relative in scopedRelative)
            {
                if (relative.StartsWith(prefix, StringComparison.Ordinal)
                    && extensions.Any(ext => relative.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    && !relative.Contains("/node_modules/", StringComparison.Ordinal))
                    files.Add(_root.PathOf(relative));
            }
        }

        return await WavePartitioner.FrontendNodesAsync(
            (_frontend ?? throw new InvalidOperationException("the frontend backend is required")), _root, generation.Graph, files, cancellationToken).ConfigureAwait(false);
    }
}
