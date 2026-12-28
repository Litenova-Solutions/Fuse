using System.Collections.Concurrent;
using System.Diagnostics;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Languages;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation;

/// <summary>
///     Answers <c>fuse refs</c>: loads the owning projects and their dependents, resolves the target with
///     <see cref="SymbolLocator"/>, searches with <see cref="WorkingReferenceFinder"/>, and assembles the
///     domain <see cref="SymbolRefsResult"/>. The search runs on an unsummarized solution derived from the
///     source view, so dependent references are never hidden behind summaries. A target in a frontend source
///     file is answered by the optional <see cref="IFrontendBackend"/> instead, and every answer is kept in a
///     bounded generation-scoped cache, so a repeat lookup on the same generation runs no second search.
/// </summary>
internal sealed class SymbolInspector
{
    /// <summary>How many inspected results the generation cache holds before it drops them all.</summary>
    private const int MaxCachedResults = 128;

    /// <summary>The shared inspector behind the static entry point, for callers holding no instance of their own.</summary>
    private static readonly SymbolInspector Shared = new();

    private readonly IFrontendBackend? _frontend;
    private readonly ConcurrentDictionary<string, SymbolRefsResult> _results = new(StringComparer.Ordinal);

    /// <summary>Creates a symbol inspector, optionally answering frontend targets through <paramref name="frontend"/>.</summary>
    /// <param name="frontend">The frontend backend for TypeScript, JavaScript, and Svelte targets, or null for C# only.</param>
    public SymbolInspector(IFrontendBackend? frontend = null)
    {
        _frontend = frontend;
    }

    /// <summary>Inspects the symbol <paramref name="target"/> names and returns its definitions and references.</summary>
    /// <param name="workspace">The workspace, for loading the scope and pinning the searched generation.</param>
    /// <param name="generation">The generation the request starts from.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="target">The location, qualified name, or file the caller names.</param>
    /// <param name="includeImplementations">True to include implementations, overrides, and derived types.</param>
    /// <param name="maxReferences">Maximum references returned, from 1 to 10000.</param>
    /// <param name="cancellationToken">Cancels loading, resolving, and searching.</param>
    /// <returns>The definitions, implementations, and capped references of the resolved symbol.</returns>
    /// <exception cref="FuseException">The target names no symbol, names several, or names an invalid location.</exception>
    internal static Task<SymbolRefsResult> InspectAsync(
        RepoWorkspace workspace,
        Generation generation,
        RepoRoot root,
        NavigationTarget target,
        bool includeImplementations,
        int maxReferences,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null) =>
        Shared.InspectOneAsync(workspace, generation, root, target, includeImplementations, maxReferences, cancellationToken, tokenIndex);

