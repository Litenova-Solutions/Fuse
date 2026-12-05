using Fuse.Paths;
namespace Fuse.Refactor.Model;

/// <summary>Planned file move or rename, guarded by the source file's base SHA-256 hash.</summary>
/// <param name="Source">Original canonical repository path.</param>
/// <param name="Target">Destination canonical repository path.</param>
/// <param name="BaseSha256">Hex SHA-256 of the decoded source text at planning time.</param>
internal sealed record PlannedFileMove(
    RepoPath Source,
    RepoPath Target,
    string BaseSha256);
