using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Navigation;

/// <summary>
///     Finds every semantic reference to a symbol against any working or intermediate <see cref="Solution"/>,
///     with the syntax token index narrowing unmodified documents while unindexed and modified documents are
///     always searched fully. Also finds implementations, overrides, and derived types for the inspector.
/// </summary>
internal sealed class WorkingReferenceFinder
{
    private static readonly ConditionalWeakTable<SyntaxTree, (string Target, string Alias)[]> TreeAliasCache = new();
    private static readonly ConditionalWeakTable<Project, Dictionary<string, string[]>> ProjectAliasCache = new();
    /// <summary>Creates a reference finder. Searching is stateless, so one value serves every request.</summary>
    public WorkingReferenceFinder()
    {
    }

    /// <summary>One semantic reference, implementation, override, or derived type location.</summary>
    /// <param name="Document">The document holding the location.</param>
    /// <param name="Span">The source span of the reference.</param>
    /// <param name="Line">1-based line number.</param>
    /// <param name="Column">1-based column number.</param>
    /// <param name="Kind">Location kind: call, read, write, type, base, attribute, using, cref, implementation, override, or derived.</param>
    /// <param name="Snippet">Trimmed source line containing the location.</param>
    internal sealed record ReferenceHit(
        Document Document,
        TextSpan Span,
        int Line,
        int Column,
        string Kind,
        string Snippet);

    /// <summary>Every semantic reference to <paramref name="symbol"/> in the scoped projects.</summary>
    /// <param name="sourceSolution">The working solution, already unsummarized for the scope being searched.</param>
    /// <param name="symbol">The symbol whose references are returned.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="tokenIndex">The syntax token index narrowing unmodified documents, or null to search fully.</param>
    /// <param name="cancellationToken">Cancels the reference search.</param>
    /// <returns>Every reference location ordered by file path, line, and column.</returns>
    internal static async Task<IReadOnlyList<ReferenceHit>> FindReferencesAsync(
        Solution sourceSolution,
        ISymbol symbol,
        IReadOnlySet<ProjectId> scopeProjectIds,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        var (hits, _) = await FindReferencesCappedAsync(sourceSolution, symbol, scopeProjectIds, tokenIndex, maxHits: 0, cancellationToken).ConfigureAwait(false);
        return hits;
    }

    /// <summary>
    ///     Every semantic reference to <paramref name="symbol"/> in the scoped projects, stopping the per-hit
    ///     document reads once <paramref name="maxHits"/> hits are held: the caller streaming a capped answer
    ///     pays for the hits it shows, while the total still counts every location the search found. A
    ///     <paramref name="maxHits"/> of 0 holds every hit.
    /// </summary>
    /// <param name="sourceSolution">The working solution, already unsummarized for the scope being searched.</param>
    /// <param name="symbol">The symbol whose references are returned.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="tokenIndex">The syntax token index narrowing unmodified documents, or null to search fully.</param>
    /// <param name="maxHits">How many hits to materialize at most, or 0 for every hit.</param>
    /// <param name="cancellationToken">Cancels the reference search.</param>
    /// <returns>The hits held (at most <paramref name="maxHits"/> when it is positive) in file order, and the total locations found.</returns>
    internal static async Task<(IReadOnlyList<ReferenceHit> Hits, int TotalCount)> FindReferencesCappedAsync(
        Solution sourceSolution,
        ISymbol symbol,
        IReadOnlySet<ProjectId> scopeProjectIds,
        SyntaxTokenIndex? tokenIndex,
        int maxHits,
        CancellationToken cancellationToken,
        bool includeDetails = true)
    {
        ArgumentNullException.ThrowIfNull(sourceSolution);
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);

