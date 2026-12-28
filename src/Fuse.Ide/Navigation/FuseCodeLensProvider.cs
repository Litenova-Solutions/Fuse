using System.Globalization;
using Fuse.Contracts.Abstractions;
using Fuse.Ide.Support;
using Fuse.Navigation;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

    public FuseCodeLensProvider(LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _rangeMapper = rangeMapper;
        _inheritance = new SymbolInheritanceResolver(rangeMapper);
    }

    internal async Task<IReadOnlyList<LspCodeLensItem>> GetLensesAsync(
        RepoRoot root,
        Solution solution,
        Document document,
        RepoPath? path,
        IContractGraph? contractGraph,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);

        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null || model is null)
            return [];

        var documentFilePath = document.FilePath ?? path?.Absolute ?? "";
        var declarations = syntaxRoot.DescendantNodes()
            .Where(static node => node is TypeDeclarationSyntax or EnumDeclarationSyntax or MethodDeclarationSyntax)
            .Take(MaxDeclarationsPerFile)
            .ToList();

        var lenses = new List<LspCodeLensItem>(declarations.Count * 2);
        foreach (var decl in declarations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (model.GetDeclaredSymbol(decl, cancellationToken) is not { } symbol)
                continue;

            var identifierToken = decl switch
            {
                TypeDeclarationSyntax typeDecl => typeDecl.Identifier,
                EnumDeclarationSyntax enumDecl => enumDecl.Identifier,
                MethodDeclarationSyntax methodDecl => methodDecl.Identifier,
                _ => default,
            };
            if (identifierToken.Span.IsEmpty)
                continue;

            var range = _rangeMapper.FromSpan(text, identifierToken.Span);
            var scopeProjectIds = SymbolInheritanceResolver.DependentProjectIds(solution, symbol, document.Project.Id);

            // 1. Downward inheritance: derived types / implementations / overrides
            if (SymbolInheritanceResolver.CanHaveDerivedOrImplementations(symbol))
            {
                var derived = await _inheritance.FindDerivedAndImplementationsAsync(
                    solution,
                    symbol,
                    scopeProjectIds,
                    tokenIndex,
                    cancellationToken).ConfigureAwait(false);
                if (derived.Count > 0)
                {
                    var derivedLocations = derived.Take(MaxLocationsPerLens).Select(static e => e.Location).ToArray();
                    lenses.Add(new LspCodeLensItem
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
                    cancellationToken).ConfigureAwait(false);
                if (baseLocations.Count > 0)
                {
                    lenses.Add(new LspCodeLensItem
                    {
                        Range = range,
                        Title = FormatUpwardTitle(symbol, baseSymbols),
                        Command = ShowReferencesCommand,
                        FilePath = documentFilePath,
                        Locations = baseLocations.Take(MaxLocationsPerLens).ToArray(),
                    });
                }
            }

            // 3. Semantic references (including 0 references for dead-code review) + test project references
            var (refHits, totalRefs) = await WorkingReferenceFinder.FindReferencesCappedAsync(
                solution,
                symbol,
                scopeProjectIds,
                tokenIndex,
                maxHits: MaxLocationsPerLens,
                cancellationToken).ConfigureAwait(false);

            var allRefLocations = new List<LspLocation>(refHits.Count);
            var testRefLocations = new List<LspLocation>();
            foreach (var hit in refHits)
            {
                if (hit.Document.FilePath is not { Length: > 0 } hitPath)
                    continue;
                var hitText = await hit.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var loc = new LspLocation
                {
                    FilePath = hitPath,
                    Range = _rangeMapper.FromSpan(hitText, hit.Span),
                };
                allRefLocations.Add(loc);
                if (IsTestProject(hit.Document.Project.Name))
                    testRefLocations.Add(loc);
            }

            var dedupedRefs = SymbolInheritanceResolver.DedupeLocations(allRefLocations);
            lenses.Add(new LspCodeLensItem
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
                lenses.Add(new LspCodeLensItem
                {
                    Range = range,
                    Title = string.Create(CultureInfo.InvariantCulture, $"{dedupedTests.Count} {(dedupedTests.Count == 1 ? "test" : "tests")}"),
                    Command = ShowReferencesCommand,
                    FilePath = documentFilePath,
                    Locations = [.. dedupedTests],
                });
            }

            // 4. Cross-stack Svelte / TypeScript frontend callers
            if (contractGraph is not null && path is { } repoPath)
            {
                var oneBasedLine = range.StartLine + 1;
                var frontendCallers = contractGraph.FindFrontendConsumersForBackendFile(repoPath, oneBasedLine);
                if (frontendCallers.Count > 0)
                {
                    var callerLocations = frontendCallers
                        .Take(MaxLocationsPerLens)
                        .Select(consumer => new LspLocation
                        {
                            FilePath = consumer.Path.Absolute,
                            Range = _rangeMapper.FromOneBasedPoint(consumer.Line, 1),
                        })
                        .ToArray();
                    lenses.Add(new LspCodeLensItem
                    {
                        Range = range,
                        Title = string.Create(CultureInfo.InvariantCulture, $"{frontendCallers.Count} {(frontendCallers.Count == 1 ? "frontend caller" : "frontend callers")}"),
                        Command = ShowReferencesCommand,
                        FilePath = documentFilePath,
                        Locations = callerLocations,
                    });
                }
            }
        }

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

    private static bool IsTestProject(string projectName) =>
        projectName.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
        || projectName.EndsWith(".Test", StringComparison.OrdinalIgnoreCase)
        || projectName.Contains(".Tests.", StringComparison.OrdinalIgnoreCase)
        || projectName.EndsWith("Tests", StringComparison.OrdinalIgnoreCase);
}
