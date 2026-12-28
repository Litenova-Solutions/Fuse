using System.Diagnostics;
using Fuse.Failures;
using Fuse.Languages;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers symbol reference requests: it converts the wire target to a domain target, syncs and pins a
///     generation, inspects the symbol's definitions and references, and maps the domain result to the wire
///     report, expanding transitive callers over the edge index when the request asks for them.
/// </summary>
internal sealed class SymbolRefsRequestHandler : IEngineRequestHandler
{
    private readonly RepoWorkspace _workspace;
    private readonly SyntaxTokenIndex? _tokenIndex;
    private readonly SymbolEdgeIndex? _edgeIndex;
    private readonly EdgeIndexEnsurer? _edgeEnsurer;
    private readonly SymbolInspector _inspector;

    /// <summary>Creates the handler over the warm workspace.</summary>
    /// <param name="workspace">The warm workspace.</param>
    /// <param name="tokenIndex">The syntax token index, or null.</param>
    /// <param name="edgeIndex">The symbol edge index, or null.</param>
    /// <param name="edgeEnsurer">The edge index ensurer, or null when no edge index serves.</param>
    /// <param name="frontend">The optional frontend backend the inspector reads.</param>
    public SymbolRefsRequestHandler(RepoWorkspace workspace, SyntaxTokenIndex? tokenIndex, SymbolEdgeIndex? edgeIndex, EdgeIndexEnsurer? edgeEnsurer, IFrontendBackend? frontend)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _tokenIndex = tokenIndex;
        _edgeIndex = edgeIndex;
        _edgeEnsurer = edgeEnsurer;
        _inspector = new SymbolInspector(frontend);
    }

    /// <inheritdoc />
    public bool CanHandle(EngineRequest request) => request is EngineRequest.SymbolRefs;

    /// <inheritdoc />
    public async Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken) =>
        await SymbolRefsAsync((EngineRequest.SymbolRefs)request, phases, cancellationToken).ConfigureAwait(false);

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
        generation = await EnsureEdgeIndexAsync(generation, cancellationToken).ConfigureAwait(false);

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

    private string ReadTrimmedLine(RepoRoot root, string relativePath, int lineNumber, Dictionary<string, string[]> cache)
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
    /// <summary>The ready generation: the edge index the ensurer loaded and indexed.</summary>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="cancellationToken">Cancels the load and indexing.</param>
    /// <returns>The generation the index was ensured over.</returns>
    private Task<Generation> EnsureEdgeIndexAsync(Generation generation, CancellationToken cancellationToken) =>
        (_edgeEnsurer ?? throw new InvalidOperationException("fuse: symbol edge index is unavailable")).EnsureReadyAsync(generation, cancellationToken);
}
