namespace Fuse.Judge.Merge;

/// <summary>What a three-way semantic merge of one file gives: the merged text, or why the texts conflict.</summary>
/// <param name="Merged">True when the texts merged into one text.</param>
/// <param name="Text">The merged text, or null when the texts conflicted.</param>
/// <param name="ConflictReason">Why the texts conflicted, naming the member and the line range in the base text, or null when they merged.</param>
internal sealed record SemanticMergeResult(bool Merged, string? Text, string? ConflictReason);
