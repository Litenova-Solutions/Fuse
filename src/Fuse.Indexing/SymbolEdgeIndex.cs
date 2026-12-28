using System.Text;
using Fuse.Indexing.Abstractions;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Workspace.Indexing;

/// <summary>
///     Persistent per-document symbol adjacency index backed by Roslyn semantic models with syntax-only fallback.
///     Populates lazily on compiled documents, invalidates incrementally by file length, timestamp, and checksum,
///     and releases its in-memory maps when idle via <see cref="ReleaseIdleAll"/> and <see cref="ReleaseIdle"/>.
/// </summary>
/// <remarks>
///     Composition root only: extraction lives in <see cref="SymbolEdgeExtractor"/>, the in-memory aggregate in
///     <see cref="SymbolEdgeGraph"/>, and FEDX persistence in <see cref="SymbolEdgeBinaryStore"/>.
/// </remarks>
internal sealed class SymbolEdgeIndex : ISymbolEdgeGraph
{
    private static readonly Lock LiveLock = new();
    private static readonly List<WeakReference<SymbolEdgeIndex>> Live = [];

    private readonly RepoRoot _root;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly Lock _reloadLock = new();
    private readonly SymbolEdgeGraph _graph;
    private readonly SymbolEdgeExtractor _extractor;
    private readonly SymbolEdgeBinaryStore _store;

    private bool _dirty;
    private bool _writeLogged;
    private string? _lastKey;
    private int _released;

    /// <summary>Creates a symbol edge index scoped to <paramref name="root"/>.</summary>
    /// <param name="root">The repository whose shared state directory persists the index.</param>
    /// <param name="log">Optional diagnostic logger.</param>
    public SymbolEdgeIndex(RepoRoot root, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        _root = root;
        _log = log ?? (_ => { });
        _graph = new SymbolEdgeGraph(root);
        _extractor = new SymbolEdgeExtractor(_graph.GetDocument);
        _store = new SymbolEdgeBinaryStore(root);
        RegisterLive(this);
    }

    /// <summary>Number of indexed documents currently held in memory.</summary>
    internal int DocumentCount => _graph.DocumentCount;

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
        var dropped = _graph.ReleaseAll();
        lock (_lock)
        {
            if (dropped == 0 && !_dirty)
                return 0;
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

                var (length, writtenTicks) = SymbolEdgeExtractor.ReadFileStamp(repoPath.Absolute);
                if (_graph.IsCurrent(repoPath, length, writtenTicks, requireSemantic: true))
                    continue;

                staleDocs.Add((document, repoPath, length, writtenTicks));
            }
        }

        if (staleDocs.Count == 0)
            return;

        var updates = new List<SymbolEdgeDocumentEntry>(staleDocs.Count);
        foreach (var (document, repoPath, length, writtenTicks) in staleDocs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = await _extractor.ExtractDocumentEntryAsync(
                document, repoPath, length, writtenTicks, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
                updates.Add(entry);
        }

        if (updates.Count > 0)
        {
            _graph.ApplyDocuments(updates);
            string effectiveKey;
            lock (_lock)
            {
                _dirty = true;
                _lastKey = persistenceKey ?? _lastKey ?? "workspace";
                effectiveKey = _lastKey;
            }

            SaveIfDirty(effectiveKey);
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

        var updates = new List<SymbolEdgeDocumentEntry>();
        foreach (var (repoPath, projectName) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (length, writtenTicks) = SymbolEdgeExtractor.ReadFileStamp(repoPath.Absolute);
            if (length < 0)
                continue;
            if (_graph.IsCurrent(repoPath, length, writtenTicks, requireSemantic: false))
                continue;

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
            var checksum = SymbolEdgeExtractor.TextChecksum(text);
            updates.Add(SymbolEdgeSyntaxExtractor.ExtractSyntaxOnly(repoPath, projectName, length, writtenTicks, checksum, root));
        }

        if (updates.Count > 0)
        {
            _graph.ApplyDocuments(updates);
            lock (_lock)
            {
                _dirty = true;
                _lastKey = persistenceKey ?? _lastKey ?? "workspace";
            }
        }
    }

    /// <summary>Returns the canonical symbol id of <paramref name="symbol"/> used across the edge index.</summary>
    /// <param name="symbol">The Roslyn symbol.</param>
    /// <returns>The stable canonical id.</returns>
    internal static string CanonicalIdOf(ISymbol symbol) => SymbolEdgeIdentity.CanonicalIdOf(symbol);

    /// <summary>Returns the indexed node for <paramref name="symbolId"/>, or null when absent.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    internal IndexedNode? GetNode(string symbolId)
    {
        ReloadIfReleased();
        return _graph.GetNode(symbolId);
    }

    /// <summary>Returns a snapshot of outgoing edges from <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    internal IReadOnlyList<IndexedEdge> GetOutgoing(string symbolId)
    {
        ReloadIfReleased();
        return _graph.GetOutgoing(symbolId);
    }

    /// <summary>Returns a snapshot of incoming edges targeting <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    internal IReadOnlyList<IndexedEdge> GetIncoming(string symbolId)
    {
        ReloadIfReleased();
        return _graph.GetIncoming(symbolId);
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
        return _graph.FindNodeIds(query);
    }

    /// <summary>Returns incoming caller edges targeting <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    public IReadOnlyList<SymbolCallEdge> GetIncomingCalls(string symbolId)
    {
        ReloadIfReleased();
        return _graph.GetIncomingCalls(symbolId);
    }

    /// <summary>Returns outgoing callee edges originating from <paramref name="symbolId"/>.</summary>
    /// <param name="symbolId">Canonical symbol id.</param>
    public IReadOnlyList<SymbolCallEdge> GetOutgoingCalls(string symbolId)
    {
        ReloadIfReleased();
        return _graph.GetOutgoingCalls(symbolId);
    }

    /// <summary>Saves any pending updates to disk under the shared state directory.</summary>
    /// <param name="key">Cache key naming the binary file, or null to use the last active key.</param>
    internal void SaveIfDirty(string? key = null)
    {
        List<SymbolEdgeDocumentEntry> snapshot;
        string effectiveKey;
        lock (_lock)
        {
            if (!_dirty)
                return;
            effectiveKey = key ?? _lastKey ?? "workspace";
            snapshot = _graph.SnapshotDocuments();
            _dirty = false;
        }

        try
        {
            _store.Save(_store.FilePathFor(effectiveKey), snapshot);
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

    private void EnsureLoaded(string? key)
    {
        ReloadIfReleased();
        var effectiveKey = key ?? _lastKey ?? "workspace";
        lock (_lock)
        {
            if (_graph.HasDocuments || string.Equals(_lastKey, effectiveKey, StringComparison.Ordinal))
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
        var path = _store.FilePathFor(key);
        if (!File.Exists(path))
            return;
        try
        {
            var loaded = _store.ReadBinary(path);
            if (_graph.TryLoadDocuments(loaded))
            {
                lock (_lock)
                    _dirty = false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log($"symbol edge index load skipped: {e.Message}");
        }
    }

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
}
