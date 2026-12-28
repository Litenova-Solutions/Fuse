using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Fuse.Contracts.Abstractions;
using Fuse.Graph;
using Fuse.Ide.Support;
using Fuse.Navigation;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Navigation;

/// <summary>
///     Emits separate, individually clickable Code Lenses above C# types, interfaces, enums, methods, and
///     ASP.NET Core endpoints using LSP <c>editor.action.showReferences</c> so Zed opens its native multi-location
///     preview for derived types, implementations/overrides, base symbols, references, tests, and frontend callers.
/// </summary>
internal sealed class FuseCodeLensProvider
{
    private const int MaxDeclarationsPerFile = 64;
    private const int MaxLocationsPerLens = 200;
    private const string ShowReferencesCommand = "editor.action.showReferences";

    private readonly LspRangeMapper _rangeMapper;
    private readonly SymbolInheritanceResolver _inheritance;
    private readonly ConditionalWeakTable<Document, ConcurrentDictionary<(int ProjectCount, bool TypeIndexReady, bool HasContracts), IReadOnlyList<LspCodeLensItem>>> _cache = new();

    public FuseCodeLensProvider(LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _rangeMapper = rangeMapper;
        _inheritance = new SymbolInheritanceResolver(rangeMapper);
    }

    internal async Task<IReadOnlyList<LspCodeLensItem>> GetLensesAsync(
        RepoRoot root,
        RepoGraph? graph,
        Solution solution,
        Document document,
        RepoPath? path,
        IContractGraph? contractGraph,
        SyntaxTokenIndex? tokenIndex,
        WorkspaceTypeIndex? typeIndex,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);

