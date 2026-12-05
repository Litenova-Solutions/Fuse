namespace Fuse.Protocol.Refactor;

/// <summary>Planned file move or rename, guarded by the source file's base SHA-256 hash.</summary>
/// <param name="SourcePath">Original repository-relative file path.</param>
/// <param name="TargetPath">Destination repository-relative file path.</param>
/// <param name="BaseSha256">Hex SHA-256 of the source file text at planning time.</param>
internal sealed record PlannedMove(
    string SourcePath,
    string TargetPath,
    string BaseSha256);
