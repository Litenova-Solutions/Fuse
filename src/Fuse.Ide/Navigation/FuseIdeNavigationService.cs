using Fuse.Contracts.Abstractions;
using Fuse.Ide.Support;
using Fuse.Navigation;
using Fuse.Navigation.Abstractions;
using Fuse.Navigation.Resolution;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Navigation;

/// <summary>
///     Implements LSP navigation queries (<c>definition</c>, <c>declaration</c>, <c>typeDefinition</c>,
///     <c>implementation</c>, <c>references</c>, <c>documentSymbol</c>, <c>workspace/symbol</c>, and
///     <c>callHierarchy</c>) over Fuse's warm Roslyn solution, ILSpy decompiler, asset index, and cross-stack contract graph.
/// </summary>
internal sealed class FuseIdeNavigationService
{
    private const int MaxWorkspaceSymbols = 100;

    private readonly ISymbolNavigator _navigator;
    private readonly ISymbolDecompiler _decompiler;
    private readonly LspRangeMapper _rangeMapper;
    private readonly IdeSymbolKindMapper _kindMapper;

    public FuseIdeNavigationService(
        ISymbolNavigator navigator,
        ISymbolDecompiler decompiler,
        LspRangeMapper rangeMapper,
        IdeSymbolKindMapper kindMapper)
    {
        ArgumentNullException.ThrowIfNull(navigator);
        ArgumentNullException.ThrowIfNull(decompiler);
        ArgumentNullException.ThrowIfNull(rangeMapper);
        ArgumentNullException.ThrowIfNull(kindMapper);
        _navigator = navigator;
        _decompiler = decompiler;
        _rangeMapper = rangeMapper;
        _kindMapper = kindMapper;
    }

