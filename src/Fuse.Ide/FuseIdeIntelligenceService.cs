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
    private readonly WorkspaceTypeIndex _typeIndex;
    private readonly FuseIdeDiagnosticService _diagnostics;
    private readonly FuseIdeRefactorService _refactor;
    private readonly ContractIndexBuilder _contractIndexBuilder;
    private readonly IFrontendBackend? _frontend;
    private readonly SyntaxTokenIndex? _tokenIndex;
    private readonly WorkspaceAssetIndex? _assetIndex;
    private readonly Lock _contractLock = new();
    private string? _cachedContractKey;
    private IContractGraph? _cachedContractGraph;
    private int _contractRefreshInFlight;
    private int _tokenIndexLoaded;
    private long _lastTokenIndexGeneration = -1;
    private int _tokenIndexWarmInFlight;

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
        _typeIndex = new WorkspaceTypeIndex(rangeMapper);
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
        CancellationToken cancellationToken,
        bool computeDiagnostics = true,
        IReadOnlyList<LspTextEdit>? changes = null)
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

        if (string.Equals(normalizedAction, "diagnostics", StringComparison.OrdinalIgnoreCase))
        {
            var (diagGen, _, diagDoc, diagPath) = await _loader.LoadDocumentAsync(
                clientId,
                filePath,
                includeDependents: false,
                cancellationToken).ConfigureAwait(false);
            TriggerBackgroundIndexes(diagGen);
            if (diagDoc is null)
                return [];

            return await _diagnostics.GetDiagnosticsAsync(diagGen, diagDoc, diagPath, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(normalizedAction, "save", StringComparison.OrdinalIgnoreCase))
            await _loader.SyncDiskPathsAsync([repoPath], cancellationToken).ConfigureAwait(false);

        if (string.Equals(normalizedAction, "open", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedAction, "save", StringComparison.OrdinalIgnoreCase))
        {
            if (!computeDiagnostics)
            {
                if (text is not null)
                {
                    var diskText = TryReadDiskText(repoPath.Absolute);
                    if (diskText is not null && string.Equals(diskText, text, StringComparison.Ordinal))
                        _overlay.RemoveDocument(clientId, repoPath);
                    else
                        _overlay.SetDocument(clientId, repoPath, text, version);
                }
                else if (string.Equals(normalizedAction, "save", StringComparison.OrdinalIgnoreCase))
                {
                    _overlay.RemoveDocument(clientId, repoPath);
                }

                TriggerBackgroundIndexes(_loader.PinGeneration());
                return [];
            }

            // Keep unmodified open/saved tabs out of OpenDocumentOverlay so Roslyn retains its
            // Compilation and SemanticModel caches and SyntaxTokenIndex stays version-matched.
            var (baseGen, _, baseDoc, resolvedBasePath) = await _loader.LoadBaseDocumentAsync(filePath, cancellationToken).ConfigureAwait(false);
            TriggerBackgroundIndexes(baseGen);
            if (baseDoc is null)
                return [];

            var diagDoc = baseDoc;
            if (text is not null)
            {
                var baseText = await baseDoc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                if (string.Equals(baseText.ToString(), text, StringComparison.Ordinal))
                {
                    _overlay.RemoveDocument(clientId, repoPath);
                }
                else
                {
                    _overlay.SetDocument(clientId, repoPath, text, version);
                    var overlaid = _overlay.ApplyTo(baseGen.SourceCurrent, _loader.Root, clientId);
                    diagDoc = IdeDocumentLoader.FindDocument(overlaid, repoPath) ?? baseDoc;
                }
            }
            else if (string.Equals(normalizedAction, "save", StringComparison.OrdinalIgnoreCase))
            {
                _overlay.RemoveDocument(clientId, repoPath);
            }

            return await _diagnostics.GetDiagnosticsAsync(baseGen, diagDoc, resolvedBasePath, cancellationToken).ConfigureAwait(false);
        }

        // Incremental or full-text change.
        if (changes is { Count: > 0 })
        {
            var tuples = new (int, int, int, int, string)[changes.Count];
            for (var i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                tuples[i] = (c.Range.StartLine, c.Range.StartCharacter, c.Range.EndLine, c.Range.EndCharacter, c.NewText);
            }

            var applied = _overlay.TryApplyChanges(
                clientId,
                repoPath,
                () => LoadBaseSourceTextForOverlay(repoPath),
                tuples,
                version);
            if (!applied && text is not null)
                _overlay.SetDocument(clientId, repoPath, text, version);
        }
        else if (text is not null)
        {
            _overlay.SetDocument(clientId, repoPath, text, version);
        }

        if (!computeDiagnostics)
            return [];

        var (generation, _, document, resolvedPath) = await _loader.LoadDocumentAsync(
            clientId,
            filePath,
            includeDependents: false,
            cancellationToken).ConfigureAwait(false);
        TriggerBackgroundIndexes(generation);
        if (document is null)
            return [];

        return await _diagnostics.GetDiagnosticsAsync(generation, document, resolvedPath, cancellationToken).ConfigureAwait(false);
    }

    private Microsoft.CodeAnalysis.Text.SourceText? LoadBaseSourceTextForOverlay(RepoPath repoPath)
    {
        var pinned = _loader.PinGeneration();
        var existingDoc = IdeDocumentLoader.FindDocument(pinned.SourceCurrent, repoPath);
        if (existingDoc is not null && existingDoc.TryGetText(out var existingText))
            return existingText;

        var disk = TryReadDiskText(repoPath.Absolute);
        return disk is null ? null : Microsoft.CodeAnalysis.Text.SourceText.From(disk, System.Text.Encoding.UTF8);
    }

    private static string? TryReadDiskText(string absolutePath)
    {
        try
        {
            return File.Exists(absolutePath) ? File.ReadAllText(absolutePath) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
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
        TriggerBackgroundIndexes(generation);

        IContractGraph? contractGraph = null;
        var isReferences = string.Equals(kind, "references", StringComparison.OrdinalIgnoreCase);
        if (repoPath is { } p && PathRules.IsFrontendSource(p.Relative))
            contractGraph = await TryBuildContractGraphAsync(generation, cancellationToken).ConfigureAwait(false);
        else if (isReferences)
            contractGraph = GetContractGraphNonBlocking(generation);

        return await _navigation.ResolveLocationsAsync(
            _loader.Root,
            generation.Graph,
            solution,
            document,
            repoPath,
            kind,
            line,
            character,
            includeDeclaration,
            contractGraph,
            _tokenIndex,
            _typeIndex,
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
        TriggerBackgroundIndexes(generation);
        if (document is null || repoPath is not { } path)
            return null;

        var contractGraph = GetContractGraphNonBlocking(generation);
        return await _hover.GetHoverAsync(
            _loader.Root,
            generation.Graph,
            solution,
            document,
            path,
            line,
            character,
            contractGraph,
            _tokenIndex,
            _typeIndex,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspSymbolItem>> GetDocumentSymbolsAsync(
        string clientId,
        string filePath,
        CancellationToken cancellationToken)
    {
        // Zero-load syntax-only fast path: document outline never needs Roslyn compilation or project loading.
        var pinned = _loader.PinGeneration();
        if (_loader.TryResolvePath(filePath, out var repoPath))
        {
            var overlaid = _overlay.ApplyTo(pinned.SourceCurrent, _loader.Root, clientId);
            if (IdeDocumentLoader.FindDocument(overlaid, repoPath) is { } loadedDoc)
                return await _navigation.GetDocumentSymbolsAsync(loadedDoc, cancellationToken).ConfigureAwait(false);

            var buffers = _overlay.GetClientBuffers(clientId);
            if (buffers.TryGetValue(repoPath, out var unsavedText))
                return _navigation.GetDocumentSymbolsFromSource(unsavedText, repoPath.Absolute, cancellationToken);

            var diskText = TryReadDiskText(repoPath.Absolute);
            if (diskText is not null)
                return _navigation.GetDocumentSymbolsFromSource(diskText, repoPath.Absolute, cancellationToken);
        }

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
        TriggerBackgroundIndexes(generation);
        if (document is null)
            return [];

        var contractGraph = GetContractGraphNonBlocking(generation);
        return await _codeLens.GetLensesAsync(
            _loader.Root,
            generation.Graph,
            solution,
            document,
            repoPath,
            contractGraph,
            _tokenIndex,
            _typeIndex,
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

    private void TriggerBackgroundIndexes(Generation generation)
    {
        _typeIndex.WarmInBackground(_loader.Root, generation.Graph);
        _navigation.WarmWorkspaceSymbols(_loader.Root, generation, _assetIndex);

        if (_tokenIndex is null)
            return;

        if (Interlocked.CompareExchange(ref _tokenIndexLoaded, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _tokenIndex.TryLoad("current");
                }
                catch (Exception)
                {
                    // Best-effort initial syntax token index load.
                }
            }, CancellationToken.None);
        }

        if (Volatile.Read(ref _lastTokenIndexGeneration) == generation.Number
            || generation.SourceCurrent.ProjectIds.Count == 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _tokenIndexWarmInFlight, 1, 0) != 0)
            return;

        var targetSolution = generation.SourceCurrent;
        var targetGenNumber = generation.Number;
        _ = Task.Run(async () =>
        {
            try
            {
                await _tokenIndex.EnsureIndexedAsync(targetSolution, CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref _lastTokenIndexGeneration, targetGenNumber);
            }
            catch (Exception)
            {
                // Best-effort token index warm.
            }
            finally
            {
                Volatile.Write(ref _tokenIndexWarmInFlight, 0);
            }
        }, CancellationToken.None);
    }

    private IContractGraph? GetContractGraphNonBlocking(Generation generation)
    {
        // Only build cross-stack contract graphs for repositories that actually have frontend roots or OpenAPI specs.
        if (generation.Graph.FrontendRoots.Count == 0)
            return null;

        var key = (generation.Head ?? "") + "|" + generation.SourceCurrent.ProjectIds.Count;
        IContractGraph? current;
        var stale = false;
        lock (_contractLock)
        {
            current = _cachedContractGraph;
            if (!string.Equals(_cachedContractKey, key, StringComparison.Ordinal))
                stale = true;
        }

        if (stale && Interlocked.CompareExchange(ref _contractRefreshInFlight, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var built = await TryBuildContractGraphAsync(generation, CancellationToken.None).ConfigureAwait(false);
                    if (built is not null)
                    {
                        lock (_contractLock)
                        {
                            _cachedContractKey = key;
                            _cachedContractGraph = built;
                        }
                    }
                }
                finally
                {
                    Volatile.Write(ref _contractRefreshInFlight, 0);
                }
            }, CancellationToken.None);
        }

        return current;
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
