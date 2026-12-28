using System.Diagnostics;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Languages;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers the navigation requests: a syntax-only outline of C# files, and the definitions, implementations,
///     overrides, derived types, and semantic references of one symbol. It syncs and pins a generation in the
///     command lane, then delegates to the navigation feature: a fast syntax pass for outlines that never forces an
///     unloaded project to compile, and a scoped load and search for symbol references.
/// </summary>
internal sealed class NavigationRoute
{
    private readonly RepoWorkspace _workspace;
    private readonly SyntaxTokenIndex? _tokenIndex;
    private readonly SymbolEdgeIndex? _edgeIndex;
    private readonly WorkspaceAssetIndex? _assetIndex;
    private readonly Func<int>? _innerParallelism;
    private readonly IFrontendBackend? _frontend;
    private readonly SymbolInspector _inspector;

    internal NavigationRoute(RepoWorkspace workspace, SyntaxTokenIndex? tokenIndex = null, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null, SymbolEdgeIndex? edgeIndex = null, WorkspaceAssetIndex? assetIndex = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _tokenIndex = tokenIndex;
        _edgeIndex = edgeIndex;
        _assetIndex = assetIndex;
        _innerParallelism = innerParallelism;
        _frontend = frontend;
        _inspector = new SymbolInspector(frontend);
    }

