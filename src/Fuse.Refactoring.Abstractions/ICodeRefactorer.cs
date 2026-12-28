using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactoring.Abstractions;

/// <summary>Plans compiler-verified in-memory C# refactorings without mutating disk.</summary>
public interface ICodeRefactorer
{
    /// <summary>Plans a verified symbol rename at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/> in <paramref name="solution"/>.</summary>
    /// <param name="solution">The solution to plan against; it is never written to disk.</param>
    /// <param name="root">The repository owning <paramref name="path"/>, for canonical result paths.</param>
    /// <param name="path">The file holding the symbol to rename.</param>
    /// <param name="line">0-based line of the symbol.</param>
    /// <param name="column">0-based column of the symbol.</param>
    /// <param name="newName">The new identifier for the symbol.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The rename plan, or an empty plan when no symbol sits at the position.</returns>
    Task<WorkspaceEditPlan> PlanRenameAsync(
        Solution solution,
        RepoRoot root,
        RepoPath path,
        int line,
        int column,
        string newName,
        CancellationToken cancellationToken);
}
