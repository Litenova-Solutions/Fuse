using System.Diagnostics;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Transforms;

/// <summary>
/// Executes an ordered sequence of refactoring commands against one immutable <see cref="Solution"/>, threading
/// each step's transformed solution into the next step and tracking moved file paths so later steps address
/// files at their live in-memory locations.
/// </summary>
internal static class BatchTransform
{
    /// <summary>Maximum number of child operations accepted in one batch.</summary>
    internal const int MaxOperations = 250;

    /// <summary>
    /// Runs every operation in <paramref name="command"/> sequentially over <paramref name="solution"/> and returns
    /// the combined solution, net file moves, deletes, conflicts, and advisory search terms.
    /// </summary>
    /// <param name="solution">The unsummarized scope solution; the working tree is never written.</param>
    /// <param name="root">The repository owning every target path.</param>
    /// <param name="graph">The evaluated project graph for namespace and project-reference checks.</param>
    /// <param name="scopeProjectIds">The owning and dependent project ids loaded for the batch.</param>
    /// <param name="command">The ordered child operations.</param>
    /// <param name="cancellationToken">Cancels waiting for Roslyn.</param>
    /// <param name="innerParallelism">The degree of parallelism the move caller scans and updates run at, or null for one loop per logical core.</param>
    /// <returns>The net transformed solution, moves, deletes, conflicts, and old names for advisory scanning.</returns>
    /// <exception cref="FuseException">The batch exceeds <see cref="MaxOperations"/> or a step names an invalid target.</exception>
    internal static async Task<TransformStepResult> ApplyAsync(
        Solution solution,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        RefactorCommand.Batch command,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null,
        Func<int>? innerParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);
        ArgumentNullException.ThrowIfNull(command);