    /// <summary>
    ///     Answers an outline request: it syncs and pins a generation, outlines the scope's files from their parsed
    ///     syntax trees, and maps the domain result to the wire report. A scope that names nothing, matches no C#
    ///     file, or matches more than its mode covers is refused with <see cref="Fuse.Failures.ErrorCode.InvalidPath"/>.
    /// </summary>
    /// <param name="outline">The outline request, with the paths or project to outline.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels the sync and the outline.</param>
    /// <returns>The outlined files and declarations, or the refusal naming what the scope did not match.</returns>
    internal async Task<EngineResponse> OutlineAsync(EngineRequest.Outline outline, PhaseTimes phases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outline);
        ArgumentNullException.ThrowIfNull(phases);
        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        var scope = new OutlineScope(
            outline.Spec.Paths,
            outline.Spec.Project,
            outline.Spec.TypesOnly ? OutlineMode.TypesOnly : OutlineMode.Skeleton);
        var result = await SyntaxOutliner.OutlineAsync(generation, _workspace.Root, scope, cancellationToken, innerParallelism: _innerParallelism, frontend: _frontend).ConfigureAwait(false);
        return new EngineResponse.OutlineAnswered(ToReport(result));
    }

    /// <summary>
    ///     Answers a symbol reference request: it converts the wire target to a domain target, syncs and pins a
    ///     generation, inspects the symbol's definitions and references, and maps the domain result to the wire
    ///     report. A target that names no symbol answers <see cref="Fuse.Failures.ErrorCode.SymbolNotFound"/>, several answers
    ///     <see cref="Fuse.Failures.ErrorCode.AmbiguousSymbol"/>, and an invalid location answers
    ///     <see cref="Fuse.Failures.ErrorCode.InvalidPath"/>.
    /// </summary>
    /// <param name="refs">The symbol reference request, with the target, the reference cap, and the format.</param>
    /// <param name="phases">The phase times the answer is timed with.</param>
    /// <param name="cancellationToken">Cancels the sync and the lookup.</param>
    /// <returns>The symbol's definitions, implementations, and capped references, or the refusal naming the target.</returns>
    internal async Task<EngineResponse> SymbolRefsAsync(EngineRequest.SymbolRefs refs, PhaseTimes phases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refs);
        ArgumentNullException.ThrowIfNull(phases);
        NavigationTarget target;
        try
        {
            target = ToTarget(refs.Spec.Target);
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }

        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        var result = await _inspector.InspectOneAsync(
            _workspace,
            generation,
            _workspace.Root,
            target,
            refs.Spec.IncludeImplementations,
            refs.Spec.MaxReferences,
            cancellationToken,
            _tokenIndex).ConfigureAwait(false);
        var report = ToReport(result);
        if (refs.Spec.CallersOnly && refs.Spec.Depth > 1 && _edgeIndex is not null)
            report = await ExpandTransitiveCallersAsync(generation, report, target, refs.Spec.Depth, refs.Spec.MaxReferences, cancellationToken).ConfigureAwait(false);
        return new EngineResponse.SymbolRefsAnswered(report);
    }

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

        generation = await EnsureEdgeIndexReadyAsync(_workspace, _edgeIndex, generation, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Loads C# projects into <paramref name="edgeIndex"/> and falls back to syntax edges for any unloaded files.</summary>
    internal static async Task<Generation> EnsureEdgeIndexReadyAsync(
        RepoWorkspace workspace,
        SymbolEdgeIndex edgeIndex,
        Generation generation,
        CancellationToken cancellationToken)
    {
        var unloaded = generation.Graph.Projects
            .Where(project => !workspace.IsLoaded(project))
            .ToList();
        if (unloaded.Count > 0)
        {
            try
            {
                generation = await workspace.EnsureLoadedAndPinAsync(unloaded, cancellationToken).ConfigureAwait(false);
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
        await edgeIndex.EnsureIndexedAsync(working.Projects, key, cancellationToken).ConfigureAwait(false);

        var loadedFiles = new HashSet<RepoPath>(
            working.Projects.SelectMany(p => p.Documents)
                .Where(d => !string.IsNullOrWhiteSpace(d.FilePath) && workspace.Root.Contains(d.FilePath))
                .Select(d => workspace.Root.PathOf(d.FilePath!)));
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
            await edgeIndex.IndexSyntaxFallbackAsync(fallbackFiles, key, cancellationToken).ConfigureAwait(false);
        return generation;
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

    private async Task<SymbolRefsReport> ExpandTransitiveCallersAsync(
        Generation generation,
        SymbolRefsReport report,
        NavigationTarget target,
        int depth,
        int maxReferences,
        CancellationToken cancellationToken)
    {
        if (_edgeIndex is null)
            return report;
        var timer = Stopwatch.StartNew();
        generation = await EnsureEdgeIndexReadyAsync(_workspace, _edgeIndex, generation, cancellationToken).ConfigureAwait(false);

        var seedIds = new List<string>();
        var working = ViewSummaryApplicator.UnsummarizeForProjects(
            generation.Current,
            generation.SourceCurrent,
            generation.SourceCurrent.Projects.Select(p => p.Id).ToHashSet());
        var resolved = await SymbolLocator.ResolveAsync(working, _workspace.Root, generation.Graph, target, cancellationToken).ConfigureAwait(false);
        if (resolved is ResolvedSymbol.Found found)
            seedIds.Add(SymbolEdgeIndex.CanonicalIdOf(found.Symbol));
        else
            seedIds.AddRange(_edgeIndex.FindNodeIds(report.DisplayName));

        if (seedIds.Count == 0)
            return report;

        var transitive = SymbolPathFinder.FindTransitiveCallers(_edgeIndex, seedIds, depth, maxReferences);
        var lineCache = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var locations = new List<ReportedSymbolLocation>(transitive.Count);
        foreach (var caller in transitive)
        {
            var snippet = ReadTrimmedLine(_workspace.Root, caller.Edge.FilePath, caller.Edge.Line, lineCache);
            locations.Add(new ReportedSymbolLocation(
                caller.Edge.FilePath,
                caller.Edge.Line,
                caller.Edge.Column,
                caller.Caller.Project,
                "call",
                snippet,
                Depth: caller.Depth,
                CallerSymbol: caller.Caller.DisplayName));
        }

        return report with
        {
            References = [.. locations],
            TotalReferenceCount = locations.Count,
            ElapsedMs = report.ElapsedMs + timer.ElapsedMilliseconds,
        };
    }

    private static string ReadTrimmedLine(RepoRoot root, string relativePath, int lineNumber, Dictionary<string, string[]> cache)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || lineNumber < 1)
            return "";
        if (!cache.TryGetValue(relativePath, out var lines))
        {
            try
            {
                lines = File.ReadAllLines(root.PathOf(relativePath).Absolute);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                lines = [];
            }

            cache[relativePath] = lines;
        }

        return lineNumber <= lines.Length ? lines[lineNumber - 1].Trim() : "";
    }

    private static bool TryParseEdgeKind(string raw, out SymbolEdgeKind kind)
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

    private static string FormatEdgeKind(SymbolEdgeKind kind) => kind switch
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

    /// <summary>The most matches one <c>fuse find</c> call returns when the request does not say otherwise.</summary>
    private const int DefaultFindMatches = 50;

    /// <summary>The most matches one <c>fuse find</c> call returns.</summary>
    private const int MaxFindMatches = 500;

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
            foreach (var raw in spec.AssetKinds!)
            {
                if (!TryParseAssetKind(raw, assetKinds))
                    return new EngineResponse.Unanswered(ErrorCode.InvalidPath, $"fuse: unknown asset kind '{raw}'");
            }
        }

        var timer = Stopwatch.StartNew();
        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);

        var csharpOrdered = new List<MatchCandidate>();
        if (includeCSharp)
        {
            var projects = generation.Graph.Projects
                .Where(project => spec.Project is null || ProjectMatches(project, spec.Project))
                .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)
                .ToList();
            var projectByPath = new Dictionary<RepoPath, string?>();
            var candidates = new List<RepoPath>();
            foreach (var project in projects)
            {
                foreach (var source in project.Sources)
                {
                    if (!source.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || projectByPath.ContainsKey(source))
                        continue;
                    projectByPath[source] = project.Name;
                    candidates.Add(source);
                }
            }

            // A direct base-type match needs the base type token the file declares, so the syntax index may narrow the scan
            // to the files it knows declare it, but only when it covers every candidate, or narrowing would miss a match.
            if (_tokenIndex is not null && derived is not null && !HasWildcard(derived))
            {
                var simpleName = RightmostSegment(derived);
                if (_tokenIndex.DirectDerivedCandidates(simpleName, candidates) is { } narrowed)
                    candidates = [.. narrowed];
            }

            var found = new List<MatchCandidate>();
            var merge = new Lock();
            var degree = Math.Clamp(_innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount));
            await Parallel.ForEachAsync(
                candidates,
                new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = cancellationToken },
                async (path, token) =>
                {
                    string text;
                    try
                    {
                        text = await File.ReadAllTextAsync(path.Absolute, token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        return;
                    }

                    var tree = CSharpSyntaxTree.ParseText(text, path: path.Absolute, cancellationToken: token);
                    var local = new List<MatchCandidate>();
                    CollectMatches(tree.GetCompilationUnitRoot(token), path, projectByPath[path], query, derived, spec.TypesOnly, local);
                    if (local.Count == 0)
                        return;
                    lock (merge)
                        found.AddRange(local);
                }).ConfigureAwait(false);

            var best = new Dictionary<(RepoPath Path, int Line, string Symbol), MatchCandidate>();
            foreach (var match in found)
            {
                var key = (match.Path, match.Line, match.Symbol);
                if (!best.TryGetValue(key, out var current) || match.Rank < current.Rank)
                    best[key] = match;
            }

            csharpOrdered = best.Values
                .OrderBy(match => match.Rank)
                .ThenBy(match => match.Path.Relative, StringComparer.Ordinal)
                .ThenBy(match => match.Line)
                .ThenBy(match => match.Symbol, StringComparer.Ordinal)
                .ToList();
        }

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

    private static bool TryParseAssetKind(string raw, HashSet<AssetKind> into)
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

    /// <summary>One matched declaration before it is ranked and mapped to the wire report.</summary>
    /// <param name="Symbol">The declared type or member name.</param>
    /// <param name="Kind">How it matched: <c>type</c>, <c>derived</c>, or <c>token</c>.</param>
    /// <param name="Rank">The sort rank, where a lower value matches more closely.</param>
    /// <param name="Path">The repository-relative file path.</param>
    /// <param name="Line">The 1-based line number of the declaration's identifier.</param>
    /// <param name="Project">The owning project name when known.</param>
    /// <param name="BaseTypes">The declared base type simple names.</param>
    private sealed record MatchCandidate(string Symbol, string Kind, int Rank, RepoPath Path, int Line, string? Project, string[] BaseTypes);

    /// <summary>Collects the type, derived, and member matches declared in one parsed syntax root.</summary>
    /// <param name="root">The compilation unit root to walk.</param>
    /// <param name="path">The file the root parses.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null when only <paramref name="derived"/> narrows.</param>
    /// <param name="derived">The base type pattern to match, or null.</param>
    /// <param name="typesOnly">True to skip member matches.</param>
    /// <param name="into">The matches collected.</param>
    private static void CollectMatches(SyntaxNode root, RepoPath path, string? project, string? query, string? derived, bool typesOnly, List<MatchCandidate> into)
    {
        foreach (var child in root.ChildNodes())
        {
            switch (child)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    CollectMatches(ns, path, project, query, derived, typesOnly, into);
                    break;
                case BaseTypeDeclarationSyntax type:
                    CollectType(type, path, project, query, derived, typesOnly, into);
                    break;
                case DelegateDeclarationSyntax del:
                    AddTypeMatch(del.Identifier, [], path, project, query, derived, del.SyntaxTree, into);
                    break;
            }
        }
    }

    /// <summary>Collects the matches a declared type contributes: itself and, when members are searched, its members.</summary>
    /// <param name="type">The declared type.</param>
    /// <param name="path">The file the type is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null.</param>
    /// <param name="derived">The base type pattern to match, or null.</param>
    /// <param name="typesOnly">True to skip member matches.</param>
    /// <param name="into">The matches collected.</param>
    private static void CollectType(BaseTypeDeclarationSyntax type, RepoPath path, string? project, string? query, string? derived, bool typesOnly, List<MatchCandidate> into)
    {
        var bases = BaseTypeNames(type);
        AddTypeMatch(type.Identifier, bases, path, project, query, derived, type.SyntaxTree, into);
        if (type is TypeDeclarationSyntax typed)
        {
            foreach (var member in typed.Members)
            {
                switch (member)
                {
                    case BaseTypeDeclarationSyntax nested:
                        CollectType(nested, path, project, query, derived, typesOnly, into);
                        break;
                    case DelegateDeclarationSyntax nestedDelegate:
                        AddTypeMatch(nestedDelegate.Identifier, [], path, project, query, derived, nestedDelegate.SyntaxTree, into);
                        break;
                    default:
                        if (!typesOnly && derived is null)
                            AddMemberMatches(member, path, project, query, into);
                        break;
                }
            }
        }
        else if (type is EnumDeclarationSyntax enumType && !typesOnly && derived is null && query is not null)
        {
            foreach (var member in enumType.Members)
                AddMemberMatch(member.Identifier, path, project, query, type.SyntaxTree, into);
        }
    }

    /// <summary>Adds the type match for one declared type name when it matches the request.</summary>
    /// <param name="identifier">The declared type name token.</param>
    /// <param name="bases">The declared base type simple names.</param>
    /// <param name="path">The file the type is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null.</param>
    /// <param name="derived">The base type pattern to match, or null.</param>
    /// <param name="tree">The tree the identifier comes from.</param>
    /// <param name="into">The matches collected.</param>
    private static void AddTypeMatch(SyntaxToken identifier, string[] bases, RepoPath path, string? project, string? query, string? derived, SyntaxTree tree, List<MatchCandidate> into)
    {
        var name = identifier.ValueText;
        if (name.Length == 0)
            return;
        if (derived is not null)
        {
            if (!bases.Any(baseName => BaseMatches(baseName, derived)))
                return;
            if (query is not null && !NameMatches(name, query, out _))
                return;
            into.Add(new MatchCandidate(name, "derived", 3, path, LineOf(tree, identifier), project, bases));
            return;
        }

        if (query is null || !NameMatches(name, query, out var rank))
            return;
        into.Add(new MatchCandidate(name, "type", rank, path, LineOf(tree, identifier), project, bases));
    }

    /// <summary>Adds a member match for each name the member declares that matches the query.</summary>
    /// <param name="member">The member declaration to read.</param>
    /// <param name="path">The file the member is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match, or null.</param>
    /// <param name="into">The matches collected.</param>
    private static void AddMemberMatches(MemberDeclarationSyntax member, RepoPath path, string? project, string? query, List<MatchCandidate> into)
    {
        if (query is null)
            return;
        var tree = member.SyntaxTree;
        switch (member)
        {
            case MethodDeclarationSyntax method:
                AddMemberMatch(method.Identifier, path, project, query, tree, into);
                break;
            case PropertyDeclarationSyntax property:
                AddMemberMatch(property.Identifier, path, project, query, tree, into);
                break;
            case EventDeclarationSyntax @event:
                AddMemberMatch(@event.Identifier, path, project, query, tree, into);
                break;
            case EventFieldDeclarationSyntax eventField:
                foreach (var variable in eventField.Declaration.Variables)
                    AddMemberMatch(variable.Identifier, path, project, query, tree, into);
                break;
            case FieldDeclarationSyntax field:
                foreach (var variable in field.Declaration.Variables)
                    AddMemberMatch(variable.Identifier, path, project, query, tree, into);
                break;
        }
    }

    /// <summary>Adds a token match for one member name when it matches the query.</summary>
    /// <param name="identifier">The member name token.</param>
    /// <param name="path">The file the member is declared in.</param>
    /// <param name="project">The owning project name, or null.</param>
    /// <param name="query">The query to match.</param>
    /// <param name="tree">The tree the identifier comes from.</param>
    /// <param name="into">The matches collected.</param>
    private static void AddMemberMatch(SyntaxToken identifier, RepoPath path, string? project, string query, SyntaxTree tree, List<MatchCandidate> into)
    {
        var name = identifier.ValueText;
        if (name.Length == 0 || !NameMatches(name, query, out _))
            return;
        into.Add(new MatchCandidate(name, "token", 4, path, LineOf(tree, identifier), project, []));
    }

    /// <summary>The simple names of the base types and interfaces a declared type lists.</summary>
    /// <param name="type">The declared type.</param>
    /// <returns>The base type simple names, in source order and without duplicates.</returns>
    private static string[] BaseTypeNames(BaseTypeDeclarationSyntax type)
    {
        if (type.BaseList is not { } baseList)
            return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        foreach (var baseType in baseList.Types)
        {
            if (RightmostTypeName(baseType.Type) is { Length: > 0 } name && seen.Add(name))
                names.Add(name);
        }

        return [.. names];
    }

    /// <summary>The rightmost simple name of a type syntax, which is the name a base list holds.</summary>
    /// <param name="type">The type syntax.</param>
    /// <returns>The simple name, or null when the syntax is a form that names no identifier.</returns>
    private static string? RightmostTypeName(TypeSyntax type) =>
        type switch
        {
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => null,
        };

    /// <summary>Whether <paramref name="name"/> matches <paramref name="query"/> and how closely.</summary>
    /// <param name="name">The declared name to test.</param>
    /// <param name="query">The query, which may hold <c>*</c> and <c>?</c> wildcards.</param>
    /// <param name="rank">The match rank: 0 exact, 1 prefix or wildcard, 2 substring.</param>
    /// <returns>True when the name matches.</returns>
    private static bool NameMatches(string name, string query, out int rank)
    {
        if (HasWildcard(query))
        {
            rank = 1;
            return GlobMatches(query, name);
        }

        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 0;
            return true;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 1;
            return true;
        }

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 2;
            return true;
        }

        rank = int.MaxValue;
        return false;
    }

    /// <summary>Whether a declared base type name matches a base-type pattern, by simple name, ignoring case, or by wildcard.</summary>
    /// <param name="baseName">The declared base type simple name.</param>
    /// <param name="pattern">The base type pattern, which may be qualified or hold wildcards.</param>
    /// <returns>True when the base name matches.</returns>
    private static bool BaseMatches(string baseName, string pattern)
    {
        if (HasWildcard(pattern))
            return GlobMatches(pattern, baseName);
        return string.Equals(baseName, pattern, StringComparison.OrdinalIgnoreCase)
            || string.Equals(baseName, RightmostSegment(pattern), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a base-type pattern holds a <c>*</c> or <c>?</c> wildcard.</summary>
    /// <param name="pattern">The pattern to test.</param>
    /// <returns>True when the pattern has a wildcard.</returns>
    private static bool HasWildcard(string pattern) => pattern.Contains('*') || pattern.Contains('?');

    /// <summary>The last dot-separated segment of a qualified name, which is its simple name.</summary>
    /// <param name="qualified">The qualified name.</param>
    /// <returns>The segment after the last dot, or the whole name when it has no dot.</returns>
    private static string RightmostSegment(string qualified) => qualified[(qualified.LastIndexOf('.') + 1)..];

    /// <summary>Matches <paramref name="text"/> against a glob pattern that holds <c>*</c> and <c>?</c>, ignoring case.</summary>
    /// <param name="pattern">The glob pattern.</param>
    /// <param name="text">The text to match.</param>
    /// <returns>True when the whole text matches the whole pattern.</returns>
    private static bool GlobMatches(string pattern, string text)
    {
        var patternIndex = 0;
        var textIndex = 0;
        var starIndex = -1;
        var starText = 0;
        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '?' || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(text[textIndex])))
            {
                patternIndex++;
                textIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                starText = textIndex;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                textIndex = ++starText;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    /// <summary>The 1-based line number of <paramref name="token"/> in <paramref name="tree"/>.</summary>
    /// <param name="tree">The tree the token comes from.</param>
    /// <param name="token">The token to place.</param>
    /// <returns>The line number, or 1 when the token has no span.</returns>
    private static int LineOf(SyntaxTree tree, SyntaxToken token) =>
        token.Span.Length == 0 ? 1 : tree.GetLineSpan(token.Span).StartLinePosition.Line + 1;

    /// <summary>Whether <paramref name="project"/> is the one <paramref name="filter"/> names, by name, file name, or path.</summary>
    /// <param name="project">The evaluated project.</param>
    /// <param name="filter">The project name or project file path.</param>
    /// <returns>True when the project matches the filter.</returns>
    private static bool ProjectMatches(ProjectNode project, string filter)
    {
        var trimmed = filter.Trim();
        if (string.Equals(project.Name, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.Path.Relative, trimmed, StringComparison.OrdinalIgnoreCase))
            return true;
        var fileName = Path.GetFileName(project.Path.Relative);
        return string.Equals(fileName, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(fileName), trimmed, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     The domain navigation target for <paramref name="spec"/>: the canonical repository path of a location or a
    ///     file, or the qualified name as named. A path that is empty or not a valid path is refused with
    ///     <see cref="Fuse.Failures.ErrorCode.InvalidPath"/>, naming it, before anything is read.
    /// </summary>
    /// <param name="spec">The wire target the request names.</param>
    /// <returns>The domain target the inspector resolves.</returns>
    /// <exception cref="FuseException">The target names a path by an empty string or one that is not a valid path.</exception>
    private NavigationTarget ToTarget(SymbolTargetSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        try
        {
            return spec switch
            {
                SymbolTargetSpec.AtLocation at => new NavigationTarget.AtLocation(_workspace.Root.PathOfNamed(at.Path), at.Line, at.Column),
                SymbolTargetSpec.BySymbol by => new NavigationTarget.BySymbol(by.QualifiedName),
                SymbolTargetSpec.ByFile by => new NavigationTarget.ByFile(_workspace.Root.PathOfNamed(by.Path)),
                _ => throw new UnreachableException($"a symbol target is a location, a qualified name, or a file, not {spec.GetType().Name}"),
            };
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            var named = spec switch
            {
                SymbolTargetSpec.AtLocation at => at.Path,
                SymbolTargetSpec.ByFile by => by.Path,
                _ => string.Empty,
            };
            throw new FuseException(
                ErrorCode.InvalidPath,
                string.IsNullOrWhiteSpace(named) ? ErrorMessages.EmptyPath : ErrorMessages.InvalidPath(named));
        }
    }

    /// <summary>A domain outline result as the client receives it, with repository-relative file paths.</summary>
    /// <param name="result">The domain outline.</param>
    /// <returns>The wire outline report.</returns>
    private static OutlineReport ToReport(OutlineResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new OutlineReport(
            result.Mode == OutlineMode.TypesOnly,
            result.FileCount,
            result.TypeCount,
            result.ElapsedMs,
            [.. result.Files.Select(ToFile)]);
    }

    /// <summary>One domain outlined file as the client receives it.</summary>
    /// <param name="file">The domain outlined file.</param>
    /// <returns>The wire outlined file.</returns>
    private static OutlinedFile ToFile(OutlinedFileResult file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new OutlinedFile(
            file.Path.Relative,
            file.Namespace,
            [.. file.Declarations.Select(ToDeclaration)]);
    }

    /// <summary>One domain outlined declaration as the client receives it, with nested members inside.</summary>
    /// <param name="declaration">The domain outlined declaration.</param>
    /// <returns>The wire outlined declaration.</returns>
    private static OutlinedDeclaration ToDeclaration(OutlinedDeclarationResult declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        return new OutlinedDeclaration(
            declaration.Kind,
            declaration.Signature,
            declaration.Line,
            declaration.DocSummary,
            declaration.Attributes.Count == 0 ? null : [.. declaration.Attributes],
            declaration.Members.Count == 0 ? null : [.. declaration.Members.Select(ToDeclaration)]);
    }

    /// <summary>A domain symbol reference result as the client receives it, with repository-relative paths.</summary>
    /// <param name="result">The domain symbol reference result.</param>
    /// <returns>The wire symbol reference report.</returns>
    private static SymbolRefsReport ToReport(SymbolRefsResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new SymbolRefsReport(
            result.SymbolKind,
            result.DisplayName,
            result.OwningProject,
            result.DocSummary,
            [.. result.Definitions.Select(ToLocation)],
            [.. result.Implementations.Select(ToLocation)],
            [.. result.References.Select(ToLocation)],
            result.TotalReferenceCount,
            result.ElapsedMs);
    }

    /// <summary>One domain symbol location as the client receives it.</summary>
    /// <param name="location">The domain location.</param>
    /// <returns>The wire symbol location.</returns>
    private static ReportedSymbolLocation ToLocation(SymbolLocationResult location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return new ReportedSymbolLocation(
            location.Path.Relative,
            location.Line,
            location.Column,
            location.Project,
            location.Kind,
            location.Snippet);
    }
}
