using Fuse.Check.Diagnostics;
using Fuse.Contracts;
using Fuse.Contracts.Abstractions;
using Fuse.Ide.Abstractions;
using Fuse.Ide.Diagnostics;
using Fuse.Ide.Hints;
using Fuse.Ide.Hover;
using Fuse.Ide.Navigation;
using Fuse.Ide.Refactoring;
using Fuse.Ide.Support;
using Fuse.Ide.Tokens;
using Fuse.Languages;
using Fuse.Navigation.Abstractions;
using Fuse.Navigation.Decompilation;
using Fuse.Navigation.Resolution;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
using Fuse.Workspace.Abstractions;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
namespace Fuse.Ide;

/// <summary>
///     Unified review-first IDE intelligence facade for <c>Fuse.Engine</c> LSP handlers.
///     All operations run against a pinned immutable workspace generation plus per-client open-buffer overlays
///     and never write to disk.
/// </summary>
internal sealed class FuseIdeIntelligenceService : IIdeIntelligenceService
{
    private readonly IdeDocumentLoader _loader;
    private readonly IOpenDocumentOverlay _overlay;
    private readonly RoslynSemanticTokenProvider _semanticTokens;
    private readonly RoslynInlayHintProvider _inlayHints;
    private readonly FuseHoverProvider _hover;
    private readonly FuseIdeNavigationService _navigation;
    private readonly FuseCodeLensProvider _codeLens;
    private readonly FuseIdeDiagnosticService _diagnostics;
    private readonly FuseIdeRefactorService _refactor;
    private readonly ContractIndexBuilder _contractIndexBuilder;
    private readonly IFrontendBackend? _frontend;
    private readonly SyntaxTokenIndex? _tokenIndex;
    private readonly WorkspaceAssetIndex? _assetIndex;
    private readonly Lock _contractLock = new();
    private long _cachedContractGeneration = -1;
    private IContractGraph? _cachedContractGraph;

