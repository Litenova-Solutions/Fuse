using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactoring.Abstractions;

/// <summary>Plans deterministic in-memory quick-fixes for the scoped files without mutating disk.</summary>
public interface IQuickFixPlanner
{
    /// <summary>Plans the verified quick-fixes for <paramref name="targets"/> in <paramref name="solution"/>.</summary>
    /// <param name="solution">The solution to transform; it is never written to disk.</param>
    /// <param name="root">The repository owning <paramref name="targets"/>.</param>
    /// <param name="targets">C# files or directories to fix, as canonical repository paths.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The verified quick-fix plan, empty when no fix verifies.</returns>
    Task<WorkspaceEditPlan> PlanQuickFixesAsync(
        Solution solution,
        RepoRoot root,
        IReadOnlyList<RepoPath> targets,
        CancellationToken cancellationToken);
}