        var flattened = new List<RefactorCommand>();
        Flatten(command.Operations, flattened);
        if (flattened.Count > MaxOperations)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                $"Batch contains {flattened.Count} operations, exceeding the limit of {MaxOperations}. Split the batch into smaller chunks.");
        }

        var working = solution;
        var currentByOriginal = new Dictionary<RepoPath, RepoPath>();
        var originalByCurrent = new Dictionary<RepoPath, RepoPath>();
        var deletes = new List<RepoPath>();
        var conflicts = new List<RefactorConflict>();
        var advisory = new HashSet<string>(StringComparer.Ordinal);

        foreach (var operation in flattened)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remapped = RemapCommand(operation, root, currentByOriginal);
            var step = await RunOneAsync(working, root, graph, scopeProjectIds, remapped, tokenIndex, cancellationToken, innerParallelism).ConfigureAwait(false);
            working = await RelocateUnmovedDocumentsAsync(step.Solution, step.Moves, cancellationToken).ConfigureAwait(false);

            foreach (var (source, target) in step.Moves)
                RecordMove(source, target, currentByOriginal, originalByCurrent);
            foreach (var deleted in step.Deletes)
                deletes.Add(originalByCurrent.TryGetValue(deleted, out var original) ? original : deleted);
            conflicts.AddRange(step.Conflicts);
            foreach (var term in step.OldNamesForAdvisoryScan)
            {
                if (term.Length > 0)
                    advisory.Add(term);
            }
        }

        var netMoves = new List<(RepoPath Source, RepoPath Target)>();
        foreach (var (original, current) in currentByOriginal.OrderBy(pair => pair.Key.Relative, StringComparer.Ordinal))
        {
            if (!string.Equals(original.Relative, current.Relative, StringComparison.Ordinal))
                netMoves.Add((original, current));
        }

        return new TransformStepResult(
            working,
            netMoves,
            deletes.Distinct().ToList(),
            conflicts,
            advisory.OrderBy(term => term, StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// Ensures every planned move in <paramref name="moves"/> is reflected in <paramref name="solution"/>'s document
    /// paths, so a <c>Rename</c> that plans a file move makes the new path visible to later steps in the same batch.
    /// </summary>
    internal static async Task<Solution> RelocateUnmovedDocumentsAsync(
        Solution solution,
        IReadOnlyList<(RepoPath Source, RepoPath Target)> moves,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(moves);
        var working = solution;
        foreach (var (source, target) in moves)
        {
            if (string.Equals(source.Relative, target.Relative, StringComparison.Ordinal))
                continue;
            var sourceIds = working.GetDocumentIdsWithFilePath(source.Absolute);
            if (sourceIds.IsEmpty)
                continue;
            var alreadyAtTarget = source.Equals(target)
                ? sourceIds.All(id => string.Equals(working.GetDocument(id)?.FilePath, target.Absolute, StringComparison.Ordinal))
                : !working.GetDocumentIdsWithFilePath(target.Absolute).IsEmpty;
            if (alreadyAtTarget)
                continue;

            foreach (var id in sourceIds)
            {
                var document = working.GetDocument(id);
                if (document is null)
                    continue;
                var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var folders = document.Folders;
                var projectId = document.Project.Id;
                working = working.RemoveDocument(id);
                var project = working.GetProject(projectId);
                if (project is null)
                    continue;
                working = project.AddDocument(target.FileName, text, folders: folders, filePath: target.Absolute).Project.Solution;
            }
        }

        return working;
    }

    /// <summary>Expands any nested batch commands in execution order.</summary>
    private static void Flatten(IReadOnlyList<RefactorCommand> operations, List<RefactorCommand> target)
    {
        foreach (var op in operations)
        {
            if (op is RefactorCommand.Batch nested)
                Flatten(nested.Operations, target);
            else
                target.Add(op);
        }
    }

    /// <summary>Dispatches one leaf refactoring command to its transform.</summary>
    private static Task<TransformStepResult> RunOneAsync(
        Solution working,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        RefactorCommand command,
        SyntaxTokenIndex? tokenIndex,
        CancellationToken cancellationToken,
        Func<int>? innerParallelism = null) => command switch
        {
            RefactorCommand.Rename rename => RenameTransform.ApplyAsync(working, root, graph, scopeProjectIds, rename, cancellationToken),
            RefactorCommand.Move move => new MoveTransform().ApplyMoveAsync(working, root, graph, scopeProjectIds, move, cancellationToken, tokenIndex, innerParallelism),
            RefactorCommand.AdjustNamespaces adjust => AdjustNamespacesTransform.ApplyAsync(working, root, graph, scopeProjectIds, adjust, cancellationToken, tokenIndex),
            RefactorCommand.FixUsings fix => FixUsingsTransform.ApplyAsync(working, root, fix.Paths, cancellationToken),
            _ => throw new UnreachableException($"batch leaf command cannot be {command.GetType().Name}"),
        };

    /// <summary>Records one step's file move into the chained original-to-current maps.</summary>
    private static void RecordMove(
        RepoPath source,
        RepoPath target,
        Dictionary<RepoPath, RepoPath> currentByOriginal,
        Dictionary<RepoPath, RepoPath> originalByCurrent)
    {
        if (originalByCurrent.TryGetValue(source, out var original))
        {
            originalByCurrent.Remove(source);
            currentByOriginal[original] = target;
            originalByCurrent[target] = original;
            return;
        }

        currentByOriginal[source] = target;
        originalByCurrent[target] = source;
    }

    /// <summary>Rewrites every path in <paramref name="command"/> through the live path map from earlier moves.</summary>
    private static RefactorCommand RemapCommand(
        RefactorCommand command,
        RepoRoot root,
        Dictionary<RepoPath, RepoPath> currentByOriginal)
    {
        if (currentByOriginal.Count == 0)
            return command;

        return command switch
        {
            RefactorCommand.Rename rename => rename with { Target = RemapTarget(rename.Target, root, currentByOriginal) },
            RefactorCommand.Move move => move with { Sources = [.. move.Sources.Select(s => RemapPath(s, root, currentByOriginal))] },
            RefactorCommand.AdjustNamespaces adjust => adjust with { Paths = [.. adjust.Paths.Select(p => RemapPath(p, root, currentByOriginal))] },
            RefactorCommand.FixUsings fix => fix with { Paths = [.. fix.Paths.Select(p => RemapPath(p, root, currentByOriginal))] },
            _ => command,
        };
    }

    /// <summary>Rewrites a navigation target's file path when an earlier move relocated it.</summary>
    private static NavigationTarget RemapTarget(
        NavigationTarget target,
        RepoRoot root,
        Dictionary<RepoPath, RepoPath> currentByOriginal) => target switch
        {
            NavigationTarget.AtLocation at => at with { Path = RemapPath(at.Path, root, currentByOriginal) },
            NavigationTarget.ByFile by => by with { Path = RemapPath(by.Path, root, currentByOriginal) },
            _ => target,
        };

    /// <summary>Returns the live path of <paramref name="path"/> if an earlier move relocated it or an enclosing directory.</summary>
    private static RepoPath RemapPath(
        RepoPath path,
        RepoRoot root,
        Dictionary<RepoPath, RepoPath> currentByOriginal)
    {
        if (currentByOriginal.TryGetValue(path, out var direct))
            return direct;
        foreach (var (original, current) in currentByOriginal)
        {
            if (path.IsUnder(original))
            {
                var relative = Path.GetRelativePath(original.Absolute, path.Absolute);
                return root.PathOf(Path.Combine(current.Absolute, relative));
            }
        }

        return path;
    }
}
