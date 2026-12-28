using Fuse.Check.Model;
using Fuse.Paths;
namespace Fuse.Diagnostics.Abstractions;

/// <summary>Computes full and HEAD-introduced compiler and analyzer diagnostics for a repository.</summary>
public interface ICodeChecker
{
    /// <summary>Returns compiler and analyzer diagnostics for <paramref name="paths"/>.</summary>
    Task<IReadOnlyList<CompilerError>> GetDocumentDiagnosticsAsync(IReadOnlyList<RepoPath> paths, CancellationToken cancellationToken);
}
