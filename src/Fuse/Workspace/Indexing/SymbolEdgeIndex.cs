using System.Security.Cryptography;
using System.Text;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Workspace.Indexing;

/// <summary>
///     Persistent per-document symbol adjacency index backed by Roslyn semantic models with syntax-only fallback.
///     Populates lazily on compiled documents, invalidates incrementally by file length, timestamp, and checksum,
///     and releases its in-memory maps when idle via <see cref="ReleaseIdleAll"/> and <see cref="ReleaseIdle"/>.
/// </summary>
internal sealed class SymbolEdgeIndex
{
    private const uint BinaryMagic = 0x58444546; // "FEDX"
    private const int BinaryVersion = 1;

    private static readonly Lock LiveLock = new();
    private static readonly List<WeakReference<SymbolEdgeIndex>> Live = [];

    private static readonly SymbolDisplayFormat QualifiedDisplayFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private readonly RepoRoot _root;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly Lock _reloadLock = new();

    private readonly Dictionary<RepoPath, DocumentEntry> _documents = [];
    private readonly Dictionary<string, IndexedNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IndexedEdge>> _outgoing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IndexedEdge>> _incoming = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _simpleNameToIds = new(StringComparer.OrdinalIgnoreCase);

    private bool _dirty;
    private bool _writeLogged;
    private string? _lastKey;
    private int _released;

    /// <summary>A symbol indexed as a vertex in the call and dependency graph.</summary>
    /// <param name="Id">Canonical symbol key (documentation comment id or qualified signature).</param>
    /// <param name="DisplayName">Human-readable qualified name (for example, <c>App.OrderService.Place</c>).</param>
    /// <param name="SimpleName">Unqualified type or member name used for fast lookup.</param>
    /// <param name="Kind">Symbol kind such as <c>method</c>, <c>property</c>, <c>class</c>, or <c>interface</c>.</param>
    /// <param name="Project">Owning project name.</param>
    /// <param name="FilePath">Repository-relative declaring file path.</param>
    /// <param name="Line">1-based declaring line number.</param>
    /// <param name="Column">1-based declaring column number.</param>
    internal sealed record IndexedNode(
        string Id,
        string DisplayName,
        string SimpleName,
        string Kind,
        string Project,
        string FilePath,
        int Line,
        int Column);

    /// <summary>One directed edge between two indexed symbols.</summary>
    /// <param name="FromId">Canonical id of the source symbol.</param>
    /// <param name="ToId">Canonical id of the target symbol.</param>
    /// <param name="Kind">Relationship kind.</param>
    /// <param name="FilePath">Repository-relative file path where the reference occurs.</param>
    /// <param name="Line">1-based line number of the edge site.</param>
    /// <param name="Column">1-based column number of the edge site.</param>
    /// <param name="IsSemantic">True when verified by a Roslyn <see cref="SemanticModel"/>; false for a syntax fallback edge.</param>
    internal sealed record IndexedEdge(
        string FromId,
        string ToId,
        SymbolEdgeKind Kind,
        string FilePath,
        int Line,
        int Column,
        bool IsSemantic);

    private sealed record DocumentEntry(
        RepoPath Path,
        string ProjectName,
        long Length,
        long WrittenTicks,
        string Checksum,
        bool IsSemantic,
        IndexedNode[] Nodes,
        IndexedEdge[] Edges);

    /// <summary>Creates a symbol edge index scoped to <paramref name="root"/>.</summary>
    /// <param name="root">The repository whose shared state directory persists the index.</param>
    /// <param name="log">Optional diagnostic logger.</param>
    public SymbolEdgeIndex(RepoRoot root, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        _root = root;
        _log = log ?? (_ => { });
        RegisterLive(this);
    }

    /// <summary>Number of indexed documents currently held in memory.</summary>
    internal int DocumentCount
    {
        get
        {
            lock (_lock)
                return _documents.Count;
        }
    }

    /// <summary>Releases in-memory adjacency maps across every live index after persisting dirty entries.</summary>
    /// <returns>Total document entries dropped across all live indexes.</returns>
    public static int ReleaseIdleAll()
    {
        List<SymbolEdgeIndex> targets;
        lock (LiveLock)
        {
            targets = [];
            for (var i = Live.Count - 1; i >= 0; i--)
            {
                if (Live[i].TryGetTarget(out var target))
                    targets.Add(target);
                else
                    Live.RemoveAt(i);
            }
        }

        var dropped = 0;
        foreach (var target in targets)
            dropped += target.ReleaseIdle();
        return dropped;
    }

