using Fuse.Languages;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers the navigation requests through one handler per capability: a syntax-only outline of C# files,
///     and the definitions, implementations, overrides, derived types, and semantic references of one symbol.
///     Each handler syncs and pins a generation, then delegates to the navigation feature. This route keeps
///     the earlier entry points and delegates to the handlers, which the router also dispatches polymorphically.
/// </summary>
internal sealed class NavigationRoute
{
    private readonly OutlineRequestHandler _outline;
    private readonly SymbolRefsRequestHandler _symbolRefs;
    private readonly SymbolPathRequestHandler _symbolPath;
    private readonly FindRequestHandler _find;

    internal NavigationRoute(RepoWorkspace workspace, SyntaxTokenIndex? tokenIndex = null, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null, SymbolEdgeIndex? edgeIndex = null, WorkspaceAssetIndex? assetIndex = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var ensurer = edgeIndex is null ? null : new EdgeIndexEnsurer(workspace, edgeIndex);
        _outline = new OutlineRequestHandler(workspace, innerParallelism, frontend);
        _symbolRefs = new SymbolRefsRequestHandler(workspace, tokenIndex, edgeIndex, ensurer, frontend);
        _symbolPath = new SymbolPathRequestHandler(workspace, edgeIndex, ensurer);
        _find = new FindRequestHandler(workspace, assetIndex, new SymbolMatchCollector(tokenIndex, innerParallelism));
    }

    /// <summary>The navigation handlers, in dispatch order.</summary>
    internal IReadOnlyList<IEngineRequestHandler> Handlers => [_outline, _symbolRefs, _symbolPath, _find];

    /// <summary>Answers an outline request through the outline handler.</summary>
    /// <param name="outline">The outline request.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels the sync and the outline.</param>
    /// <returns>The outlined files and declarations, or the refusal naming what the scope did not match.</returns>
    internal Task<EngineResponse> OutlineAsync(EngineRequest.Outline outline, PhaseTimes phases, CancellationToken cancellationToken) =>
        _outline.OutlineAsync(outline, phases, cancellationToken);

    /// <summary>Answers a symbol reference request through the symbol references handler.</summary>
    /// <param name="refs">The symbol reference request.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels the sync and the lookup.</param>
    /// <returns>The symbol's definitions, implementations, and capped references, or the refusal naming the target.</returns>
    internal Task<EngineResponse> SymbolRefsAsync(EngineRequest.SymbolRefs refs, PhaseTimes phases, CancellationToken cancellationToken) =>
        _symbolRefs.SymbolRefsAsync(refs, phases, cancellationToken);

    /// <summary>Answers a multi-hop symbol path request through the symbol path handler.</summary>
    /// <param name="request">The path request naming both symbols.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels syncing, indexing, and traversal.</param>
    /// <returns>The shortest paths found, or a refusal when either symbol is missing or invalid.</returns>
    internal Task<EngineResponse> SymbolPathAsync(EngineRequest.SymbolPath request, PhaseTimes phases, CancellationToken cancellationToken) =>
        _symbolPath.SymbolPathAsync(request, phases, cancellationToken);

    /// <summary>Answers a find request through the find handler.</summary>
    /// <param name="find">The find request.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels the sync and the search.</param>
    /// <returns>The ranked matches, or the refusal naming what the request did not supply.</returns>
    internal Task<EngineResponse> FindAsync(EngineRequest.Find find, PhaseTimes phases, CancellationToken cancellationToken) =>
        _find.FindAsync(find, phases, cancellationToken);

    /// <summary>Loads C# projects into <paramref name="edgeIndex"/> and falls back to syntax edges for any unloaded files.</summary>
    /// <param name="workspace">The warm workspace.</param>
    /// <param name="edgeIndex">The symbol edge index.</param>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="cancellationToken">Cancels the load and indexing.</param>
    /// <returns>The generation the index was ensured over.</returns>
    internal static Task<Generation> EnsureEdgeIndexReadyAsync(
        RepoWorkspace workspace,
        SymbolEdgeIndex edgeIndex,
        Generation generation,
        CancellationToken cancellationToken) =>
        new EdgeIndexEnsurer(workspace, edgeIndex).EnsureReadyAsync(generation, cancellationToken);
}
