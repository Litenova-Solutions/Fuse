using Fuse.Check.Model;
using Fuse.Paths;
namespace Fuse.Diagnostics.Abstractions;

/// <summary>Computes the compiler and analyzer errors the working tree introduced since HEAD for a repository.</summary>
public interface ICodeChecker
{
    /// <summary>
    ///     The errors in <paramref name="paths"/> that HEAD does not have, ordered by file and position. The answer is
    ///     capped as a check's answer is, so it holds the first errors, not every error found.
    /// </summary>
    /// <param name="paths">The files to check, usually the ones an agent has just edited.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The introduced errors in the named files.</returns>
    Task<IReadOnlyList<CompilerError>> GetDocumentDiagnosticsAsync(IReadOnlyList<RepoPath> paths, CancellationToken cancellationToken);
}