    /// <summary>Persists dirty entries and drops in-memory maps so an idle engine returns memory.</summary>
    /// <returns>How many document entries were dropped.</returns>
    public int ReleaseIdle()
    {
        string? key;
        lock (_lock)
            key = _lastKey;
        SaveIfDirty(key);
        lock (_lock)
        {
            if (_documents.Count == 0 && !_dirty)
                return 0;
            var dropped = _documents.Count;
            ClearLocked();
            Interlocked.Exchange(ref _released, 1);
            return dropped;
        }
    }

    /// <summary>
    ///     Ensures every C# document in <paramref name="projects"/> is indexed up to date. Unchanged files
    ///     whose disk length and timestamp match the stored entry are skipped without binding a semantic model.
    /// </summary>
    /// <param name="projects">The Roslyn projects to index.</param>
    /// <param name="persistenceKey">Optional cache key naming the binary file on disk.</param>
    /// <param name="cancellationToken">Cancels semantic binding and scanning.</param>
    public async Task EnsureIndexedAsync(
        IEnumerable<Project> projects,
        string? persistenceKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projects);
        EnsureLoaded(persistenceKey);

        var projectList = projects
            .Where(p => string.Equals(p.Language, LanguageNames.CSharp, StringComparison.Ordinal))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
        if (projectList.Count == 0)
            return;

        var seenPaths = new HashSet<RepoPath>();
        var staleDocs = new List<(Document Document, RepoPath Path, long Length, long WrittenTicks)>();

