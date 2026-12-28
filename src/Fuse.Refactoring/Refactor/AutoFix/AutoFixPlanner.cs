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
using Fuse.Judge;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Refactor.Model;
using Fuse.Refactor.Planning;
using Fuse.Refactor.Transforms;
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
internal sealed class AutoFixPlanner
{
    private readonly RepoWorkspace _workspace;
    private readonly RepoRoot _root;
    private readonly SessionEdits _sessions;
    private readonly Func<IReadOnlyList<RepoPath>, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>>, IReadOnlyList<RefactorGuardViolation>> _findGuardViolations;
    private readonly SyntaxTokenIndex _tokenIndex;
    private readonly IntroducedErrors _introduced;
    private readonly ChangeReach _reacher;
    private readonly CandidateBinding _binding;
    private readonly bool _ownsIntroduced;
    private readonly IFrontendBackend? _frontend;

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
        _frontend = frontend;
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
        _introduced = introduced ?? new IntroducedErrors(workspace);
        _reacher = new ChangeReach(workspace, _tokenIndex);
        _binding = new CandidateBinding(workspace, _introduced);
    }

    /// <summary>
    /// Runs the five fixers in order (missing usings, member typos, async signatures, interface stubs, unused
    /// usings last so usings made unnecessary by earlier fixes are pruned) over <paramref name="solution"/>.
    /// </summary>
    /// <param name="solution">The solution to transform; the working tree is never written.</param>
    /// <param name="root">The repository that owns <paramref name="targets"/>.</param>
    /// <param name="targets">C# files or directories to fix, as canonical repository paths.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    /// <returns>The transformed solution holding only verified fixes, with one conflict per target outside the root.</returns>
    internal static async Task<TransformStepResult> ApplyFixersAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, CancellationToken cancellationToken)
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
    internal static List<DocumentId> ResolveDocuments(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> targets, List<RefactorConflict> conflicts, string unchangedNoun)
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
    private static void AddRetainedConflicts(List<RefactorConflict> conflicts, TransformStepResult step)
    {
        foreach (var conflict in step.Conflicts.Where(c => c.Kind == RefactorConflictKind.OutOfRepository))
        {
            if (!conflicts.Any(c => c.Kind == conflict.Kind && c.Path.Absolute == conflict.Path.Absolute))
                conflicts.Add(conflict);
        }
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
        var (fixerTargets, seedPaths) = ResolveTargets(generation, session, paths);
        var scope = await RefactorScopeLoader.LoadAsync(_workspace, generation, seedPaths, cancellationToken).ConfigureAwait(false);
        var loadMs = stage.ElapsedMilliseconds;
        var pinned = scope.Generation;
        var sourceSolution = scope.SourceSolution;
        var scopeIds = scope.ScopeProjectIds;

        stage.Restart();
        var step = await ApplyFixersAsync(sourceSolution, _root, fixerTargets, cancellationToken).ConfigureAwait(false);
        var finalSolution = step.Solution;
        var conflicts = new List<RefactorConflict>(step.Conflicts);

        var editsResult = await CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
        var transformMs = stage.ElapsedMilliseconds;

        stage.Restart();
        var guarded = await DropGuardConflictedFilesAsync(sourceSolution, finalSolution, editsResult, session, cancellationToken).ConfigureAwait(false);
        finalSolution = guarded.FinalSolution;
        var (edits, finalFileChanges, finalTouched) = await CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
        if (finalTouched.Count > 0)
        {
            var beforeCounts = await CompilationErrorCountsAsync(sourceSolution, scopeIds, cancellationToken).ConfigureAwait(false);
            var afterCounts = await CompilationErrorCountsAsync(finalSolution, scopeIds, cancellationToken).ConfigureAwait(false);
            if (IntroducesNewError(beforeCounts, afterCounts))
            {
                // Per-file isolation: a file whose own fixes introduce a new error drops alone, and the verified
                // fixes in other files stay. Only when no such split verifies (every file fails alone, or the
                // kept files still fail together) does the whole plan drop.
                var culprits = await FindErrorIntroducingFilesAsync(sourceSolution, finalSolution, beforeCounts, scopeIds, finalTouched, cancellationToken).ConfigureAwait(false);
                var dropAll = culprits.Count == 0 || culprits.Count >= finalTouched.Count;
                if (!dropAll)
                {
                    finalSolution = await RevertFilesAsync(finalSolution, sourceSolution, culprits, cancellationToken).ConfigureAwait(false);
                    (edits, finalFileChanges, finalTouched) = await CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
                    var keptCounts = await CompilationErrorCountsAsync(finalSolution, scopeIds, cancellationToken).ConfigureAwait(false);
                    dropAll = IntroducesNewError(beforeCounts, keptCounts);
                    if (!dropAll)
                        _workspace.Log($"autofix: dropped fixes in {culprits.Count} file(s) that introduce a new compiler error; kept the verified fixes in the rest");
                }

                if (dropAll)
                {
                    _workspace.Log("autofix: combined fixes introduce a new compiler error, so every edit was dropped");
                    finalSolution = sourceSolution;
                    (edits, finalFileChanges, finalTouched) = await CollectChangesAsync(sourceSolution, finalSolution, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var collectMs = stage.ElapsedMilliseconds;

        stage.Restart();
        var introducedErrors = finalTouched.Count > 0
            ? await VerifyForkAsync(pinned, finalSolution, scopeIds, finalTouched, cancellationToken).ConfigureAwait(false)
            : new List<IntroducedError>();
        var verifyMs = stage.ElapsedMilliseconds;
        foreach (var (frontendEdit, frontendChange) in await FrontendEditsAsync(pinned, session, paths, cancellationToken).ConfigureAwait(false))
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

    /// <summary>
    ///     The verified whole-file edits the frontend backend plans for the frontend targets: only a result the
    ///     backend verified with strictly fewer errors than the file held becomes an edit, guarded by the SHA-256
    ///     of the text on disk it replaces, exactly as a C# edit guards its base text.
    /// </summary>
    /// <param name="generation">The pinned generation whose graph names the frontend roots and whose non-sources hold the changed frontend files.</param>
    /// <param name="session">The session whose files to fix when <paramref name="paths"/> is empty, or null for every changed frontend file.</param>
    /// <param name="paths">Files or directories to fix; empty means the session's changed frontend files, or every changed frontend file.</param>
    /// <param name="cancellationToken">Cancels the backend call.</param>
    /// <returns>The verified edits with their before and after texts for diffing.</returns>
    private async Task<List<(PlannedFileEdit Edit, (string? Before, string? After) Change)>> FrontendEditsAsync(
        Generation generation,
        string? session,
        IReadOnlyList<RepoPath> paths,
        CancellationToken cancellationToken)
    {
        if (_frontend is null || generation.Graph.FrontendRoots.Count == 0)
            return [];

        var files = FrontendTargetFiles(generation, session, paths);
        if (files.Count == 0)
            return [];

        var results = await _frontend.PlanAutoFixAsync(_root, generation.Graph, files, cancellationToken).ConfigureAwait(false);
        var byAbsolute = files.ToDictionary(file => file.Absolute, StringComparer.Ordinal);
        var edits = new List<(PlannedFileEdit, (string?, string?))>();
        foreach (var result in results)
        {
            if (!result.Verified || result.ErrorsAfter >= result.ErrorsBefore)
                continue;
            RepoPath path;
            try
            {
                path = _root.PathOf(result.Path);
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                continue;
            }

            if (!byAbsolute.TryGetValue(path.Absolute, out var target))
                continue;
            string current;
            try
            {
                current = await File.ReadAllTextAsync(target.Absolute, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                continue;
            }

            var currentNorm = current.Replace("\r\n", "\n", StringComparison.Ordinal);
            var fixedNorm = result.FixedContent.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (string.Equals(currentNorm, fixedNorm, StringComparison.Ordinal))
                continue;
            edits.Add((
                new PlannedFileEdit(target, BaseSha256(currentNorm), [new RefactorSpanEdit(0, currentNorm.Length, fixedNorm)]),
                (currentNorm, fixedNorm)));
        }

        return edits;
    }

    /// <summary>The frontend files to fix, with another session's files left out when <paramref name="session"/> is named.</summary>
    /// <param name="generation">The pinned generation whose non-sources hold the changed frontend files.</param>
    /// <param name="session">The requesting session, when no path is named.</param>
    /// <param name="paths">The files or directories the caller named.</param>
    /// <returns>The distinct frontend target files in path order.</returns>
    private List<RepoPath> FrontendTargetFiles(Generation generation, string? session, IReadOnlyList<RepoPath> paths)
    {
        var files = new List<RepoPath>();
        if (paths.Count > 0)
        {
            foreach (var path in paths)
            {
                if (PathRules.IsFrontendSource(path.Absolute) && File.Exists(path.Absolute))
                    files.Add(path);
                else if (Directory.Exists(path.Absolute))
                    files.AddRange(FrontendFilesUnder(path.Absolute));
            }
        }
        else
        {
            files = [.. generation.NonSources.Where(path => PathRules.IsFrontendSource(path.Absolute))];
            if (!string.IsNullOrWhiteSpace(session))
            {
                var writers = _sessions.WritersOf(files);
                var own = files
                    .Where(path => writers.TryGetValue(path, out var pathWriters) && pathWriters.Any(w => _sessions.IsOwnEdit(w, session)))
                    .ToList();
                if (own.Count > 0)
                    files = own;
            }
        }

        var distinct = files.DistinctBy(path => path.Absolute).OrderBy(path => path.Relative, StringComparer.Ordinal).ToList();
        if (!string.IsNullOrWhiteSpace(session) && paths.Count > 0)
        {
            var writers = _sessions.WritersOf(distinct);
            distinct = [.. distinct.Where(path => !writers.TryGetValue(path, out var pathWriters) || pathWriters.Any(w => _sessions.IsOwnEdit(w, session)))];
        }

        return distinct;
    }

    /// <summary>The frontend files under one directory, pruning dependency and build-output directories.</summary>
    /// <param name="directory">The absolute directory to walk.</param>
    /// <returns>The frontend files found, as repository paths under the root.</returns>
    private List<RepoPath> FrontendFilesUnder(string directory)
    {
        var files = new List<RepoPath>();
        var stack = new Stack<string>();
        stack.Push(directory);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly))
                {
                    if (PathRules.IsFrontendSource(file) && _root.Contains(file))
                        files.Add(_root.PathOf(file));
                }

                foreach (var sub in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                        || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                        || name.Equals(".svelte-kit", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stack.Push(sub);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return files;
    }

    /// <summary>The files to fix and the seed paths that load their projects for one request.</summary>
    /// <param name="generation">The pinned generation whose changed set the targets come from.</param>
    /// <param name="session">The requesting session, when no path is named.</param>
    /// <param name="paths">The files or directories the caller named.</param>
    private (List<RepoPath> FixerTargets, List<RepoPath> SeedPaths) ResolveTargets(Generation generation, string? session, IReadOnlyList<RepoPath> paths)
    {
        if (paths.Count > 0)
        {
            var distinct = new List<RepoPath>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                if (seen.Add(path.Absolute))
                    distinct.Add(path);
            }

            return (distinct, ExpandDirectories(distinct));
        }

        var changed = generation.Changed
            .Where(p => p.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (string.IsNullOrWhiteSpace(session))
            return (changed, changed);
        var writers = _sessions.WritersOf(changed);
        var sessionFiles = changed
            .Where(p => writers.TryGetValue(p, out var pathWriters) && pathWriters.Any(w => _sessions.IsOwnEdit(w, session)))
            .ToList();
        var targets = sessionFiles.Count > 0 ? sessionFiles : changed;
        return (targets, targets);
    }

    /// <summary>Expands directory targets to the C# files under them so their projects load for the scope.</summary>
    /// <param name="paths">The named files or directories.</param>
    private List<RepoPath> ExpandDirectories(IReadOnlyList<RepoPath> paths)
    {
        var result = new List<RepoPath>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!Directory.Exists(path.Absolute))
            {
                if (seen.Add(path.Absolute))
                    result.Add(path);
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(path.Absolute, "*.cs", SearchOption.AllDirectories)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var candidate = _root.PathOf(file);
                if (seen.Add(candidate.Absolute))
                    result.Add(candidate);
            }
        }

        return result;
    }

    /// <summary>Reverts every file whose edits hit a session-ownership or frozen-guard conflict, dropping those fixes.</summary>
    /// <param name="sourceSolution">The solution before any fix.</param>
    /// <param name="finalSolution">The solution after every fixer ran.</param>
    /// <param name="collected">The edits, file changes, and touched paths of <paramref name="finalSolution"/>.</param>
    /// <param name="session">The requesting session, or null.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private async Task<(Solution FinalSolution, List<PlannedFileEdit> Edits, Dictionary<RepoPath, (string? Before, string? After)> FileChanges, HashSet<RepoPath> Touched)> DropGuardConflictedFilesAsync(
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
        var reverted = await RevertFilesAsync(finalSolution, sourceSolution, paths, cancellationToken).ConfigureAwait(false);
        return (reverted, collected.Edits, collected.FileChanges, collected.Touched);
    }

    /// <summary>Restores the source text of every listed file in <paramref name="finalSolution"/>.</summary>
    /// <param name="finalSolution">The solution holding the fixes to revert.</param>
    /// <param name="sourceSolution">The solution before any fix.</param>
    /// <param name="paths">The files to revert.</param>
    /// <param name="cancellationToken">Stops waiting for Roslyn.</param>
    private static async Task<Solution> RevertFilesAsync(Solution finalSolution, Solution sourceSolution, IReadOnlyList<RepoPath> paths, CancellationToken cancellationToken)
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

    /// <summary>
    /// Computes minimal span edits guarded by base SHA-256 hashes, the before and after texts for diffing, and
    /// the set of every touched path between <paramref name="sourceSolution"/> and <paramref name="finalSolution"/>.
    /// </summary>
    private async Task<(List<PlannedFileEdit> Edits, Dictionary<RepoPath, (string? Before, string? After)> FileChanges, HashSet<RepoPath> Touched)> CollectChangesAsync(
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

    /// <summary>Extracts changed declaration headers per edited C# file for frozen surface guard checks.</summary>
    private static async Task<Dictionary<RepoPath, IReadOnlyList<string>>> ChangedDeclarationsAsync(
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

    /// <summary>The compilation-wide error counts of the scoped projects, keyed by diagnostic id and message.</summary>
    private static async Task<Dictionary<string, int>> CompilationErrorCountsAsync(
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
    private static async Task<List<RepoPath>> FindErrorIntroducingFilesAsync(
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
                : await RevertFilesAsync(finalSolution, sourceSolution, others, cancellationToken).ConfigureAwait(false);
            var soloCounts = await CompilationErrorCountsAsync(solo, scopeIds, cancellationToken).ConfigureAwait(false);
            if (IntroducesNewError(beforeCounts, soloCounts))
                culprits.Add(file);
        }

        return culprits;
    }

    /// <summary>True when <paramref name="after"/> reports any error key more often than <paramref name="before"/>.</summary>
    private static bool IntroducesNewError(Dictionary<string, int> before, Dictionary<string, int> after)
    {
        foreach (var (key, count) in after)
        {
            if (count > (before.TryGetValue(key, out var already) ? already : 0))
                return true;
        }

        return false;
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

    /// <summary>Normalizes line endings to <c>\n</c> to match the client applier's base hash and edit offsets.</summary>
    private static string NormalizeText(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="normalizedText"/>.</summary>
    private static string BaseSha256(string normalizedText) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedText)));

    /// <summary>One-line summary describing the planned edits, any blockers, and the errors that remain.</summary>
    private static string BuildSummary(bool clean, int edits, int conflicts, int remainingErrors)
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
