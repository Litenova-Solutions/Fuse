namespace Fuse.Protocol.Refactor;

/// <summary>Wire request for <c>fuse refactor</c> planning and verification.</summary>
/// <param name="Operation">The refactoring operation or batch to plan.</param>
/// <param name="Session">Active caller session name for ownership conflict checks, or null.</param>
/// <param name="IncludeDiff">True to compute and return a git-style unified diff on the plan.</param>
internal sealed record RefactorPlanRequest(
    RefactorOpSpec Operation,
    string? Session = null,
    bool IncludeDiff = false);
