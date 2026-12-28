using System.Diagnostics;
using Fuse.Failures;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers multi-hop symbol path requests over the incremental symbol edge index: it ensures the index
///     is ready, resolves both symbols, and runs a bounded cycle-safe search across calls, implementations,
///     and overrides.
/// </summary>
internal sealed class SymbolPathRequestHandler : IEngineRequestHandler
{
    private readonly RepoWorkspace _workspace;
    private readonly SymbolEdgeIndex? _edgeIndex;
    private readonly EdgeIndexEnsurer? _edgeEnsurer;

    /// <summary>Creates the handler over the warm workspace.</summary>
    /// <param name="workspace">The warm workspace.</param>
    /// <param name="edgeIndex">The symbol edge index, or null.</param>
    /// <param name="edgeEnsurer">The edge index ensurer, or null when no edge index serves.</param>
    public SymbolPathRequestHandler(RepoWorkspace workspace, SymbolEdgeIndex? edgeIndex, EdgeIndexEnsurer? edgeEnsurer)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _edgeIndex = edgeIndex;
        _edgeEnsurer = edgeEnsurer;
    }

    /// <inheritdoc />
    public bool CanHandle(EngineRequest request) => request is EngineRequest.SymbolPath;

    /// <inheritdoc />
    public async Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken) =>
        await SymbolPathAsync((EngineRequest.SymbolPath)request, phases, cancellationToken).ConfigureAwait(false);

    /// <summary>
    ///     Answers a multi-hop symbol path request (<c>fuse path</c>) over the incremental <see cref="SymbolEdgeIndex"/>.
    ///     Ensures C# projects are indexed semantically (falling back to syntax edges for projects that cannot load),
    ///     resolves both symbols, and runs bounded cycle-safe BFS across calls, implementations, and overrides.
    /// </summary>
    /// <param name="request">The path request naming both symbols, hop cap, path cap, and optional edge kinds.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels syncing, indexing, and traversal.</param>
    /// <returns>The shortest paths found, or a refusal when either symbol is missing or invalid.</returns>
    internal async Task<EngineResponse> SymbolPathAsync(EngineRequest.SymbolPath request, PhaseTimes phases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(phases);
        var spec = request.Spec;
        if (string.IsNullOrWhiteSpace(spec.FromSymbol) || string.IsNullOrWhiteSpace(spec.ToSymbol))
            return new EngineResponse.Unanswered(ErrorCode.InvalidPath, "fuse: path takes <from-symbol> <to-symbol>; give both symbols");
        if (_edgeIndex is null)
            return new EngineResponse.Unanswered(ErrorCode.Internal, "fuse: symbol edge index is unavailable");

        var timer = Stopwatch.StartNew();
        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);

        generation = await EnsureEdgeIndexAsync(generation, cancellationToken).ConfigureAwait(false);
        var fromIds = await ResolveEdgeSymbolIdsAsync(generation, spec.FromSymbol, cancellationToken).ConfigureAwait(false);
        if (fromIds.Count == 0)
            return new EngineResponse.Unanswered(ErrorCode.SymbolNotFound, $"fuse: no indexed symbol matches '{spec.FromSymbol}'");
        var toIds = await ResolveEdgeSymbolIdsAsync(generation, spec.ToSymbol, cancellationToken).ConfigureAwait(false);
        if (toIds.Count == 0)
            return new EngineResponse.Unanswered(ErrorCode.SymbolNotFound, $"fuse: no indexed symbol matches '{spec.ToSymbol}'");

        HashSet<SymbolEdgeKind>? kinds = null;
        if (spec.Kinds is { Length: > 0 })
        {
            kinds = [];
            foreach (var raw in spec.Kinds)
            {
                if (!TryParseEdgeKind(raw, out var kind))
                    return new EngineResponse.Unanswered(ErrorCode.InvalidPath, $"fuse: unknown edge kind '{raw}'");
                kinds.Add(kind);
            }
        }

        var maxDepth = Math.Clamp(spec.MaxDepth, 1, SymbolPathFinder.MaxDepthLimit);
        var maxPaths = Math.Clamp(spec.MaxPaths, 1, SymbolPathFinder.MaxPathsLimit);
        var foundPaths = SymbolPathFinder.FindPaths(_edgeIndex, fromIds, toIds, maxDepth, maxPaths, kinds);
        var entries = new SymbolPathReport.PathEntry[foundPaths.Count];
        var hasSyntax = false;
        for (var i = 0; i < foundPaths.Count; i++)
        {
            var foundPath = foundPaths[i];
            if (!foundPath.AllSemantic)
                hasSyntax = true;
            var steps = new SymbolPathReport.PathStep[foundPath.Steps.Count];
            for (var s = 0; s < foundPath.Steps.Count; s++)
            {
                var edge = foundPath.Steps[s];
                var fromDisplay = _edgeIndex.GetNode(edge.FromId)?.DisplayName ?? edge.FromId;
                var toDisplay = _edgeIndex.GetNode(edge.ToId)?.DisplayName ?? edge.ToId;
                steps[s] = new SymbolPathReport.PathStep(
                    fromDisplay,
                    toDisplay,
                    FormatEdgeKind(edge.Kind),
                    edge.IsSemantic ? "semantic" : "syntax",
                    edge.FilePath,
                    edge.Line,
                    edge.Column);
            }

            entries[i] = new SymbolPathReport.PathEntry(steps.Length, foundPath.AllSemantic, steps);
        }

        var fromLabel = _edgeIndex.GetNode(fromIds[0])?.DisplayName ?? spec.FromSymbol;
        var toLabel = _edgeIndex.GetNode(toIds[0])?.DisplayName ?? spec.ToSymbol;
        return new EngineResponse.SymbolPathAnswered(new SymbolPathReport(
            fromLabel,
            toLabel,
            entries,
            maxDepth,
            timer.ElapsedMilliseconds,
            hasSyntax));
    }

    private async Task<IReadOnlyList<string>> ResolveEdgeSymbolIdsAsync(
        Generation generation,
        string query,
        CancellationToken cancellationToken)
    {
        if (_edgeIndex is null)
            return [];
        var direct = _edgeIndex.FindNodeIds(query);
        if (direct.Count > 0)
            return direct;

        var working = ViewSummaryApplicator.UnsummarizeForProjects(
            generation.Current,
            generation.SourceCurrent,
            generation.SourceCurrent.Projects.Select(p => p.Id).ToHashSet());
        var resolved = await SymbolLocator.ResolveAsync(working, _workspace.Root, generation.Graph, new NavigationTarget.BySymbol(query), cancellationToken).ConfigureAwait(false);
        if (resolved is ResolvedSymbol.Found found)
            return [SymbolEdgeIndex.CanonicalIdOf(found.Symbol)];
        return [];
    }

    private bool TryParseEdgeKind(string raw, out SymbolEdgeKind kind)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "call":
                kind = SymbolEdgeKind.Call;
                return true;
            case "implementation":
                kind = SymbolEdgeKind.Implementation;
                return true;
            case "override":
                kind = SymbolEdgeKind.Override;
                return true;
            case "type":
            case "typereference":
                kind = SymbolEdgeKind.TypeReference;
                return true;
            case "read":
            case "fieldorpropertyread":
                kind = SymbolEdgeKind.FieldOrPropertyRead;
                return true;
            case "write":
                kind = SymbolEdgeKind.Write;
                return true;
            case "attribute":
                kind = SymbolEdgeKind.Attribute;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    private string FormatEdgeKind(SymbolEdgeKind kind) => kind switch
    {
        SymbolEdgeKind.Call => "call",
        SymbolEdgeKind.Implementation => "implementation",
        SymbolEdgeKind.Override => "override",
        SymbolEdgeKind.TypeReference => "type",
        SymbolEdgeKind.FieldOrPropertyRead => "read",
        SymbolEdgeKind.Write => "write",
        SymbolEdgeKind.Attribute => "attribute",
        _ => kind.ToString().ToLowerInvariant(),
    };


    /// <summary>The most matches one <c>fuse find</c> call returns.</summary>
    private const int MaxFindMatches = 500;
    /// <summary>The ready generation: the edge index the ensurer loaded and indexed.</summary>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="cancellationToken">Cancels the load and indexing.</param>
    /// <returns>The generation the index was ensured over.</returns>
    private Task<Generation> EnsureEdgeIndexAsync(Generation generation, CancellationToken cancellationToken) =>
        (_edgeEnsurer ?? throw new InvalidOperationException("fuse: symbol edge index is unavailable")).EnsureReadyAsync(generation, cancellationToken);
}
