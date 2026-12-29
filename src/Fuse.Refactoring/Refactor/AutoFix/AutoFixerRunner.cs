using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.AutoFix;

/// <summary>Runs the five deterministic fixers in order over one solution and resolves fixer target documents.</summary>
internal sealed class AutoFixerRunner
{
    /// <summary>
    /// Runs the five fixers in order (missing usings, member typos, async signatures, interface stubs, unused
    /// usings last so usings made unnecessary by earlier fixes are pruned) over <paramref name="solution"/>.
    /// </summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns <paramref name="targets"/>.</param>
    /// <param name="targets">C# files or directories to fix, as canonical repository paths.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The transformed solution holding only verified fixes, with one conflict per target outside the root.</returns>
    internal async Task<TransformStepResult> ApplyFixersAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(targets);
        var working = solution;
        var conflicts = new List<RefactorConflict>();
        var step = await MissingUsingFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false);
        working = step.Solution;
        AddRetainedConflicts(conflicts, step);
        step = await TypoMemberFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false);
        working = step.Solution;
        AddRetainedConflicts(conflicts, step);
        step = await AsyncSignatureFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false);
        working = step.Solution;
        AddRetainedConflicts(conflicts, step);
        step = await InterfaceStubFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false);
        working = step.Solution;
        AddRetainedConflicts(conflicts, step);
        step = await UnusedUsingFixer.ApplyAsync(working, root, targets, cancellationToken).ConfigureAwait(false);
        working = step.Solution;
        AddRetainedConflicts(conflicts, step);
        return new TransformStepResult(working, [], [], conflicts, []);
    }

    /// <summary>The ids of the C# documents the targets address, recording a conflict for paths outside the root. Every fixer resolves its targets through this one method, so they all treat a file and a directory target alike.</summary>
    /// <param name="solution">The solution whose documents to resolve.</param>
    /// <param name="root">The repository that owns the targets.</param>
    /// <param name="targets">C# files or directories, as canonical repository paths.</param>
    /// <param name="conflicts">Collects one conflict per path outside the repository root.</param>
    /// <param name="unchangedNoun">The noun the conflict message gives what was left unchanged, as in its usings were left unchanged.</param>
    internal List<DocumentId> ResolveDocuments(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, List<RefactorConflict> conflicts, string unchangedNoun)
    {
        var self = root.PathOf(root.Path);
        var ids = new List<DocumentId>();
        var seen = new HashSet<DocumentId>();
        foreach (var target in targets)
        {
            if (!target.Matches(self.Absolute) && !target.IsUnder(self))
            {
                conflicts.Add(new RefactorConflict(
                    RefactorConflictKind.OutOfRepository,
                    target,
                    "Path '" + target.Relative + "' lies outside the repository root, so its " + unchangedNoun + " were left unchanged."));
                continue;
            }

            if (target.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var id in solution.GetDocumentIdsWithFilePath(target.Absolute))
                {
                    if (seen.Add(id))
                        ids.Add(id);
                }
            }
            else if (Directory.Exists(target.Absolute))
            {
                foreach (var project in solution.Projects)
                {
                    foreach (var document in project.Documents)
                    {
                        if (document.FilePath is null || !target.Encloses(document.FilePath))
                            continue;
                        if (!document.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (seen.Add(document.Id))
                            ids.Add(document.Id);
                    }
                }
            }
        }

        return ids;
    }

    /// <summary>Adds the out-of-repository conflicts of one fixer step, dropping failed-fix conflicts cleanly.</summary>
    /// <param name="conflicts">Collects the retained conflicts.</param>
    /// <param name="step">The fixer step whose conflicts to filter.</param>
    private void AddRetainedConflicts(List<RefactorConflict> conflicts, TransformStepResult step)
    {
        foreach (var conflict in step.Conflicts.Where(c => c.Kind == RefactorConflictKind.OutOfRepository))
        {
            if (!conflicts.Any(c => c.Kind == conflict.Kind && c.Path.Absolute == conflict.Path.Absolute))
                conflicts.Add(conflict);
        }
    }
}
