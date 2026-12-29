using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Fuse.Changes;
using Fuse.Changes.Model;
using Fuse.Check.Candidates;
using Fuse.Check.Diagnostics;
using Fuse.Check.Enrichment;
using Fuse.Check.Model;
using Fuse.Check.Sessions;
using Fuse.Graph;
using Fuse.Judge;
using Fuse.Navigation.Model;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Transforms;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Planning;

/// <summary>
/// Plans and verifies a semantic C# refactoring in memory without writing the working tree: loads the owning
/// projects and their transitive dependents as an unsummarized source view, runs the transform or batch, checks
/// session ownership and frozen surface guards, verifies the transformed solution once with
/// <see cref="ForkChecker"/>, computes minimal span edits guarded by base SHA-256 hashes, optionally renders a
/// git-style unified diff, and scans non-C# files for read-only advisory mentions.
/// </summary>
internal sealed class RefactorPlanner
{
    private readonly RepoWorkspace _workspace;
    private readonly RepoRoot _root;
    private readonly SessionEdits _sessions;
    private readonly Func<IReadOnlyList<RepoPath>, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>>, IReadOnlyList<RefactorGuardViolation>> _findGuardViolations;
    private readonly SyntaxTokenIndex _tokenIndex;
    private readonly IntroducedErrors _introduced;
    private readonly ChangeReach _reacher;
    private readonly CandidateBinding _binding;
    private readonly Func<int>? _innerParallelism;
    private readonly bool _ownsIntroduced;

    /// <param name="workspace">The repository's warm workspace and views.</param>
    /// <param name="root">The repository owning every file in the plan.</param>
    /// <param name="sessions">Tracks which sessions wrote each file for ownership conflict checks.</param>
    /// <param name="findGuardViolations">Callback querying frozen surface guards for changed declarations.</param>
    /// <param name="tokenIndex">Optional shared syntax token index warmed across engine requests.</param>
    /// <param name="introduced">Optional shared introduced-error collector with warm analyzer profiles and baseline store.</param>
    /// <param name="innerParallelism">The degree of parallelism the transform and verification loops run at, read at every loop, or null for one loop per logical core. The engine passes its scheduler's inner parallelism here.</param>
    internal RefactorPlanner(
        RepoWorkspace workspace,
        RepoRoot root,
        SessionEdits sessions,
        Func<IReadOnlyList<RepoPath>, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>>, IReadOnlyList<RefactorGuardViolation>> findGuardViolations,
        SyntaxTokenIndex? tokenIndex = null,
        IntroducedErrors? introduced = null,
        Func<int>? innerParallelism = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(findGuardViolations);
        _workspace = workspace;
        _root = root;
        _sessions = sessions;
        _findGuardViolations = findGuardViolations;
        _tokenIndex = tokenIndex ?? new SyntaxTokenIndex(root, workspace.Log);
        _ownsIntroduced = introduced is null;
        _innerParallelism = innerParallelism;
        _introduced = introduced ?? new IntroducedErrors(workspace, innerParallelism);
        _reacher = new ChangeReach(workspace, _tokenIndex, innerParallelism);
        _binding = new CandidateBinding(workspace, _introduced, innerParallelism);
    }

