using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.AutoFix;

/// <summary>Counts compilation errors and isolates the files whose own fixes introduce a new compiler error.</summary>
internal sealed class AutoFixErrorValidator
{
    private readonly SolutionFileReverter _reverter;

    internal AutoFixErrorValidator(SolutionFileReverter reverter)
    {
        ArgumentNullException.ThrowIfNull(reverter);
        _reverter = reverter;
    }

    /// <summary>The compilation-wide error counts of the scoped projects, keyed by diagnostic id and message.</summary>
    internal async Task<Dictionary<string, int>> CompilationErrorCountsAsync(
        Solution solution,
        IReadOnlySet<ProjectId> scopeIds,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var projectId in scopeIds)
        {
            var project = solution.GetProject(projectId);
            var compilation = project is null ? null : await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
                continue;
            foreach (var diagnostic in compilation.GetDiagnostics(cancellationToken))
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                    continue;
                var key = diagnostic.Id + " " + diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
                counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
            }
        }

        return counts;
    }

    /// <summary>
    ///     The touched files whose own fixes alone introduce a new compiler error: each file is verified on a
    ///     solution holding only its fixes (every other touched file reverted), against the error counts of
    ///     <paramref name="sourceSolution"/>.
    /// </summary>
    internal async Task<List<RepoPath>> FindErrorIntroducingFilesAsync(
        Solution sourceSolution,
        Solution finalSolution,
        Dictionary<string, int> beforeCounts,
        IReadOnlySet<ProjectId> scopeIds,
        HashSet<RepoPath> touched,
        CancellationToken cancellationToken)
    {
        var culprits = new List<RepoPath>();
        foreach (var file in touched.OrderBy(p => p.Relative, StringComparer.Ordinal))
        {
            var others = touched.Where(p => !string.Equals(p.Absolute, file.Absolute, StringComparison.Ordinal)).ToList();
            var solo = others.Count == 0
                ? finalSolution
                : await _reverter.RevertFilesAsync(finalSolution, sourceSolution, others, cancellationToken).ConfigureAwait(false);
            var soloCounts = await CompilationErrorCountsAsync(solo, scopeIds, cancellationToken).ConfigureAwait(false);
            if (IntroducesNewError(beforeCounts, soloCounts))
                culprits.Add(file);
        }

        return culprits;
    }

    /// <summary>True when <paramref name="after"/> reports any error key more often than <paramref name="before"/>.</summary>
    internal bool IntroducesNewError(Dictionary<string, int> before, Dictionary<string, int> after)
    {
        foreach (var (key, count) in after)
        {
            if (count > (before.TryGetValue(key, out var already) ? already : 0))
                return true;
        }

        return false;
    }
}
