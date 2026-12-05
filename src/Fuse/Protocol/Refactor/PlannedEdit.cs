namespace Fuse.Protocol.Refactor;

/// <summary>Planned text edits for one file, guarded by its base SHA-256 hash.</summary>
/// <param name="Path">Repository-relative file path (post-move path when combined with a move).</param>
/// <param name="BaseSha256">Hex SHA-256 of the base file text at planning time.</param>
/// <param name="Edits">Non-overlapping span edits ordered by ascending start offset.</param>
internal sealed record PlannedEdit(
    string Path,
    string BaseSha256,
    TextSpanEdit[] Edits)
{
    /// <summary>Ordered span edits, never null after deserialization.</summary>
    public TextSpanEdit[] Edits { get; init; } = Edits ?? [];
}
