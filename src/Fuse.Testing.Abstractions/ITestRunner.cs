using Fuse.Paths;
namespace Fuse.Testing.Abstractions;

/// <summary>Plans the test runs the working-tree changes affect, as one summary beside the affected test projects.</summary>
public interface ITestRunner
{
    /// <summary>Plans the runs <paramref name="changedPaths"/> affect and summarizes the selection.</summary>
    Task<TestPlanSummary> PlanAsync(IReadOnlyList<RepoPath> changedPaths, CancellationToken cancellationToken);
}
