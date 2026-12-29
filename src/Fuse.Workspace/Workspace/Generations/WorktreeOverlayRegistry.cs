using System.Collections.Concurrent;
using Fuse.Paths;
namespace Fuse.Workspace.Generations;

/// <summary>
///     The worktree overlays one <see cref="RepoWorkspace"/> hypervisor holds: the primary overlay it opened with,
///     and one secondary overlay per registered worktree of the same repository, sharing the primary's immutable
///     HEAD resources. A root from a different repository's pipe is rejected at registration.
/// </summary>
internal sealed class WorktreeOverlayRegistry : IDisposable
{
    private readonly RepoRoot _root;
    private readonly WorktreeOverlay _primary;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, WorktreeOverlay> _overlays = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _registerLock = new(1, 1);

    public WorktreeOverlayRegistry(RepoRoot root, WorktreeOverlay primary, Action<string> log)
    {
        _root = root;
        _primary = primary;
        _log = log;
    }

    /// <summary>The primary worktree overlay opened when the hypervisor was created.</summary>
    public WorktreeOverlay Primary => _primary;

    /// <summary>Snapshot of all worktree overlays registered on this hypervisor, primary first.</summary>
    public IReadOnlyCollection<WorktreeOverlay> Worktrees => [_primary, .. _overlays.Values];

    /// <summary>
    ///     Registers or retrieves the <see cref="WorktreeOverlay"/> for <paramref name="worktreeRoot"/>, sharing this
    ///     hypervisor's immutable HEAD resources. Rejects roots from a different repository.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="worktreeRoot"/> belongs to a different repository pipe.</exception>
    public async Task<WorktreeOverlay> RegisterWorktreeAsync(RepoRoot worktreeRoot, CancellationToken cancellationToken)
    {
        if (!string.Equals(worktreeRoot.PipeName, _root.PipeName, StringComparison.Ordinal))
            throw new ArgumentException($"Worktree '{worktreeRoot.Path}' belongs to engine '{worktreeRoot.PipeName}', expected '{_root.PipeName}'.", nameof(worktreeRoot));

        if (string.Equals(worktreeRoot.StateDirectory, _root.StateDirectory, StringComparison.Ordinal))
            return _primary;

        if (_overlays.TryGetValue(worktreeRoot.StateDirectory, out var existing))
            return existing;

        await _registerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_overlays.TryGetValue(worktreeRoot.StateDirectory, out existing))
                return existing;

            var overlay = new WorktreeOverlay(worktreeRoot, _log, _primary.ResourceCache)
            {
                UseSummaries = _primary.UseSummaries,
            };
            await overlay.InitializeAsync(cancellationToken).ConfigureAwait(false);
            _overlays[worktreeRoot.StateDirectory] = overlay;
            _log($"registered worktree overlay: {worktreeRoot.Path}");
            return overlay;
        }
        finally
        {
            _registerLock.Release();
        }
    }

    /// <summary>Returns the registered <see cref="WorktreeOverlay"/> for <paramref name="worktreeRoot"/>, or null when unregistered.</summary>
    public WorktreeOverlay? GetWorktree(RepoRoot worktreeRoot)
    {
        if (string.Equals(worktreeRoot.StateDirectory, _root.StateDirectory, StringComparison.Ordinal))
            return _primary;
        return _overlays.TryGetValue(worktreeRoot.StateDirectory, out var overlay) ? overlay : null;
    }

    /// <summary>Attempts to retrieve the registered overlay for <paramref name="worktreeRoot"/>.</summary>
    public bool TryGetWorktree(RepoRoot worktreeRoot, out WorktreeOverlay? overlay)
    {
        overlay = GetWorktree(worktreeRoot);
        return overlay is not null;
    }

    /// <summary>Unregisters and disposes a secondary worktree overlay when its session ends or worktree is deleted.</summary>
    /// <returns>True when a secondary overlay was removed; false for the primary overlay or unknown roots.</returns>
    public bool UnregisterWorktree(RepoRoot worktreeRoot)
    {
        if (string.Equals(worktreeRoot.StateDirectory, _root.StateDirectory, StringComparison.Ordinal))
            return false;
        if (!_overlays.TryRemove(worktreeRoot.StateDirectory, out var overlay))
            return false;
        overlay.Dispose();
        return true;
    }

    /// <summary>Disposes the primary overlay and every secondary overlay, primary first.</summary>
    public void Dispose()
    {
        _primary.Dispose();
        foreach (var overlay in _overlays.Values)
            overlay.Dispose();
        _overlays.Clear();
        _registerLock.Dispose();
    }
}
