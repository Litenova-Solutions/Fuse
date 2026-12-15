namespace Fuse.Operations.Worktrees;

/// <summary>
///     One managed worktree in a plan pool: a numbered <c>slot-&lt;n&gt;</c> a claimed slice works in, or the plan's
///     <c>integration</c> worktree that verified slices land into. The slot lives under the shared repository state
///     directory (see <see cref="WorktreePool"/>), never inside the main working tree.
/// </summary>
/// <param name="SlotName">The slot name (<c>slot-1</c> through <c>slot-256</c>, or <c>integration</c>).</param>
/// <param name="Path">The absolute directory of the worktree.</param>
/// <param name="Registered">True when <c>git worktree list</c> names this directory.</param>
/// <param name="Exists">True when the directory exists on disk.</param>
internal sealed record WorktreeSlot(string SlotName, string Path, bool Registered, bool Exists)
{
    /// <summary>The slot number, or null for the integration worktree.</summary>
    public int? Number => WorktreePool.TrySlotNumber(SlotName, out var number) ? number : null;

    /// <summary>True when the directory exists but git has no registration for it: the remains of a removal a crash interrupted.</summary>
    public bool IsOrphan => Exists && !Registered;

    /// <summary>True when git still registers the worktree but its directory is gone.</summary>
    public bool IsStaleRegistration => !Exists && Registered;
}
