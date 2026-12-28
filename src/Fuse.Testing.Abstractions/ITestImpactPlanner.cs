using Fuse.Paths;
namespace Fuse.Testing.Abstractions;

/// <summary>Identifies affected test projects and test classes for a set of changed repository paths.</summary>
public interface ITestImpactPlanner
{
    /// <summary>Returns repository-relative test project paths affected by <paramref name="changedPaths"/>.</summary>
    Task<IReadOnlyList<RepoPath>> FindAffectedTestProjectsAsync(IReadOnlyList<RepoPath> changedPaths, CancellationToken cancellationToken);
}
