using System.Collections.Concurrent;
using System.Text;
using Fuse.Ide.Support;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing.Assets;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Navigation;

/// <summary>
///     Zero-compile, generation-cached workspace symbol catalog supporting Rider-style Search Everywhere:
///     exact, prefix, CamelHumps (<c>IVRR</c> -> <c>IVatRatesRulebook</c>), substring, and subsequence matching
///     across every C# project in the repository (loaded or unloaded) plus indexed non-C# assets.
/// </summary>
internal sealed class WorkspaceSymbolCatalog
{
    private const int MaxWorkspaceSymbols = 100;
    private const int MaxDiskBytesPerFile = 512 * 1024;

    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private readonly LspRangeMapper _rangeMapper;
    private readonly IdeSymbolKindMapper _kindMapper;
    private readonly Lock _cacheLock = new();
    private long _cachedGeneration = -1;
    private Entry[] _cachedEntries = [];

    public WorkspaceSymbolCatalog(LspRangeMapper rangeMapper, IdeSymbolKindMapper kindMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        ArgumentNullException.ThrowIfNull(kindMapper);
        _rangeMapper = rangeMapper;
        _kindMapper = kindMapper;
    }

    internal async Task<IReadOnlyList<LspSymbolItem>> SearchAsync(
        RepoRoot root,
        Generation generation,
        WorkspaceAssetIndex? assetIndex,
        string query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(generation);

        var entries = await GetOrBuildCatalogAsync(generation, cancellationToken).ConfigureAwait(false);
        var trimmed = (query ?? "").Trim();
        var scored = new List<(int Rank, LspSymbolItem Item)>();

        if (trimmed.Length == 0)
        {
            foreach (var entry in entries)
            {
                if (!entry.IsType)
                    continue;
                scored.Add((0, entry.Item));
                if (scored.Count >= MaxWorkspaceSymbols)
                    break;
            }
        }
        else
        {
            foreach (var entry in entries)
            {
                if (TryScore(entry.Name, trimmed, entry.IsType, out var rank))
                    scored.Add((rank, entry.Item));
            }
        }

        if (assetIndex is not null && trimmed.Length > 0)
        {
            try
            {
                await assetIndex.RefreshAsync(generation.Head ?? "workspace", cancellationToken).ConfigureAwait(false);
                var (_, assetMatches) = assetIndex.Search(trimmed, kinds: null, max: 30);
                foreach (var asset in assetMatches)
                {
                    var abs = root.PathOf(asset.Path).Absolute;
                    var range = _rangeMapper.FromOneBasedPoint(asset.Line, 1, asset.Symbol.Length);
                    scored.Add((asset.Rank + 3, new LspSymbolItem
                    {
                        Name = asset.Symbol,
                        Detail = asset.Kind,
                        Kind = IdeSymbolKindMapper.FunctionKind,
                        FilePath = abs,
                        Range = range,
                        SelectionRange = range,
                    }));
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Asset index search is best-effort enrichment.
            }
        }

        return scored
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Item.Name.Length)
            .ThenBy(item => item.Item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Item.FilePath, StringComparer.OrdinalIgnoreCase)
            .Take(MaxWorkspaceSymbols)
            .Select(item => item.Item)
            .ToList();
    }

    internal static bool TryScore(string name, string query, bool isType, out int rank)
    {
        rank = int.MaxValue;
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(query))
            return false;

        var typeBonus = isType ? 0 : 1;

        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
        {
            rank = typeBonus;
            return true;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 2 + typeBonus;
            return true;
        }