    /// <summary>Plans and verifies <paramref name="command"/> against a fresh generation without touching disk.</summary>
    /// <param name="command">The refactoring command or batch to plan.</param>
    /// <param name="session">The active session id for ownership checks, or null when none is set.</param>
    /// <param name="includeDiff">True to populate <see cref="RefactorResult.UnifiedDiff"/>.</param>
    /// <param name="cancellationToken">Cancels the sync, transform, or verification.</param>
    /// <returns>The verified refactoring plan with moves, edits, conflicts, errors, and advisories.</returns>
    internal async Task<RefactorResult> PlanAsync(
        RefactorCommand command,
        string? session,
        bool includeDiff,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var timer = Stopwatch.StartNew();
        var stage = Stopwatch.StartNew();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        var scope = await LoadScopeAsync(generation, command, cancellationToken).ConfigureAwait(false);
        var loadMs = stage.ElapsedMilliseconds;
        var pinned = scope.Generation;
        var sourceSolution = scope.SourceSolution;
        var scopeIds = scope.ScopeProjectIds;

        stage.Restart();
        var step = await RunTransformAsync(sourceSolution, pinned.Graph, scopeIds, command, cancellationToken).ConfigureAwait(false);
        var finalSolution = await BatchTransform.RelocateUnmovedDocumentsAsync(step.Solution, step.Moves, cancellationToken).ConfigureAwait(false);
        var transformMs = stage.ElapsedMilliseconds;

        stage.Restart();
        var (moves, edits, deletes, fileChanges, touchedPaths) = await CollectChangesAsync(
            sourceSolution,
            finalSolution,
            step.Moves,
            step.Deletes,
            cancellationToken).ConfigureAwait(false);

        var changedDeclarations = await ChangedDeclarationsAsync(
            sourceSolution,
            finalSolution,
            moves,
            edits,
            deletes,
            cancellationToken).ConfigureAwait(false);

        var conflicts = new List<RefactorConflict>(step.Conflicts);
        conflicts.AddRange(RefactorGuardCheck.Check(
            _root,
            _sessions,
            _findGuardViolations,
            session,
            touchedPaths,
            changedDeclarations));
        var collectMs = stage.ElapsedMilliseconds;

        stage.Restart();
        long verifyMs = 0;
        long mentionsMs = 0;
        var verifyTask = touchedPaths.Count > 0
            ? TimeAsync(() => VerifyForkAsync(pinned, finalSolution, scopeIds, touchedPaths, cancellationToken), ms => verifyMs = ms)
            : Task.FromResult<IReadOnlyList<IntroducedError>>([]);
        var mentionsTask = step.OldNamesForAdvisoryScan.Count > 0
            ? TimeAsync(() => NonCSharpMentionScanner.ScanAsync(_root, sourceSolution, step.OldNamesForAdvisoryScan, cancellationToken), ms => mentionsMs = ms)
            : Task.FromResult<IReadOnlyList<string>>([]);
        var diffTask = includeDiff && (moves.Count > 0 || fileChanges.Count > 0)
            ? Task.Run(() => (string?)PlanDiffBuilder.BuildUnifiedDiff(_root, moves, fileChanges), cancellationToken)
            : Task.FromResult<string?>(null);

        await Task.WhenAll(verifyTask, mentionsTask, diffTask).ConfigureAwait(false);
        var introducedErrors = await verifyTask.ConfigureAwait(false);
        var mentions = await mentionsTask.ConfigureAwait(false);
        var diff = await diffTask.ConfigureAwait(false);

        var clean = conflicts.Count == 0 && introducedErrors.Count == 0;
        var summary = BuildSummary(clean, moves.Count, edits.Count, deletes.Count, conflicts.Count, introducedErrors.Count);
        timer.Stop();
        _workspace.Log($"refactor: load={loadMs}ms transform={transformMs}ms collect={collectMs}ms verify={verifyMs}ms mentions={mentionsMs}ms touched={touchedPaths.Count} total={timer.ElapsedMilliseconds}ms");
        return new RefactorResult(
            clean,
            summary,
            moves,
            edits,
            deletes,
            conflicts,
            introducedErrors,
            mentions,
            diff,
            timer.ElapsedMilliseconds);
    }

    /// <summary>Times an async stage and records its elapsed milliseconds.</summary>
    private static async Task<T> TimeAsync<T>(Func<Task<T>> action, Action<long> record)
    {
        var sw = Stopwatch.StartNew();
        var value = await action().ConfigureAwait(false);
        record(sw.ElapsedMilliseconds);
        return value;
    }