        foreach (var project in projectList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var document in project.Documents)
            {
                if (string.IsNullOrWhiteSpace(document.FilePath) || !_root.Contains(document.FilePath))
                    continue;
                var repoPath = _root.PathOf(document.FilePath);
                if (!seenPaths.Add(repoPath))
                    continue;

                var (length, writtenTicks) = ReadFileStamp(repoPath.Absolute);
                lock (_lock)
                {
                    if (_documents.TryGetValue(repoPath, out var existing)
                        && existing.IsSemantic
                        && existing.Length == length
                        && existing.WrittenTicks == writtenTicks
                        && length >= 0)
                    {
                        continue;
                    }
                }

                staleDocs.Add((document, repoPath, length, writtenTicks));
            }
        }

        if (staleDocs.Count == 0)
            return;

        var updates = new List<DocumentEntry>(staleDocs.Count);
        foreach (var (document, repoPath, length, writtenTicks) in staleDocs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = await ExtractDocumentEntryAsync(document, repoPath, length, writtenTicks, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
                updates.Add(entry);
        }

        if (updates.Count > 0)
        {
            lock (_lock)
            {
                foreach (var update in updates)
                    _documents[update.Path] = update;
                RebuildAdjacencyLocked();
                _dirty = true;
                _lastKey = persistenceKey ?? _lastKey ?? "workspace";
            }

            SaveIfDirty(_lastKey);
        }
    }

    /// <summary>
    ///     Adds syntax-only fallback entries for files whose owning projects are not compiled in Roslyn, so
    ///     <c>fuse path</c> can still propose candidate edges tagged as <c>syntax</c>.
    /// </summary>
    /// <param name="files">Repository paths paired with their project names.</param>
    /// <param name="persistenceKey">Optional cache key naming the binary file on disk.</param>
    /// <param name="cancellationToken">Cancels file reads and syntax parsing.</param>
    public async Task IndexSyntaxFallbackAsync(
        IEnumerable<(RepoPath Path, string ProjectName)> files,
        string? persistenceKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        EnsureLoaded(persistenceKey);

        var updates = new List<DocumentEntry>();
        foreach (var (repoPath, projectName) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (length, writtenTicks) = ReadFileStamp(repoPath.Absolute);
            if (length < 0)
                continue;
            lock (_lock)
            {
                if (_documents.TryGetValue(repoPath, out var existing)
                    && existing.Length == length
                    && existing.WrittenTicks == writtenTicks)
                {
                    continue;
                }
            }

            string text;
            try
            {
                text = await File.ReadAllTextAsync(repoPath.Absolute, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                continue;
            }

            var sourceText = SourceText.From(text, Encoding.UTF8);
            var tree = CSharpSyntaxTree.ParseText(sourceText, path: repoPath.Absolute, cancellationToken: cancellationToken);
            var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            var checksum = HashText(text);
            updates.Add(ExtractSyntaxOnly(repoPath, projectName, length, writtenTicks, checksum, root));
        }

        if (updates.Count > 0)
        {
            lock (_lock)
            {
                foreach (var update in updates)
                    _documents[update.Path] = update;
                RebuildAdjacencyLocked();
                _dirty = true;
                _lastKey = persistenceKey ?? _lastKey ?? "workspace";
            }
        }
    }

    /// <summary>Returns the canonical symbol id of <paramref name="symbol"/> used across the edge index.</summary>
    /// <param name="symbol">The Roslyn symbol.</param>
    /// <returns>The stable canonical id.</returns>
    internal static string CanonicalIdOf(ISymbol symbol)
    {
        var original = symbol.OriginalDefinition;
        if (original is IMethodSymbol { ReducedFrom: { } reducedFrom })
            original = reducedFrom.OriginalDefinition;
        var docId = original.GetDocumentationCommentId();
        if (!string.IsNullOrWhiteSpace(docId))
            return docId;
        return $"{original.Kind}:{original.ToDisplayString(QualifiedDisplayFormat)}";
    }

    /// <summary>Returns the indexed node for <paramref name="symbolId"/>, or null when absent.</summary>
    internal IndexedNode? GetNode(string symbolId)
    {
        ReloadIfReleased();
        lock (_lock)
            return _nodes.TryGetValue(symbolId, out var node) ? node : null;
    }

    /// <summary>Returns a snapshot of outgoing edges from <paramref name="symbolId"/>.</summary>
    internal IReadOnlyList<IndexedEdge> GetOutgoing(string symbolId)
    {
        ReloadIfReleased();
        lock (_lock)
            return _outgoing.TryGetValue(symbolId, out var edges) ? [.. edges] : [];
    }

    /// <summary>Returns a snapshot of incoming edges targeting <paramref name="symbolId"/>.</summary>
    internal IReadOnlyList<IndexedEdge> GetIncoming(string symbolId)
    {
        ReloadIfReleased();
        lock (_lock)
            return _incoming.TryGetValue(symbolId, out var edges) ? [.. edges] : [];
    }

    /// <summary>
    ///     Resolves a symbol query (canonical doc id, qualified name, <c>Type.Member</c>, or simple name)
    ///     to matching canonical symbol ids ordered by specificity.
    /// </summary>
    /// <param name="query">The symbol name or id supplied by a caller.</param>
    /// <returns>Matching canonical ids, empty when none match.</returns>
    internal IReadOnlyList<string> FindNodeIds(string query)
    {
        ReloadIfReleased();
        var trimmed = query.Trim().Replace("global::", "", StringComparison.Ordinal);
        if (trimmed.Length == 0)
            return [];

        lock (_lock)
        {
            if (_nodes.ContainsKey(trimmed))
                return [trimmed];

            var exactDisplay = new List<string>();
            var suffixDisplay = new List<string>();
            var dotSuffix = "." + trimmed;
            foreach (var (id, node) in _nodes)
            {
                if (string.Equals(node.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase))
                    exactDisplay.Add(id);
                else if (node.DisplayName.EndsWith(dotSuffix, StringComparison.OrdinalIgnoreCase))
                    suffixDisplay.Add(id);
            }

            if (exactDisplay.Count > 0)
            {
                exactDisplay.Sort(StringComparer.Ordinal);
                return exactDisplay;
            }

            if (suffixDisplay.Count > 0)
            {
                suffixDisplay.Sort(StringComparer.Ordinal);
                return suffixDisplay;
            }

            if (_simpleNameToIds.TryGetValue(trimmed, out var bySimple) && bySimple.Count > 0)
                return [.. bySimple.OrderBy(id => id, StringComparer.Ordinal)];

            return [];
        }
    }

    /// <summary>Saves any pending updates to disk under the shared state directory.</summary>
    /// <param name="key">Cache key naming the binary file, or null to use the last active key.</param>
    internal void SaveIfDirty(string? key = null)
    {
        List<DocumentEntry> snapshot;
        string effectiveKey;
        lock (_lock)
        {
            if (!_dirty)
                return;
            effectiveKey = key ?? _lastKey ?? "workspace";
            snapshot = [.. _documents.Values.OrderBy(d => d.Path.Relative, StringComparer.Ordinal)];
            _dirty = false;
        }

        try
        {
            var directory = IndexDirectory;
            Directory.CreateDirectory(directory);
            using var writeLock = TokenIndexStore.AcquireWriteLock(directory);
            if (writeLock is null)
                return;
            var target = FilePathFor(effectiveKey);
            var temp = $"{target}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            WriteBinary(temp, snapshot);
            File.Move(temp, target, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!_writeLogged)
            {
                _writeLogged = true;
                _log($"symbol edge index save skipped: {e.Message}");
            }
        }
    }

    private string IndexDirectory => Path.Combine(_root.SharedStateDirectory, "symbol-edge-index");

    private string FilePathFor(string? key)
    {
        var name = string.IsNullOrWhiteSpace(key)
            ? "workspace"
            : key.Length <= 64 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? key
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
        return Path.Combine(IndexDirectory, name + ".bin");
    }

    private void EnsureLoaded(string? key)
    {
        ReloadIfReleased();
        var effectiveKey = key ?? _lastKey ?? "workspace";
        lock (_lock)
        {
            if (_documents.Count > 0 || string.Equals(_lastKey, effectiveKey, StringComparison.Ordinal))
                return;
            _lastKey = effectiveKey;
        }

        LoadFromDisk(effectiveKey);
    }

    private void ReloadIfReleased()
    {
        if (Volatile.Read(ref _released) == 0)
            return;
        lock (_reloadLock)
        {
            if (Volatile.Read(ref _released) == 0)
                return;
            string? key;
            lock (_lock)
                key = _lastKey;
            if (!string.IsNullOrWhiteSpace(key))
                LoadFromDisk(key);
            Interlocked.Exchange(ref _released, 0);
        }
    }

    private void LoadFromDisk(string key)
    {
        var path = FilePathFor(key);
        if (!File.Exists(path))
            return;
        try
        {
            var loaded = ReadBinary(path);
            lock (_lock)
            {
                if (_documents.Count > 0)
                    return;
                foreach (var entry in loaded)
                    _documents[entry.Path] = entry;
                RebuildAdjacencyLocked();
                _dirty = false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log($"symbol edge index load skipped: {e.Message}");
        }
    }

    private void ClearLocked()
    {
        _documents.Clear();
        _nodes.Clear();
        _outgoing.Clear();
        _incoming.Clear();
        _simpleNameToIds.Clear();
        _dirty = false;
    }

    private void RebuildAdjacencyLocked()
    {
        _nodes.Clear();
        _outgoing.Clear();
        _incoming.Clear();
        _simpleNameToIds.Clear();

        foreach (var doc in _documents.Values)
        {
            foreach (var node in doc.Nodes)
            {
                if (!_nodes.TryGetValue(node.Id, out var existing) || string.IsNullOrEmpty(existing.FilePath))
                    _nodes[node.Id] = node;
                if (!string.IsNullOrEmpty(node.SimpleName))
                {
                    if (!_simpleNameToIds.TryGetValue(node.SimpleName, out var ids))
                    {
                        ids = new HashSet<string>(StringComparer.Ordinal);
                        _simpleNameToIds[node.SimpleName] = ids;
                    }

                    ids.Add(node.Id);
                }
            }
        }

        // Synthesize lightweight placeholder nodes for external or syntax-only edge targets not declared in indexed documents.
        foreach (var doc in _documents.Values)
        {
            foreach (var edge in doc.Edges)
            {
                EnsurePlaceholderNodeLocked(edge.FromId, doc.ProjectName);
                EnsurePlaceholderNodeLocked(edge.ToId, doc.ProjectName);

                if (!_outgoing.TryGetValue(edge.FromId, out var outList))
                {
                    outList = [];
                    _outgoing[edge.FromId] = outList;
                }

                outList.Add(edge);

                if (!_incoming.TryGetValue(edge.ToId, out var inList))
                {
                    inList = [];
                    _incoming[edge.ToId] = inList;
                }

                inList.Add(edge);
            }
        }
    }

    private void EnsurePlaceholderNodeLocked(string id, string projectName)
    {
        if (_nodes.ContainsKey(id))
            return;
        var display = DisplayNameFromId(id);
        var simple = SimpleNameFromDisplay(display);
        _nodes[id] = new IndexedNode(id, display, simple, "symbol", projectName, "", 0, 0);
        if (!string.IsNullOrEmpty(simple))
        {
            if (!_simpleNameToIds.TryGetValue(simple, out var ids))
            {
                ids = new HashSet<string>(StringComparer.Ordinal);
                _simpleNameToIds[simple] = ids;
            }

            ids.Add(id);
        }
    }

    private async Task<DocumentEntry?> ExtractDocumentEntryAsync(
        Document document,
        RepoPath repoPath,
        long length,
        long writtenTicks,
        CancellationToken cancellationToken)
    {
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var checksum = Convert.ToHexString(text.GetContentHash().AsSpan());
        lock (_lock)
        {
            if (_documents.TryGetValue(repoPath, out var existing)
                && existing.IsSemantic
                && string.Equals(existing.Checksum, checksum, StringComparison.Ordinal))
            {
                return existing with { Length = length, WrittenTicks = writtenTicks };
            }
        }

        var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (syntaxRoot is null)
            return null;

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel is null)
            return ExtractSyntaxOnly(repoPath, document.Project.Name, length, writtenTicks, checksum, syntaxRoot);

        var nodes = new Dictionary<string, IndexedNode>(StringComparer.Ordinal);
        var edgeSet = new HashSet<(string From, string To, SymbolEdgeKind Kind, int Line, int Column)>();
        var edges = new List<IndexedEdge>();
        var projectName = document.Project.Name;
        var relPath = repoPath.Relative;

        void AddNode(ISymbol symbol, SyntaxNode? syntaxNode = null)
        {
            var id = CanonicalIdOf(symbol);
            if (nodes.ContainsKey(id))
                return;
            var (line, col) = LocationOf(symbol, syntaxNode);
            var display = symbol.OriginalDefinition.ToDisplayString(QualifiedDisplayFormat);
            nodes[id] = new IndexedNode(id, display, symbol.Name, KindLabelOf(symbol), projectName, relPath, line, col);
        }

        void AddEdge(ISymbol fromSymbol, ISymbol toSymbol, SymbolEdgeKind kind, SyntaxNode site)
        {
            var fromId = CanonicalIdOf(fromSymbol);
            var toId = CanonicalIdOf(toSymbol);
            if (string.Equals(fromId, toId, StringComparison.Ordinal))
                return;
            var span = site.GetLocation().GetLineSpan();
            var line = span.StartLinePosition.Line + 1;
            var col = span.StartLinePosition.Character + 1;
            if (edgeSet.Add((fromId, toId, kind, line, col)))
                edges.Add(new IndexedEdge(fromId, toId, kind, relPath, line, col, IsSemantic: true));
        }

        foreach (var typeDecl in syntaxRoot.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (semanticModel.GetDeclaredSymbol(typeDecl, cancellationToken) is not INamedTypeSymbol typeSymbol)
                continue;
            AddNode(typeSymbol, typeDecl);

            foreach (var iface in typeSymbol.Interfaces)
            {
                AddEdge(iface, typeSymbol, SymbolEdgeKind.Implementation, typeDecl);
                AddEdge(typeSymbol, iface, SymbolEdgeKind.TypeReference, typeDecl);
            }

            if (typeSymbol.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
                AddEdge(typeSymbol, baseType, SymbolEdgeKind.TypeReference, typeDecl);

            foreach (var attrList in typeDecl.AttributeLists)
            {
                foreach (var attr in attrList.Attributes)
                {
                    if (semanticModel.GetSymbolInfo(attr, cancellationToken).Symbol is IMethodSymbol attrCtor)
                        AddEdge(typeSymbol, attrCtor.ContainingType, SymbolEdgeKind.Attribute, attr);
                }
            }

            // Map interface members implemented by this concrete type so forward call paths traverse interface boundaries.
            if (typeSymbol.TypeKind is TypeKind.Class or TypeKind.Struct)
            {
                foreach (var iface in typeSymbol.AllInterfaces)
                {
                    foreach (var ifaceMember in iface.GetMembers())
                    {
                        if (ifaceMember is not (IMethodSymbol or IPropertySymbol or IEventSymbol))
                            continue;
                        var impl = typeSymbol.FindImplementationForInterfaceMember(ifaceMember);
                        if (impl is not null && SymbolEqualityComparer.Default.Equals(impl.ContainingType, typeSymbol))
                        {
                            AddNode(impl);
                            AddEdge(ifaceMember, impl, SymbolEdgeKind.Implementation, typeDecl);
                        }
                    }
                }
            }
        }

        foreach (var memberDecl in syntaxRoot.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (memberDecl is BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax)
                continue;

            if (memberDecl is FieldDeclarationSyntax fieldDecl)
            {
                foreach (var variable in fieldDecl.Declaration.Variables)
                {
                    if (semanticModel.GetDeclaredSymbol(variable, cancellationToken) is not IFieldSymbol fieldSymbol)
                        continue;
                    AddNode(fieldSymbol, variable);
                    if (fieldSymbol.Type is INamedTypeSymbol fieldType && fieldType.SpecialType == SpecialType.None)
                        AddEdge(fieldSymbol, fieldType, SymbolEdgeKind.TypeReference, variable);
                    ScanExecutableBody(variable.Initializer, fieldSymbol, semanticModel, AddEdge, cancellationToken);
                }

                continue;
            }

            var declared = semanticModel.GetDeclaredSymbol(memberDecl, cancellationToken);
            if (declared is null)
                continue;
            AddNode(declared, memberDecl);

            if (declared is IMethodSymbol methodSymbol)
            {
                if (methodSymbol.OverriddenMethod is { } overriddenMethod)
                    AddEdge(overriddenMethod, methodSymbol, SymbolEdgeKind.Override, memberDecl);
                foreach (var explicitImpl in methodSymbol.ExplicitInterfaceImplementations)
                    AddEdge(explicitImpl, methodSymbol, SymbolEdgeKind.Implementation, memberDecl);
                if (methodSymbol.ReturnType is INamedTypeSymbol retType && retType.SpecialType == SpecialType.None)
                    AddEdge(methodSymbol, retType, SymbolEdgeKind.TypeReference, memberDecl);
                foreach (var param in methodSymbol.Parameters)
                {
                    if (param.Type is INamedTypeSymbol paramType && paramType.SpecialType == SpecialType.None)
                        AddEdge(methodSymbol, paramType, SymbolEdgeKind.TypeReference, memberDecl);
                }
            }
            else if (declared is IPropertySymbol propSymbol)
            {
                if (propSymbol.OverriddenProperty is { } overriddenProp)
                    AddEdge(overriddenProp, propSymbol, SymbolEdgeKind.Override, memberDecl);
                foreach (var explicitImpl in propSymbol.ExplicitInterfaceImplementations)
                    AddEdge(explicitImpl, propSymbol, SymbolEdgeKind.Implementation, memberDecl);
                if (propSymbol.Type is INamedTypeSymbol propType && propType.SpecialType == SpecialType.None)
                    AddEdge(propSymbol, propType, SymbolEdgeKind.TypeReference, memberDecl);
            }

            foreach (var attrList in memberDecl.AttributeLists)
            {
                foreach (var attr in attrList.Attributes)
                {
                    if (semanticModel.GetSymbolInfo(attr, cancellationToken).Symbol is IMethodSymbol attrCtor)
                        AddEdge(declared, attrCtor.ContainingType, SymbolEdgeKind.Attribute, attr);
                }
            }

            ScanExecutableBody(memberDecl, declared, semanticModel, AddEdge, cancellationToken);
        }

        return new DocumentEntry(repoPath, projectName, length, writtenTicks, checksum, IsSemantic: true, [.. nodes.Values], [.. edges]);
    }

    private static void ScanExecutableBody(
        SyntaxNode? root,
        ISymbol owner,
        SemanticModel model,
        Action<ISymbol, ISymbol, SymbolEdgeKind, SyntaxNode> addEdge,
        CancellationToken cancellationToken)
    {
        if (root is null)
            return;

        foreach (var node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                    if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol called)
                        addEdge(owner, called, SymbolEdgeKind.Call, invocation);
                    break;

                case BaseObjectCreationExpressionSyntax creation:
                    if (model.GetSymbolInfo(creation, cancellationToken).Symbol is IMethodSymbol ctor)
                        addEdge(owner, ctor, SymbolEdgeKind.Call, creation);
                    break;

                case IdentifierNameSyntax identifier when identifier.Parent is not QualifiedNameSyntax and not NameColonSyntax and not TypeParameterSyntax:
                    {
                        if (identifier.Parent is MemberAccessExpressionSyntax ma && ma.Name == identifier)
                            continue;
                        if (identifier.Parent is InvocationExpressionSyntax inv && inv.Expression == identifier)
                            continue;
                        var sym = model.GetSymbolInfo(identifier, cancellationToken).Symbol;
                        RecordSymbolUsage(owner, sym, identifier, addEdge);
                        break;
                    }

                case MemberAccessExpressionSyntax memberAccess:
                    {
                        if (memberAccess.Parent is InvocationExpressionSyntax inv && inv.Expression == memberAccess)
                            continue;
                        var sym = model.GetSymbolInfo(memberAccess, cancellationToken).Symbol;
                        RecordSymbolUsage(owner, sym, memberAccess, addEdge);
                        break;
                    }
            }
        }
    }

    private static void RecordSymbolUsage(
        ISymbol owner,
        ISymbol? target,
        SyntaxNode site,
        Action<ISymbol, ISymbol, SymbolEdgeKind, SyntaxNode> addEdge)
    {
        if (target is null)
            return;
        if (target is IFieldSymbol or IPropertySymbol)
        {
            var isWrite = IsWriteTarget(site);
            addEdge(owner, target, isWrite ? SymbolEdgeKind.Write : SymbolEdgeKind.FieldOrPropertyRead, site);
        }
        else if (target is INamedTypeSymbol { SpecialType: SpecialType.None } namedType)
        {
            addEdge(owner, namedType, SymbolEdgeKind.TypeReference, site);
        }
    }

    private static bool IsWriteTarget(SyntaxNode site) => site.Parent switch
    {
        AssignmentExpressionSyntax assignment => assignment.Left == site,
        PrefixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression,
        PostfixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression,
        ArgumentSyntax arg => arg.RefKindKeyword.Kind() is SyntaxKind.OutKeyword or SyntaxKind.RefKeyword,
        _ => false,
    };

    private static DocumentEntry ExtractSyntaxOnly(
        RepoPath repoPath,
        string projectName,
        long length,
        long writtenTicks,
        string checksum,
        SyntaxNode root)
    {
        var nodes = new List<IndexedNode>();
        var edges = new List<IndexedEdge>();
        var relPath = repoPath.Relative;

        foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var typeName = QualifiedSyntaxName(typeDecl);
            var typeId = "S:" + typeName;
            var typeSpan = typeDecl.Identifier.GetLocation().GetLineSpan();
            var kindLabel = typeDecl is TypeDeclarationSyntax td ? td.Keyword.ValueText : "enum";
            nodes.Add(new IndexedNode(
                typeId,
                typeName,
                typeDecl.Identifier.ValueText,
                kindLabel,
                projectName,
                relPath,
                typeSpan.StartLinePosition.Line + 1,
                typeSpan.StartLinePosition.Character + 1));

            if (typeDecl.BaseList is not null)
            {
                foreach (var baseType in typeDecl.BaseList.Types)
                {
                    var baseName = baseType.Type.ToString().Trim();
                    var baseSpan = baseType.GetLocation().GetLineSpan();
                    edges.Add(new IndexedEdge(
                        "S:" + baseName,
                        typeId,
                        SymbolEdgeKind.Implementation,
                        relPath,
                        baseSpan.StartLinePosition.Line + 1,
                        baseSpan.StartLinePosition.Character + 1,
                        IsSemantic: false));
                }
            }

            foreach (var method in typeDecl.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var methodName = $"{typeName}.{method.Identifier.ValueText}";
                var methodId = "S:" + methodName;
                var mSpan = method.Identifier.GetLocation().GetLineSpan();
                nodes.Add(new IndexedNode(
                    methodId,
                    methodName,
                    method.Identifier.ValueText,
                    "method",
                    projectName,
                    relPath,
                    mSpan.StartLinePosition.Line + 1,
                    mSpan.StartLinePosition.Character + 1));

                foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var targetName = invocation.Expression switch
                    {
                        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        _ => null,
                    };
                    if (string.IsNullOrEmpty(targetName))
                        continue;
                    var invSpan = invocation.GetLocation().GetLineSpan();
                    edges.Add(new IndexedEdge(
                        methodId,
                        "S:" + targetName,
                        SymbolEdgeKind.Call,
                        relPath,
                        invSpan.StartLinePosition.Line + 1,
                        invSpan.StartLinePosition.Character + 1,
                        IsSemantic: false));
                }
            }
        }

        return new DocumentEntry(repoPath, projectName, length, writtenTicks, checksum, IsSemantic: false, [.. nodes], [.. edges]);
    }

    private static string QualifiedSyntaxName(BaseTypeDeclarationSyntax typeDecl)
    {
        var parts = new Stack<string>();
        parts.Push(typeDecl.Identifier.ValueText);
        for (var current = typeDecl.Parent; current is not null; current = current.Parent)
        {
            if (current is BaseTypeDeclarationSyntax parentType)
                parts.Push(parentType.Identifier.ValueText);
            else if (current is BaseNamespaceDeclarationSyntax ns)
                parts.Push(ns.Name.ToString());
        }

        return string.Join('.', parts);
    }

    private static (int Line, int Column) LocationOf(ISymbol symbol, SyntaxNode? fallback)
    {
        var loc = symbol.Locations.FirstOrDefault(l => l.IsInSource) ?? fallback?.GetLocation();
        if (loc is null || !loc.IsInSource)
            return (0, 0);
        var span = loc.GetLineSpan();
        return (span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
    }

    private static string KindLabelOf(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Struct => "struct",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => "class",
        },
        IMethodSymbol { MethodKind: MethodKind.Constructor } => "constructor",
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        _ => "symbol",
    };

    private static string DisplayNameFromId(string id)
    {
        var trimmed = id.Length > 2 && id[1] == ':' ? id[2..] : id;
        var paren = trimmed.IndexOf('(');
        return paren > 0 ? trimmed[..paren] : trimmed;
    }

    private static string SimpleNameFromDisplay(string display)
    {
        var dot = display.LastIndexOf('.');
        return dot >= 0 && dot + 1 < display.Length ? display[(dot + 1)..] : display;
    }

    private static (long Length, long WrittenTicks) ReadFileStamp(string absolutePath)
    {
        try
        {
            var info = new FileInfo(absolutePath);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (-1, 0);
        }
    }

    private static string HashText(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void RegisterLive(SymbolEdgeIndex index)
    {
        lock (LiveLock)
        {
            for (var i = Live.Count - 1; i >= 0; i--)
            {
                if (!Live[i].TryGetTarget(out _))
                    Live.RemoveAt(i);
            }

            Live.Add(new WeakReference<SymbolEdgeIndex>(index));
        }
    }

    private static void WriteBinary(string path, List<DocumentEntry> entries)
    {
        var stringIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var strings = new List<string>();
        int IdOf(string value)
        {
            if (stringIds.TryGetValue(value, out var id))
                return id;
            id = strings.Count;
            strings.Add(value);
            stringIds[value] = id;
            return id;
        }

        foreach (var doc in entries)
        {
            IdOf(doc.ProjectName);
            foreach (var n in doc.Nodes)
            {
                IdOf(n.Id);
                IdOf(n.DisplayName);
                IdOf(n.SimpleName);
                IdOf(n.Kind);
                IdOf(n.Project);
                IdOf(n.FilePath);
            }

            foreach (var e in doc.Edges)
            {
                IdOf(e.FromId);
                IdOf(e.ToId);
                IdOf(e.FilePath);
            }
        }

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(BinaryMagic);
        writer.Write(BinaryVersion);

        writer.Write7BitEncodedInt(strings.Count);
        foreach (var s in strings)
            writer.Write(s);

        writer.Write7BitEncodedInt(entries.Count);
        foreach (var doc in entries)
        {
            writer.Write(doc.Path.Relative);
            writer.Write7BitEncodedInt(IdOf(doc.ProjectName));
            writer.Write(doc.Length);
            writer.Write(doc.WrittenTicks);
            writer.Write(doc.Checksum);
            writer.Write(doc.IsSemantic);

            writer.Write7BitEncodedInt(doc.Nodes.Length);
            foreach (var n in doc.Nodes)
            {
                writer.Write7BitEncodedInt(IdOf(n.Id));
                writer.Write7BitEncodedInt(IdOf(n.DisplayName));
                writer.Write7BitEncodedInt(IdOf(n.SimpleName));
                writer.Write7BitEncodedInt(IdOf(n.Kind));
                writer.Write7BitEncodedInt(IdOf(n.Project));
                writer.Write7BitEncodedInt(IdOf(n.FilePath));
                writer.Write7BitEncodedInt(n.Line);
                writer.Write7BitEncodedInt(n.Column);
            }

            writer.Write7BitEncodedInt(doc.Edges.Length);
            foreach (var e in doc.Edges)
            {
                writer.Write7BitEncodedInt(IdOf(e.FromId));
                writer.Write7BitEncodedInt(IdOf(e.ToId));
                writer.Write((byte)e.Kind);
                writer.Write7BitEncodedInt(IdOf(e.FilePath));
                writer.Write7BitEncodedInt(e.Line);
                writer.Write7BitEncodedInt(e.Column);
                writer.Write(e.IsSemantic);
            }
        }
    }

    private List<DocumentEntry> ReadBinary(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadUInt32() != BinaryMagic || reader.ReadInt32() != BinaryVersion)
            throw new InvalidDataException("unsupported symbol edge index header");

        var stringCount = reader.Read7BitEncodedInt();
        if (stringCount < 0 || stringCount > stream.Length)
            throw new InvalidDataException("symbol edge index string table out of range");
        var strings = new string[stringCount];
        for (var i = 0; i < stringCount; i++)
            strings[i] = reader.ReadString();

        string StringAt(int idx) => (uint)idx < (uint)strings.Length
            ? strings[idx]
            : throw new InvalidDataException("symbol edge index string id out of range");

        var docCount = reader.Read7BitEncodedInt();
        if (docCount < 0 || docCount > stream.Length)
            throw new InvalidDataException("symbol edge index document table out of range");
        var result = new List<DocumentEntry>(docCount);
        for (var i = 0; i < docCount; i++)
        {
            var rel = reader.ReadString();
            var projectName = StringAt(reader.Read7BitEncodedInt());
            var length = reader.ReadInt64();
            var ticks = reader.ReadInt64();
            var checksum = reader.ReadString();
            var isSemantic = reader.ReadBoolean();

            var nodeCount = reader.Read7BitEncodedInt();
            if (nodeCount < 0 || nodeCount > stream.Length)
                throw new InvalidDataException("symbol edge index node count out of range");
            var nodes = nodeCount == 0 ? [] : new IndexedNode[nodeCount];
            for (var n = 0; n < nodeCount; n++)
            {
                nodes[n] = new IndexedNode(
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    reader.Read7BitEncodedInt(),
                    reader.Read7BitEncodedInt());
            }

            var edgeCount = reader.Read7BitEncodedInt();
            if (edgeCount < 0 || edgeCount > stream.Length)
                throw new InvalidDataException("symbol edge index edge count out of range");
            var edges = edgeCount == 0 ? [] : new IndexedEdge[edgeCount];
            for (var e = 0; e < edgeCount; e++)
            {
                edges[e] = new IndexedEdge(
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    (SymbolEdgeKind)reader.ReadByte(),
                    StringAt(reader.Read7BitEncodedInt()),
                    reader.Read7BitEncodedInt(),
                    reader.Read7BitEncodedInt(),
                    reader.ReadBoolean());
            }

            result.Add(new DocumentEntry(_root.PathOf(rel), projectName, length, ticks, checksum, isSemantic, nodes, edges));
        }

        return result;
    }
}