    /// <summary>Inspects one symbol through this inspector's frontend backend and generation cache.</summary>
    /// <param name="workspace">The workspace, for loading the scope and pinning the searched generation.</param>
    /// <param name="generation">The generation the request starts from.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="target">The location, qualified name, or file the caller names.</param>
    /// <param name="includeImplementations">True to include implementations, overrides, and derived types.</param>
    /// <param name="maxReferences">Maximum references returned, from 1 to 10000.</param>
    /// <param name="cancellationToken">Cancels loading, resolving, and searching.</param>
    /// <param name="tokenIndex">The syntax token index narrowing the C# search, or null to search fully.</param>
    /// <returns>The definitions, implementations, and capped references of the resolved symbol.</returns>
    /// <exception cref="FuseException">The target names no symbol, names several, or names an invalid location.</exception>
    internal async Task<SymbolRefsResult> InspectOneAsync(
        RepoWorkspace workspace,
        Generation generation,
        RepoRoot root,
        NavigationTarget target,
        bool includeImplementations,
        int maxReferences,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(target);

        var watch = Stopwatch.StartNew();
        var take = Math.Clamp(maxReferences, 1, 10000);
        var cacheKey = CacheKeyOf(generation, root, target, includeImplementations, take);
        if (_results.TryGetValue(cacheKey, out var cached))
            return cached;

        SymbolRefsResult result;
        if (_frontend is not null && FrontendFileOf(generation, target) is { } frontendFile)
        {
            result = await InspectFrontendAsync(generation, root, target, frontendFile, includeImplementations, take, watch, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            result = await InspectCSharpAsync(workspace, generation, root, target, includeImplementations, take, watch, tokenIndex, cancellationToken).ConfigureAwait(false);
        }

        if (_results.Count >= MaxCachedResults)
            _results.Clear();
        _results[cacheKey] = result;
        return result;
    }

    /// <summary>Inspects one C# symbol: loads its scope, resolves it, and searches it semantically.</summary>
    /// <param name="workspace">The workspace, for loading the scope and pinning the searched generation.</param>
    /// <param name="generation">The generation the request starts from.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="target">The location, qualified name, or file the caller names.</param>
    /// <param name="includeImplementations">True to include implementations, overrides, and derived types.</param>
    /// <param name="take">Maximum references returned, already clamped.</param>
    /// <param name="watch">The stopwatch the answer's elapsed time is read from.</param>
    /// <param name="tokenIndex">The syntax token index narrowing the search, or null to search fully.</param>
    /// <param name="cancellationToken">Cancels loading, resolving, and searching.</param>
    /// <returns>The definitions, implementations, and capped references of the resolved symbol.</returns>
    /// <exception cref="FuseException">The target names no symbol, names several, or names an invalid location.</exception>
    private static async Task<SymbolRefsResult> InspectCSharpAsync(
        RepoWorkspace workspace,
        Generation generation,
        RepoRoot root,
        NavigationTarget target,
        bool includeImplementations,
        int take,
        Stopwatch watch,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {

        var seedNodes = SeedNodesOf(generation.Graph, target);
        var pinned = seedNodes.Count > 0
            ? await workspace.EnsureLoadedAndPinAsync(seedNodes, cancellationToken).ConfigureAwait(false)
            : generation;
        var working = ViewSummaryApplicator.UnsummarizeForProjects(
            pinned.Current,
            pinned.SourceCurrent,
            ScopeProjectIds(pinned.SourceCurrent, seedNodes));

        var resolved = await SymbolLocator.ResolveAsync(working, root, pinned.Graph, target, cancellationToken).ConfigureAwait(false);
        var preciseNodes = ScopeNodesOf(pinned.Graph, root, resolved);
        if (preciseNodes.Count > 0 && !IsScopeLoaded(working, preciseNodes))
        {
            pinned = await workspace.EnsureLoadedAndPinAsync(preciseNodes, cancellationToken).ConfigureAwait(false);
            working = ViewSummaryApplicator.UnsummarizeForProjects(
                pinned.Current,
                pinned.SourceCurrent,
                ScopeProjectIds(pinned.SourceCurrent, preciseNodes));
            resolved = await SymbolLocator.ResolveAsync(working, root, pinned.Graph, target, cancellationToken).ConfigureAwait(false);
            preciseNodes = ScopeNodesOf(pinned.Graph, root, resolved);
        }

        var found = RequireSingle(root, target, resolved);
        var scope = ScopeProjectIds(working, preciseNodes);
        if (tokenIndex is not null)
        {
            var scopedProjects = working.Projects.Where(p => p.Language == LanguageNames.CSharp && (scope.Count == 0 || scope.Contains(p.Id)));
            await tokenIndex.EnsureIndexedAsync(working, scopedProjects, cancellationToken).ConfigureAwait(false);
        }

        var definitionsTask = DefinitionResultsAsync(root, working, found.Symbol, found.OwningProject, cancellationToken);
        var implementationsTask = includeImplementations
            ? ImplementationResultsAsync(root, working, found.Symbol, scope, tokenIndex, cancellationToken)
            : Task.FromResult(new List<SymbolLocationResult>());
        var hitsTask = WorkingReferenceFinder.FindReferencesCappedAsync(working, found.Symbol, scope, tokenIndex, take, cancellationToken);
        await Task.WhenAll(definitionsTask, implementationsTask, hitsTask).ConfigureAwait(false);

        var definitions = await definitionsTask.ConfigureAwait(false);
        var implementations = await implementationsTask.ConfigureAwait(false);
        var (hits, totalReferences) = await hitsTask.ConfigureAwait(false);
        var references = await LocationResultsAsync(root, working, hits, cancellationToken).ConfigureAwait(false);

        return new SymbolRefsResult(
            SymbolKindOf(found.Symbol),
            found.Symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            found.OwningProject.Name,
            DocSummaryOf(found.Symbol),
            definitions,
            implementations,
            references,
            totalReferences,
            watch.ElapsedMilliseconds);
    }

    /// <summary>Inspects one frontend symbol through the backend: definitions, implementations, and capped references.</summary>
    /// <param name="generation">The generation whose graph names the frontend roots.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="target">The location or file naming the symbol.</param>
    /// <param name="file">The frontend file the target names.</param>
    /// <param name="includeImplementations">True to include implementations, overrides, and derived types.</param>
    /// <param name="take">Maximum references returned, already clamped.</param>
    /// <param name="watch">The stopwatch the answer's elapsed time is read from.</param>
    /// <param name="cancellationToken">Cancels the backend search.</param>
    /// <returns>The definitions, implementations, and capped references of the frontend symbol.</returns>
    /// <exception cref="FuseException">The backend finds no symbol at the target.</exception>
    private async Task<SymbolRefsResult> InspectFrontendAsync(
        Generation generation,
        RepoRoot root,
        NavigationTarget target,
        RepoPath file,
        bool includeImplementations,
        int take,
        Stopwatch watch,
        CancellationToken cancellationToken)
    {
        var (line, column) = target is NavigationTarget.AtLocation at ? (at.Line, at.Column) : (1, 1);
        var hits = await _frontend!.FindRefsAsync(root, generation.Graph, file, line, column, take, cancellationToken).ConfigureAwait(false);
        if (hits.Count == 0)
            throw new FuseException(ErrorCode.SymbolNotFound, $"The target names no symbol at {file.Relative}:{line}:{column}.");

        var owners = generation.Graph.FrontendOwnersOf(file);
        var projectName = owners.Count > 0 ? owners[0].Name : file.Relative;
        var definitions = new List<SymbolLocationResult>();
        var implementations = new List<SymbolLocationResult>();
        var references = new List<SymbolLocationResult>();
        foreach (var hit in hits)
        {
            RepoPath path;
            try
            {
                path = root.PathOf(hit.Path);
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                continue;
            }

            var location = new SymbolLocationResult(path, hit.Line, hit.Column, projectName, hit.Kind, hit.LineText?.Trim() ?? "");
            if (string.Equals(hit.Kind, "definition", StringComparison.OrdinalIgnoreCase))
                definitions.Add(location);
            else if (string.Equals(hit.Kind, "implementation", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(hit.Kind, "override", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(hit.Kind, "derived", StringComparison.OrdinalIgnoreCase))
            {
                if (includeImplementations)
                    implementations.Add(location);
            }
            else
            {
                references.Add(location);
            }
        }

        definitions.Sort(CompareLocations);
        implementations.Sort(CompareLocations);
        references.Sort(CompareLocations);
        var displayName = await FrontendDefinitionNameAsync(root, hits, cancellationToken).ConfigureAwait(false)
                          ?? await FrontendDisplayNameAsync(file, line, column, target, cancellationToken).ConfigureAwait(false);
        var definitionKind = definitions.FirstOrDefault()?.Kind;
        var symbolKind = definitionKind is { Length: > 0 }
                         && !string.Equals(definitionKind, "definition", StringComparison.OrdinalIgnoreCase)
            ? definitionKind
            : "symbol";
        return new SymbolRefsResult(
            symbolKind,
            displayName,
            projectName,
            null,
            definitions,
            implementations,
            references,
            references.Count,
            watch.ElapsedMilliseconds);
    }

    /// <summary>The frontend file <paramref name="target"/> names, when it is a frontend source under a frontend root.</summary>
    /// <param name="generation">The generation whose graph names the frontend roots.</param>
    /// <param name="target">The location, qualified name, or file the caller names.</param>
    /// <returns>The frontend file, or null when the target is a C# target.</returns>
    private static RepoPath? FrontendFileOf(Generation generation, NavigationTarget target)
    {
        RepoPath? path = target switch
        {
            NavigationTarget.AtLocation at => at.Path,
            NavigationTarget.ByFile by => by.Path,
            _ => null,
        };
        if (path is not { } namedPath)
            return null;
        if (!PathRules.IsFrontendSource(namedPath.Absolute))
            return null;
        return generation.Graph.FrontendOwnersOf(namedPath).Count > 0 ? namedPath : null;
    }

    /// <summary>The identifier at one frontend position, read from the file text, or the file stem when none is held there.</summary>
    /// <param name="file">The frontend file holding the target.</param>
    /// <param name="line">The 1-based line of the target.</param>
    /// <param name="column">The 1-based column of the target.</param>
    /// <param name="target">The domain target, for its qualified name when it names one.</param>
    /// <param name="cancellationToken">Cancels reading the file.</param>
    /// <returns>The identifier text at the position, the qualified name, or the file stem.</returns>
    private static async Task<string> FrontendDisplayNameAsync(
        RepoPath file,
        int line,
        int column,
        NavigationTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            var text = await File.ReadAllTextAsync(file.Absolute, cancellationToken).ConfigureAwait(false);
            var lines = text.Split('\n');
            if (line >= 1 && line <= lines.Length)
            {
                var sourceLine = lines[line - 1];
                var word = NameInLine(sourceLine, column);
                if (word is { Length: > 0 })
                    return word;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return target is NavigationTarget.BySymbol by ? by.QualifiedName : Path.GetFileNameWithoutExtension(file.Absolute);
    }

    /// <summary>The defined symbol's name, read at its definition hit's line text or file line, or null when no definition names one.</summary>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="hits">The backend hits of the inspection.</param>
    /// <param name="cancellationToken">Cancels reading a definition file.</param>
    /// <returns>The identifier at the first definition hit, or null when no definition hit names one.</returns>
    private static async Task<string?> FrontendDefinitionNameAsync(
        RepoRoot root,
        IReadOnlyList<(string Path, int Line, int Column, string LineText, string Kind)> hits,
        CancellationToken cancellationToken)
    {
        foreach (var hit in hits)
        {
            if (!string.Equals(hit.Kind, "definition", StringComparison.OrdinalIgnoreCase))
                continue;
            if (hit.LineText is { Length: > 0 } && NameInLine(hit.LineText, hit.Column) is { Length: > 0 } fromLine)
                return fromLine;
            try
            {
                var path = root.PathOf(hit.Path);
                var lines = (await File.ReadAllTextAsync(path.Absolute, cancellationToken).ConfigureAwait(false)).Split('\n');
                if (hit.Line >= 1 && hit.Line <= lines.Length && NameInLine(lines[hit.Line - 1].TrimEnd('\r'), hit.Column) is { Length: > 0 } fromFile)
                    return fromFile;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return null;
    }

    /// <summary>The identifier at one 1-based column of one source line, skipping a declaration keyword held there to the name beside it.</summary>
    /// <param name="sourceLine">The source line to read.</param>
    /// <param name="column">The 1-based column of the same name.</param>
    /// <returns>The identifier text, or an empty string when no identifier touches the column or the words after it.</returns>
    private static string NameInLine(string sourceLine, int column)
    {
        var position = Math.Clamp(column - 1, 0, sourceLine.Length);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var start = position;
            while (start > 0 && IsNameChar(sourceLine[start - 1]))
                start--;
            if (start == position)
            {
                while (position < sourceLine.Length && !IsNameChar(sourceLine[position]))
                    position++;
                start = position;
            }

            var end = start;
            while (end < sourceLine.Length && IsNameChar(sourceLine[end]))
                end++;
            if (end == start)
                return "";
            var word = sourceLine[start..end];
            if (!IsDeclarationKeyword(word))
                return word;
            position = end;
        }

        return "";
    }

    /// <summary>True when <paramref name="c"/> can hold an identifier character of a frontend name.</summary>
    /// <param name="c">The character to classify.</param>
    /// <returns>True for a letter, digit, underscore, or dollar sign.</returns>
    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    /// <summary>True when <paramref name="word"/> only opens a declaration and never names the declared symbol.</summary>
    /// <param name="word">The identifier word to classify.</param>
    /// <returns>True for a declaration keyword.</returns>
    private static bool IsDeclarationKeyword(string word) =>
        word is "export" or "const" or "let" or "var" or "function" or "class" or "interface" or "type" or "enum"
            or "namespace" or "import" or "default" or "async" or "public" or "private" or "protected" or "static"
            or "readonly" or "abstract" or "declare";

    /// <summary>The generation cache key of one inspection: repository, generation identity, target, and switches.</summary>
    /// <param name="generation">The generation the inspection starts from.</param>
    /// <param name="root">The repository owning the target.</param>
    /// <param name="target">The location, qualified name, or file the caller names.</param>
    /// <param name="includeImplementations">True when implementations are included.</param>
    /// <param name="take">Maximum references returned, already clamped.</param>
    /// <returns>The cache key, distinct per repository and generation so no answer crosses either.</returns>
    private static string CacheKeyOf(
        Generation generation,
        RepoRoot root,
        NavigationTarget target,
        bool includeImplementations,
        int take)
    {
        var targetKey = target switch
        {
            NavigationTarget.AtLocation at => $"at:{at.Path.Relative}:{at.Line}:{at.Column}",
            NavigationTarget.BySymbol by => $"symbol:{by.QualifiedName}",
            NavigationTarget.ByFile file => $"file:{file.Path.Relative}",
            _ => target.GetType().Name,
        };
        return $"{root.Path}|{generation.Number}|{generation.Head ?? ""}|{targetKey}|{includeImplementations}|{take}";
    }

    /// <summary>The single resolved symbol, or the refusal as a thrown failure.</summary>
    /// <param name="root">The repository, for candidate paths in messages.</param>
    /// <param name="target">The target the caller names, for the error kind.</param>
    /// <param name="resolved">The resolution to require single.</param>
    /// <returns>The resolved symbol and its owning project.</returns>
    /// <exception cref="FuseException">The target names no symbol or names several.</exception>
    private static ResolvedSymbol.Found RequireSingle(RepoRoot root, NavigationTarget target, ResolvedSymbol resolved)
    {
        if (resolved is ResolvedSymbol.Found found)
            return found;
        if (resolved is ResolvedSymbol.Ambiguous ambiguous)
        {
            var lines = ambiguous.Candidates.Select(c => c.Path.Relative + ":" + c.Line + ":" + c.Column + " " + c.DisplayName + " in " + c.Project);
            throw new FuseException(ErrorCode.AmbiguousSymbol, ambiguous.Message + " " + string.Join("; ", lines) + ".");
        }

        var missing = resolved as ResolvedSymbol.NotFound;
        var message = missing is null ? "The target names no symbol." : missing.Message;
        var code = target is NavigationTarget.AtLocation ? ErrorCode.InvalidPath : ErrorCode.SymbolNotFound;
        throw new FuseException(code, message);
    }

    /// <summary>The projects to load before resolving, so compilation exists when the target is resolved.</summary>
    /// <param name="graph">The evaluated project graph.</param>
    /// <param name="target">The target the caller names.</param>
    /// <returns>The owners and dependents of a located path, or every project for a qualified name.</returns>
    private static List<ProjectNode> SeedNodesOf(RepoGraph graph, NavigationTarget target)
    {
        if (target is NavigationTarget.AtLocation at)
            return OwnersAndDependents(graph, at.Path);
        if (target is NavigationTarget.ByFile by)
            return OwnersAndDependents(graph, by.Path);
        return [.. graph.Projects];
    }

    /// <summary>The owners of <paramref name="path"/> and every transitive dependent.</summary>
    /// <param name="graph">The evaluated project graph.</param>
    /// <param name="path">The repository path the target names.</param>
    /// <returns>The scope nodes to load, or none when no project owns the path.</returns>
    private static List<ProjectNode> OwnersAndDependents(RepoGraph graph, RepoPath path)
    {
        var owners = graph.OwnersOf(path);
        var scope = new HashSet<ProjectNode>(owners);
        foreach (var owner in owners)
        {
            foreach (var dependent in graph.DependentsOf(owner))
                scope.Add(dependent);
        }

        return [.. scope];
    }

    /// <summary>True when <paramref name="solution"/> holds every project of <paramref name="nodes"/>.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="nodes">The scope nodes the search needs.</param>
    /// <returns>True when no further load is needed.</returns>
    private static bool IsScopeLoaded(Solution solution, List<ProjectNode> nodes)
    {
        foreach (var node in nodes)
        {
            var present = false;
            foreach (var project in solution.Projects)
            {
                if (project.FilePath is not null && node.Path.Matches(project.FilePath))
                {
                    present = true;
                    break;
                }
            }

            if (!present)
                return false;
        }

        return true;
    }

    /// <summary>The owning projects of the resolved target and every transitive dependent.</summary>
    /// <param name="graph">The evaluated project graph.</param>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="resolved">The resolution naming the scope.</param>
    /// <returns>The scope nodes to load, or none when the target resolves to nothing.</returns>
    private static List<ProjectNode> ScopeNodesOf(RepoGraph graph, RepoRoot root, ResolvedSymbol resolved)
    {
        if (resolved is not ResolvedSymbol.Found found)
            return [];
        var owners = new HashSet<ProjectNode>();
        if (found.DeclaringFiles.Count == 0)
        {
            foreach (var project in graph.Projects)
                owners.Add(project);
            return [.. owners];
        }

        foreach (var file in found.DeclaringFiles)
        {
            foreach (var owner in graph.OwnersOf(file))
                owners.Add(owner);
        }

        if (owners.Count == 0 && found.OwningProject.FilePath is not null)
        {
            var owning = root.PathOf(found.OwningProject.FilePath);
            var node = graph.Find(owning) ?? graph.ContainingProject(owning);
            if (node is not null)
                owners.Add(node);
        }

        var scope = new HashSet<ProjectNode>(owners);
        foreach (var owner in owners)
        {
            foreach (var dependent in graph.DependentsOf(owner))
                scope.Add(dependent);
        }

        return [.. scope];
    }

    /// <summary>The Roslyn project ids of the scope nodes in <paramref name="solution"/>.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="scopeNodes">The owning projects and their dependents.</param>
    /// <returns>The matching project ids, or empty when nothing matches.</returns>
    private static HashSet<ProjectId> ScopeProjectIds(Solution solution, List<ProjectNode> scopeNodes)
    {
        var ids = new HashSet<ProjectId>();
        foreach (var project in solution.Projects)
        {
            if (project.FilePath is null)
                continue;
            foreach (var node in scopeNodes)
            {
                if (node.Path.Matches(project.FilePath))
                {
                    ids.Add(project.Id);
                    break;
                }
            }
        }

        return ids;
    }

    /// <summary>Every declaring location of the symbol, including partial parts.</summary>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="solution">The working solution.</param>
    /// <param name="symbol">The resolved symbol.</param>
    /// <param name="owningProject">The project whose compilation declares the symbol.</param>
    /// <param name="cancellationToken">Cancels reading documents.</param>
    /// <returns>The definitions ordered by path, line, and column.</returns>
    private static async Task<List<SymbolLocationResult>> DefinitionResultsAsync(
        RepoRoot root,
        Solution solution,
        ISymbol symbol,
        Project owningProject,
        CancellationToken cancellationToken)
    {
        var definitions = new List<SymbolLocationResult>();
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource || location.SourceTree?.FilePath is null)
                continue;
            var path = root.PathOf(location.SourceTree.FilePath);
            var document = solution.GetDocument(location.SourceTree);
            var projectName = document is null ? owningProject.Name : document.Project.Name;
            var text = await location.SourceTree.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var position = text.Lines.GetLinePosition(location.SourceSpan.Start);
            definitions.Add(new SymbolLocationResult(
                path,
                position.Line + 1,
                position.Character + 1,
                projectName,
                "definition",
                SnippetOf(text, position.Line)));
        }

        definitions.Sort(CompareLocations);
        return definitions;
    }

    /// <summary>Every implementation, override, and derived type of the symbol in scope.</summary>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="solution">The working solution.</param>
    /// <param name="symbol">The resolved symbol.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <returns>The implementations ordered by path, line, and column.</returns>
    private static async Task<List<SymbolLocationResult>> ImplementationResultsAsync(
        RepoRoot root,
        Solution solution,
        ISymbol symbol,
        HashSet<ProjectId> scopeProjectIds,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        var hits = new List<WorkingReferenceFinder.ReferenceHit>();
        if (symbol is INamedTypeSymbol namedType)
        {
            hits.AddRange(await WorkingReferenceFinder.FindDerivedTypesAsync(solution, namedType, scopeProjectIds, cancellationToken, tokenIndex).ConfigureAwait(false));
            if (namedType.TypeKind == TypeKind.Interface || namedType.IsAbstract)
                hits.AddRange(await WorkingReferenceFinder.FindImplementationsAsync(solution, namedType, scopeProjectIds, cancellationToken, tokenIndex).ConfigureAwait(false));
        }
        else if (IsOverridable(symbol))
        {
            hits.AddRange(await WorkingReferenceFinder.FindImplementationsAsync(solution, symbol, scopeProjectIds, cancellationToken, tokenIndex).ConfigureAwait(false));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<SymbolLocationResult>();
        foreach (var hit in hits)
        {
            if (hit.Document.FilePath is null)
                continue;
            var key = hit.Document.FilePath + ":" + hit.Span.Start + ":" + hit.Kind;
            if (!seen.Add(key))
                continue;
            results.Add(new SymbolLocationResult(
                root.PathOf(hit.Document.FilePath),
                hit.Line,
                hit.Column,
                hit.Document.Project.Name,
                hit.Kind,
                hit.Snippet));
        }

        results.Sort(CompareLocations);
        return results;
    }

    /// <summary>True when implementations or overrides of <paramref name="symbol"/> can exist.</summary>
    /// <param name="symbol">The resolved symbol.</param>
    /// <returns>True for virtual, abstract, override, interface, and sealed-override members.</returns>
    internal static bool IsOverridable(ISymbol symbol) =>
        symbol switch
        {
            IMethodSymbol method => method.IsVirtual || method.IsAbstract || method.IsOverride
                || method.ContainingType.TypeKind == TypeKind.Interface
                || method.ExplicitInterfaceImplementations.Length > 0,
            IPropertySymbol property => property.IsVirtual || property.IsAbstract || property.IsOverride
                || property.ContainingType.TypeKind == TypeKind.Interface
                || property.ExplicitInterfaceImplementations.Length > 0,
            IEventSymbol evt => evt.IsVirtual || evt.IsAbstract || evt.IsOverride
                || evt.ContainingType.TypeKind == TypeKind.Interface
                || evt.ExplicitInterfaceImplementations.Length > 0,
            _ => false,
        };

    /// <summary>Reference hits as domain locations.</summary>
    /// <param name="root">The repository, for canonical paths.</param>
    /// <param name="solution">The working solution, for project names.</param>
    /// <param name="hits">The hits in file order.</param>
    /// <param name="cancellationToken">Cancels reading documents.</param>
    /// <returns>The locations in file order.</returns>
    private static Task<List<SymbolLocationResult>> LocationResultsAsync(
        RepoRoot root,
        Solution solution,
        IReadOnlyList<WorkingReferenceFinder.ReferenceHit> hits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        var results = new List<SymbolLocationResult>();
        foreach (var hit in hits)
        {
            if (hit.Document.FilePath is null)
                continue;
            results.Add(new SymbolLocationResult(
                root.PathOf(hit.Document.FilePath),
                hit.Line,
                hit.Column,
                hit.Document.Project.Name,
                hit.Kind,
                hit.Snippet));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(results);
    }

    /// <summary>The display kind of <paramref name="symbol"/> for the header line.</summary>
    /// <param name="symbol">The resolved symbol.</param>
    /// <returns>One of class, interface, struct, enum, method, constructor, property, field, event, or the lowercased symbol kind.</returns>
    internal static string SymbolKindOf(ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol namedType)
            return namedType.TypeKind.ToString().ToLowerInvariant();
        if (symbol is IMethodSymbol method)
        {
            return method.MethodKind switch
            {
                MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.SharedConstructor => "constructor",
                MethodKind.Destructor => "destructor",
                MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.BuiltinOperator => "operator",
                _ => "method",
            };
        }

        return symbol.Kind.ToString().ToLowerInvariant();
    }

    /// <summary>The condensed XML doc summary of <paramref name="symbol"/>, or null when absent.</summary>
    /// <param name="symbol">The resolved symbol.</param>
    /// <returns>The summary on one line, or null when the symbol carries none.</returns>
    internal static string? DocSummaryOf(ISymbol symbol)
    {
        string? xml;
        try
        {
            xml = symbol.GetDocumentationCommentXml();
        }
        catch (Exception)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(xml))
            return null;
        var summary = InnerElement(xml, "summary");
        var condensed = Condense(summary ?? StripTags(xml));
        return string.IsNullOrWhiteSpace(condensed) ? null : condensed;
    }

    /// <summary>The inner XML of the first <paramref name="element"/> in <paramref name="xml"/>.</summary>
    /// <param name="xml">The documentation comment XML.</param>
    /// <param name="element">The element name.</param>
    /// <returns>The inner text, or null when the element is absent.</returns>
    private static string? InnerElement(string xml, string element)
    {
        var open = xml.IndexOf("<" + element, StringComparison.OrdinalIgnoreCase);
        if (open < 0)
            return null;
        var start = xml.IndexOf('>', open);
        if (start < 0)
            return null;
        var close = xml.IndexOf("</" + element + ">", start, StringComparison.OrdinalIgnoreCase);
        if (close < 0)
            return null;
        return xml[(start + 1)..close];
    }

    /// <summary>Text without its XML tags.</summary>
    /// <param name="xml">The documentation XML.</param>
    /// <returns>The text with every tag removed.</returns>
    private static string StripTags(string xml)
    {
        var builder = new System.Text.StringBuilder(xml.Length);
        var inside = false;
        foreach (var ch in xml)
        {
            if (ch == '<')
            {
                inside = true;
                continue;
            }

            if (ch == '>')
            {
                inside = false;
                continue;
            }

            if (!inside)
                builder.Append(ch);
        }

        return builder.ToString();
    }

    /// <summary>Text on one line with single spaces.</summary>
    /// <param name="text">The raw summary text.</param>
    /// <returns>The condensed summary.</returns>
    private static string Condense(string text)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts).Trim();
    }

    /// <summary>The trimmed source line at <paramref name="line"/>.</summary>
    /// <param name="text">The document text.</param>
    /// <param name="line">The 0-based line number.</param>
    /// <returns>The line without leading or trailing whitespace.</returns>
    private static string SnippetOf(Microsoft.CodeAnalysis.Text.SourceText text, int line) =>
        line >= 0 && line < text.Lines.Count ? text.Lines[line].ToString().Trim() : "";

    /// <summary>Locations ordered by relative path, line, and column.</summary>
    /// <param name="left">The first location.</param>
    /// <param name="right">The second location.</param>
    /// <returns>The file order of the two locations.</returns>
    private static int CompareLocations(SymbolLocationResult left, SymbolLocationResult right)
    {
        var path = string.Compare(left.Path.Relative, right.Path.Relative, StringComparison.Ordinal);
        if (path != 0)
            return path;
        var line = left.Line.CompareTo(right.Line);
        return line != 0 ? line : left.Column.CompareTo(right.Column);
    }
}
