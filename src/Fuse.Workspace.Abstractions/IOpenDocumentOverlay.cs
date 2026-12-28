using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Workspace.Abstractions;

/// <summary>
///     Tracks unsaved in-memory text buffers opened by interactive IDE clients (such as LSP sessions),
///     strictly isolated per client so agent sessions continue reading strict disk truth.
/// </summary>
public interface IOpenDocumentOverlay
{
    /// <summary>Records or updates an open document buffer for <paramref name="clientId"/>.</summary>
    void SetDocument(string clientId, RepoPath path, string text, int version);

    /// <summary>Removes one closed document buffer for <paramref name="clientId"/>.</summary>
    void RemoveDocument(string clientId, RepoPath path);

    /// <summary>Removes all buffers owned by <paramref name="clientId"/> when an LSP session exits.</summary>
    void ClearClient(string clientId);

    /// <summary>Returns the current open buffers held for <paramref name="clientId"/>.</summary>
    IReadOnlyDictionary<RepoPath, string> GetClientBuffers(string clientId);

    /// <summary>Applies all open buffers of <paramref name="clientId"/> onto <paramref name="solution"/> in memory.</summary>
    Solution ApplyTo(Solution solution, RepoRoot root, string clientId);
}
