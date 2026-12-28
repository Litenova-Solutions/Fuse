using System.Diagnostics;
using Fuse.Check.Candidates;
using Fuse.Check.Diagnostics;
using Fuse.Check.Enrichment;
using Fuse.Check.Model;
using Fuse.Check.Sessions;
using Fuse.Judge;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Refactor.Transforms;
using Fuse.Refactoring.Abstractions;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.AutoFix;

/// <summary>
/// Plans deterministic in-memory auto-fixes for the scoped files without writing the working tree: loads the
/// owning projects and their transitive dependents as an unsummarized source view, runs the five fixers in
/// order, drops every file whose edits touch another session's file or a frozen surface, verifies the
/// combined result introduces no new compiler error, checks it once with <see cref="ForkChecker"/>, and
/// computes minimal span edits guarded by base SHA-256 hashes. The engine route answers a PlanAutoFix request
/// with this plan mapped to the wire, so the client writes verified fixes through the refactoring applier and
/// the engine stays read-only.
/// </summary>
/// <remarks>
/// A fix that fails its recompile verification is dropped cleanly: it contributes no edit and no conflict, and
/// the remaining compiler errors still surface through the check that follows. Only a target path outside the
/// repository is reported as a conflict, because the caller named it. The result is clean when it holds no
/// conflict; errors the fixes could not repair remain listed as introduced errors against HEAD and do not block
/// applying the verified edits.
/// </remarks>
internal sealed class AutoFixPlanner : IQuickFixPlanner
{
    private readonly RepoWorkspace _workspace;
    private readonly RepoRoot _root;
    private readonly IntroducedErrors _introduced;
    private readonly ChangeReach _reacher;
    private readonly CandidateBinding _binding;
    private readonly bool _ownsIntroduced;
    private readonly AutoFixerRunner _runner = new();
    private readonly AutoFixTargetResolver _targetResolver;
    private readonly FrontendAutoFixPlanner _frontendPlanner;
    private readonly AutoFixChangeCollector _changeCollector;
    private readonly SolutionFileReverter _reverter = new();
    private readonly GuardConflictDropper _guardDropper;
    private readonly AutoFixErrorValidator _errorValidator;
    private readonly WorkspaceEditPlanConverter _planConverter = new();

    /// <param name="workspace">The repository's warm workspace and views.</param>
    /// <param name="root">The repository owning every file in the plan.</param>
    /// <param name="sessions">Tracks which sessions wrote each file for ownership conflict checks.</param>
    /// <param name="findGuardViolations">Callback querying frozen surface guards for changed declarations.</param>
    /// <param name="tokenIndex">Optional shared syntax token index warmed across engine requests.</param>
    /// <param name="introduced">Optional shared introduced-error collector with warm analyzer profiles and baseline store.</param>
    /// <param name="frontend">Optional frontend backend planning verified fixes for the frontend targets, or null for C# only.</param>
    internal AutoFixPlanner(
        RepoWorkspace workspace,
        RepoRoot root,
        SessionEdits sessions,
        Func<IReadOnlyList<RepoPath>, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>>, IReadOnlyList<RefactorGuardViolation>> findGuardViolations,
        SyntaxTokenIndex? tokenIndex = null,
        IntroducedErrors? introduced = null,
        IFrontendBackend? frontend = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(findGuardViolations);
        _workspace = workspace;
        _root = root;
        _ownsIntroduced = introduced is null;
        _introduced = introduced ?? new IntroducedErrors(workspace);
        var sharedTokenIndex = tokenIndex ?? new SyntaxTokenIndex(root, workspace.Log);
        _reacher = new ChangeReach(workspace, sharedTokenIndex);
        _binding = new CandidateBinding(workspace, _introduced);
        _targetResolver = new AutoFixTargetResolver(root, sessions);
        _frontendPlanner = new FrontendAutoFixPlanner(root, sessions, frontend);
        _changeCollector = new AutoFixChangeCollector(root);
        _guardDropper = new GuardConflictDropper(workspace, root, sessions, findGuardViolations, _reverter);
        _errorValidator = new AutoFixErrorValidator(_reverter);
    }

