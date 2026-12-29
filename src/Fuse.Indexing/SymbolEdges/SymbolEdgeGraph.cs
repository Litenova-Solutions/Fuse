using Fuse.Indexing.Abstractions;
using Fuse.Paths;
namespace Fuse.Workspace.Indexing;

/// <summary>
///     The in-memory symbol edge aggregate: per-document entries plus the rebuilt node and adjacency maps
///     that answer incoming and outgoing call queries. Holds no extraction or persistence logic.
/// </summary>
internal sealed class SymbolEdgeGraph : ISymbolEdgeGraph
{
    private readonly RepoRoot _root;
    private readonly Lock _lock = new();

    private readonly Dictionary<RepoPath, SymbolEdgeDocumentEntry> _documents = [];
    private readonly Dictionary<string, IndexedNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IndexedEdge>> _outgoing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IndexedEdge>> _incoming = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _simpleNameToIds = new(StringComparer.OrdinalIgnoreCase);

    internal SymbolEdgeGraph(RepoRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        _root = root;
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

    /// <summary>True when any document entry is held in memory.</summary>
    internal bool HasDocuments
    {
        get
        {
            lock (_lock)
                return _documents.Count > 0;
        }
    }

    /// <summary>Returns the entry held for <paramref name="path"/>, or null when none is held.</summary>
    /// <param name="path">The document path.</param>
    internal SymbolEdgeDocumentEntry? GetDocument(RepoPath path)
    {
        lock (_lock)
            return _documents.TryGetValue(path, out var entry) ? entry : null;
    }

    /// <summary>True when the entry for <paramref name="path"/> was scanned from the given file stamp.</summary>
    /// <param name="path">The document path.</param>
    /// <param name="length">Current file length.</param>
    /// <param name="writtenTicks">Current file write ticks.</param>
    /// <param name="requireSemantic">True when only semantic entries count as current.</param>
    internal bool IsCurrent(RepoPath path, long length, long writtenTicks, bool requireSemantic)
    {
        lock (_lock)
        {
            return _documents.TryGetValue(path, out var existing)
                && (!requireSemantic || existing.IsSemantic)
                && existing.Length == length
                && existing.WrittenTicks == writtenTicks
                && length >= 0;
        }
    }

    /// <summary>Merges <paramref name="updates"/> into the held entries and rebuilds the adjacency maps.</summary>
    /// <param name="updates">Entries replacing any held entry for the same path.</param>
    internal void ApplyDocuments(IReadOnlyList<SymbolEdgeDocumentEntry> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        lock (_lock)
        {
            foreach (var update in updates)
                _documents[update.Path] = update;
            RebuildAdjacencyLocked();
        }
    }

    /// <summary>Holds <paramref name="loaded"/> entries when no entry is held yet, rebuilding the adjacency maps.</summary>
    /// <param name="loaded">Entries read from disk.</param>
    /// <returns>True when the entries were held; false when entries were already held.</returns>
    internal bool TryLoadDocuments(IReadOnlyList<SymbolEdgeDocumentEntry> loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        lock (_lock)
        {
            if (_documents.Count > 0)
                return false;
            foreach (var entry in loaded)
                _documents[entry.Path] = entry;
            RebuildAdjacencyLocked();
            return true;
        }
    }

    /// <summary>Returns a snapshot of the held entries ordered by path, for persistence.</summary>
    internal List<SymbolEdgeDocumentEntry> SnapshotDocuments()
    {
        lock (_lock)
            return [.. _documents.Values.OrderBy(d => d.Path.Relative, StringComparer.Ordinal)];
    }

    /// <summary>Drops every held entry and returns how many documents were dropped.</summary>
    internal int ReleaseAll()
    {
        lock (_lock)
        {
            if (_documents.Count == 0)
                return 0;
            var dropped = _documents.Count;
            ClearLocked();
            return dropped;
        }
    }

    /// <summary>Returns the indexed node for <paramref name="symbolId"/>, or null when absent.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    internal IndexedNode? GetNode(string symbolId)
    {
        ArgumentNullException.ThrowIfNull(symbolId);
        lock (_lock)
            return _nodes.TryGetValue(symbolId, out var node) ? node : null;
    }

    /// <summary>Returns a snapshot of outgoing edges from <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    internal IReadOnlyList<IndexedEdge> GetOutgoing(string symbolId)
    {
        ArgumentNullException.ThrowIfNull(symbolId);
        lock (_lock)
            return _outgoing.TryGetValue(symbolId, out var edges) ? [.. edges] : [];
    }

    /// <summary>Returns a snapshot of incoming edges targeting <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    internal IReadOnlyList<IndexedEdge> GetIncoming(string symbolId)
    {
        ArgumentNullException.ThrowIfNull(symbolId);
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
        ArgumentNullException.ThrowIfNull(query);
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

    /// <summary>Returns incoming caller edges targeting <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    public IReadOnlyList<SymbolCallEdge> GetIncomingCalls(string symbolId)
    {
        ArgumentNullException.ThrowIfNull(symbolId);
        var incoming = GetIncoming(symbolId);
        var result = new List<SymbolCallEdge>(incoming.Count);
        foreach (var edge in incoming)
            result.Add(ToCallEdge(edge, GetNode(edge.FromId) ?? PlaceholderNode(edge.FromId)));
        return result;
    }

    /// <summary>Returns outgoing callee edges originating from <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    public IReadOnlyList<SymbolCallEdge> GetOutgoingCalls(string symbolId)
    {
        ArgumentNullException.ThrowIfNull(symbolId);
        var outgoing = GetOutgoing(symbolId);
        var result = new List<SymbolCallEdge>(outgoing.Count);
        foreach (var edge in outgoing)
            result.Add(ToCallEdge(edge, GetNode(edge.ToId) ?? PlaceholderNode(edge.ToId)));
        return result;
    }

    private SymbolCallEdge ToCallEdge(IndexedEdge edge, IndexedNode related) =>
        new()
        {
            FromSymbolId = edge.FromId,
            ToSymbolId = edge.ToId,
            DisplayName = related.DisplayName,
            Kind = related.Kind,
            FilePath = _root.PathOf(edge.FilePath),
            Line = edge.Line,
            Column = edge.Column,
        };

    private static IndexedNode PlaceholderNode(string id) =>
        new(id, DisplayNameFromId(id), SimpleNameFromDisplay(DisplayNameFromId(id)), "symbol", "", "", 0, 0);

    private void ClearLocked()
    {
        _documents.Clear();
        _nodes.Clear();
        _outgoing.Clear();
        _incoming.Clear();
        _simpleNameToIds.Clear();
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
                AddSimpleNameLocked(node.SimpleName, node.Id);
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
        AddSimpleNameLocked(simple, id);
    }

    private void AddSimpleNameLocked(string simpleName, string id)
    {
        if (string.IsNullOrEmpty(simpleName))
            return;
        if (!_simpleNameToIds.TryGetValue(simpleName, out var ids))
        {
            ids = new HashSet<string>(StringComparer.Ordinal);
            _simpleNameToIds[simpleName] = ids;
        }

        ids.Add(id);
    }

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
}
