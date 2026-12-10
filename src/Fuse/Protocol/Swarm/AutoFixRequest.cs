namespace Fuse.Protocol.Swarm;

/// <summary>
///     Input for deterministic in-memory Roslyn auto-fixing (<c>fuse fix</c> and <c>fuse gate --autofix</c>).
///     Answered with <see cref="Fuse.Protocol.Analysis.EngineResponse.RefactorPlanned"/> so the client applies
///     verified fixes through <c>RefactorApplier</c> while keeping the engine strictly read-only.
/// </summary>
/// <param name="Session">Optional session id whose files to fix and check for ownership conflicts.</param>
/// <param name="Paths">Optional repository-relative or absolute paths/patterns restricting which files to fix; empty fixes all changed files in scope.</param>
/// <param name="IncludeDiff">True to populate <c>UnifiedDiff</c> on the returned refactoring plan.</param>
internal sealed record AutoFixRequest(
    string? Session = null,
    string[]? Paths = null,
    bool IncludeDiff = false)
{
    /// <summary>Optional path filters. Empty means every changed file in the session or working tree.</summary>
    public string[] Paths { get; init; } = Paths ?? [];
}
