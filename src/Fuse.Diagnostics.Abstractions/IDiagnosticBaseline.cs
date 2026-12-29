using Fuse.Check.Model;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Diagnostics.Abstractions;

/// <summary>
///     HEAD's compiler and analyzer errors (the baseline), kept in memory and in the on-disk baseline store so a
///     check compares the working tree with HEAD without binding HEAD again. A baseline result whose analyzers did
///     not finish reports <c>AnalyzersFinished</c> false; only its compiler errors are complete.
/// </summary>
public interface IDiagnosticBaseline
{
    /// <summary>HEAD's errors in <paramref name="path"/> of <paramref name="baseline"/>, at baseline <paramref name="generation"/>.</summary>
    /// <param name="baseline">The baseline solution, holding each file as HEAD has it.</param>
    /// <param name="generation">The baseline generation the errors are keyed by.</param>
    /// <param name="path">The file to read HEAD's errors in.</param>
    /// <param name="cancellationToken">Cancels reading the baseline.</param>
    /// <returns>HEAD's errors in the file, and whether its analyzers finished.</returns>
    Task<(IReadOnlyList<CompilerError> Errors, bool AnalyzersFinished)> GetFileBaselineAsync(Solution baseline, int generation, RepoPath path, CancellationToken cancellationToken);

    /// <summary>HEAD's errors in every file of <paramref name="baselineProject"/>.</summary>
    /// <param name="baselineProject">The project at HEAD, in the baseline view.</param>
    /// <param name="generation">The baseline generation the errors are keyed by.</param>
    /// <param name="cancellationToken">Cancels reading the baseline.</param>
    /// <returns>HEAD's errors in the project, and whether its analyzers finished.</returns>
    Task<(IReadOnlyList<CompilerError> Errors, bool AnalyzersFinished)> GetProjectBaselineAsync(Project baselineProject, int generation, CancellationToken cancellationToken);

    /// <summary>
    ///     Binds <paramref name="baselineProject"/> at HEAD and keeps its finished results in the baseline store, so a
    ///     later check reads them instead of binding HEAD again.
    /// </summary>
    /// <param name="baselineProject">The project at HEAD, in the baseline view.</param>
    /// <param name="generation">The baseline generation the results are keyed by.</param>
    /// <param name="cancellationToken">Cancels the warm.</param>
    /// <returns>True when the project has compilation-wide analyzers whose finished results were stored.</returns>
    Task<bool> FillStoreAsync(Project baselineProject, int generation, CancellationToken cancellationToken);

    /// <summary>Releases what a fill or a check built over <paramref name="baselineProject"/> at <paramref name="generation"/>; results kept in the store stay readable.</summary>
    /// <param name="baselineProject">The project at HEAD, in the baseline view.</param>
    /// <param name="generation">The baseline generation to release.</param>
    void ReleaseBaselineProject(Project baselineProject, int generation);
}