    /// <summary>Compatibility delegator for <see cref="AutoFixerRunner.ApplyFixersAsync"/>.</summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns <paramref name="targets"/>.</param>
    /// <param name="targets">C# files or directories to fix, as canonical repository paths.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The transformed solution holding only verified fixes, with one conflict per target outside the root.</returns>
    internal static Task<TransformStepResult> ApplyFixersAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, CancellationToken cancellationToken) =>
        new AutoFixerRunner().ApplyFixersAsync(solution, root, targets, cancellationToken);

    /// <summary>Compatibility delegator for <see cref="AutoFixerRunner.ResolveDocuments"/>.</summary>
    /// <param name="solution">The solution whose documents to resolve.</param>
    /// <param name="root">The repository that owns the targets.</param>
    /// <param name="targets">C# files or directories, as canonical repository paths.</param>
    /// <param name="conflicts">Collects one conflict per path outside the repository root.</param>
    /// <param name="unchangedNoun">The noun the conflict message gives what was left unchanged.</param>
    /// <returns>The ids of the C# documents the targets address.</returns>
    internal static List<DocumentId> ResolveDocuments(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, List<RefactorConflict> conflicts, string unchangedNoun) =>
        new AutoFixerRunner().ResolveDocuments(solution, root, targets, conflicts, unchangedNoun);

    /// <summary>Plans the verified quick-fixes for <paramref name="targets"/> as a <see cref="WorkspaceEditPlan"/>.</summary>
    /// <param name="solution">The solution to transform; it is never written to disk.</param>
    /// <param name="root">The repository owning <paramref name="targets"/>.</param>
    /// <param name="targets">C# files or directories to fix, as canonical repository paths.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The verified quick-fix plan, empty when no fix verifies.</returns>
    public async Task<WorkspaceEditPlan> PlanQuickFixesAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(targets);
        var step = await _runner.ApplyFixersAsync(solution, root, targets, cancellationToken).ConfigureAwait(false);
        var collected = await _changeCollector.CollectChangesAsync(solution, step.Solution, cancellationToken).ConfigureAwait(false);
        return await _planConverter.ToWorkspaceEditPlanAsync(collected.Edits, solution, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Plans and verifies auto-fixes against a fresh generation without touching disk.</summary>
    /// <param name="session">The session whose files to fix when <paramref name="paths"/> is empty, or null for every changed file.</param>
    /// <param name="paths">Files or directories to fix; empty means the session files, or every changed C# file.</param>
    /// <param name="includeDiff">True to populate <see cref="RefactorResult.UnifiedDiff"/>.</param>
    /// <param name="cancellationToken">Cancels the sync, transform, or verification.</param>
    /// <returns>The verified auto-fix plan with edits, remaining errors, and out-of-repository conflicts.</returns>
    internal async Task<RefactorResult> PlanAsync(
        string? session,
        IReadOnlyList<RepoPath> paths,
        bool includeDiff,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var timer = Stopwatch.StartNew();
        var stage = Stopwatch.StartNew();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        var (fixerTargets, seedPaths) = _targetResolver.ResolveTargets(generation, session, paths);
        var scope = await RefactorScopeLoader.LoadAsync(_workspace, generation, seedPaths, cancellationToken).ConfigureAwait(false);
        var loadMs = stage.ElapsedMilliseconds;
        var pinned = scope.Generation;
        var sourceSolution = scope.SourceSolution;
        var scopeIds = scope.ScopeProjectIds;

        stage.Restart();
        var step = await _runner.ApplyFixersAsync(sourceSolution, _root, fixerTargets, cancellationToken).ConfigureAwait(false);
        var finalSolution = step.Solution;
        var conflicts = new List<RefactorConflict>(step.Conflicts);

        var editsResult = await _changeCollector.CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
        var transformMs = stage.ElapsedMilliseconds;

        stage.Restart();
        var guarded = await _guardDropper.DropGuardConflictedFilesAsync(sourceSolution, finalSolution, editsResult, session, cancellationToken).ConfigureAwait(false);
        finalSolution = guarded.FinalSolution;
        var (edits, finalFileChanges, finalTouched) = await _changeCollector.CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
        if (finalTouched.Count > 0)
        {
            var beforeCounts = await _errorValidator.CompilationErrorCountsAsync(sourceSolution, scopeIds, cancellationToken).ConfigureAwait(false);
            var afterCounts = await _errorValidator.CompilationErrorCountsAsync(finalSolution, scopeIds, cancellationToken).ConfigureAwait(false);
            if (_errorValidator.IntroducesNewError(beforeCounts, afterCounts))
            {
                // Per-file isolation: a file whose own fixes introduce a new error drops alone, and the verified
                // fixes in other files stay. Only when no such split verifies (every file fails alone, or the
                // kept files still fail together) does the whole plan drop.
                var culprits = await _errorValidator.FindErrorIntroducingFilesAsync(sourceSolution, finalSolution, beforeCounts, scopeIds, finalTouched, cancellationToken).ConfigureAwait(false);
                var dropAll = culprits.Count == 0 || culprits.Count >= finalTouched.Count;
                if (!dropAll)
                {
                    finalSolution = await _reverter.RevertFilesAsync(finalSolution, sourceSolution, culprits, cancellationToken).ConfigureAwait(false);
                    (edits, finalFileChanges, finalTouched) = await _changeCollector.CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
                    var keptCounts = await _errorValidator.CompilationErrorCountsAsync(finalSolution, scopeIds, cancellationToken).ConfigureAwait(false);
                    dropAll = _errorValidator.IntroducesNewError(beforeCounts, keptCounts);
                    if (!dropAll)
                        _workspace.Log($"autofix: dropped fixes in {culprits.Count} file(s) that introduce a new compiler error; kept the verified fixes in the rest");
                }

                if (dropAll)
                {
                    _workspace.Log("autofix: combined fixes introduce a new compiler error, so every edit was dropped");
                    finalSolution = sourceSolution;
                    (edits, finalFileChanges, finalTouched) = await _changeCollector.CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var collectMs = stage.ElapsedMilliseconds;

        stage.Restart();
        var introducedErrors = finalTouched.Count > 0
            ? await VerifyForkAsync(pinned, finalSolution, scopeIds, finalTouched, cancellationToken).ConfigureAwait(false)
            : new List<IntroducedError>();
        var verifyMs = stage.ElapsedMilliseconds;
        foreach (var (frontendEdit, frontendChange) in await _frontendPlanner.FrontendEditsAsync(pinned, session, paths, cancellationToken).ConfigureAwait(false))
        {
            edits.Add(frontendEdit);
            finalFileChanges[frontendEdit.Path] = frontendChange;
        }

        edits.Sort((left, right) => string.Compare(left.Path.Relative, right.Path.Relative, StringComparison.Ordinal));
        var diff = includeDiff && edits.Count > 0
            ? PlanDiffBuilder.BuildUnifiedDiff(_root, [], finalFileChanges)
            : null;
        var clean = conflicts.Count == 0;
        var summary = BuildSummary(clean, edits.Count, conflicts.Count, introducedErrors.Count);
        timer.Stop();
        _workspace.Log($"autofix: load={loadMs}ms transform={transformMs}ms collect={collectMs}ms verify={verifyMs}ms touched={finalTouched.Count} total={timer.ElapsedMilliseconds}ms");
        return new RefactorResult(
            clean,
            summary,
            [],
            edits,
            [],
            conflicts,
            introducedErrors,
            [],
            diff,
            timer.ElapsedMilliseconds);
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
                cancellationToken).ConfigureAwait(false);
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

    /// <summary>One-line summary describing the planned edits, any blockers, and the errors that remain.</summary>
    private string BuildSummary(bool clean, int edits, int conflicts, int remainingErrors)
    {
        if (edits == 0 && conflicts == 0 && remainingErrors == 0)
            return "no changes";
        var parts = new List<string>();
        if (edits > 0)
            parts.Add(edits == 1 ? "1 file edited" : edits + " files edited");
        if (conflicts > 0)
            parts.Add(conflicts == 1 ? "1 conflict" : conflicts + " conflicts");
        if (remainingErrors > 0)
            parts.Add(remainingErrors == 1 ? "1 error remains" : remainingErrors + " errors remain");
        var body = string.Join(", ", parts);
        return clean ? "clean: " + body : "blocked: " + body;
    }
}
