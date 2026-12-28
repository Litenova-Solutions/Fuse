using Fuse.Paths;
namespace Fuse.Refactoring.Abstractions;

/// <summary>Plans compiler-verified in-memory C# refactorings and quick-fixes without mutating disk.</summary>
public interface ICodeRefactorer
{
    /// <summary>Plans a verified symbol rename at <paramref name="path"/>:<paramref name="line"/>:<paramref name="column"/>.</summary>
    Task<IReadOnlyDictionary<RepoPath, IReadOnlyList<TextReplacement>>> PlanRenameAsync(
        RepoPath path,
        int line,
        int column,
        string newName,
        CancellationToken cancellationToken);
}
