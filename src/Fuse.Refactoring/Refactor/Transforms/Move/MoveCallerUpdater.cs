using Fuse.Graph;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Transforms;

/// <summary>Updates every caller of the moved types: qualified rewrites, new usings with ambiguity handling, and pruning of old usings.</summary>
internal sealed class MoveCallerUpdater
{
    private readonly CallerReferenceScanner _referenceScanner;

    private readonly CallerUpdateComputer _callerComputer;

    internal MoveCallerUpdater(CallerReferenceScanner referenceScanner, CallerUpdateComputer callerComputer)
    {
        ArgumentNullException.ThrowIfNull(referenceScanner);
        ArgumentNullException.ThrowIfNull(callerComputer);
        _referenceScanner = referenceScanner;
        _callerComputer = callerComputer;
    }

    /// <summary>
    /// Updates every caller of the moved types: qualified rewrites, new usings with ambiguity handling,
    /// and pruning of old usings that nothing binds to anymore.
    /// </summary>
    /// <param name="originalSolution">The solution before moves or namespace rewrites, used to find semantic callers.</param>
    /// <param name="solution">The solution with relocated files and rewritten namespaces.</param>
    /// <param name="relocatedIds">Original document ids to their relocated ids when files moved.</param>
    /// <param name="root">The repository owning the files, for conflict paths.</param>
    /// <param name="graph">The project graph used to check consumer project references.</param>
    /// <param name="scopeProjectIds">The owning projects and their dependents to search.</param>
    /// <param name="moved">Old and new names, source and target files, and target projects of the moved types.</param>
    /// <param name="conflicts">Collects one conflict per missing reference or ambiguity.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <param name="tokenIndex">The syntax token index that narrows the caller search, or null to scan every scoped document.</param>
    /// <param name="innerParallelism">The degree of parallelism the caller scans and updates run at, or null for one loop per logical core.</param>
    /// <returns>The solution with every caller updated.</returns>
    internal async Task<Solution> UpdateCallersAsync(
        Solution originalSolution,
        Solution solution,
        IReadOnlyDictionary<DocumentId, DocumentId> relocatedIds,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeProjectIds,
        IReadOnlyList<(string OldFullName, string NewFullName, string OldNamespace, string NewNamespace, RepoPath SourceFile, RepoPath TargetFile, ProjectNode? TargetProject)> moved,
        List<RefactorConflict> conflicts,
        CancellationToken cancellationToken,
        SyntaxTokenIndex? tokenIndex = null,
        Func<int>? innerParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(originalSolution);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(relocatedIds);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(scopeProjectIds);
        ArgumentNullException.ThrowIfNull(moved);
        ArgumentNullException.ThrowIfNull(conflicts);
        if (moved.Count == 0)
            return solution;
        if (tokenIndex is not null)
        {
            var scopedProjects = originalSolution.Projects.Where(p => p.Language == LanguageNames.CSharp && (scopeProjectIds.Count == 0 || scopeProjectIds.Contains(p.Id)));
            await tokenIndex.EnsureIndexedAsync(originalSolution, scopedProjects, cancellationToken).ConfigureAwait(false);
        }

        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in moved)
        {
            if (!string.Equals(entry.OldFullName, entry.NewFullName, StringComparison.Ordinal))
                renames.TryAdd(entry.OldFullName, entry.NewFullName);
        }

        var oldNamespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in moved)
        {
            if (entry.OldNamespace.Length != 0)
                oldNamespaces.Add(entry.OldNamespace);
        }

        var textualByName = renames.Count > 0
            ? await _referenceScanner.TextualReferencingDocumentsByNameAsync(solution, scopeProjectIds, renames.Keys, tokenIndex, cancellationToken, innerParallelism).ConfigureAwait(false)
            : new Dictionary<string, List<DocumentId>>(StringComparer.Ordinal);

        var working = solution;
        foreach (var entry in moved)
        {
            var byDocument = await _referenceScanner.CollectCallerDocumentsAsync(
                originalSolution, relocatedIds, entry, scopeProjectIds, textualByName, tokenIndex, cancellationToken).ConfigureAwait(false);

            // Compute caller updates per project against a single compilation snapshot, then apply in one batch
            // so editing caller N does not invalidate the compilation for caller N+1 in the same project.
            var callers = byDocument.ToList();
            if (callers.Count == 1)
            {
                var (id, info) = callers[0];
                var (updatedRoot, callerConflicts) = await _callerComputer.ComputeCallerUpdateAsync(working, root, graph, entry, renames, oldNamespaces, id, info.HasSemanticHit, info.HasUnqualifiedHit, cancellationToken).ConfigureAwait(false);
                conflicts.AddRange(callerConflicts);
                if (updatedRoot is not null)
                    working = working.WithDocumentSyntaxRoot(id, updatedRoot);
            }
            else if (callers.Count > 1)
            {
                var snapshot = working;
                var results = new (DocumentId Id, SyntaxNode? UpdatedRoot, List<RefactorConflict> Conflicts)[callers.Count];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, callers.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount)), CancellationToken = cancellationToken },
                    async (i, ct) =>
                    {
                        var (id, info) = callers[i];
                        var (updatedRoot, callerConflicts) = await _callerComputer.ComputeCallerUpdateAsync(snapshot, root, graph, entry, renames, oldNamespaces, id, info.HasSemanticHit, info.HasUnqualifiedHit, ct).ConfigureAwait(false);
                        results[i] = (id, updatedRoot, callerConflicts);
                    }).ConfigureAwait(false);

                foreach (var (id, updatedRoot, callerConflicts) in results)
                {
                    conflicts.AddRange(callerConflicts);
                    if (updatedRoot is not null)
                        working = working.WithDocumentSyntaxRoot(id, updatedRoot);
                }
            }
        }

        return working;
    }
}