    public FuseIdeIntelligenceService(
        RepoWorkspace workspace,
        IOpenDocumentOverlay overlay,
        IntroducedErrors introduced,
        SyntaxTokenIndex? tokenIndex = null,
        WorkspaceAssetIndex? assetIndex = null,
        IFrontendBackend? frontend = null,
        ISymbolDecompiler? decompiler = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(introduced);

        var resolvedDecompiler = decompiler ?? new IlSpySymbolDecompiler();
        var navigator = new SymbolNavigator(resolvedDecompiler);
        var rangeMapper = new LspRangeMapper();
        var kindMapper = new IdeSymbolKindMapper();

        _overlay = overlay;
        _loader = new IdeDocumentLoader(workspace, overlay);
        _semanticTokens = new RoslynSemanticTokenProvider();
        _inlayHints = new RoslynInlayHintProvider();
        _hover = new FuseHoverProvider(rangeMapper);
        _navigation = new FuseIdeNavigationService(navigator, resolvedDecompiler, rangeMapper, kindMapper);
        _codeLens = new FuseCodeLensProvider(rangeMapper);
        _diagnostics = new FuseIdeDiagnosticService(introduced, rangeMapper);
        _refactor = new FuseIdeRefactorService(rangeMapper);
        _contractIndexBuilder = new ContractIndexBuilder();
        _frontend = frontend;
        _tokenIndex = tokenIndex;
        _assetIndex = assetIndex;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspDiagnosticItem>> SyncDocumentAsync(
        string clientId,
        string filePath,
        string action,
        string? text,
        int version,
        CancellationToken cancellationToken)
    {
        var normalizedAction = (action ?? "open").Trim();
        if (string.Equals(normalizedAction, "closeClient", StringComparison.OrdinalIgnoreCase))
        {
            _overlay.ClearClient(clientId);
            return [];
        }

        if (!_loader.TryResolvePath(filePath, out var repoPath))
            return [];

        if (string.Equals(normalizedAction, "close", StringComparison.OrdinalIgnoreCase))
        {
            _overlay.RemoveDocument(clientId, repoPath);
            return [];
        }

        if (text is not null)
            _overlay.SetDocument(clientId, repoPath, text, version);

        var (generation, _, document, resolvedPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: false,
            cancellationToken).ConfigureAwait(false);
        if (document is null)
            return [];

        return await _diagnostics.GetDiagnosticsAsync(generation, document, resolvedPath, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspLocation>> ResolveLocationsAsync(
        string clientId,
        string kind,
        string filePath,
        int line,
        int character,
        bool includeDeclaration,
        CancellationToken cancellationToken)
    {
        var needsDependents = string.Equals(kind, "implementation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "references", StringComparison.OrdinalIgnoreCase);

        var (generation, solution, document, repoPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: needsDependents,
            cancellationToken).ConfigureAwait(false);

        IContractGraph? contractGraph = null;
        var isReferences = string.Equals(kind, "references", StringComparison.OrdinalIgnoreCase);
        if (isReferences || (repoPath is { } p && PathRules.IsFrontendSource(p.Relative)))
            contractGraph = await TryBuildContractGraphAsync(generation, cancellationToken).ConfigureAwait(false);

        return await _navigation.ResolveLocationsAsync(
            _loader.Root,
            solution,
            document,
            repoPath,
            kind,
            line,
            character,
            includeDeclaration,
            contractGraph,
            _tokenIndex,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LspHoverPayload?> GetHoverAsync(
        string clientId,
        string filePath,
        int line,
        int character,
        CancellationToken cancellationToken)
    {
        var (generation, solution, document, repoPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: false,
            cancellationToken).ConfigureAwait(false);
        if (document is null || repoPath is not { } path)
            return null;

        var contractGraph = await GetCachedContractGraphAsync(generation, cancellationToken).ConfigureAwait(false);
        return await _hover.GetHoverAsync(
            _loader.Root,
            solution,
            document,
            path,
            line,
            character,
            contractGraph,
            _tokenIndex,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspSymbolItem>> GetDocumentSymbolsAsync(
        string clientId,
        string filePath,
        CancellationToken cancellationToken)
    {
        var (_, _, document, _) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: false,
            cancellationToken).ConfigureAwait(false);
        if (document is null)
            return [];

        return await _navigation.GetDocumentSymbolsAsync(document, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LspSymbolItem>> SearchWorkspaceSymbolsAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var generation = _loader.PinGeneration();
        return _navigation.SearchWorkspaceSymbolsAsync(_loader.Root, generation, _assetIndex, query, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int[]> GetSemanticTokensAsync(
        string clientId,
        string filePath,
        int? startLine,
        int? endLine,
        CancellationToken cancellationToken)
    {
        var (_, _, document, _) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: false,
            cancellationToken).ConfigureAwait(false);
        if (document is null)
            return [];

        return await _semanticTokens.GetTokensAsync(document, startLine, endLine, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspInlayHintItem>> GetInlayHintsAsync(
        string clientId,
        string filePath,
        int startLine,
        int endLine,
        CancellationToken cancellationToken)
    {
        var (_, _, document, _) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: false,
            cancellationToken).ConfigureAwait(false);
        if (document is null)
            return [];

        return await _inlayHints.GetHintsAsync(document, startLine, endLine, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspCodeLensItem>> GetCodeLensesAsync(
        string clientId,
        string filePath,
        CancellationToken cancellationToken)
    {
        var (generation, solution, document, repoPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: true,
            cancellationToken).ConfigureAwait(false);
        if (document is null)
            return [];

        var contractGraph = await GetCachedContractGraphAsync(generation, cancellationToken).ConfigureAwait(false);
        return await _codeLens.GetLensesAsync(
            _loader.Root,
            solution,
            document,
            repoPath,
            contractGraph,
            _tokenIndex,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspCallHierarchyNode>> ResolveCallHierarchyAsync(
        string clientId,
        string stage,
        string filePath,
        int line,
        int character,
        string? symbolId,
        CancellationToken cancellationToken)
    {
        var includeDependents = !string.Equals(stage, "prepare", StringComparison.OrdinalIgnoreCase);
        var (_, solution, document, repoPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: includeDependents,
            cancellationToken).ConfigureAwait(false);
        if (document is null || repoPath is not { } path)
            return [];

        return await _navigation.ResolveCallHierarchyAsync(
            solution,
            document,
            path,
            stage,
            line,
            character,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LspRenamePayload?> PlanRenameAsync(
        string clientId,
        string filePath,
        int line,
        int character,
        string? newName,
        bool prepareOnly,
        CancellationToken cancellationToken)
    {
        var (_, solution, document, repoPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: !prepareOnly,
            cancellationToken).ConfigureAwait(false);
        if (document is null || repoPath is not { } path)
            return null;

        return await _refactor.PlanRenameAsync(
            _loader.Root,
            solution,
            document,
            path,
            line,
            character,
            newName,
            prepareOnly,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspCodeActionItem>> GetCodeActionsAsync(
        string clientId,
        string filePath,
        LspRange range,
        CancellationToken cancellationToken)
    {
        var (_, solution, document, repoPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: false,
            cancellationToken).ConfigureAwait(false);
        if (document is null || repoPath is not { } path)
            return [];

        return await _refactor.GetCodeActionsAsync(_loader.Root, solution, document, path, range, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IContractGraph?> GetCachedContractGraphAsync(Generation generation, CancellationToken cancellationToken)
    {
        lock (_contractLock)
        {
            if (_cachedContractGeneration == generation.Number)
                return _cachedContractGraph;
        }

        var built = await TryBuildContractGraphAsync(generation, cancellationToken).ConfigureAwait(false);
        lock (_contractLock)
        {
            _cachedContractGeneration = generation.Number;
            _cachedContractGraph = built;
        }

        return built;
    }

    private async Task<IContractGraph?> TryBuildContractGraphAsync(Generation generation, CancellationToken cancellationToken)
    {
        try
        {
            var index = await _contractIndexBuilder.BuildAsync(_loader.Root, generation, _frontend, cancellationToken).ConfigureAwait(false);
            return new ContractGraph(_loader.Root, index);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}
