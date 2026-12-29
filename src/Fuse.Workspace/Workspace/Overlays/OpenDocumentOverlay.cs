using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Fuse.Paths;
using Fuse.Workspace.Abstractions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Workspace.Overlays;

/// <summary>
///     Thread-safe per-client in-memory text overlay for open IDE buffers.
///     Disk-backed agent sessions never query this overlay, keeping interactive editor buffers strictly isolated.
/// </summary>
public sealed class OpenDocumentOverlay : IOpenDocumentOverlay
{
    private readonly ConcurrentDictionary<string, ClientOverlayState> _clients =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void SetDocument(string clientId, RepoPath path, string text, int version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(text);

        var state = _clients.GetOrAdd(clientId, static _ => new ClientOverlayState());
        if (state.Buffers.TryGetValue(path, out var existing)
            && existing.Matches(text))
        {
            if (existing.Version != version)
                state.Buffers[path] = existing with { Version = version };
            return;
        }

        var sourceText = SourceText.From(text, Encoding.UTF8);
        state.Buffers[path] = new OpenBuffer(text, sourceText, version);
        state.BumpRevision();
    }

    /// <inheritdoc />
    public bool TryApplyChanges(
        string clientId,
        RepoPath path,
        Func<SourceText?> loadBaseText,
        IReadOnlyList<(int StartLine, int StartCharacter, int EndLine, int EndCharacter, string NewText)> changes,
        int version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(loadBaseText);
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
            return true;

        var state = _clients.GetOrAdd(clientId, static _ => new ClientOverlayState());
        SourceText? current = state.Buffers.TryGetValue(path, out var existing)
            ? existing.SourceText
            : loadBaseText();
        if (current is null)
            return false;

        var updated = current;
        foreach (var (startLine, startChar, endLine, endChar, newText) in changes)
        {
            if (!TryToTextSpan(updated, startLine, startChar, endLine, endChar, out var span))
                return false;
            updated = updated.WithChanges(new TextChange(span, newText ?? ""));
        }

        state.Buffers[path] = new OpenBuffer(CachedText: null, updated, version);
        state.BumpRevision();
        return true;
    }

    /// <inheritdoc />
    public void RemoveDocument(string clientId, RepoPath path)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            return;

        if (_clients.TryGetValue(clientId, out var state) && state.Buffers.TryRemove(path, out _))
            state.BumpRevision();
    }

    /// <inheritdoc />
    public void ClearClient(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            return;

        _clients.TryRemove(clientId, out _);
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<RepoPath, string> GetClientBuffers(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId) || !_clients.TryGetValue(clientId, out var state) || state.Buffers.IsEmpty)
            return new Dictionary<RepoPath, string>();

        var snapshot = new Dictionary<RepoPath, string>(state.Buffers.Count);
        foreach (var (path, buffer) in state.Buffers)
            snapshot[path] = buffer.GetText();

        return snapshot;
    }

    /// <inheritdoc />
    public Solution ApplyTo(Solution solution, RepoRoot root, string clientId)
    {
        ArgumentNullException.ThrowIfNull(solution);
        if (string.IsNullOrWhiteSpace(clientId) || !_clients.TryGetValue(clientId, out var state) || state.Buffers.IsEmpty)
            return solution;

        var revision = state.Revision;
        if (state.TryGetCached(solution, revision, out var cached))
            return cached;

        var current = solution;
        foreach (var (path, buffer) in state.Buffers)
        {
            var documentIds = current.GetDocumentIdsWithFilePath(path.Absolute);
            if (documentIds.IsDefaultOrEmpty)
                continue;

            foreach (var documentId in documentIds)
            {
                var existingDoc = current.GetDocument(documentId);
                if (existingDoc is not null
                    && existingDoc.TryGetText(out var existingText)
                    && existingText.Length == buffer.SourceText.Length
                    && existingText.ContentEquals(buffer.SourceText))
                {
                    continue;
                }

                current = current.WithDocumentText(documentId, buffer.SourceText, PreservationMode.PreserveIdentity);
            }
        }

        state.StoreCached(solution, revision, current);
        return current;
    }

    private static bool TryToTextSpan(SourceText text, int startLine, int startChar, int endLine, int endChar, out TextSpan span)
    {
        span = default;
        var lines = text.Lines;
        if (lines.Count == 0)
            return false;

        if (startLine < 0 || endLine < startLine || startLine >= lines.Count)
            return false;

        var startLineInfo = lines[startLine];
        var startPos = Math.Clamp(startLineInfo.Start + Math.Max(0, startChar), startLineInfo.Start, text.Length);

        int endPos;
        if (endLine >= lines.Count)
        {
            endPos = text.Length;
        }
        else
        {
            var endLineInfo = lines[endLine];
            endPos = Math.Clamp(endLineInfo.Start + Math.Max(0, endChar), endLineInfo.Start, text.Length);
        }

        if (endPos < startPos)
            return false;

        span = TextSpan.FromBounds(startPos, endPos);
        return true;
    }

    private sealed record OpenBuffer(string? CachedText, SourceText SourceText, int Version)
    {
        public string GetText() => CachedText ?? SourceText.ToString();

        public bool Matches(string text) =>
            CachedText is not null
                ? string.Equals(CachedText, text, StringComparison.Ordinal)
                : SourceText.Length == text.Length && string.Equals(SourceText.ToString(), text, StringComparison.Ordinal);
    }

    private sealed class CachedSolutionEntry(long revision, Solution overlaid)
    {
        public long Revision { get; } = revision;

        public Solution Overlaid { get; } = overlaid;
    }

    private sealed class ClientOverlayState
    {
        private readonly Lock _cacheLock = new();
        private long _revision;
        private ConditionalWeakTable<Solution, CachedSolutionEntry> _cache = new();

        public ConcurrentDictionary<RepoPath, OpenBuffer> Buffers { get; } = new();

        public long Revision => Volatile.Read(ref _revision);

        public void BumpRevision()
        {
            Interlocked.Increment(ref _revision);
            lock (_cacheLock)
                _cache = new ConditionalWeakTable<Solution, CachedSolutionEntry>();
        }

        public bool TryGetCached(Solution baseSolution, long revision, out Solution overlaid)
        {
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(baseSolution, out var entry) && entry.Revision == revision)
                {
                    overlaid = entry.Overlaid;
                    return true;
                }
            }

            overlaid = null!;
            return false;
        }

        public void StoreCached(Solution baseSolution, long revision, Solution overlaid)
        {
            lock (_cacheLock)
            {
                if (Volatile.Read(ref _revision) != revision)
                    return;
                _cache.AddOrUpdate(baseSolution, new CachedSolutionEntry(revision, overlaid));
            }
        }
    }
}
