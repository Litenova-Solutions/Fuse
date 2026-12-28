namespace Fuse.Workspace.Generations;

/// <summary>
///     The live <see cref="RepoWorkspace"/> instances of this process, held weakly so the registry itself keeps
///     nothing alive. An idle engine releases every live workspace's cheaply rebuilt caches through it.
/// </summary>
internal sealed class LiveWorkspaceRegistry
{
    private readonly Lock _liveLock = new();
    private readonly List<WeakReference<RepoWorkspace>> _live = [];

    /// <summary>Registers <paramref name="workspace"/> as live, pruning entries no process keeps alive any more.</summary>
    public void Register(RepoWorkspace workspace)
    {
        lock (_liveLock)
        {
            for (var i = _live.Count - 1; i >= 0; i--)
            {
                if (!_live[i].TryGetTarget(out _))
                    _live.RemoveAt(i);
            }

            _live.Add(new WeakReference<RepoWorkspace>(workspace));
        }
    }

    /// <summary>Removes <paramref name="workspace"/> from the live set.</summary>
    public void Unregister(RepoWorkspace workspace)
    {
        lock (_liveLock)
        {
            for (var i = _live.Count - 1; i >= 0; i--)
            {
                if (!_live[i].TryGetTarget(out var target) || ReferenceEquals(target, workspace))
                    _live.RemoveAt(i);
            }
        }
    }

    /// <summary>Releases every live workspace's cheaply rebuilt caches, so an idle engine returns that memory.</summary>
    public void ReleaseIdleAll()
    {
        List<RepoWorkspace> targets;
        lock (_liveLock)
        {
            targets = [];
            for (var i = _live.Count - 1; i >= 0; i--)
            {
                if (_live[i].TryGetTarget(out var target))
                    targets.Add(target);
                else
                    _live.RemoveAt(i);
            }
        }

        foreach (var target in targets)
            target.ReleaseIdle();
    }
}
