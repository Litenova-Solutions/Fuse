using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Refactoring.Abstractions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Refactor;

/// <summary>Converts planned span edits and before/after texts into an immutable <see cref="WorkspaceEditPlan"/>.</summary>
internal sealed class WorkspaceEditPlanConverter
{
    /// <summary>Converts planned file edits against the texts of <paramref name="sourceSolution"/>.</summary>
    /// <param name="edits">The planned edits, guarded by base SHA-256 hashes.</param>
    /// <param name="sourceSolution">The solution holding the base texts the edit offsets refer to.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The plan with one replacement list per edited file present in the solution.</returns>
    internal async Task<WorkspaceEditPlan> ToWorkspaceEditPlanAsync(
        IReadOnlyList<PlannedFileEdit> edits,
        Solution sourceSolution,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(edits);
        ArgumentNullException.ThrowIfNull(sourceSolution);
        var result = new Dictionary<RepoPath, IReadOnlyList<TextReplacement>>();
        foreach (var edit in edits)
        {
            var ids = sourceSolution.GetDocumentIdsWithFilePath(edit.Path.Absolute);
            if (ids.Length == 0)
                continue;
            var document = sourceSolution.GetDocument(ids[0]);
            if (document is null)
                continue;
            var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            result[edit.Path] = ToReplacements(edit.Edits, text);
        }

        return new WorkspaceEditPlan { Edits = result };
    }

    /// <summary>Converts before/after file texts into minimal span replacements.</summary>
    /// <param name="changes">The before and after text of each changed file.</param>
    /// <returns>The plan with one replacement list per file whose text changed.</returns>
    internal WorkspaceEditPlan FromTextChanges(IReadOnlyList<(RepoPath Path, string Before, string After)> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var result = new Dictionary<RepoPath, IReadOnlyList<TextReplacement>>();
        foreach (var (path, before, after) in changes)
        {
            var spanEdits = TextChangeBuilder.ComputeEdits(before, after);
            if (spanEdits.Count == 0)
                continue;
            result[path] = ToReplacements(spanEdits, SourceText.From(before, System.Text.Encoding.UTF8));
        }

        return new WorkspaceEditPlan { Edits = result };
    }

    /// <summary>The line/column replacements for span edits over one base text.</summary>
    /// <param name="edits">Non-overlapping span edits ordered by ascending start offset.</param>
    /// <param name="text">The base text the edit offsets refer to.</param>
    /// <returns>One replacement per span edit.</returns>
    private static List<TextReplacement> ToReplacements(IReadOnlyList<RefactorSpanEdit> edits, SourceText text)
    {
        var replacements = new List<TextReplacement>(edits.Count);
        foreach (var edit in edits)
        {
            var start = text.Lines.GetLinePosition(edit.Start);
            var end = text.Lines.GetLinePosition(edit.Start + edit.Length);
            replacements.Add(new TextReplacement
            {
                StartLine = start.Line,
                StartCharacter = start.Character,
                EndLine = end.Line,
                EndCharacter = end.Character,
                NewText = edit.NewText,
            });
        }

        return replacements;
    }
}