        if (MatchesCamelHumps(name, query))
        {
            rank = 4 + typeBonus;
            return true;
        }

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 6 + typeBonus;
            return true;
        }

        if (query.Length >= 3 && MatchesOrderedSubsequence(name, query))
        {
            rank = 8 + typeBonus;
            return true;
        }

        return false;
    }

    internal static bool MatchesCamelHumps(string symbol, string query)
    {
        if (query.Length < 2 || query.Length > symbol.Length)
            return false;

        var qi = 0;
        for (var si = 0; si < symbol.Length && qi < query.Length; si++)
        {
            var c = symbol[si];
            var isBoundary = si == 0
                || char.IsUpper(c)
                || (si > 0 && symbol[si - 1] is '_' or '.');

            if (isBoundary && char.ToUpperInvariant(c) == char.ToUpperInvariant(query[qi]))
            {
                qi++;
                continue;
            }

            // Allow continuing characters immediately following a matched hump (for example "VatRow" -> "VatRateRow").
            if (qi > 0 && char.ToUpperInvariant(c) == char.ToUpperInvariant(query[qi])
                && si > 0 && char.ToUpperInvariant(symbol[si - 1]) == char.ToUpperInvariant(query[qi - 1]))
            {
                qi++;
            }
        }

        return qi == query.Length;
    }

    private static bool MatchesOrderedSubsequence(string symbol, string query)
    {
        var qi = 0;
        for (var si = 0; si < symbol.Length && qi < query.Length; si++)
        {
            if (char.ToUpperInvariant(symbol[si]) == char.ToUpperInvariant(query[qi]))
                qi++;
        }

        return qi == query.Length;
    }

    private async Task<Entry[]> GetOrBuildCatalogAsync(Generation generation, CancellationToken cancellationToken)
    {
        lock (_cacheLock)
        {
            if (_cachedGeneration == generation.Number && _cachedEntries.Length > 0)
                return _cachedEntries;
        }

        var loadedDocs = new Dictionary<string, (Document Doc, string ProjectName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in generation.SourceCurrent.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            foreach (var doc in project.Documents)
            {
                if (doc.FilePath is { Length: > 0 } path)
                    loadedDocs.TryAdd(path, (doc, project.Name));
            }
        }

        var diskWork = new List<(string FilePath, string ProjectName)>();
        var seenPaths = new HashSet<string>(loadedDocs.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var project in generation.Graph.Projects)
        {
            foreach (var source in project.Sources)
            {
                if (!source.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seenPaths.Add(source.Absolute))
                    diskWork.Add((source.Absolute, project.Name));
            }
        }

        var bag = new ConcurrentBag<Entry>();

        // 1. Collect from already-loaded syntax trees.
        foreach (var (filePath, (doc, projectName)) in loadedDocs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var syntaxRoot = await doc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (syntaxRoot is not CompilationUnitSyntax cu)
                continue;
            var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
            CollectDeclarations(cu.Members, text, filePath, projectName, bag);
        }

        // 2. Parse unloaded C# files from disk in parallel (syntax-only, zero MSBuild/compilation cost).
        if (diskWork.Count > 0)
        {
            await Parallel.ForEachAsync(
                diskWork,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16), CancellationToken = cancellationToken },
                async (item, ct) =>
                {
                    try
                    {
                        var info = new FileInfo(item.FilePath);
                        if (!info.Exists || info.Length == 0 || info.Length > MaxDiskBytesPerFile)
                            return;
                        var raw = await File.ReadAllTextAsync(item.FilePath, Encoding.UTF8, ct).ConfigureAwait(false);
                        var sourceText = SourceText.From(raw, Encoding.UTF8);
                        var tree = CSharpSyntaxTree.ParseText(sourceText, ParseOptions, item.FilePath, ct);
                        var cu = tree.GetCompilationUnitRoot(ct);
                        CollectDeclarations(cu.Members, sourceText, item.FilePath, item.ProjectName, bag);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Skip unreadable or vanished files cleanly.
                    }
                }).ConfigureAwait(false);
        }

        var snapshot = bag.ToArray();
        lock (_cacheLock)
        {
            _cachedGeneration = generation.Number;
            _cachedEntries = snapshot;
        }

        return snapshot;
    }

    private void CollectDeclarations(
        SyntaxList<MemberDeclarationSyntax> members,
        SourceText text,
        string filePath,
        string projectName,
        ConcurrentBag<Entry> bag)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    CollectDeclarations(ns.Members, text, filePath, projectName, bag);
                    break;
                case TypeDeclarationSyntax typeDecl:
                    AddEntry(typeDecl.Identifier.ValueText, projectName, _kindMapper.FromDeclaration(typeDecl), isType: true, filePath, _rangeMapper.FromSpan(text, typeDecl.Span), _rangeMapper.FromSpan(text, typeDecl.Identifier.Span), bag);
                    CollectDeclarations(typeDecl.Members, text, filePath, projectName, bag);
                    break;
                case EnumDeclarationSyntax enumDecl:
                    AddEntry(enumDecl.Identifier.ValueText, projectName, IdeSymbolKindMapper.EnumKind, isType: true, filePath, _rangeMapper.FromSpan(text, enumDecl.Span), _rangeMapper.FromSpan(text, enumDecl.Identifier.Span), bag);
                    break;
                case DelegateDeclarationSyntax del:
                    AddEntry(del.Identifier.ValueText, projectName, IdeSymbolKindMapper.ClassKind, isType: true, filePath, _rangeMapper.FromSpan(text, del.Span), _rangeMapper.FromSpan(text, del.Identifier.Span), bag);
                    break;
                case MethodDeclarationSyntax method:
                    AddEntry(method.Identifier.ValueText, projectName, IdeSymbolKindMapper.MethodKind, isType: false, filePath, _rangeMapper.FromSpan(text, method.Span), _rangeMapper.FromSpan(text, method.Identifier.Span), bag);
                    break;
                case PropertyDeclarationSyntax prop:
                    AddEntry(prop.Identifier.ValueText, projectName, IdeSymbolKindMapper.PropertyKind, isType: false, filePath, _rangeMapper.FromSpan(text, prop.Span), _rangeMapper.FromSpan(text, prop.Identifier.Span), bag);
                    break;
            }
        }
    }

    private static void AddEntry(
        string name,
        string projectName,
        int kind,
        bool isType,
        string filePath,
        LspRange range,
        LspRange selectionRange,
        ConcurrentBag<Entry> bag)
    {
        if (string.IsNullOrEmpty(name))
            return;
        bag.Add(new Entry(name, isType, new LspSymbolItem
        {
            Name = name,
            Detail = projectName,
            Kind = kind,
            FilePath = filePath,
            Range = range,
            SelectionRange = selectionRange,
        }));
    }

    private sealed record Entry(string Name, bool IsType, LspSymbolItem Item);
}