        var cacheKey = (solution.ProjectIds.Count, typeIndex?.IsReady ?? false, contractGraph is not null);
        var perDoc = _cache.GetOrCreateValue(document);
        if (perDoc.TryGetValue(cacheKey, out var cached))
            return cached;

        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null || model is null)
            return [];

        var documentFilePath = document.FilePath ?? path?.Absolute ?? "";
        var declarations = new List<(SyntaxNode Node, ISymbol Symbol, LspRange Range)>(16);
        foreach (var node in syntaxRoot.DescendantNodes())
        {
            if (node is not (TypeDeclarationSyntax or EnumDeclarationSyntax or MethodDeclarationSyntax))
                continue;
            if (declarations.Count >= MaxDeclarationsPerFile)
                break;

            var identifierToken = node switch
            {
                TypeDeclarationSyntax typeDecl => typeDecl.Identifier,
                EnumDeclarationSyntax enumDecl => enumDecl.Identifier,
                MethodDeclarationSyntax methodDecl => methodDecl.Identifier,
                _ => default,
            };
            if (identifierToken.Span.IsEmpty)
                continue;
            if (model.GetDeclaredSymbol(node, cancellationToken) is not { } symbol)
                continue;

            declarations.Add((node, symbol, _rangeMapper.FromSpan(text, identifierToken.Span)));
        }

        if (declarations.Count == 0)
        {
            perDoc[cacheKey] = [];
            return [];
        }

        var perDeclLenses = new List<LspCodeLensItem>[declarations.Count];
        var hitTextCache = new ConcurrentDictionary<DocumentId, SourceText>();
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount, 2, 4));

        async Task ProcessDeclarationAsync(int index)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (_, symbol, range) = declarations[index];
                var slot = new List<LspCodeLensItem>(4);
                var scopeProjectIds = SymbolInheritanceResolver.DependentProjectIds(solution, symbol, document.Project.Id);

                // 1. Downward inheritance: derived types / implementations / overrides
                if (SymbolInheritanceResolver.CanHaveDerivedOrImplementations(symbol))
                {
                    var derived = await _inheritance.FindDerivedAndImplementationsAsync(
                        solution,
                        symbol,
                        scopeProjectIds,
                        tokenIndex,
                        cancellationToken,
                        root,
                        graph,
                        typeIndex,
                        TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                    if (derived.Count > 0)
                    {
                        var takeCount = Math.Min(derived.Count, MaxLocationsPerLens);
                        var derivedLocations = new LspLocation[takeCount];
                        for (var i = 0; i < takeCount; i++)
                            derivedLocations[i] = derived[i].Location;
                        slot.Add(new LspCodeLensItem
                        {
                            Range = range,
                            Title = FormatDownwardTitle(symbol, derived.Count),
                            Command = ShowReferencesCommand,
                            FilePath = documentFilePath,
                            Locations = derivedLocations,
                        });
                    }
                }

                // 2. Upward inheritance: base class / implemented interfaces / overridden base member
                var baseSymbols = SymbolInheritanceResolver.FindBaseSymbols(symbol);
                if (baseSymbols.Count > 0)
                {
                    var baseLocations = await _inheritance.ResolveBaseLocationsAsync(
                        solution,
                        symbol,
                        document.Project,
                        decompiler: null,
                        cancellationToken,
                        root,
                        graph,
                        typeIndex).ConfigureAwait(false);
                    if (baseLocations.Count > 0)
                    {
                        var takeCount = Math.Min(baseLocations.Count, MaxLocationsPerLens);
                        var trimmedBase = new LspLocation[takeCount];
                        for (var i = 0; i < takeCount; i++)
                            trimmedBase[i] = baseLocations[i];
                        slot.Add(new LspCodeLensItem
                        {
                            Range = range,
                            Title = FormatUpwardTitle(symbol, baseSymbols),
                            Command = ShowReferencesCommand,
                            FilePath = documentFilePath,
                            Locations = trimmedBase,
                        });
                    }
                }

                // 3. Semantic references (including 0 references for dead-code review) + test project references.
                if (!SymbolInheritanceResolver.IsObjectBaseOverride(symbol))
                {
                    var (refHits, totalRefs) = await WorkingReferenceFinder.FindReferencesCappedAsync(
                        solution,
                        symbol,
                        scopeProjectIds,
                        tokenIndex,
                        maxHits: MaxLocationsPerLens,
                        cancellationToken,
                        includeDetails: false).ConfigureAwait(false);

                    var allRefLocations = new List<LspLocation>(refHits.Count);
                    var testRefLocations = new List<LspLocation>();
                    foreach (var hit in refHits)
                    {
                        if (hit.Document.FilePath is not { Length: > 0 } hitPath)
                            continue;
                        if (!hitTextCache.TryGetValue(hit.Document.Id, out var hitText))
                        {
                            hitText = await hit.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                            hitTextCache.TryAdd(hit.Document.Id, hitText);
                        }

                        var loc = new LspLocation
                        {
                            FilePath = hitPath,
                            Range = _rangeMapper.FromSpan(hitText, hit.Span),
                        };
                        allRefLocations.Add(loc);
                        if (SymbolInheritanceResolver.IsTestProject(root, graph, hit.Document.Project))
                            testRefLocations.Add(loc);
                    }

                    var dedupedRefs = SymbolInheritanceResolver.DedupeLocations(allRefLocations);
                    slot.Add(new LspCodeLensItem
                    {
                        Range = range,
                        Title = string.Create(CultureInfo.InvariantCulture, $"{totalRefs} {(totalRefs == 1 ? "reference" : "references")}"),
                        Command = dedupedRefs.Count > 0 ? ShowReferencesCommand : "",
                        FilePath = documentFilePath,
                        Locations = dedupedRefs.Count > 0 ? [.. dedupedRefs] : [],
                    });

                    if (testRefLocations.Count > 0)
                    {
                        var dedupedTests = SymbolInheritanceResolver.DedupeLocations(testRefLocations);
                        slot.Add(new LspCodeLensItem
                        {
                            Range = range,
                            Title = string.Create(CultureInfo.InvariantCulture, $"{dedupedTests.Count} {(dedupedTests.Count == 1 ? "test" : "tests")}"),
                            Command = ShowReferencesCommand,
                            FilePath = documentFilePath,
                            Locations = [.. dedupedTests],
                        });
                    }
                }

                // 4. Cross-stack Svelte / TypeScript frontend callers
                if (contractGraph is not null && path is { } repoPath)
                {
                    var oneBasedLine = range.StartLine + 1;
                    var frontendCallers = contractGraph.FindFrontendConsumersForBackendFile(repoPath, oneBasedLine);
                    if (frontendCallers.Count > 0)
                    {
                        var takeCount = Math.Min(frontendCallers.Count, MaxLocationsPerLens);
                        var callerLocations = new LspLocation[takeCount];
                        for (var i = 0; i < takeCount; i++)
                        {
                            callerLocations[i] = new LspLocation
                            {
                                FilePath = frontendCallers[i].Path.Absolute,
                                Range = _rangeMapper.FromOneBasedPoint(frontendCallers[i].Line, 1),
                            };
                        }

                        slot.Add(new LspCodeLensItem
                        {
                            Range = range,
                            Title = string.Create(CultureInfo.InvariantCulture, $"{frontendCallers.Count} {(frontendCallers.Count == 1 ? "frontend caller" : "frontend callers")}"),
                            Command = ShowReferencesCommand,
                            FilePath = documentFilePath,
                            Locations = callerLocations,
                        });
                    }
                }

                perDeclLenses[index] = slot;
            }
            finally
            {
                gate.Release();
            }
        }

        if (declarations.Count == 1)
        {
            await ProcessDeclarationAsync(0).ConfigureAwait(false);
        }
        else
        {
            var tasks = new Task[declarations.Count];
            for (var i = 0; i < declarations.Count; i++)
                tasks[i] = ProcessDeclarationAsync(i);
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var lenses = new List<LspCodeLensItem>(declarations.Count * 2);
        foreach (var slot in perDeclLenses)
        {
            if (slot is { Count: > 0 })
                lenses.AddRange(slot);
        }

        var resultKey = (solution.ProjectIds.Count, typeIndex?.IsReady ?? false, contractGraph is not null);
        perDoc[resultKey] = lenses;
        return lenses;
    }

    private static string FormatDownwardTitle(ISymbol symbol, int count) => symbol switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Interface } =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "implementation" : "implementations")}"),
        INamedTypeSymbol =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "derived type" : "derived types")}"),
        IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "implementation" : "implementations")}"),
        _ =>
            string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "override" : "overrides")}"),
    };

    private static string FormatUpwardTitle(ISymbol symbol, IReadOnlyList<ISymbol> baseSymbols)
    {
        var first = baseSymbols[0];
        var suffix = baseSymbols.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $" +{baseSymbols.Count - 1}")
            : "";

        if (symbol is INamedTypeSymbol)
            return "base: " + first.Name + suffix;

        if (symbol is IMethodSymbol { IsOverride: true })
            return "overrides " + (first.ContainingType?.Name is { Length: > 0 } owner ? owner + "." + first.Name : first.Name) + suffix;

        return "implements " + (first.ContainingType?.Name is { Length: > 0 } iface ? iface + "." + first.Name : first.Name) + suffix;
    }
}
