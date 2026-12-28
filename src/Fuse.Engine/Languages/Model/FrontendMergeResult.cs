namespace Fuse.Languages.Model;

/// <summary>Outcome of an AST-based three-way merge for a frontend source file.</summary>
/// <param name="Merged">True when the merge succeeded and passed semantic verification without conflicts.</param>
/// <param name="MergedContent">Merged UTF-8 file text when <paramref name="Merged"/> is true.</param>
/// <param name="ConflictReason">Specific conflict reason when <paramref name="Merged"/> is false.</param>
internal sealed record FrontendMergeResult(
    bool Merged,
    string? MergedContent = null,
    string? ConflictReason = null);
