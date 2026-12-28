using System.Diagnostics;
using Fuse.Failures;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing.Assets;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers find requests: it syncs and pins a generation, searches the C# sources of the selected
///     projects as syntax only through the match collector, optionally unions asset index matches, and maps
///     the ranked matches to the wire report.
/// </summary>
internal sealed class FindRequestHandler : IEngineRequestHandler
{
    /// <summary>The most matches one <c>fuse find</c> call returns.</summary>
    private const int MaxFindMatches = 500;

    private readonly RepoWorkspace _workspace;
    private readonly WorkspaceAssetIndex? _assetIndex;
    private readonly SymbolMatchCollector _collector;

    /// <summary>Creates the handler over the warm workspace.</summary>
    /// <param name="workspace">The warm workspace.</param>
    /// <param name="assetIndex">The workspace asset index, or null to build one over the root.</param>
    /// <param name="collector">The C# match collector.</param>
    public FindRequestHandler(RepoWorkspace workspace, WorkspaceAssetIndex? assetIndex, SymbolMatchCollector collector)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(collector);
        _workspace = workspace;
        _assetIndex = assetIndex;
        _collector = collector;
    }

    /// <inheritdoc />
    public bool CanHandle(EngineRequest request) => request is EngineRequest.Find;

    /// <inheritdoc />
    public async Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken) =>
        await FindAsync((EngineRequest.Find)request, phases, cancellationToken).ConfigureAwait(false);

    /// <summary>
    ///     Answers a find request: it syncs and pins a generation, then searches the C# sources of the selected projects
    ///     by parsing their text as syntax only. It never loads a <see cref="SemanticModel"/> or a compilation, so it
    ///     answers from a working tree that has compile errors or that was never compiled. Declared type names, their
    ///     base-type lists, and member names are matched against the query and the optional derived base type, ranked,
    ///     capped at the request's maximum, and mapped to the wire report. A request that names neither a query nor a
    ///     derived base type is refused with <see cref="Fuse.Failures.ErrorCode.InvalidPath"/>.
    /// </summary>
    /// <param name="find">The find request, with the query, derived base type, project filter, and cap.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels the sync and the search.</param>
    /// <returns>The ranked matches, or the refusal naming what the request did not supply.</returns>
    internal async Task<EngineResponse> FindAsync(EngineRequest.Find find, PhaseTimes phases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(find);
        ArgumentNullException.ThrowIfNull(phases);
        var spec = find.Spec;
        var query = string.IsNullOrWhiteSpace(spec.Query) ? null : spec.Query.Trim();
        var derived = string.IsNullOrWhiteSpace(spec.Derived) ? null : spec.Derived.Trim();
        if (query is null && derived is null)
            return new EngineResponse.Unanswered(ErrorCode.InvalidPath, "fuse: find takes a query or --derived <baseType>; give one to search for");

        var includeAll = spec.IncludeAll;
        var hasAssetFilter = spec.AssetKinds is { Length: > 0 };
        var includeCSharp = includeAll || !hasAssetFilter;
        var includeAssets = includeAll || hasAssetFilter;
        HashSet<AssetKind>? assetKinds = null;
        if (hasAssetFilter)
        {
            assetKinds = [];
            foreach (var raw in spec.AssetKinds ?? [])
            {
                if (!TryParseAssetKind(raw, assetKinds))
                    return new EngineResponse.Unanswered(ErrorCode.InvalidPath, $"fuse: unknown asset kind '{raw}'");
            }
        }

        var timer = Stopwatch.StartNew();
        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);

        var csharpOrdered = new List<SymbolMatchCollector.MatchCandidate>();
        if (includeCSharp)
            csharpOrdered = await _collector.ScanAsync(generation, query, derived, spec.Project, spec.TypesOnly, cancellationToken).ConfigureAwait(false);

        var max = Math.Clamp(spec.Max, 1, MaxFindMatches);
        if (!includeAssets || query is null)
        {
            var csharpMatches = csharpOrdered
                .Take(max)
                .Select(match => new FindReport.FindMatch(match.Symbol, match.Kind, match.Path.Relative, match.Line, match.Project, match.BaseTypes))
                .ToArray();
            return new EngineResponse.FindAnswered(new FindReport(csharpOrdered.Count, csharpMatches, timer.ElapsedMilliseconds));
        }

        var assetIndex = _assetIndex ?? new WorkspaceAssetIndex(_workspace.Root);
        var cacheKey = generation.Head is { Length: >= 12 } head ? head[..12] : "workspace";
        await assetIndex.RefreshAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        var (assetTotal, assetMatches) = assetIndex.Search(query, assetKinds, max);

        var combined = new List<(int Rank, FindReport.FindMatch Match)>(csharpOrdered.Count + assetMatches.Count);
        foreach (var match in csharpOrdered)
        {
            combined.Add((match.Rank, new FindReport.FindMatch(
                match.Symbol,
                match.Kind,
                match.Path.Relative,
                match.Line,
                match.Project,
                match.BaseTypes,
                Category: "csharp")));
        }

        foreach (var asset in assetMatches)
        {
            combined.Add((asset.Rank, new FindReport.FindMatch(
                asset.Symbol,
                asset.Kind,
                asset.Path,
                asset.Line,
                Project: null,
                BaseTypes: [],
                Category: WorkspaceAssetIndex.CategoryOf(asset.AssetKind))));
        }

        var finalMatches = combined
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Match.Category, StringComparer.Ordinal)
            .ThenBy(item => item.Match.Path, StringComparer.Ordinal)
            .ThenBy(item => item.Match.Line)
            .ThenBy(item => item.Match.Symbol, StringComparer.Ordinal)
            .Take(max)
            .Select(item => item.Match)
            .ToArray();
        var total = csharpOrdered.Count + assetTotal;
        return new EngineResponse.FindAnswered(new FindReport(total, finalMatches, timer.ElapsedMilliseconds));
    }

    private bool TryParseAssetKind(string raw, HashSet<AssetKind> into)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "ts":
            case "typescript":
                into.Add(AssetKind.TypeScript);
                return true;
            case "svelte":
                into.Add(AssetKind.Svelte);
                return true;
            case "frontend":
                into.Add(AssetKind.TypeScript);
                into.Add(AssetKind.Svelte);
                return true;
            case "yaml":
            case "specs":
                into.Add(AssetKind.YamlSpec);
                return true;
            case "markdown":
            case "docs":
                into.Add(AssetKind.Markdown);
                return true;
            case "sql":
                into.Add(AssetKind.Sql);
                return true;
            default:
                return false;
        }
    }
}
