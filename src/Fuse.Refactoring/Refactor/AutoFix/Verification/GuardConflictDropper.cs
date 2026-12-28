using Fuse.Changes;
using Fuse.Changes.Model;
using Fuse.Check.Sessions;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.AutoFix;

/// <summary>Reverts every file whose edits hit a session-ownership or frozen-guard conflict, dropping those fixes.</summary>
internal sealed class GuardConflictDropper
{
    private readonly RepoWorkspace _workspace;

    private readonly RepoRoot _root;

    private readonly SessionEdits _sessions;

    private readonly Func<IReadOnlyList<RepoPath>, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>>, IReadOnlyList<RefactorGuardViolation>> _findGuardViolations;

    private readonly SolutionFileReverter _reverter;

    internal GuardConflictDropper(
        RepoWorkspace workspace,
        RepoRoot root,
        SessionEdits sessions,
        Func<IReadOnlyList<RepoPath>, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>>, IReadOnlyList<RefactorGuardViolation>> findGuardViolations,
        SolutionFileReverter reverter)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(findGuardViolations);
        ArgumentNullException.ThrowIfNull(reverter);
        _workspace = workspace;
        _root = root;
        _sessions = sessions;
        _findGuardViolations = findGuardViolations;
        _reverter = reverter;
    }

    /// <summary>Reverts every file whose edits hit a session-ownership or frozen-guard conflict, dropping those fixes.</summary>
    /// <param name="sourceSolution">The solution before any fix.</param>
    /// <param name="finalSolution">The solution after every fixer ran.</param>
    /// <param name="collected">The edits, file changes, and touched paths of <paramref name="finalSolution"/>.</param>
    /// <param name="session">The requesting session, or null.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    internal async Task<(Solution FinalSolution, List<PlannedFileEdit> Edits, Dictionary<RepoPath, (string? Before, string? After)> FileChanges, HashSet<RepoPath> Touched)> DropGuardConflictedFilesAsync(
        Solution sourceSolution,
        Solution finalSolution,
        (List<PlannedFileEdit> Edits, Dictionary<RepoPath, (string? Before, string? After)> FileChanges, HashSet<RepoPath> Touched) collected,
        string? session,
        CancellationToken cancellationToken)
    {
        if (collected.Touched.Count == 0)
            return (finalSolution, collected.Edits, collected.FileChanges, collected.Touched);
        var changedDeclarations = await ChangedDeclarationsAsync(sourceSolution, finalSolution, collected.Edits, cancellationToken).ConfigureAwait(false);
        var guardConflicts = RefactorGuardCheck.Check(_root, _sessions, _findGuardViolations, session, collected.Touched, changedDeclarations);
        var conflicted = guardConflicts.Select(c => c.Path.Absolute).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (conflicted.Count == 0)
            return (finalSolution, collected.Edits, collected.FileChanges, collected.Touched);
        var paths = collected.Touched.Where(p => conflicted.Contains(p.Absolute)).ToList();
        _workspace.Log($"autofix: dropped edits in {paths.Count} guard-conflicted files");
        var reverted = await _reverter.RevertFilesAsync(finalSolution, sourceSolution, paths, cancellationToken).ConfigureAwait(false);
        return (reverted, collected.Edits, collected.FileChanges, collected.Touched);
    }

    /// <summary>Extracts changed declaration headers per edited C# file for frozen surface guard checks.</summary>
    private async Task<Dictionary<RepoPath, IReadOnlyList<string>>> ChangedDeclarationsAsync(
        Solution sourceSolution,
        Solution finalSolution,
        IReadOnlyList<PlannedFileEdit> edits,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<RepoPath, IReadOnlyList<string>>();
        foreach (var edit in edits)
        {
            var before = await DeclarationsAtAsync(sourceSolution, edit.Path, cancellationToken).ConfigureAwait(false);
            var after = await DeclarationsAtAsync(finalSolution, edit.Path, cancellationToken).ConfigureAwait(false);
            var headers = DiffHeaders(before, after);
            if (headers.Count > 0)
                result[edit.Path] = headers;
        }

        return result;
    }

    /// <summary>The parsed declarations of <paramref name="path"/> in <paramref name="solution"/>, or empty when absent.</summary>
    private async Task<FileDeclarations> DeclarationsAtAsync(Solution solution, RepoPath path, CancellationToken cancellationToken)
    {
        if (!path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return FileDeclarations.Empty;
        var ids = solution.GetDocumentIdsWithFilePath(path.Absolute);
        if (ids.IsEmpty)
            return FileDeclarations.Empty;
        var doc = solution.GetDocument(ids[0]);
        if (doc is null || await doc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
            return FileDeclarations.Empty;
        return FileDeclarations.Of(root);
    }

    /// <summary>Declaration headers that changed between <paramref name="before"/> and <paramref name="after"/>.</summary>
    private List<string> DiffHeaders(FileDeclarations before, FileDeclarations after)
    {
        var headers = new List<string>();
        foreach (var change in SurfaceDiff.Compare(before, after).Changes)
        {
            if (change is DeclarationChange.Added && change.Key is DeclarationKey.Using)
                continue;
            var header = change switch
            {
                DeclarationChange.Added added => added.After,
                DeclarationChange.Removed removed => removed.Before,
                DeclarationChange.Changed edited => edited.Before,
                _ => string.Empty,
            };
            if (header.Length > 0 && !headers.Contains(header, StringComparer.Ordinal))
                headers.Add(header);
        }

        return headers;
    }
}