    /// <summary>Loads every owning project, move destination project, and transitive dependent as an unsummarized source view.</summary>
    private async Task<RefactorScope> LoadScopeAsync(
        Generation generation,
        RefactorCommand command,
        CancellationToken cancellationToken)
    {
        var graph = generation.Graph;
        var seedProjects = new HashSet<ProjectNode>();
        var loadAll = false;
        CollectSeedProjects(graph, command, seedProjects, ref loadAll);

        IReadOnlyList<ProjectNode> toLoad;
        if (loadAll)
        {
            toLoad = graph.Projects;
        }
        else
        {
            var dependents = seedProjects.SelectMany(graph.DependentsOf);
            toLoad = seedProjects.Concat(dependents).DistinctBy(node => node.Path).ToList();
        }

        var pinned = toLoad.Count == 0
            ? generation
            : await _workspace.EnsureLoadedAndPinAsync(toLoad, cancellationToken).ConfigureAwait(false);

        var scopeIds = new HashSet<ProjectId>();
        foreach (var node in toLoad)
        {
            foreach (var project in RepoWorkspace.ProjectsFor(pinned.SourceCurrent, node))
                scopeIds.Add(project.Id);
        }

        var sourceSolution = ViewSummaryApplicator.UnsummarizeForProjects(pinned.Current, pinned.SourceCurrent, scopeIds);
        return new RefactorScope(pinned, sourceSolution, scopeIds);
    }

    /// <summary>Finds every project a command directly reads or writes so its owners and dependents are pinned loaded.</summary>
    private static void CollectSeedProjects(
        RepoGraph graph,
        RefactorCommand command,
        HashSet<ProjectNode> projects,
        ref bool loadAll)
    {
        switch (command)
        {
            case RefactorCommand.Rename rename:
                switch (rename.Target)
                {
                    case NavigationTarget.AtLocation at:
                        AddProjectsForPath(graph, at.Path, projects);
                        break;
                    case NavigationTarget.ByFile by:
                        AddProjectsForPath(graph, by.Path, projects);
                        break;
                    case NavigationTarget.BySymbol:
                        loadAll = true;
                        break;
                }

                break;

            case RefactorCommand.Move move:
                foreach (var source in move.Sources)
                    AddProjectsForPath(graph, source, projects);
                AddProjectsForPath(graph, move.Destination, projects);
                break;

            case RefactorCommand.AdjustNamespaces adjust:
                foreach (var path in adjust.Paths)
                    AddProjectsForPath(graph, path, projects);
                break;

            case RefactorCommand.FixUsings fix:
                foreach (var path in fix.Paths)
                    AddProjectsForPath(graph, path, projects);
                break;

            case RefactorCommand.Batch batch:
                foreach (var op in batch.Operations)
                    CollectSeedProjects(graph, op, projects, ref loadAll);
                break;
        }
    }

    /// <summary>Adds every project matching a file, directory, or project file path.</summary>
    private static void AddProjectsForPath(RepoGraph graph, RepoPath path, HashSet<ProjectNode> projects)
    {
        if (path.Absolute.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var project = graph.Find(path) ?? graph.ContainingProject(path);
            if (project is not null)
                projects.Add(project);
            return;
        }

        var foundAny = false;
        foreach (var owner in graph.OwnersOf(path))
        {
            projects.Add(owner);
            foundAny = true;
        }

        if (graph.ContainingProject(path) is { } containing)
        {
            projects.Add(containing);
            foundAny = true;
        }

        if (!path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var node in graph.Projects)
            {
                if (node.Directory.Matches(path.Absolute)
                    || node.Directory.IsUnder(path)
                    || path.IsUnder(node.Directory)
                    || node.Sources.Any(source => source.Matches(path.Absolute) || source.IsUnder(path)))
                {
                    projects.Add(node);
                    foundAny = true;
                }
            }
        }