        var documents = await CandidateDocumentsAsync(sourceSolution, symbol, scopeProjectIds, tokenIndex, cancellationToken).ConfigureAwait(false);
        var references = await SymbolFinder.FindReferencesAsync(symbol, sourceSolution, documents, cancellationToken).ConfigureAwait(false);
        var hits = new List<ReferenceHit>();
        Dictionary<DocumentId, (SourceText Text, SyntaxNode? Root)>? docCache = includeDetails ? new() : null;
        var total = 0;
        foreach (var reference in references)
        {
            foreach (var location in reference.Locations)
            {
                total++;
                if (maxHits > 0 && hits.Count >= maxHits)
                    continue;
                if (!includeDetails)
                {
                    hits.Add(new ReferenceHit(location.Document, location.Location.SourceSpan, 0, 0, "", ""));
                    continue;
                }

                if (!docCache!.TryGetValue(location.Document.Id, out var cached))
                {
                    var text = await location.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                    var root = await location.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                    cached = (text, root);
                    docCache[location.Document.Id] = cached;
                }

                hits.Add(ToHit(location.Document, cached.Text, cached.Root, location.Location.SourceSpan));
            }
        }

        return (includeDetails ? Order(hits) : hits, total);
    }

    /// <summary>Every implementation and override of an interface or virtual member in the scoped projects.</summary>
    /// <param name="sourceSolution">The working solution, already unsummarized for the scope being searched.</param>
    /// <param name="symbol">The interface member, virtual member, or type whose implementations are returned.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <param name="tokenIndex">Optional syntax token index narrowing candidate projects.</param>
    /// <returns>Every implementation with kind <c>implementation</c> and every override with kind <c>override</c>.</returns>
    internal static async Task<IReadOnlyList<ReferenceHit>> FindImplementationsAsync(
        Solution sourceSolution,
        ISymbol symbol,
        IReadOnlySet<ProjectId> scopeProjectIds,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null)
    {
        ArgumentNullException.ThrowIfNull(sourceSolution);
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);

        var scopeProjects = ScopeProjects(sourceSolution, scopeProjectIds);
        var implProjects = await CandidateProjectsAsync(sourceSolution, symbol, scopeProjectIds, scopeProjects, tokenIndex, includeBaseTypes: true, cancellationToken).ConfigureAwait(false);
        var overrideProjects = await CandidateProjectsAsync(sourceSolution, symbol, scopeProjectIds, scopeProjects, tokenIndex, includeBaseTypes: false, cancellationToken).ConfigureAwait(false);
        var hits = new List<ReferenceHit>();
        if (implProjects is null || !implProjects.IsEmpty)
        {
            foreach (var implementation in await SymbolFinder.FindImplementationsAsync(symbol, sourceSolution, implProjects, cancellationToken).ConfigureAwait(false))
                hits.AddRange(await DeclarationHitsAsync(sourceSolution, implementation, scopeProjectIds, "implementation", cancellationToken).ConfigureAwait(false));
        }

        if (overrideProjects is null || !overrideProjects.IsEmpty)
        {
            foreach (var over in await SymbolFinder.FindOverridesAsync(symbol, sourceSolution, overrideProjects, cancellationToken).ConfigureAwait(false))
                hits.AddRange(await DeclarationHitsAsync(sourceSolution, over, scopeProjectIds, "override", cancellationToken).ConfigureAwait(false));
        }

        return Order(hits);
    }

    /// <summary>Every class deriving from <paramref name="type"/> in the scoped projects.</summary>
    /// <param name="sourceSolution">The working solution, already unsummarized for the scope being searched.</param>
    /// <param name="type">The class or interface whose derived types are returned.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <param name="tokenIndex">Optional syntax token index narrowing candidate projects.</param>
    /// <returns>Every derived class with kind <c>derived</c>, plus implementations for interfaces.</returns>
    internal static async Task<IReadOnlyList<ReferenceHit>> FindDerivedTypesAsync(
        Solution sourceSolution,
        INamedTypeSymbol type,
        IReadOnlySet<ProjectId> scopeProjectIds,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null)
    {
        ArgumentNullException.ThrowIfNull(sourceSolution);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);

        var scopeProjects = ScopeProjects(sourceSolution, scopeProjectIds);
        var projects = await CandidateProjectsForDerivedAsync(sourceSolution, type, scopeProjectIds, scopeProjects, tokenIndex, cancellationToken).ConfigureAwait(false);
        if (projects is not null && projects.IsEmpty)
            return [];
        var hits = new List<ReferenceHit>();
        foreach (var derived in await SymbolFinder.FindDerivedClassesAsync(type, sourceSolution, transitive: true, projects, cancellationToken).ConfigureAwait(false))
            hits.AddRange(await DeclarationHitsAsync(sourceSolution, derived, scopeProjectIds, "derived", cancellationToken).ConfigureAwait(false));
        if (type.TypeKind == TypeKind.Interface)
        {
            foreach (var implementation in await SymbolFinder.FindImplementationsAsync(type, sourceSolution, projects, cancellationToken).ConfigureAwait(false))
                hits.AddRange(await DeclarationHitsAsync(sourceSolution, implementation, scopeProjectIds, "implementation", cancellationToken).ConfigureAwait(false));
        }

        return Order(hits);
    }

    /// <summary>The documents narrowed by the token index, with declaring and unindexed documents always kept.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="symbol">The symbol being searched for.</param>
    /// <param name="scopeProjectIds">The projects to search.</param>
    /// <param name="tokenIndex">The syntax token index, or null to search every scoped document.</param>
    /// <param name="cancellationToken">Cancels reading the alias directives of a type search.</param>
    /// <returns>The candidate documents, including every declaring document of the symbol.</returns>
    private static async Task<ImmutableHashSet<Document>> CandidateDocumentsAsync(
        Solution solution,
        ISymbol symbol,
        IReadOnlySet<ProjectId> scopeProjectIds,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        if (!TryGetSymbolFilterTokens(symbol, out var identifiers, out var baseTypeNames))
        {
            var all = solution.Projects
                .Where(p => p.Language == LanguageNames.CSharp && (scopeProjectIds.Count == 0 || scopeProjectIds.Contains(p.Id)))
                .SelectMany(p => p.Documents);
            return [.. all];
        }

        if (tokenIndex is not null && symbol is INamedTypeSymbol namedType)
        {
            // A use through a using alias (using Foo = Lib.Calc) never writes the type name, so narrowing by the
            // type name alone would drop the document that holds the use. The alias names widen the identifier
            // set; semantic search still decides which hits are real.
            var aliases = await AliasNamesOfAsync(solution, scopeProjectIds, namedType.Name, cancellationToken).ConfigureAwait(false);
            if (aliases.Count > 0)
                identifiers = [.. identifiers, .. aliases];
        }

        var candidates = tokenIndex is null
            ? solution.Projects
                .Where(p => p.Language == LanguageNames.CSharp && (scopeProjectIds.Count == 0 || scopeProjectIds.Contains(p.Id)))
                .SelectMany(p => p.Documents)
                .ToImmutableHashSet()
            : tokenIndex.CandidateDocumentsSnapshot(solution, identifiers, baseTypeNames, scopeProjectIds.Count == 0 ? null : scopeProjectIds);

        var builder = candidates.ToBuilder();
        foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            if (solution.GetDocument(syntaxRef.SyntaxTree) is { } declaring
                && (scopeProjectIds.Count == 0 || scopeProjectIds.Contains(declaring.Project.Id)))
                builder.Add(declaring);
        }

        return builder.ToImmutable();
    }

    /// <summary>The scoped projects as Roslyn projects, or every C# project when the scope is empty.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="scopeProjectIds">The projects to search.</param>
    /// <returns>The projects the implementation and derived searches cover, or null for the whole solution.</returns>
    private static ImmutableHashSet<Project>? ScopeProjects(Solution solution, IReadOnlySet<ProjectId> scopeProjectIds)
    {
        if (scopeProjectIds.Count == 0)
            return null;
        return [.. solution.Projects.Where(p => scopeProjectIds.Contains(p.Id))];
    }

    /// <summary>Projects narrowed by the syntax token index for implementation or override searches.</summary>
    private static async Task<ImmutableHashSet<Project>?> CandidateProjectsAsync(
        Solution solution,
        ISymbol symbol,
        IReadOnlySet<ProjectId> scopeProjectIds,
        ImmutableHashSet<Project>? allProjects,
        SyntaxTokenIndex? tokenIndex,
        bool includeBaseTypes,
        CancellationToken cancellationToken)
    {
        if (tokenIndex is null || !TryGetSymbolFilterTokens(symbol, out var identifiers, out var baseTypeNames))
            return allProjects;
        if (symbol is INamedTypeSymbol namedType)
        {
            var aliases = await AliasNamesOfAsync(solution, scopeProjectIds, namedType.Name, cancellationToken).ConfigureAwait(false);
            if (aliases.Count > 0)
            {
                identifiers = [.. identifiers, .. aliases];
                if (includeBaseTypes)
                    baseTypeNames = [.. baseTypeNames, .. aliases];
            }
        }

        var docs = tokenIndex.CandidateDocumentsSnapshot(
            solution,
            identifiers,
            includeBaseTypes ? baseTypeNames : [],
            scopeProjectIds.Count == 0 ? null : scopeProjectIds);
        return ProjectsFromCandidateDocs(docs, allProjects);
    }

    /// <summary>Projects narrowed by the syntax token index for derived-type searches.</summary>
    private static async Task<ImmutableHashSet<Project>?> CandidateProjectsForDerivedAsync(
        Solution solution,
        INamedTypeSymbol type,
        IReadOnlySet<ProjectId> scopeProjectIds,
        ImmutableHashSet<Project>? allProjects,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken)
    {
        if (tokenIndex is null || type.IsAnonymousType || type.IsTupleType || string.IsNullOrEmpty(type.Name))
            return allProjects;
        var aliases = await AliasNamesOfAsync(solution, scopeProjectIds, type.Name, cancellationToken).ConfigureAwait(false);
        var docs = tokenIndex.CandidateDocumentsSnapshot(
            solution,
            [],
            aliases.Count == 0 ? [type.Name] : [type.Name, .. aliases],
            scopeProjectIds.Count == 0 ? null : scopeProjectIds);
        return ProjectsFromCandidateDocs(docs, allProjects);
    }

    /// <summary>
    ///     The using-alias names in the scoped projects whose target's last name segment is <paramref name="typeName"/>.
    ///     A use through such an alias never writes the type name, so token narrowing must keep documents holding
    ///     the alias. The match is by simple name only, which may widen the candidate set for a same-named type in
    ///     another namespace; semantic search decides which hits are real.
    /// </summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="scopeProjectIds">The projects to scan for alias directives.</param>
    /// <param name="typeName">The simple type name the alias targets.</param>
    /// <param name="cancellationToken">Cancels reading syntax roots.</param>
    /// <returns>The distinct alias identifier names targeting a type with that simple name.</returns>
    private static async Task<IReadOnlyList<string>> AliasNamesOfAsync(
        Solution solution,
        IReadOnlySet<ProjectId> scopeProjectIds,
        string typeName,
        CancellationToken cancellationToken)
    {
        HashSet<string>? aliases = null;
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            if (scopeProjectIds.Count > 0 && !scopeProjectIds.Contains(project.Id))
                continue;

            if (!ProjectAliasCache.TryGetValue(project, out var projectMap))
            {
                projectMap = await BuildProjectAliasMapAsync(project, cancellationToken).ConfigureAwait(false);
                ProjectAliasCache.AddOrUpdate(project, projectMap);
            }

            if (projectMap.Count == 0 || !projectMap.TryGetValue(typeName, out var hits))
                continue;

            aliases ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var alias in hits)
                aliases.Add(alias);
        }

        return aliases is null ? [] : [.. aliases];
    }

    private static async Task<Dictionary<string, string[]>> BuildProjectAliasMapAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        Dictionary<string, HashSet<string>>? grouped = null;
        foreach (var document in project.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null)
                continue;

            if (!TreeAliasCache.TryGetValue(tree, out var entries))
            {
                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                if (root is CompilationUnitSyntax cu)
                {
                    var collected = new List<(string Target, string Alias)>();
                    CollectAllAliases(cu.Usings, cu.Members, collected);
                    entries = collected.Count == 0 ? [] : [.. collected];
                }
                else
                {
                    entries = [];
                }

                TreeAliasCache.AddOrUpdate(tree, entries);
            }

            if (entries.Length == 0)
                continue;

            grouped ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var (target, alias) in entries)
            {
                if (!grouped.TryGetValue(target, out var set))
                    grouped[target] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(alias);
            }
        }

        if (grouped is null)
            return [];

        var result = new Dictionary<string, string[]>(grouped.Count, StringComparer.Ordinal);
        foreach (var (target, set) in grouped)
            result[target] = [.. set];
        return result;
    }

    private static void CollectAllAliases(
        IEnumerable<UsingDirectiveSyntax> usings,
        IEnumerable<MemberDeclarationSyntax> members,
        List<(string Target, string Alias)> into)
    {
        foreach (var usingDirective in usings)
        {
            if (usingDirective.Alias is { } alias && usingDirective.Name is { } targetName)
            {
                var target = LastNameSegment(targetName);
                if (target.Length > 0)
                    into.Add((target, alias.Name.Identifier.Text));
            }
        }

        foreach (var member in members)
        {
            if (member is BaseNamespaceDeclarationSyntax namespaceDeclaration)
                CollectAllAliases(namespaceDeclaration.Usings, namespaceDeclaration.Members, into);
        }
    }

    /// <summary>The last segment of one type name syntax, without qualification or generic arguments.</summary>
    /// <param name="name">The name syntax to read.</param>
    /// <returns>The simple identifier text, or an empty string when the name holds none.</returns>
    private static string LastNameSegment(NameSyntax name) => name switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        QualifiedNameSyntax qualified => LastNameSegment(qualified.Right),
        AliasQualifiedNameSyntax aliasQualified => aliasQualified.Name.Identifier.Text,
        _ => "",
    };

    /// <summary>Maps candidate documents back to their owning projects, keeping any project with unsaved documents.</summary>
    private static ImmutableHashSet<Project> ProjectsFromCandidateDocs(
        ImmutableHashSet<Document> candidates,
        ImmutableHashSet<Project>? allProjects)
    {
        var builder = ImmutableHashSet.CreateBuilder<Project>();
        foreach (var doc in candidates)
            builder.Add(doc.Project);
        if (allProjects is not null)
        {
            foreach (var project in allProjects)
            {
                if (project.Documents.Any(d => string.IsNullOrEmpty(d.FilePath)))
                    builder.Add(project);
            }
        }

        return builder.ToImmutable();
    }

    /// <summary>One reference location with its 1-based position, kind, and trimmed source line.</summary>
    private static ReferenceHit ToHit(
        Document document,
        SourceText text,
        SyntaxNode? syntaxRoot,
        TextSpan span)
    {
        var position = text.Lines.GetLinePosition(span.Start);
        var kind = syntaxRoot is null ? "read" : ClassifyNode(syntaxRoot, span);
        return new ReferenceHit(document, span, position.Line + 1, position.Character + 1, kind, SnippetOf(text, position.Line));
    }

    /// <summary>Every declaring location of <paramref name="symbol"/> in the scoped projects.</summary>
    /// <param name="solution">The working solution.</param>
    /// <param name="symbol">The implementation, override, or derived symbol.</param>
    /// <param name="scopeProjectIds">The projects to keep.</param>
    /// <param name="kind">The kind naming how the symbol relates to the inspected one.</param>
    /// <param name="cancellationToken">Cancels reading documents.</param>
    /// <returns>One hit per declaring location in scope.</returns>
    private static async Task<List<ReferenceHit>> DeclarationHitsAsync(
        Solution solution,
        ISymbol symbol,
        IReadOnlySet<ProjectId> scopeProjectIds,
        string kind,
        CancellationToken cancellationToken)
    {
        var hits = new List<ReferenceHit>();
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource || location.SourceTree is null)
                continue;
            if (solution.GetDocument(location.SourceTree) is not { } document)
                continue;
            if (scopeProjectIds.Count > 0 && !scopeProjectIds.Contains(document.Project.Id))
                continue;
            var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var position = text.Lines.GetLinePosition(location.SourceSpan.Start);
            hits.Add(new ReferenceHit(document, location.SourceSpan, position.Line + 1, position.Character + 1, kind, SnippetOf(text, position.Line)));
        }

        return hits;
    }

    /// <summary>The kind of one reference: single-pass parent walk with zero LINQ or reflection allocations.</summary>
    private static string ClassifyNode(SyntaxNode syntaxRoot, TextSpan span)
    {
        var node = syntaxRoot.FindNode(span, getInnermostNodeForTie: true);
        var hasCall = false;
        var hasType = false;
        var hasBase = false;
        var hasCref = false;
        var hasUsing = false;
        for (var current = node; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case AttributeSyntax:
                    return "attribute";
                case UsingDirectiveSyntax:
                    hasUsing = true;
                    break;
                case BaseTypeSyntax:
                    hasBase = true;
                    break;
                case CrefSyntax:
                    hasCref = true;
                    break;
                case InvocationExpressionSyntax:
                case ObjectCreationExpressionSyntax:
                case ImplicitObjectCreationExpressionSyntax:
                    hasCall = true;
                    break;
                case TypeSyntax:
                    hasType = true;
                    break;
            }
        }

        if (hasUsing)
            return "using";
        if (hasBase)
            return "base";
        if (hasCref)
            return "cref";
        if (hasCall)
            return "call";
        if (IsWrittenTarget(node))
            return "write";
        if (hasType)
            return "type";
        return "read";
    }

    /// <summary>True when <paramref name="node"/> is assigned to rather than read.</summary>
    /// <param name="node">The referenced node.</param>
    /// <returns>True for assignment targets, increment and decrement operands, and ref and out arguments.</returns>
    private static bool IsWrittenTarget(SyntaxNode node)
    {
        var current = node;
        while (current.Parent is not null)
        {
            var parent = current.Parent;
            if (parent is AssignmentExpressionSyntax assignment && assignment.Left == current)
                return true;
            if (parent is PrefixUnaryExpressionSyntax prefix
                && prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
                return true;
            if (parent is PostfixUnaryExpressionSyntax)
                return true;
            if (parent is ArgumentSyntax argument
                && argument.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword)
                return true;
            current = parent;
        }

        return false;
    }

    /// <summary>The trimmed source line at <paramref name="line"/>.</summary>
    /// <param name="text">The document text.</param>
    /// <param name="line">The 0-based line number.</param>
    /// <returns>The line without leading or trailing whitespace.</returns>
    private static string SnippetOf(SourceText text, int line) =>
        line >= 0 && line < text.Lines.Count ? text.Lines[line].ToString().Trim() : "";

    /// <summary>Hits ordered by file path, line, and column.</summary>
    /// <param name="hits">The hits in search order.</param>
    /// <returns>The same hits in file order.</returns>
    private static List<ReferenceHit> Order(List<ReferenceHit> hits)
    {
        hits.Sort((left, right) =>
        {
            var path = string.Compare(left.Document.FilePath, right.Document.FilePath, StringComparison.Ordinal);
            if (path != 0)
                return path;
            var line = left.Line.CompareTo(right.Line);
            return line != 0 ? line : left.Column.CompareTo(right.Column);
        });
        return hits;
    }

    /// <summary>The token names narrowing a search for <paramref name="symbol"/>.</summary>
    /// <param name="symbol">The symbol being searched for.</param>
    /// <param name="identifiers">The identifier names a use must mention.</param>
    /// <param name="baseTypeNames">The base type names widening the search across inheritance.</param>
    /// <returns>False for a symbol no token narrows, which is searched without narrowing.</returns>
    private static bool TryGetSymbolFilterTokens(
        ISymbol symbol,
        out IReadOnlyList<string> identifiers,
        out IReadOnlyList<string> baseTypeNames)
    {
        identifiers = [];
        baseTypeNames = [];

        if (symbol.IsImplicitlyDeclared)
            return false;

        switch (symbol)
        {
            case IMethodSymbol method:
                if (method.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.SharedConstructor
                    or MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.BuiltinOperator or MethodKind.Destructor)
                    return false;
                if (method.AssociatedSymbol is IPropertySymbol { IsIndexer: true })
                    return false;
                var methodName = SimpleMemberName(method.AssociatedSymbol?.Name ?? method.Name);
                if (string.IsNullOrEmpty(methodName) || IsImplicitPatternMember(methodName))
                    return false;
                identifiers = [methodName];
                baseTypeNames = method.ContainingType is { } methodOwner ? [methodOwner.Name] : [];
                return true;

            case IPropertySymbol property:
                if (property.IsIndexer)
                    return false;
                var propertyName = SimpleMemberName(property.Name);
                if (string.IsNullOrEmpty(propertyName) || IsImplicitPatternMember(propertyName))
                    return false;
                identifiers = [propertyName];
                baseTypeNames = property.ContainingType is { } propertyOwner ? [propertyOwner.Name] : [];
                return true;

            case IEventSymbol evt:
                var eventName = SimpleMemberName(evt.Name);
                if (string.IsNullOrEmpty(eventName))
                    return false;
                identifiers = [eventName];
                baseTypeNames = evt.ContainingType is { } eventOwner ? [eventOwner.Name] : [];
                return true;

            case IFieldSymbol field:
                if (string.IsNullOrEmpty(field.Name))
                    return false;
                identifiers = [field.Name];
                return true;

            case INamedTypeSymbol type:
                if (type.IsAnonymousType || type.IsTupleType || string.IsNullOrEmpty(type.Name))
                    return false;
                identifiers = type.Name.Length > "Attribute".Length && type.Name.EndsWith("Attribute", StringComparison.Ordinal)
                    ? [type.Name, type.Name[..^"Attribute".Length]]
                    : [type.Name];
                baseTypeNames = [type.Name];
                return true;

            default:
                return false;
        }
    }

    /// <summary>A member name without its dotted qualifier.</summary>
    /// <param name="name">The possibly qualified name.</param>
    /// <returns>The segment after the last dot.</returns>
    private static string SimpleMemberName(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    /// <summary>True for a compiler-named member no caller writes, which no token narrows.</summary>
    /// <param name="name">The member name.</param>
    /// <returns>True for implicit pattern and plumbing members.</returns>
    private static bool IsImplicitPatternMember(string name) =>
        name is "GetEnumerator" or "GetAsyncEnumerator" or "MoveNext" or "MoveNextAsync"
            or "Current" or "Dispose" or "DisposeAsync"
            or "GetAwaiter" or "IsCompleted" or "GetResult" or "OnCompleted" or "UnsafeOnCompleted"
            or "Deconstruct" or "Add" or "Slice" or "Length" or "Count"
            or "GetPinnableReference" or "PrintMembers" or "EqualityContract" or "<Clone>$";
}
