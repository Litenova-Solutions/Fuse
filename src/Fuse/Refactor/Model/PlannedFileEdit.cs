using Fuse.Paths;
namespace Fuse.Refactor.Model;

/// <summary>Planned text edits for one file, guarded by its base SHA-256 hash.</summary>
/// <param name="Path">Canonical repository path of the edited file (destination path when also moved).</param>
/// <param name="BaseSha256">Hex SHA-256 of the decoded base text at planning time.</param>
/// <param name="Edits">Non-overlapping span edits ordered by ascending start offset.</param>
internal sealed record PlannedFileEdit(
    RepoPath Path,
    string BaseSha256,
    IReadOnlyList<RefactorSpanEdit> Edits);