        if (!foundAny && graph.ContainingProject(path) is { } fallback)
            projects.Add(fallback);
    }

    /// <summary>Dispatches the top-level command to its transform.</summary>
    private Task<TransformStepResult> RunTransformAsync(
        Solution sourceSolution,
        RepoGraph graph,
        IReadOnlySet<ProjectId> scopeIds,
        RefactorCommand command,
        CancellationToken cancellationToken) => command switch
        {
            RefactorCommand.Rename rename => RenameTransform.ApplyAsync(sourceSolution, _root, graph, scopeIds, rename, cancellationToken),
            RefactorCommand.Move move => new MoveTransform().ApplyMoveAsync(sourceSolution, _root, graph, scopeIds, move, cancellationToken, _tokenIndex, _innerParallelism),
            RefactorCommand.AdjustNamespaces adjust => AdjustNamespacesTransform.ApplyAsync(sourceSolution, _root, graph, scopeIds, adjust, cancellationToken, _tokenIndex),
            RefactorCommand.FixUsings fix => FixUsingsTransform.ApplyAsync(sourceSolution, _root, fix.Paths, cancellationToken),
            RefactorCommand.Batch batch => BatchTransform.ApplyAsync(sourceSolution, _root, graph, scopeIds, batch, cancellationToken, _tokenIndex, _innerParallelism),
            _ => throw new UnreachableException($"unsupported refactor command {command.GetType().Name}"),
        };

    /// <summary>
    /// Computes net file moves, minimal span edits guarded by base SHA-256 hashes, deletions, before/after text
    /// pairs for unified diffing, and the set of every touched path.
    /// </summary>
    private async Task<(
        List<PlannedFileMove> Moves,
        List<PlannedFileEdit> Edits,
        List<RepoPath> Deletes,
        Dictionary<RepoPath, (string? Before, string? After)> FileChanges,
        HashSet<RepoPath> TouchedPaths)> CollectChangesAsync(
        Solution sourceSolution,
        Solution finalSolution,
        IReadOnlyList<(RepoPath Source, RepoPath Target)> rawMoves,
        IReadOnlyList<RepoPath> rawDeletes,
        CancellationToken cancellationToken)
    {
        var plannedMoves = new List<PlannedFileMove>();
        var plannedEdits = new List<PlannedFileEdit>();
        var deletes = new List<RepoPath>(rawDeletes.Distinct().OrderBy(p => p.Relative, StringComparer.Ordinal));
        var fileChanges = new Dictionary<RepoPath, (string? Before, string? After)>();
        var touched = new HashSet<RepoPath>();

        var movedSources = new HashSet<RepoPath>();
        var movedTargets = new HashSet<RepoPath>();
        foreach (var (source, target) in rawMoves.OrderBy(m => m.Source.Relative, StringComparer.Ordinal))
        {
            if (string.Equals(source.Relative, target.Relative, StringComparison.Ordinal))
                continue;
            var movedMerged = await MergeMovedDocumentChangesAsync(sourceSolution, finalSolution, source, target, cancellationToken).ConfigureAwait(false);
            var originalNorm = movedMerged.OriginalNorm;
            var updatedNorm = movedMerged.UpdatedNorm;
            var sha = BaseSha256(originalNorm);

            plannedMoves.Add(new PlannedFileMove(source, target, sha));
            movedSources.Add(source);
            movedTargets.Add(target);
            touched.Add(source);
            touched.Add(target);

            if (!string.Equals(originalNorm, updatedNorm, StringComparison.Ordinal))
            {
                var spanEdits = movedMerged.Edits;
                if (spanEdits.Count > 0)
                    plannedEdits.Add(new PlannedFileEdit(target, sha, spanEdits));
                fileChanges[target] = (originalNorm, updatedNorm);
            }
        }

        foreach (var deleted in deletes)
        {
            touched.Add(deleted);
            var before = await DocumentTextAsync(sourceSolution, deleted, cancellationToken).ConfigureAwait(false);
            if (before is not null)
                fileChanges[deleted] = (NormalizeText(before), null);
        }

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
            if (movedSources.Contains(path) || movedTargets.Contains(path) || deletes.Contains(path))
                continue;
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
        return (plannedMoves, plannedEdits, deletes, fileChanges, touched);
    }

    /// <summary>Extracts changed declaration headers per touched C# file for frozen surface guard checks.</summary>
    private static async Task<Dictionary<RepoPath, IReadOnlyList<string>>> ChangedDeclarationsAsync(
        Solution sourceSolution,
        Solution finalSolution,
        IReadOnlyList<PlannedFileMove> moves,
        IReadOnlyList<PlannedFileEdit> edits,
        IReadOnlyList<RepoPath> deletes,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<RepoPath, IReadOnlyList<string>>();
        var moveByTarget = new Dictionary<RepoPath, RepoPath>();
        foreach (var move in moves)
        {
            moveByTarget[move.Target] = move.Source;
            var before = await DeclarationsAtAsync(sourceSolution, move.Source, cancellationToken).ConfigureAwait(false);
            var after = await DeclarationsAtAsync(finalSolution, move.Target, cancellationToken).ConfigureAwait(false);
            var headers = DiffHeaders(before, after);
            if (headers.Count > 0)
            {
                result[move.Source] = headers;
                result[move.Target] = headers;
            }
            else if (before.All.Count > 0)
            {
                // Moving a file removes its declarations from the frozen source location.
                var removed = DiffHeaders(before, FileDeclarations.Empty);
                if (removed.Count > 0)
                    result[move.Source] = removed;
            }
        }

        foreach (var edit in edits)
        {
            if (moveByTarget.ContainsKey(edit.Path))
                continue;
            var before = await DeclarationsAtAsync(sourceSolution, edit.Path, cancellationToken).ConfigureAwait(false);
            var after = await DeclarationsAtAsync(finalSolution, edit.Path, cancellationToken).ConfigureAwait(false);
            var headers = DiffHeaders(before, after);
            if (headers.Count > 0)
                result[edit.Path] = headers;
        }

        foreach (var deleted in deletes)
        {
            var before = await DeclarationsAtAsync(sourceSolution, deleted, cancellationToken).ConfigureAwait(false);
            var headers = DiffHeaders(before, FileDeclarations.Empty);
            if (headers.Count > 0)
                result[deleted] = headers;
        }

        return result;
    }

    /// <summary>Verifies the final in-memory solution once through <see cref="ForkChecker"/>.</summary>
    private async Task<IReadOnlyList<IntroducedError>> VerifyForkAsync(
        Generation pinned,
        Solution finalSolution,
        IReadOnlySet<ProjectId> scopeIds,
        IReadOnlyCollection<RepoPath> touchedPaths,
        CancellationToken cancellationToken)
    {
        var targets = touchedPaths.OrderBy(p => p.Relative, StringComparer.Ordinal).ToList();
        var unsummarizedBaseline = ViewSummaryApplicator.UnsummarizeForProjects(pinned.Baseline, pinned.SourceBaseline, scopeIds);
        try
        {
            var (errors, reach, _) = await ForkChecker.CheckForkAsync(
                finalSolution,
                pinned with { Baseline = unsummarizedBaseline },
                targets,
                _introduced,
                _reacher,
                _binding,
                cancellationToken, _innerParallelism).ConfigureAwait(false);
            var ordered = errors
                .Distinct()
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ThenBy(e => e.Line)
                .ThenBy(e => e.Column)
                .ToList();
            return CauseLines.Attach(ordered, reach, _root, targets);
        }
        finally
        {
            if (_ownsIntroduced)
                _introduced.ReleaseBaseline();
        }
    }

    /// <summary>
    /// Merges text changes across all target-framework documents of one file so edits inside conditional
    /// <c>#if</c> branches are never dropped when another target framework left that branch untouched.
    /// </summary>
    private static async Task<(string OriginalNorm, string UpdatedNorm, IReadOnlyList<RefactorSpanEdit> Edits)?> MergeDocumentChangesAsync(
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

    /// <summary>Merges text changes across all target-framework documents of a moved file.</summary>
    private static async Task<(string OriginalNorm, string UpdatedNorm, IReadOnlyList<RefactorSpanEdit> Edits)> MergeMovedDocumentChangesAsync(
        Solution sourceSolution,
        Solution finalSolution,
        RepoPath source,
        RepoPath target,
        CancellationToken cancellationToken)
    {
        var originalRaw = await DocumentTextAsync(sourceSolution, source, cancellationToken).ConfigureAwait(false);
        var originalNorm = NormalizeText(originalRaw ?? string.Empty);
        var collected = new List<RefactorSpanEdit>();
        foreach (var id in finalSolution.GetDocumentIdsWithFilePath(target.Absolute))
        {
            var afterDoc = finalSolution.GetDocument(id);
            if (afterDoc is null)
                continue;
            var afterNorm = NormalizeText((await afterDoc.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString());
            if (!string.Equals(originalNorm, afterNorm, StringComparison.Ordinal))
                collected.AddRange(TextChangeBuilder.ComputeEdits(originalNorm, afterNorm));
        }

        if (collected.Count == 0)
            return (originalNorm, originalNorm, []);

        var mergedEdits = MergeSpanEdits(collected);
        var updatedNorm = ApplySpanEdits(originalNorm, mergedEdits);
        var normalizedEdits = TextChangeBuilder.ComputeEdits(originalNorm, updatedNorm);
        return (originalNorm, updatedNorm, normalizedEdits);
    }

    /// <summary>Deduplicates and sorts span edits across target frameworks, skipping overlapping duplicates.</summary>
    private static List<RefactorSpanEdit> MergeSpanEdits(List<RefactorSpanEdit> raw)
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
    private static string ApplySpanEdits(string text, List<RefactorSpanEdit> edits)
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

    /// <summary>The text of the first document matching <paramref name="path"/> in <paramref name="solution"/>, or null.</summary>
    private static async Task<string?> DocumentTextAsync(Solution solution, RepoPath path, CancellationToken cancellationToken)
    {
        var ids = solution.GetDocumentIdsWithFilePath(path.Absolute);
        if (ids.IsEmpty)
            return null;
        var doc = solution.GetDocument(ids[0]);
        return doc is null ? null : (await doc.GetTextAsync(cancellationToken).ConfigureAwait(false)).ToString();
    }

    /// <summary>The parsed declarations of <paramref name="path"/> in <paramref name="solution"/>, or empty when absent.</summary>
    private static async Task<FileDeclarations> DeclarationsAtAsync(Solution solution, RepoPath path, CancellationToken cancellationToken)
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
    private static List<string> DiffHeaders(FileDeclarations before, FileDeclarations after)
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

    /// <summary>Normalizes line endings to <c>\n</c> to match the client applier's base hash and edit offsets.</summary>
    private static string NormalizeText(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="normalizedText"/>.</summary>
    private static string BaseSha256(string normalizedText) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedText)));

    /// <summary>One-line summary describing the planned changes and any blockers.</summary>
    private static string BuildSummary(bool clean, int moves, int edits, int deletes, int conflicts, int errors)
    {
        if (moves == 0 && edits == 0 && deletes == 0 && conflicts == 0 && errors == 0)
            return "no changes";
        var parts = new List<string>();
        if (moves > 0)
            parts.Add(moves == 1 ? "1 file moved" : $"{moves} files moved");
        if (edits > 0)
            parts.Add(edits == 1 ? "1 file edited" : $"{edits} files edited");
        if (deletes > 0)
            parts.Add(deletes == 1 ? "1 file deleted" : $"{deletes} files deleted");
        if (conflicts > 0)
            parts.Add(conflicts == 1 ? "1 conflict" : $"{conflicts} conflicts");
        if (errors > 0)
            parts.Add(errors == 1 ? "1 introduced error" : $"{errors} introduced errors");
        var body = string.Join(", ", parts);
        return clean ? $"clean: {body}" : $"blocked: {body}";
    }
}
