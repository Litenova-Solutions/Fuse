using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using Fuse.Changes;
using Fuse.Changes.Model;
using Fuse.Check.Diagnostics;
using Fuse.Check.Model;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Check.Candidates;

/// <summary>
///     Decides which other files a declaration change can break, by resolving each changed declaration to its symbol
///     at HEAD and asking Roslyn where that symbol is used. The baseline does not change between edits, so the
///     reference sets stay in a concurrent cache keyed by the baseline generation and the symbol.
/// </summary>
/// <remarks>
///     <para>
///         A file is compared once for each project that compiles it, which is once per target framework, with that
///         project's parse options, so a declaration inside <c>#if DEBUG</c> or <c>#if NET8_0_OR_GREATER</c> is compared
///         where its symbol is defined. A change any framework sees counts.
///     </para>
///     <list type="bullet">
///         <item>A changed or removed member: files referencing it, plus implementations and overrides of it.</item>
///         <item>A changed or removed constructor: additionally every type deriving from its type (implicit base calls).</item>
///         <item>
///             An added instance constructor: files using any constructor of its type, the implicit one included, which it
///             can remove or make ambiguous, and every type deriving from its type.
///         </item>
///         <item>
///             An added member: files referencing same-named members of the type and its bases (a new overload can
///             make a call ambiguous), and, for an interface or abstract type, every implementation.
///         </item>
///         <item>A removed type: files referencing it. An added type: files mentioning its name (it can clash with a same-named type).</item>
///         <item>
///             A member whose call sites a reference search cannot return, because they do not name it: an operator, a
///             conversion or an indexer reaches every file mentioning its type's name, and a method or property the
///             language applies by pattern (iteration, deconstruction, awaiting, collection initializers) every file
///             referencing its type.
///         </item>
///         <item>
///             A changed type header, delegate, global using or assembly attribute can break code that never names it,
///             so the reach is <see cref="Reach.Broad"/> over that cause's owning project and its transitive
///             dependents only, never over an unrelated sibling project in the same batch. Files a precise change
///             in the same batch reaches stay candidates beside the broad cone's files.
///         </item>
///     </list>
/// </remarks>
internal sealed class ChangeReach
{
    /// <summary>The most reference sets kept; past it the set unused the longest goes.</summary>
    internal const int MaxCacheEntries = SymbolReferenceFinder.MaxCacheEntries;

    private readonly RepoWorkspace _workspace;
    private readonly SymbolReferenceFinder _finder;
    private readonly Func<int>? _innerParallelism;

    public ChangeReach(RepoWorkspace workspace, Func<int>? innerParallelism = null)
        : this(workspace, new SyntaxTokenIndex(workspace.Root, workspace.Log), innerParallelism)
    {
    }

    public ChangeReach(RepoWorkspace workspace, SyntaxTokenIndex tokenIndex, Func<int>? innerParallelism = null)
    {
        _workspace = workspace;
        _innerParallelism = innerParallelism;
        _finder = new SymbolReferenceFinder(workspace.Root, tokenIndex, innerParallelism);
    }

    /// <summary>Syntax token and inheritance index used to narrow symbol searches.</summary>
    internal SyntaxTokenIndex TokenIndex => _finder.TokenIndex;

    /// <summary>
    ///     Indexes the baseline documents of <paramref name="projects"/> for later searches, for the background warm.
    ///     A search never waits for it: what it has not indexed yet is searched fully.
    /// </summary>
    internal Task WarmIndexAsync(Solution baseline, IEnumerable<Project> projects, CancellationToken cancellationToken) =>
        _finder.WarmIndexAsync(baseline, projects, cancellationToken);

    /// <summary>Persists the search index when the background warm changed it.</summary>
    internal void SaveIndex() => _finder.SaveIndex();

    /// <summary>How many reference sets are kept.</summary>
    public int CachedSets => _finder.CachedSets;

    /// <summary>
    ///     True when the file has a declaration change against HEAD in any target framework it compiles for. Syntax only;
    ///     binds nothing.
    /// </summary>
    public Task<bool> HasDeclarationChangeAsync(RepoPath path, CancellationToken cancellationToken) =>
        HasDeclarationChangeAsync(path, _workspace.PinGeneration(), cancellationToken);

