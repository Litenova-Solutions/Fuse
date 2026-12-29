using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.AutoFix;

/// <summary>Restores the source text of listed files in a solution, dropping their planned fixes.</summary>
internal sealed class SolutionFileReverter
{
    /// <summary>Restores the source text of every listed file in <paramref name="finalSolution"/>.</summary>
    /// <param name="finalSolution">The solution holding the fixes to revert.</param>
    /// <param name="sourceSolution">The solution before any fix.</param>
    /// <param name="paths">The files to revert.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    internal async Task<Solution> RevertFilesAsync(Solution finalSolution, Solution sourceSolution, IReadOnlyList<RepoPath> paths, CancellationToken cancellationToken)
    {
        var reverted = finalSolution;
        foreach (var path in paths)
        {
            var sourceIds = sourceSolution.GetDocumentIdsWithFilePath(path.Absolute);
            if (sourceIds.IsEmpty)
                continue;
            var sourceDocument = sourceSolution.GetDocument(sourceIds[0]);
            if (sourceDocument is null)
                continue;
            var text = await sourceDocument.GetTextAsync(cancellationToken).ConfigureAwait(false);
            foreach (var id in reverted.GetDocumentIdsWithFilePath(path.Absolute))
            {
                if (reverted.GetDocument(id) is not null)
                    reverted = reverted.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
            }
        }

        return reverted;
    }
}
