namespace Fuse.Protocol.Refactor;

/// <summary>One conflict preventing a refactoring plan from applying cleanly.</summary>
/// <param name="Kind">Conflict category name (such as SessionOwnership, SurfaceGuard, NameCollision, AmbiguousUsing, MissingProjectReference, DestinationExists, or OutOfRepository).</param>
/// <param name="Path">Repository-relative path where the conflict occurred.</param>
/// <param name="Message">Human-readable description naming the fix or conflicting owner.</param>
internal sealed record ReportedRefactorConflict(
    string Kind,
    string Path,
    string Message);
