using Fuse.Paths;
namespace Fuse.Repository.Abstractions;

/// <summary>
///     Version-control capability boundary for a repository root: resolves the current HEAD revision,
///     lists tracked and changed working-tree paths, and reads file content at HEAD.
/// </summary>
public interface IRepositoryVcs
{
    /// <summary>Reads the current HEAD commit hash, or null when the repository has no commits.</summary>
    /// <param name="root">The repository root to inspect.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    Task<string?> GetHeadRevisionAsync(RepoRoot root, CancellationToken cancellationToken);

    /// <summary>Reads repository-relative paths changed relative to HEAD.</summary>
    /// <param name="root">The repository root to inspect.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    Task<IReadOnlyList<RepoPath>> GetChangedPathsAsync(RepoRoot root, CancellationToken cancellationToken);

    /// <summary>Reads the UTF-8 content of <paramref name="path"/> at HEAD, or null when absent at HEAD.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="path">The repository-relative file path.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<string?> ReadAtHeadAsync(RepoRoot root, RepoPath path, CancellationToken cancellationToken);
}
