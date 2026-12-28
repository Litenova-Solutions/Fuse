using Fuse.Languages;
using Fuse.Navigation;
using Fuse.Navigation.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers outline requests: it syncs and pins a generation, outlines the scope's files from their parsed
///     syntax trees, and maps the domain result to the wire report.
/// </summary>
internal sealed class OutlineRequestHandler : IEngineRequestHandler
{
    private readonly RepoWorkspace _workspace;
    private readonly Func<int>? _innerParallelism;
    private readonly IFrontendBackend? _frontend;

    /// <summary>Creates the handler over the warm workspace.</summary>
    /// <param name="workspace">The warm workspace.</param>
    /// <param name="innerParallelism">The adaptive inner degree of parallelism, or null for the processor count.</param>
    /// <param name="frontend">The optional frontend backend.</param>
    public OutlineRequestHandler(RepoWorkspace workspace, Func<int>? innerParallelism, IFrontendBackend? frontend)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _innerParallelism = innerParallelism;
        _frontend = frontend;
    }

    /// <inheritdoc />
    public bool CanHandle(EngineRequest request) => request is EngineRequest.Outline;

    /// <inheritdoc />
    public async Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken) =>
        await OutlineAsync((EngineRequest.Outline)request, phases, cancellationToken).ConfigureAwait(false);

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
}