    /// <summary>True when the file has a declaration change in the pinned generation.</summary>
    public async Task<bool> HasDeclarationChangeAsync(RepoPath path, Generation generation, CancellationToken cancellationToken)
    {
        var head = await BaselineTextAsync(path, generation.Baseline, cancellationToken).ConfigureAwait(false) ?? _workspace.HeadText(path);
        var now = await CurrentTextAsync(path, generation.Current, cancellationToken).ConfigureAwait(false);
        if (head is not null && now is not null && head.ContentEquals(now))
            return false;
        if (!path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var version in await VersionsAsync(path, generation, cancellationToken).ConfigureAwait(false))
        {
            // An added using changes nothing another file can see, so it alone does not send the check to the dependents.
            if (SurfaceDiff.Compare(version.Before, version.After).Changes.Any(c => !(c is DeclarationChange.Added && c.Key is DeclarationKey.Using)))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     The files in the reached projects that the declaration changes in <paramref name="paths"/> can break. The reach
    ///     is <see cref="Reach.Precise"/>, with the change that made each file a candidate so an error there can name its
    ///     cause, unless one change is broad, which makes it <see cref="Reach.Broad"/>.
    /// </summary>
    /// <param name="paths">The targets with a declaration change, in any order: they are taken in path order.</param>
    /// <param name="reached">The projects that own those targets, and their dependents, all loaded.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    public Task<Reach> ReachAsync(IReadOnlyList<RepoPath> paths, IReadOnlyList<ProjectNode> reached, CancellationToken cancellationToken) =>
        ReachAsync(paths, reached, _workspace.PinGeneration(), cancellationToken);

    /// <summary>The reach of the changes in the pinned generation.</summary>
    public async Task<Reach> ReachAsync(IReadOnlyList<RepoPath> paths, IReadOnlyList<ProjectNode> reached, Generation generation, CancellationToken cancellationToken)
    {
        var projects = reached.SelectMany(n => RepoWorkspace.ProjectsFor(generation.Current, n)).ToList();

        // Every way the changes reach other files, in the order that decides which cause a file gets: the targets in
        // path order, and each target's changes in the order SurfaceDiff lists them.
        var routes = new List<Route>();
        // A change that several target frameworks see is followed once, from the first framework that has it.
        var seen = new HashSet<(DeclarationKey Key, Cause Cause)>();
        var broadCauses = new List<(RepoPath File, Cause Cause)>();
        var causeFiles = new Dictionary<Cause, RepoPath>();
        foreach (var path in paths.OrderBy(p => p.Absolute, StringComparer.Ordinal))
        {
            if (!path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                // A Razor component or view is used by its file name.
                var name = Path.GetFileNameWithoutExtension(path.Absolute);
                var razorCause = new Cause.Changed(name);
                routes.Add(new Route.ByName(name, razorCause));
                causeFiles.TryAdd(razorCause, path);
                continue;
            }

            foreach (var version in await VersionsAsync(path, generation, cancellationToken).ConfigureAwait(false))
            {
                var changes = SurfaceDiff.Compare(version.Before, version.After);
                if (changes.HasBroadChange)
                {
                    foreach (var broad in changes.Changes)
                    {
                        if (IsBroadChange(broad, version))
                            broadCauses.Add((path, CauseOf(broad)));
                    }

                    continue;
                }

                var isGenerated = path.Absolute.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase);
                var hasIvt = isGenerated && await HasInternalsVisibleToAsync(version, cancellationToken).ConfigureAwait(false);
                foreach (var change in changes.Changes)
                {
                    var cause = CauseOf(change);
                    if (!seen.Add((change.Key, cause)))
                        continue;
                    causeFiles.TryAdd(cause, path);
                    if (isGenerated && !HasCrossFileVisibility(change, version, hasIvt))
                        continue;
                    if (!await AddRoutesAsync(routes, change, cause, version, cancellationToken).ConfigureAwait(false))
                    {
                        broadCauses.Add((path, cause));
                        break;
                    }
                }
            }
        }

        if (broadCauses.Count > 0)
        {
            // Each broad cause widens only to its own cone; a precise change in the same batch still contributes
            // the files it reaches, searched here, instead of widening the broad cone to its sibling projects.
            var files = ConeFiles(reached, generation, broadCauses);
            if (routes.Count > 0)
            {
                var preciseCauses = await CausesAsync(routes, projects, generation, cancellationToken).ConfigureAwait(false);
                foreach (var file in preciseCauses.Keys)
                    files.Add(file);
                // The precise causes ride in BroadCauses with their declaring files, so whole-project causes
                // filter by each cause's origin cone in a mixed batch instead of naming every reached project.
                foreach (var cause in preciseCauses.Values.SelectMany(v => v).Distinct())
                {
                    if (causeFiles.TryGetValue(cause, out var origin) && !broadCauses.Contains((origin, cause)))
                        broadCauses.Add((origin, cause));
                }
            }

            return new Reach.Broad(files, broadCauses);
        }
        var causes = await CausesAsync(routes, projects, generation, cancellationToken).ConfigureAwait(false);
        return new Reach.Precise(causes.ToDictionary(c => c.Key, c => c.Value[0]), causes, causeFiles);
    }

    /// <summary>True when a declaration change on a generated file can be seen by another file or project.</summary>
    private static bool HasCrossFileVisibility(DeclarationChange change, FileVersion version, bool hasInternalsVisibleTo)
    {
        if (change.Key is DeclarationKey.GlobalUsing or DeclarationKey.AssemblyAttribute or DeclarationKey.Using or DeclarationKey.NamedType)
            return true;

        var beforeNode = version.Before.Find(change.Key)?.Node;
        var afterNode = version.After.Find(change.Key)?.Node;
        // If either version is public or protected, downstream callers can observe the change.
        if (IsExternallyAccessible(beforeNode) || IsExternallyAccessible(afterNode))
            return true;

        // Private members in a single non-partial generated file cannot be seen outside the file.
        if (!IsInternalAccessible(beforeNode) && !IsInternalAccessible(afterNode))
            return false;

        // Internal members propagate when the project exposes InternalsVisibleTo; otherwise same-project files
        // still stay covered by target/cone checks, while skipping cross-project fan-out on comments/internals.
        return hasInternalsVisibleTo;
    }

    private static bool IsExternallyAccessible(SyntaxNode? node)
    {
        if (node is not MemberDeclarationSyntax member)
            return false;
        return member.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword));
    }

    private static bool IsInternalAccessible(SyntaxNode? node)
    {
        if (node is not MemberDeclarationSyntax member)
            return false;
        return member.Modifiers.Any(m => m.IsKind(SyntaxKind.InternalKeyword));
    }

    private static async Task<bool> HasInternalsVisibleToAsync(FileVersion version, CancellationToken cancellationToken)
    {
        var compilation = await version.CompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
            return true;
        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass?.Name is "InternalsVisibleToAttribute" or "InternalsVisibleTo")
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Adds the routes by which <paramref name="change"/> reaches other files. Returns false when the change cannot be
    ///     bounded, because HEAD's declaration does not resolve to a symbol.
    /// </summary>
    private static async Task<bool> AddRoutesAsync(List<Route> routes, DeclarationChange change, Cause cause, FileVersion version, CancellationToken cancellationToken)
    {
        if (change.Key is DeclarationKey.Using)
        {
            // An added using cannot change what another file sees. A removed one can change every signature in this file,
            // so every file that names one of this file's types is a candidate.
            if (cause is Cause.Removed)
                routes.AddRange(change.Names.Select(typeName => new Route.ByName(typeName, cause)));
            return true;
        }

        if (ImplicitUseTypeName(change, version) is { } implicitUseType)
            routes.Add(new Route.ByName(implicitUseType, cause));

        if (change.Key is DeclarationKey.NamedType)
        {
            // A type whose header changed made the reach broad, so this type was added or removed.
            if (change is DeclarationChange.Removed && await version.DeclaredAsync(version.Before.Find(change.Key)?.Node, cancellationToken).ConfigureAwait(false) is { } removedType)
                routes.Add(new Route.BySymbol(removedType, IncludesImplementations: true, cause));
            else
                routes.Add(new Route.ByName(change.Names[0], new Cause.Changed(cause.Declaration)));
            return true;
        }

        if (change is not DeclarationChange.Added)
        {
            if (await version.DeclaredAsync(version.Before.Find(change.Key)?.Node, cancellationToken).ConfigureAwait(false) is not { } member)
                return false;
            routes.Add(new Route.BySymbol(member, IncludesImplementations: true, cause));
            if (member is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } constructed })
                routes.Add(new Route.ByDerivedTypes(constructed, cause));
            if (ImplicitPatternOwner(member) is { } owner)
                routes.Add(new Route.BySymbol(owner, IncludesImplementations: false, cause));
            return true;
        }

        // An added member of a type that existed at HEAD.
        if (change.Key is not DeclarationKey.Member { Container: var containerKey } || version.Before.Find(containerKey) is not { } container
            || await version.DeclaredAsync(container.Node, cancellationToken).ConfigureAwait(false) is not INamedTypeSymbol containingType)
            return true;
        if (version.After.Find(change.Key)?.Node is ConstructorDeclarationSyntax ctor && !ctor.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            // An added constructor can remove the implicit parameterless one or make a construction ambiguous, and every
            // derived constructor calls one of them without naming it.
            routes.AddRange(containingType.InstanceConstructors.Select(c => new Route.BySymbol(c, IncludesImplementations: false, cause)));
            routes.Add(new Route.ByDerivedTypes(containingType, cause));
            return true;
        }

        if (IsImplicitPatternDeclaration(version.After.Find(change.Key)?.Node))
            routes.Add(new Route.BySymbol(containingType, IncludesImplementations: false, cause));

        var name = change.Names[0];
        for (var type = containingType; type is not null; type = type.BaseType)
            routes.AddRange(type.GetMembers(name).Where(m => !m.IsImplicitlyDeclared).Select(m => new Route.BySymbol(m, IncludesImplementations: false, cause)));
        if (containingType.TypeKind == TypeKind.Interface || containingType.IsAbstract)
            routes.Add(new Route.ByDerivedTypes(containingType, cause));
        return true;
    }

    /// <summary>
    ///     The containing type's name when <paramref name="change"/> is to an operator, a conversion or an indexer,
    ///     whose call sites a reference search cannot return, because they do not name the member. Every file that
    ///     names the type is a candidate too. Null for any other change.
    /// </summary>
    private static string? ImplicitUseTypeName(DeclarationChange change, FileVersion version)
    {
        var node = (version.After.Find(change.Key) ?? version.Before.Find(change.Key))?.Node;
        return node is ConversionOperatorDeclarationSyntax or OperatorDeclarationSyntax or IndexerDeclarationSyntax
            ? change.Names[0]
            : null;
    }

    /// <summary>
    ///     The type that owns <paramref name="member"/> when its call sites a reference search cannot return, because
    ///     they do not name it: a method or property the language applies by pattern (iteration, deconstruction,
    ///     awaiting, collection initializers). Every file referencing the type is a candidate too. Null for any other
    ///     symbol.
    /// </summary>
    private static INamedTypeSymbol? ImplicitPatternOwner(ISymbol member) => member switch
    {
        IMethodSymbol method when method.ContainingType is { } methodOwner
            && SymbolReferenceFinder.IsImplicitPatternMember(SymbolReferenceFinder.SimpleMemberName(method.AssociatedSymbol?.Name ?? method.Name)) => methodOwner,
        IPropertySymbol property when property is { ContainingType: { } propOwner, IsIndexer: false }
            && SymbolReferenceFinder.IsImplicitPatternMember(SymbolReferenceFinder.SimpleMemberName(property.Name)) => propOwner,
        _ => null,
    };

    /// <summary>True when <paramref name="node"/> declares a method or property the language applies by pattern.</summary>
    private static bool IsImplicitPatternDeclaration(SyntaxNode? node) => node switch
    {
        MethodDeclarationSyntax method => SymbolReferenceFinder.IsImplicitPatternMember(method.Identifier.Text),
        PropertyDeclarationSyntax property => SymbolReferenceFinder.IsImplicitPatternMember(property.Identifier.Text),
        _ => false,
    };

    /// <summary>
    ///     Each file the routes reach, with the cause of every route that reaches it, in route order, so the causes do not
    ///     depend on the order of any set. A symbol or a type is searched once however many routes name it, and every name
    ///     is looked for in one pass over the reached projects' documents.
    /// </summary>
    private async Task<Dictionary<RepoPath, IReadOnlyList<Cause>>> CausesAsync(IReadOnlyList<Route> routes, IReadOnlyList<Project> projects, Generation generation, CancellationToken cancellationToken)
    {
        var baseline = generation.Baseline;
        var searchedIds = projects.Select(p => p.Id).ToHashSet();
        // Reference sets depend on which projects were searched; a background load adds projects to the search.
        var searchKey = string.Join(",", searchedIds.Select(id => id.Id.ToString("N")).Order(StringComparer.Ordinal));
        var baselineProjects = baseline.Projects.Where(p => searchedIds.Contains(p.Id)).ToImmutableHashSet();
        var baselineDocuments = baselineProjects.SelectMany(p => p.Documents).ToImmutableHashSet();

        // The persisted entries are read once; what they do not hold yet is indexed in the background
        // (see WarmIndexAsync), and searched fully until then, so a search never waits for the index.
        _finder.EnsureIndexLoaded();

        // The indexes in routes of the routes that reach each file.
        var reachedBy = new Dictionary<RepoPath, SortedSet<int>>();
        void Add(RepoPath file, int index)
        {
            if (!reachedBy.TryGetValue(file, out var indexes))
                reachedBy[file] = indexes = [];
            indexes.Add(index);
        }

        var searched = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var searchedWithImplementations = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var searchedTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var workItems = new List<(int Index, Route Route)>();
        for (var index = 0; index < routes.Count; index++)
        {
            // A route whose symbol or type an earlier route searched reaches no file first, so it is not searched again.
            if (routes[index] is Route.BySymbol symbol && (symbol.IncludesImplementations ? searchedWithImplementations : searched).Add(symbol.Symbol))
            {
                searched.Add(symbol.Symbol);
                workItems.Add((index, symbol));
            }
            else if (routes[index] is Route.ByDerivedTypes derived && searchedTypes.Add(derived.Type))
            {
                workItems.Add((index, derived));
            }
        }

        if (workItems.Count > 0)
        {
            var routeHits = new ConcurrentBag<(int Index, List<RepoPath> Files)>();
            await Parallel.ForEachAsync(
                workItems,
                new ParallelOptions { MaxDegreeOfParallelism = IntroducedErrors.ResolveInnerParallelism(_innerParallelism), CancellationToken = cancellationToken },
                async (item, ct) =>
                {
                    var files = new List<RepoPath>();
                    if (item.Route is Route.BySymbol symbol)
                        files.AddRange(await _finder.FilesReferencingAsync(symbol.Symbol, symbol.IncludesImplementations, searchKey, searchedIds, baselineProjects, baselineDocuments, generation, ct).ConfigureAwait(false));
                    else if (item.Route is Route.ByDerivedTypes derived)
                        files.AddRange(await _finder.FilesDerivingAsync(derived.Type, searchedIds, baselineProjects, generation, ct).ConfigureAwait(false));

                    if (files.Count > 0)
                        routeHits.Add((item.Index, files));
                }).ConfigureAwait(false);

            foreach (var (index, files) in routeHits)
            {
                foreach (var file in files)
                    Add(file, index);
            }
        }

        var byName = new List<(string Name, int Index)>();
        for (var index = 0; index < routes.Count; index++)
        {
            if (routes[index] is Route.ByName named)
                byName.Add((named.Name, index));
        }

        if (byName.Count > 0)
        {
            foreach (var (file, index) in await _finder.FilesNamingAsync(byName, projects, cancellationToken).ConfigureAwait(false))
                Add(file, index);
        }

        return reachedBy.ToDictionary(f => f.Key, IReadOnlyList<Cause> (f) => [.. f.Value.Select(i => routes[i].Cause).Distinct()]);
    }

    private static async Task<SourceText?> BaselineTextAsync(RepoPath path, Solution baseline, CancellationToken cancellationToken)
    {
        var ids = baseline.GetDocumentIdsWithFilePath(path.Absolute);
        if (ids.IsEmpty)
            return null;
        TextDocument? doc = baseline.GetDocument(ids[0]) ?? (TextDocument?)baseline.GetAdditionalDocument(ids[0]);
        return doc is null ? null : await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     The cause an error in a file this change reaches names. A removal has no working-tree declaration, so the one
    ///     that goes with it is the one at HEAD.
    /// </summary>
    private static Cause CauseOf(DeclarationChange change) => change switch
    {
        DeclarationChange.Added added => new Cause.Changed(added.After),
        DeclarationChange.Changed edited => new Cause.Changed(edited.After),
        DeclarationChange.Removed removed => new Cause.Removed(removed.Before),
        _ => throw new UnreachableException($"a declaration change is added, changed or removed, not {change.GetType().Name}"),
    };

    /// <summary>True when <paramref name="change"/> is one no reference search can bound, as <see cref="SurfaceDiff"/> decides.</summary>
    private static bool IsBroadChange(DeclarationChange change, FileVersion version)
    {
        if (change.Key is DeclarationKey.GlobalUsing or DeclarationKey.AssemblyAttribute)
            return true;
        if ((version.After.Find(change.Key) ?? version.Before.Find(change.Key))?.Node is DelegateDeclarationSyntax)
            return true;
        return change is DeclarationChange.Changed { Key: DeclarationKey.NamedType };
    }

    /// <summary>
    ///     The project-file paths of the cone of one broad cause: the projects that own <paramref name="causeFile"/>
    ///     and every project that transitively depends on them. A cause file no project owns widens to all of
    ///     <paramref name="reached"/>, so a check never misses a file because ownership cannot be read.
    /// </summary>
    internal static HashSet<RepoPath> ConePaths(RepoGraph graph, RepoPath causeFile, IReadOnlyList<ProjectNode> reached)
    {
        var cone = new HashSet<RepoPath>();
        var owners = graph.OwnersOf(causeFile);
        if (owners.Count == 0)
        {
            foreach (var node in reached)
                cone.Add(node.Path);
            return cone;
        }

        foreach (var owner in owners)
        {
            cone.Add(owner.Path);
            foreach (var dependent in graph.DependentsOf(owner))
                cone.Add(dependent.Path);
        }

        return cone;
    }

    /// <summary>Every source file in the cone of each of <paramref name="broadCauses"/>, for changes a reference search cannot bound.</summary>
    private HashSet<RepoPath> ConeFiles(IReadOnlyList<ProjectNode> reached, Generation generation, IReadOnlyList<(RepoPath File, Cause Cause)> broadCauses)
    {
        var cone = new HashSet<RepoPath>();
        foreach (var (file, _) in broadCauses)
            cone.UnionWith(ConePaths(generation.Graph, file, reached));
        if (cone.Count == 0)
        {
            foreach (var node in reached)
                cone.Add(node.Path);
        }

        var files = new HashSet<RepoPath>();
        foreach (var node in reached.Where(n => cone.Contains(n.Path)))
        {
            foreach (var project in RepoWorkspace.ProjectsFor(generation.Current, node))
            {
                foreach (var path in project.Documents.Select(d => d.FilePath).OfType<string>())
                    files.Add(_workspace.Root.PathOf(path));
            }
        }

        return files;
    }

    /// <summary>
    ///     The file at HEAD and in the working tree, once for each project that compiles it: HEAD's from the baseline's
    ///     document and the working tree's from the current one, each parsed with that project's options. When no loaded
    ///     project compiles the file, both texts are parsed with no preprocessor symbols and no symbol resolves.
    /// </summary>
    private async Task<List<FileVersion>> VersionsAsync(RepoPath path, Generation generation, CancellationToken cancellationToken)
    {
        var baseline = generation.Baseline;
        var current = generation.Current;
        var versions = new List<FileVersion>();
        var projectIds = baseline.GetDocumentIdsWithFilePath(path.Absolute).Concat(current.GetDocumentIdsWithFilePath(path.Absolute)).Select(id => id.ProjectId).Distinct();
        foreach (var projectId in projectIds)
        {
            var before = DocumentIn(baseline, projectId, path);
            var after = DocumentIn(current, projectId, path);
            if (before is null && after is null)
                continue;
            versions.Add(new FileVersion(
                await DeclarationsOfAsync(before, cancellationToken).ConfigureAwait(false),
                await DeclarationsOfAsync(after, cancellationToken).ConfigureAwait(false),
                before));
        }

        if (versions.Count > 0)
            return versions;
        var head = _workspace.HeadText(path);
        var now = await CurrentTextAsync(path, generation.Current, cancellationToken).ConfigureAwait(false);
        return
        [
            new FileVersion(
                head is null ? FileDeclarations.Empty : FileDeclarations.Of(await ParseAsync(head, cancellationToken).ConfigureAwait(false)),
                now is null ? FileDeclarations.Empty : FileDeclarations.Of(await ParseAsync(now, cancellationToken).ConfigureAwait(false)),
                null),
        ];
    }

    private static Document? DocumentIn(Solution solution, ProjectId projectId, RepoPath path) =>
        solution.GetDocumentIdsWithFilePath(path.Absolute).Where(id => id.ProjectId == projectId).Select(solution.GetDocument).FirstOrDefault(d => d is not null);

    private static async Task<FileDeclarations> DeclarationsOfAsync(Document? document, CancellationToken cancellationToken) =>
        document is not null && await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is { } root ? FileDeclarations.Of(root) : FileDeclarations.Empty;

    private static async Task<SourceText?> CurrentTextAsync(RepoPath path, Solution current, CancellationToken cancellationToken)
    {
        if (!File.Exists(path.Absolute))
            return null;
        var id = current.GetDocumentIdsWithFilePath(path.Absolute).FirstOrDefault();
        TextDocument? document = id is null ? null : current.GetDocument(id) ?? (TextDocument?)current.GetAdditionalDocument(id);
        return document is not null
            ? await document.GetTextAsync(cancellationToken).ConfigureAwait(false)
            : SolutionViews.Decode(await SharedRead.AllBytesAsync(path.Absolute, cancellationToken).ConfigureAwait(false));
    }

    private static Task<SyntaxNode> ParseAsync(SourceText text, CancellationToken cancellationToken) =>
        CSharpSyntaxTree.ParseText(text, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview), cancellationToken: cancellationToken)
            .GetRootAsync(cancellationToken);

    /// <summary>
    ///     One project's reading of a target: its declarations at HEAD and in the working tree, and the baseline document
    ///     whose semantic model resolves HEAD's declarations to symbols. The model is bound on first use, because a target
    ///     framework whose changes another framework already showed needs none.
    /// </summary>
    private sealed class FileVersion
    {
        private readonly Document? _baseline;
        private SemanticModel? _model;

        public FileVersion(FileDeclarations before, FileDeclarations after, Document? baseline)
        {
            Before = before;
            After = after;
            _baseline = baseline;
        }

        /// <summary>The declarations at HEAD, read from the baseline document when there is one.</summary>
        public FileDeclarations Before { get; }

        /// <summary>The declarations in the working tree.</summary>
        public FileDeclarations After { get; }

        /// <summary>The symbol a node of <see cref="Before"/> declares, or null when HEAD's version has no baseline document.</summary>
        public async Task<ISymbol?> DeclaredAsync(SyntaxNode? node, CancellationToken cancellationToken)
        {
            if (_baseline is null || node is null)
                return null;
            _model ??= await _baseline.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            return _model?.GetDeclaredSymbol(node, cancellationToken);
        }

        /// <summary>The baseline compilation owning this document, or null when HEAD's version has none.</summary>
        public Task<Compilation?> CompilationAsync(CancellationToken cancellationToken) =>
            _baseline is null
                ? Task.FromResult<Compilation?>(null)
                : _baseline.Project.GetCompilationAsync(cancellationToken);
    }

    /// <summary>One way a declaration change reaches other files, with the cause an error in such a file names.</summary>
    private abstract record Route(Cause Cause)
    {
        /// <summary>The files that use <paramref name="Symbol"/>, and the files that implement or override it when asked.</summary>
        public sealed record BySymbol(ISymbol Symbol, bool IncludesImplementations, Cause Cause) : Route(Cause);

        /// <summary>The files that declare a type deriving from <paramref name="Type"/> or, for an interface, implementing it.</summary>
        public sealed record ByDerivedTypes(INamedTypeSymbol Type, Cause Cause) : Route(Cause);

        /// <summary>The files whose text holds <paramref name="Name"/>, for a change code can reach without naming a symbol Roslyn finds.</summary>
        public sealed record ByName(string Name, Cause Cause) : Route(Cause);
    }
}
