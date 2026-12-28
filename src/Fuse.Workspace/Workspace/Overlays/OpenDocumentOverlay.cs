using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<RepoPath, OpenBuffer>> _clients =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void SetDocument(string clientId, RepoPath path, string text, int version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(text);

        var buffers = _clients.GetOrAdd(clientId, static _ => new ConcurrentDictionary<RepoPath, OpenBuffer>());
        buffers[path] = new OpenBuffer(text, version);
    }

    /// <inheritdoc />
    public void RemoveDocument(string clientId, RepoPath path)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            return;

        if (_clients.TryGetValue(clientId, out var buffers))
            buffers.TryRemove(path, out _);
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
        if (string.IsNullOrWhiteSpace(clientId) || !_clients.TryGetValue(clientId, out var buffers) || buffers.IsEmpty)
            return new Dictionary<RepoPath, string>();

        var snapshot = new Dictionary<RepoPath, string>(buffers.Count);
        foreach (var (path, buffer) in buffers)
            snapshot[path] = buffer.Text;

        return snapshot;
    }

    /// <inheritdoc />
    public Solution ApplyTo(Solution solution, RepoRoot root, string clientId)
    {
        ArgumentNullException.ThrowIfNull(solution);
        if (string.IsNullOrWhiteSpace(clientId) || !_clients.TryGetValue(clientId, out var buffers) || buffers.IsEmpty)
            return solution;

        var current = solution;
        foreach (var (path, buffer) in buffers)
        {
            var documentIds = current.GetDocumentIdsWithFilePath(path.Absolute);
            if (documentIds.IsDefaultOrEmpty)
                continue;

            var sourceText = SourceText.From(buffer.Text, Encoding.UTF8);
            foreach (var documentId in documentIds)
                current = current.WithDocumentText(documentId, sourceText, PreservationMode.PreserveIdentity);
        }

        return current;
    }

    private sealed record OpenBuffer(string Text, int Version);
}
