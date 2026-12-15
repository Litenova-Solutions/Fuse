using System.Diagnostics;
using Fuse.Failures;
using Fuse.Languages;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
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
    private readonly Func<int>? _innerParallelism;
    private readonly IFrontendBackend? _frontend;
    private readonly SymbolInspector _inspector;

    internal NavigationRoute(RepoWorkspace workspace, SyntaxTokenIndex? tokenIndex = null, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _tokenIndex = tokenIndex;
        _innerParallelism = innerParallelism;
        _frontend = frontend;
        _inspector = new SymbolInspector(frontend);
    }

    /// <summary>
    ///     Answers an outline request: it syncs and pins a generation, outlines the scope's files from their parsed
    ///     syntax trees, and maps the domain result to the wire report. A scope that names nothing, matches no C#
    ///     file, or matches more than its mode covers is refused with <see cref="ErrorCode.InvalidPath"/>.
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
    ///     report. A target that names no symbol answers <see cref="ErrorCode.SymbolNotFound"/>, several answers
    ///     <see cref="ErrorCode.AmbiguousSymbol"/>, and an invalid location answers
    ///     <see cref="ErrorCode.InvalidPath"/>.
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
        return new EngineResponse.SymbolRefsAnswered(ToReport(result));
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
