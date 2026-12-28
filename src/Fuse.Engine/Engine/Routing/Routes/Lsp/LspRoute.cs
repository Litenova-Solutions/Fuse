using Fuse.Check.Diagnostics;
using Fuse.Ide;
using Fuse.Ide.Abstractions;
using Fuse.Languages;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
using Fuse.Workspace.Overlays;
namespace Fuse.Engine.Routing;

/// <summary>
///     Engine route handling all interactive <c>EngineRequest.Lsp*</c> requests through
///     <see cref="IIdeIntelligenceService"/> and per-client <see cref="OpenDocumentOverlay"/>.
///     Runs on <c>SchedulerLane.Interactive</c> and never writes to disk.
/// </summary>
internal sealed class LspRoute
{
    private readonly IIdeIntelligenceService _ide;

    public LspRoute(
        RepoWorkspace workspace,
        IntroducedErrors introduced,
        SyntaxTokenIndex? tokenIndex = null,
        WorkspaceAssetIndex? assetIndex = null,
        IFrontendBackend? frontend = null)
        : this(new FuseIdeIntelligenceService(workspace, new OpenDocumentOverlay(), introduced, tokenIndex, assetIndex, frontend))
    {
    }

    public LspRoute(IIdeIntelligenceService ide)
    {
        ArgumentNullException.ThrowIfNull(ide);
        _ide = ide;
    }

    internal static bool IsLspRequest(EngineRequest request) => request is
        EngineRequest.LspSyncDocument
        or EngineRequest.LspLocations
        or EngineRequest.LspHover
        or EngineRequest.LspDocumentSymbol
        or EngineRequest.LspWorkspaceSymbol
        or EngineRequest.LspSemanticTokens
        or EngineRequest.LspInlayHints
        or EngineRequest.LspCodeLens
        or EngineRequest.LspCallHierarchy
        or EngineRequest.LspRename
        or EngineRequest.LspCodeAction;

    internal async Task<EngineResponse> HandleAsync(EngineRequest request, CancellationToken cancellationToken) => request switch
    {
        EngineRequest.LspSyncDocument sync => new EngineResponse.LspDiagnosticsAnswered(
            [.. await _ide.SyncDocumentAsync(sync.ClientId, sync.Path, sync.Action, sync.Text, sync.Version, cancellationToken, sync.ComputeDiagnostics, sync.Changes).ConfigureAwait(false)]),
        EngineRequest.LspLocations locations => new EngineResponse.LspLocationsAnswered(
            [.. await _ide.ResolveLocationsAsync(locations.ClientId, locations.Kind, locations.Path, locations.Line, locations.Character, locations.IncludeDeclaration, cancellationToken).ConfigureAwait(false)]),
        EngineRequest.LspHover hover => new EngineResponse.LspHoverAnswered(
            await _ide.GetHoverAsync(hover.ClientId, hover.Path, hover.Line, hover.Character, cancellationToken).ConfigureAwait(false)),
        EngineRequest.LspDocumentSymbol docSymbols => new EngineResponse.LspSymbolsAnswered(
            [.. await _ide.GetDocumentSymbolsAsync(docSymbols.ClientId, docSymbols.Path, cancellationToken).ConfigureAwait(false)]),
        EngineRequest.LspWorkspaceSymbol wsSymbols => new EngineResponse.LspSymbolsAnswered(
            [.. await _ide.SearchWorkspaceSymbolsAsync(wsSymbols.Query, cancellationToken).ConfigureAwait(false)]),
        EngineRequest.LspSemanticTokens tokens => new EngineResponse.LspSemanticTokensAnswered(
            await _ide.GetSemanticTokensAsync(tokens.ClientId, tokens.Path, tokens.StartLine, tokens.EndLine, cancellationToken).ConfigureAwait(false)),
        EngineRequest.LspInlayHints hints => new EngineResponse.LspInlayHintsAnswered(
            [.. await _ide.GetInlayHintsAsync(hints.ClientId, hints.Path, hints.StartLine, hints.EndLine, cancellationToken).ConfigureAwait(false)]),
        EngineRequest.LspCodeLens lenses => new EngineResponse.LspCodeLensesAnswered(
            [.. await _ide.GetCodeLensesAsync(lenses.ClientId, lenses.Path, cancellationToken).ConfigureAwait(false)]),
        EngineRequest.LspCallHierarchy hierarchy => new EngineResponse.LspCallHierarchyAnswered(
            [.. await _ide.ResolveCallHierarchyAsync(hierarchy.ClientId, hierarchy.Stage, hierarchy.Path, hierarchy.Line, hierarchy.Character, hierarchy.SymbolId, cancellationToken).ConfigureAwait(false)]),
        EngineRequest.LspRename rename => new EngineResponse.LspRenameAnswered(
            await _ide.PlanRenameAsync(rename.ClientId, rename.Path, rename.Line, rename.Character, rename.NewName, rename.PrepareOnly, cancellationToken).ConfigureAwait(false)),
        EngineRequest.LspCodeAction actions => new EngineResponse.LspCodeActionsAnswered(
            [.. await _ide.GetCodeActionsAsync(actions.ClientId, actions.Path, actions.Range, cancellationToken).ConfigureAwait(false)]),
        _ => throw new InvalidOperationException($"Unsupported LSP request {request.GetType().Name}."),
    };
}
