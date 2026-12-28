using System.Security.Cryptography;
using System.Text;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.AutoFix;

/// <summary>Computes minimal span edits guarded by base SHA-256 hashes between a source and a fixed solution.</summary>
internal sealed class AutoFixChangeCollector
{
    private readonly RepoRoot _root;

    internal AutoFixChangeCollector(RepoRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        _root = root;
    }

    /// <summary>
    /// Computes minimal span edits guarded by base SHA-256 hashes, the before and after texts for diffing, and
    /// the set of every touched path between <paramref name="sourceSolution"/> and <paramref name="finalSolution"/>.
    /// </summary>
    internal async Task<(List<PlannedFileEdit> Edits, Dictionary<RepoPath, (string? Before, string? After)> FileChanges, HashSet<RepoPath> Touched)> CollectChangesAsync(
        Solution sourceSolution,
        Solution finalSolution,
        CancellationToken cancellationToken)
    {
        var plannedEdits = new List<PlannedFileEdit>();
        var fileChanges = new Dictionary<RepoPath, (string? Before, string? After)>();
        var touched = new HashSet<RepoPath>();
        var changedByPath = new Dictionary<RepoPath, List<DocumentId>>();
        var changes = finalSolution.GetChanges(sourceSolution);
        foreach (var projectChanges in changes.GetProjectChanges())
        {
            foreach (var docId in projectChanges.GetChangedDocuments())
            {
                var doc = finalSolution.GetDocument(docId);
                if (doc?.FilePath is null || !_root.Contains(doc.FilePath))
                    continue;
                var path = _root.PathOf(doc.FilePath);
                if (!changedByPath.TryGetValue(path, out var ids))
                {
                    ids = [];
                    changedByPath[path] = ids;
                }

                ids.Add(docId);
            }
        }

        foreach (var (path, docIds) in changedByPath.OrderBy(pair => pair.Key.Relative, StringComparer.Ordinal))
        {
            var merged = await MergeDocumentChangesAsync(sourceSolution, finalSolution, docIds, cancellationToken).ConfigureAwait(false);
            if (merged is null)
                continue;
            var (originalNorm, updatedNorm, spanEdits) = merged.Value;
            var sha = BaseSha256(originalNorm);
            plannedEdits.Add(new PlannedFileEdit(path, sha, spanEdits));
            fileChanges[path] = (originalNorm, updatedNorm);
            touched.Add(path);
        }

        plannedEdits.Sort((left, right) => string.Compare(left.Path.Relative, right.Path.Relative, StringComparison.Ordinal));
        return (plannedEdits, fileChanges, touched);
    }

    /// <summary>
    /// Merges text changes across all target-framework documents of one file so edits inside conditional
    /// <c>#if</c> branches are never dropped when another target framework left that branch untouched.
    /// </summary>
    private async Task<(string OriginalNorm, string UpdatedNorm, IReadOnlyList<RefactorSpanEdit> Edits)?> MergeDocumentChangesAsync(
        Solution sourceSolution,
        Solution finalSolution,
        IReadOnlyList<DocumentId> changedIds,
        CancellationToken cancellationToken)
    {
        string? originalNorm = null;
        var collected = new List<RefactorSpanEdit>();
        foreach (var id in changedIds)
        {
            var beforeDoc = sourceSolution.GetDocument(id);
            var afterDoc = finalSolution.GetDocument(id);
            if (beforeDoc is null || afterDoc is null)
                continue;
            var beforeNorm = NormalizeText((await beforeDoc.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString());
            var afterNorm = NormalizeText((await afterDoc.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString());
            if (string.Equals(beforeNorm, afterNorm, StringComparison.Ordinal))
                continue;
            originalNorm ??= beforeNorm;
            collected.AddRange(TextChangeBuilder.ComputeEdits(beforeNorm, afterNorm));
        }

        if (originalNorm is null || collected.Count == 0)
            return null;
        var mergedEdits = MergeSpanEdits(collected);
        var updatedNorm = ApplySpanEdits(originalNorm, mergedEdits);
        if (string.Equals(originalNorm, updatedNorm, StringComparison.Ordinal))
            return null;
        var normalizedEdits = TextChangeBuilder.ComputeEdits(originalNorm, updatedNorm);
        return normalizedEdits.Count == 0 ? null : (originalNorm, updatedNorm, normalizedEdits);
    }

    /// <summary>Deduplicates and sorts span edits across target frameworks, skipping overlapping duplicates.</summary>
    private List<RefactorSpanEdit> MergeSpanEdits(List<RefactorSpanEdit> raw)
    {
        var ordered = raw
            .Distinct()
            .OrderBy(e => e.Start)
            .ThenBy(e => e.Length)
            .ThenBy(e => e.NewText, StringComparer.Ordinal)
            .ToList();
        var merged = new List<RefactorSpanEdit>(ordered.Count);
        var lastEnd = -1;
        foreach (var edit in ordered)
        {
            if (edit.Start < lastEnd)
                continue;
            merged.Add(edit);
            lastEnd = edit.Start + edit.Length;
        }

        return merged;
    }

    /// <summary>Applies sorted non-overlapping span edits in reverse order to <paramref name="text"/>.</summary>
    private string ApplySpanEdits(string text, List<RefactorSpanEdit> edits)
    {
        var updated = text;
        for (var i = edits.Count - 1; i >= 0; i--)
        {
            var edit = edits[i];
            if (edit.Start < 0 || edit.Length < 0 || edit.Start + edit.Length > updated.Length)
                continue;
            updated = updated[..edit.Start] + edit.NewText + updated[(edit.Start + edit.Length)..];
        }

        return updated;
    }

    /// <summary>Normalizes line endings to <c>\n</c> to match the client applier's base hash and edit offsets.</summary>
    private string NormalizeText(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="normalizedText"/>.</summary>
    private string BaseSha256(string normalizedText) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedText)));
}