    internal async Task<IReadOnlyList<LspLocation>> ResolveLocationsAsync(
        RepoRoot root,
        Solution solution,
        Document? document,
        RepoPath? path,
        string kind,
        int line,
        int character,
        bool includeDeclaration,
        IContractGraph? contractGraph,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        var normalizedKind = (kind ?? "definition").Trim();

        // Cross-stack navigation when invoked from a frontend file (TypeScript / Svelte).
        if (document is null && path is { } frontendPath && contractGraph is not null
            && PathRules.IsFrontendSource(frontendPath.Relative)
            && normalizedKind is "definition" or "declaration" or "implementation" or "references")
        {
            var endpoints = contractGraph.FindBackendEndpointsForFrontendFile(frontendPath, line + 1);
            return endpoints.Select(ep => new LspLocation
            {
                FilePath = ep.Path.Absolute,
                Range = _rangeMapper.FromOneBasedPoint(ep.Line, 1),
            }).ToList();
        }

        if (document is null || path is not { } repoPath)
            return [];

        if (string.Equals(normalizedKind, "typeDefinition", StringComparison.OrdinalIgnoreCase))
        {
            var typeDef = await _navigator.ResolveTypeDefinitionAsync(solution, repoPath, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
            if (typeDef is null)
                return [];
            return
            [
                new LspLocation
                {
                    FilePath = typeDef.Location.FilePath,
                    Range = _rangeMapper.FromOneBasedPoint(typeDef.Location.Line, typeDef.Location.Column),
                },
            ];
        }

        if (string.Equals(normalizedKind, "definition", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedKind, "declaration", StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveDefinitionsAsync(solution, repoPath, line, character, cancellationToken).ConfigureAwait(false);
        }

        var resolved = await LocationSymbolResolver.ResolveAsync(solution, repoPath, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
            return [];

        var scopeProjectIds = DependentProjectIds(solution, resolved.Symbol, resolved.Document.Project.Id);
        if (string.Equals(normalizedKind, "implementation", StringComparison.OrdinalIgnoreCase))
        {
            var hits = await WorkingReferenceFinder.FindImplementationsAsync(solution, resolved.Symbol, scopeProjectIds, cancellationToken).ConfigureAwait(false);
            var locations = new List<LspLocation>(hits.Count);
            foreach (var hit in hits)
            {
                if (hit.Document.FilePath is not { Length: > 0 } hitPath)
                    continue;
                var hitText = await hit.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                locations.Add(new LspLocation
                {
                    FilePath = hitPath,
                    Range = _rangeMapper.FromSpan(hitText, hit.Span),
                });
            }

            return DedupeLocations(locations);
        }

        if (string.Equals(normalizedKind, "references", StringComparison.OrdinalIgnoreCase))
        {
            var locations = new List<LspLocation>();
            if (includeDeclaration)
            {
                foreach (var loc in resolved.Symbol.Locations)
                {
                    if (_rangeMapper.ToLocation(loc) is { } mapped)
                        locations.Add(mapped);
                }
            }

            var hits = await WorkingReferenceFinder.FindReferencesAsync(solution, resolved.Symbol, scopeProjectIds, tokenIndex, cancellationToken).ConfigureAwait(false);
            foreach (var hit in hits)
            {
                if (hit.Document.FilePath is not { Length: > 0 } hitPath)
                    continue;
                var hitText = await hit.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                locations.Add(new LspLocation
                {
                    FilePath = hitPath,
                    Range = _rangeMapper.FromSpan(hitText, hit.Span),
                });
            }

            // Append cross-stack TypeScript/Svelte client references when inspecting a backend endpoint or DTO.
            if (contractGraph is not null)
            {
                var declaringLoc = resolved.Symbol.Locations.FirstOrDefault(loc => loc.IsInSource && loc.SourceTree?.FilePath is not null);
                if (declaringLoc?.SourceTree?.FilePath is { Length: > 0 } declaringFile && root.Contains(declaringFile))
                {
                    var declaringRepoPath = root.PathOf(declaringFile);
                    var declaringLine = declaringLoc.GetLineSpan().StartLinePosition.Line + 1;
                    foreach (var consumer in contractGraph.FindFrontendConsumersForBackendFile(declaringRepoPath, declaringLine))
                    {
                        locations.Add(new LspLocation
                        {
                            FilePath = consumer.Path.Absolute,
                            Range = _rangeMapper.FromOneBasedPoint(consumer.Line, 1),
                        });
                    }
                }
            }

            return DedupeLocations(locations);
        }

        return [];
    }

    internal async Task<IReadOnlyList<LspSymbolItem>> GetDocumentSymbolsAsync(Document document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (root is not CompilationUnitSyntax compilationUnit)
            return [];

        var items = new List<LspSymbolItem>();
        foreach (var member in compilationUnit.Members)
            CollectMemberSymbols(member, text, filePath: null, items);
        return items;
    }

    internal async Task<IReadOnlyList<LspSymbolItem>> SearchWorkspaceSymbolsAsync(
        RepoRoot root,
        Generation generation,
        WorkspaceAssetIndex? assetIndex,
        string query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(generation);
        var trimmed = (query ?? "").Trim();
        var scored = new List<(int Rank, LspSymbolItem Item)>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in generation.SourceCurrent.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            foreach (var doc in project.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (doc.FilePath is not { Length: > 0 } filePath || !seenFiles.Add(filePath))
                    continue;
                var syntaxRoot = await doc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                if (syntaxRoot is not CompilationUnitSyntax cu)
                    continue;
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                CollectWorkspaceMatches(cu.Members, text, filePath, project.Name, trimmed, scored);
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
                    scored.Add((asset.Rank + 2, new LspSymbolItem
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
            .OrderBy(entry => entry.Rank)
            .ThenBy(entry => entry.Item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Item.FilePath, StringComparer.OrdinalIgnoreCase)
            .Take(MaxWorkspaceSymbols)
            .Select(entry => entry.Item)
            .ToList();
    }

    internal async Task<IReadOnlyList<LspCallHierarchyNode>> ResolveCallHierarchyAsync(
        Solution solution,
        Document document,
        RepoPath path,
        string stage,
        int line,
        int character,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(document);

        var normalizedStage = (stage ?? "prepare").Trim();
        if (string.Equals(normalizedStage, "prepare", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
            if (resolved is null)
                return [];

            var symbol = resolved.Symbol;
            var sourceLoc = symbol.Locations.FirstOrDefault(loc => loc.IsInSource && loc.SourceTree?.FilePath is not null);
            var filePath = sourceLoc?.SourceTree?.FilePath ?? document.FilePath ?? path.Absolute;
            var range = sourceLoc is not null
                ? _rangeMapper.FromFileLinePositionSpan(sourceLoc.GetLineSpan())
                : _rangeMapper.FromOneBasedPoint(line + 1, character + 1);
            var symbolId = symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            return
            [
                new LspCallHierarchyNode
                {
                    SymbolId = symbolId,
                    Name = symbol.Name,
                    Detail = symbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? resolved.Document.Project.Name,
                    Kind = _kindMapper.FromSymbol(symbol),
                    FilePath = filePath,
                    Range = range,
                    SelectionRange = range,
                },
            ];
        }

        var hierarchy = await _navigator.FindCallHierarchyAsync(solution, path, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
        var entries = string.Equals(normalizedStage, "outgoing", StringComparison.OrdinalIgnoreCase)
            ? hierarchy.OutgoingCalls
            : hierarchy.IncomingCalls;

        var nodes = new List<LspCallHierarchyNode>(entries.Count);
        foreach (var entry in entries)
        {
            var range = _rangeMapper.FromOneBasedPoint(entry.Line, entry.Column, Math.Max(1, entry.DisplayName.Length));
            nodes.Add(new LspCallHierarchyNode
            {
                SymbolId = entry.DisplayName + "@" + entry.FilePath + ":" + entry.Line,
                Name = entry.DisplayName,
                Detail = entry.Kind,
                Kind = IdeSymbolKindMapper.MethodKind,
                FilePath = entry.FilePath,
                Range = range,
                SelectionRange = range,
                FromRanges = [range],
            });
        }

        return nodes;
    }

    private async Task<IReadOnlyList<LspLocation>> ResolveDefinitionsAsync(
        Solution solution,
        RepoPath path,
        int line,
        int character,
        CancellationToken cancellationToken)
    {
        var resolved = await LocationSymbolResolver.ResolveAsync(solution, path, line + 1, character + 1, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
            return [];

        var symbol = resolved.Symbol;
        var sourceLocations = new List<LspLocation>();
        foreach (var loc in symbol.Locations)
        {
            if (_rangeMapper.ToLocation(loc) is { } mapped)
                sourceLocations.Add(mapped);
        }

        if (sourceLocations.Count > 0)
            return DedupeLocations(sourceLocations);

        // External metadata symbol (NuGet package or .NET BCL): decompile with ILSpy to cached read-only .cs file.
        var compilation = await resolved.Document.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
            return [];
        var decompiled = await _decompiler.DecompileToCachedFileAsync(symbol, compilation, cancellationToken).ConfigureAwait(false);
        if (decompiled is null)
            return [];

        return
        [
            new LspLocation
            {
                FilePath = decompiled.FilePath,
                Range = new LspRange
                {
                    StartLine = Math.Max(0, decompiled.Line),
                    StartCharacter = Math.Max(0, decompiled.Column),
                    EndLine = Math.Max(0, decompiled.Line),
                    EndCharacter = Math.Max(0, decompiled.Column) + Math.Max(1, symbol.Name.Length),
                },
            },
        ];
    }

    private void CollectMemberSymbols(MemberDeclarationSyntax member, SourceText text, string? filePath, List<LspSymbolItem> into)
    {
        switch (member)
        {
            case BaseNamespaceDeclarationSyntax ns:
                var nsChildren = new List<LspSymbolItem>();
                foreach (var child in ns.Members)
                    CollectMemberSymbols(child, text, filePath, nsChildren);
                into.Add(new LspSymbolItem
                {
                    Name = ns.Name.ToString(),
                    Kind = IdeSymbolKindMapper.NamespaceKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, ns.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, ns.Name.Span),
                    Children = [.. nsChildren],
                });
                break;

            case TypeDeclarationSyntax typeDecl:
                var typeChildren = new List<LspSymbolItem>();
                foreach (var child in typeDecl.Members)
                    CollectMemberSymbols(child, text, filePath, typeChildren);
                into.Add(new LspSymbolItem
                {
                    Name = typeDecl.Identifier.ValueText + (typeDecl.TypeParameterList?.ToString() ?? ""),
                    Kind = _kindMapper.FromDeclaration(typeDecl),
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, typeDecl.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, typeDecl.Identifier.Span),
                    Children = [.. typeChildren],
                });
                break;

            case EnumDeclarationSyntax enumDecl:
                var enumChildren = enumDecl.Members.Select(em => new LspSymbolItem
                {
                    Name = em.Identifier.ValueText,
                    Kind = IdeSymbolKindMapper.EnumMemberKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, em.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, em.Identifier.Span),
                }).ToArray();
                into.Add(new LspSymbolItem
                {
                    Name = enumDecl.Identifier.ValueText,
                    Kind = IdeSymbolKindMapper.EnumKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, enumDecl.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, enumDecl.Identifier.Span),
                    Children = enumChildren,
                });
                break;

            case DelegateDeclarationSyntax del:
                into.Add(new LspSymbolItem
                {
                    Name = del.Identifier.ValueText,
                    Detail = del.ReturnType.ToString(),
                    Kind = IdeSymbolKindMapper.ClassKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, del.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, del.Identifier.Span),
                });
                break;

            case MethodDeclarationSyntax method:
                into.Add(new LspSymbolItem
                {
                    Name = method.Identifier.ValueText + (method.TypeParameterList?.ToString() ?? "") + method.ParameterList,
                    Detail = method.ReturnType.ToString(),
                    Kind = IdeSymbolKindMapper.MethodKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, method.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, method.Identifier.Span),
                });
                break;

            case ConstructorDeclarationSyntax ctor:
                into.Add(new LspSymbolItem
                {
                    Name = ctor.Identifier.ValueText + ctor.ParameterList,
                    Kind = IdeSymbolKindMapper.ConstructorKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, ctor.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, ctor.Identifier.Span),
                });
                break;

            case PropertyDeclarationSyntax prop:
                into.Add(new LspSymbolItem
                {
                    Name = prop.Identifier.ValueText,
                    Detail = prop.Type.ToString(),
                    Kind = IdeSymbolKindMapper.PropertyKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, prop.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, prop.Identifier.Span),
                });
                break;

            case EventDeclarationSyntax ev:
                into.Add(new LspSymbolItem
                {
                    Name = ev.Identifier.ValueText,
                    Detail = ev.Type.ToString(),
                    Kind = IdeSymbolKindMapper.EventKind,
                    FilePath = filePath,
                    Range = _rangeMapper.FromSpan(text, ev.Span),
                    SelectionRange = _rangeMapper.FromSpan(text, ev.Identifier.Span),
                });
                break;

            case FieldDeclarationSyntax field:
                foreach (var variable in field.Declaration.Variables)
                {
                    into.Add(new LspSymbolItem
                    {
                        Name = variable.Identifier.ValueText,
                        Detail = field.Declaration.Type.ToString(),
                        Kind = IdeSymbolKindMapper.FieldKind,
                        FilePath = filePath,
                        Range = _rangeMapper.FromSpan(text, field.Span),
                        SelectionRange = _rangeMapper.FromSpan(text, variable.Identifier.Span),
                    });
                }

                break;

            case EventFieldDeclarationSyntax evField:
                foreach (var variable in evField.Declaration.Variables)
                {
                    into.Add(new LspSymbolItem
                    {
                        Name = variable.Identifier.ValueText,
                        Detail = evField.Declaration.Type.ToString(),
                        Kind = IdeSymbolKindMapper.EventKind,
                        FilePath = filePath,
                        Range = _rangeMapper.FromSpan(text, evField.Span),
                        SelectionRange = _rangeMapper.FromSpan(text, variable.Identifier.Span),
                    });
                }

                break;
        }
    }

    private void CollectWorkspaceMatches(
        SyntaxList<MemberDeclarationSyntax> members,
        SourceText text,
        string filePath,
        string projectName,
        string query,
        List<(int Rank, LspSymbolItem Item)> scored)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    CollectWorkspaceMatches(ns.Members, text, filePath, projectName, query, scored);
                    break;
                case TypeDeclarationSyntax typeDecl:
                    TryScoreMatch(typeDecl.Identifier.ValueText, projectName, _kindMapper.FromDeclaration(typeDecl), filePath, _rangeMapper.FromSpan(text, typeDecl.Span), _rangeMapper.FromSpan(text, typeDecl.Identifier.Span), query, scored);
                    CollectWorkspaceMatches(typeDecl.Members, text, filePath, projectName, query, scored);
                    break;
                case EnumDeclarationSyntax enumDecl:
                    TryScoreMatch(enumDecl.Identifier.ValueText, projectName, IdeSymbolKindMapper.EnumKind, filePath, _rangeMapper.FromSpan(text, enumDecl.Span), _rangeMapper.FromSpan(text, enumDecl.Identifier.Span), query, scored);
                    break;
                case DelegateDeclarationSyntax del:
                    TryScoreMatch(del.Identifier.ValueText, projectName, IdeSymbolKindMapper.ClassKind, filePath, _rangeMapper.FromSpan(text, del.Span), _rangeMapper.FromSpan(text, del.Identifier.Span), query, scored);
                    break;
                case MethodDeclarationSyntax method:
                    TryScoreMatch(method.Identifier.ValueText, projectName, IdeSymbolKindMapper.MethodKind, filePath, _rangeMapper.FromSpan(text, method.Span), _rangeMapper.FromSpan(text, method.Identifier.Span), query, scored);
                    break;
                case PropertyDeclarationSyntax prop:
                    TryScoreMatch(prop.Identifier.ValueText, projectName, IdeSymbolKindMapper.PropertyKind, filePath, _rangeMapper.FromSpan(text, prop.Span), _rangeMapper.FromSpan(text, prop.Identifier.Span), query, scored);
                    break;
            }
        }
    }

    private static void TryScoreMatch(
        string name,
        string projectName,
        int kind,
        string filePath,
        LspRange range,
        LspRange selectionRange,
        string query,
        List<(int Rank, LspSymbolItem Item)> scored)
    {
        if (string.IsNullOrEmpty(name))
            return;
        var rank = 0;
        if (query.Length > 0)
        {
            if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
                rank = 0;
            else if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                rank = 1;
            else if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
                rank = 2;
            else
                return;
        }

        scored.Add((rank, new LspSymbolItem
        {
            Name = name,
            Detail = projectName,
            Kind = kind,
            FilePath = filePath,
            Range = range,
            SelectionRange = selectionRange,
        }));
    }

    private static HashSet<ProjectId> DependentProjectIds(Solution solution, ISymbol symbol, ProjectId fallbackProjectId)
    {
        var declaringIds = new HashSet<ProjectId>();
        foreach (var location in symbol.Locations)
        {
            if (location.IsInSource && location.SourceTree is { } tree && solution.GetDocument(tree) is { } doc)
                declaringIds.Add(doc.Project.Id);
        }

        if (declaringIds.Count == 0)
            declaringIds.Add(fallbackProjectId);

        var depGraph = solution.GetProjectDependencyGraph();
        var scope = new HashSet<ProjectId>(declaringIds);
        foreach (var declaringId in declaringIds)
            scope.UnionWith(depGraph.GetProjectsThatTransitivelyDependOnThisProject(declaringId));
        return scope;
    }

    private static List<LspLocation> DedupeLocations(List<LspLocation> locations)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<LspLocation>(locations.Count);
        foreach (var loc in locations)
        {
            var key = loc.FilePath + "|" + loc.Range.StartLine + ":" + loc.Range.StartCharacter;
            if (seen.Add(key))
                unique.Add(loc);
        }

        return unique;
    }
}
