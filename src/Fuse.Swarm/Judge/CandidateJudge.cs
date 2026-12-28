using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Fuse.Check.Candidates;
using Fuse.Check.Diagnostics;
using Fuse.Check.Enrichment;
using Fuse.Check.Model;
using Fuse.Check.Sessions;
using Fuse.Contracts.Model;
using Fuse.Failures;
using Fuse.Judge.Merge;
using Fuse.Judge.Model;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Judge;

/// <summary>
///     Scores candidate unified diffs in memory. Each candidate is applied to a fork of the current solution without
///     writing disk, the fork is checked for the errors it introduces compared with the baseline, and the candidates
///     are ranked (race) or checked applied together with overlaps reported (combine). Frontend files a candidate
///     touches join the same verdicts through the optional frontend backend: their merged texts are checked as
///     overlays, and an overlap merges through the backend instead of the Roslyn merger. When a contract index is
///     supplied, a candidate set that modifies an endpoint-referenced DTO or OpenAPI artifact without updating the
///     tracked artifact and generated client is refused with a named stale-contract conflict instead of a clean verdict.
/// </summary>
internal sealed class CandidateJudge
{
    /// <summary>How many introduced errors one verdict holds at most; the count itself is not capped.</summary>
    private const int MaxReportedErrors = 200;

    private readonly RepoWorkspace _workspace;
    private readonly RepoRoot _root;
    private readonly SessionEdits? _sessions;
    private readonly Func<int>? _innerParallelism;
    private readonly IFrontendBackend? _frontend;

    /// <summary>The generation and green-subset fork each verdict was judged with, keyed by the verdict instance.</summary>
    private readonly ConditionalWeakTable<JudgeVerdict, JudgedExtras> _judged = [];

    /// <param name="workspace">The repository's projects and views.</param>
    /// <param name="root">The repository, which turns a diff's paths into values.</param>
    /// <param name="sessions">The sessions that wrote the working tree's files, whose writer map joins the candidates' own for the <c>CausedBy</c> each error carries, or null when no session is recorded.</param>
    /// <param name="innerParallelism">The degree of parallelism one judging loop runs at, read at every loop, or null for one loop per logical core. The engine passes its scheduler's inner parallelism here.</param>
    /// <param name="frontend">Optional frontend backend scoring the TypeScript, JavaScript, and Svelte files a candidate touches, or null to score C# only. Without it a candidate touching only frontend files conflicts instead of scoring clean.</param>
    public CandidateJudge(RepoWorkspace workspace, RepoRoot root, SessionEdits? sessions = null, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null)
    {
        _workspace = workspace;
        _root = root;
        _sessions = sessions;
        _innerParallelism = innerParallelism;
        _frontend = frontend;
    }

    /// <summary>
    ///     What judging <paramref name="verdict"/> ran against: the generation it pinned and, for a combine whose
    ///     bisect split off a proper green subset, the fork holding exactly that subset. A verdict this judge did
    ///     not produce answers nulls throughout. The generation and the green fork stay in this weak table rather
    ///     than on <see cref="JudgeVerdict"/> because a generation lives in <c>Fuse.Workspace</c>, which the
    ///     <c>Fuse.Judge.Model</c> dependency row may not use; the green subset's touched paths, which name only
    ///     foundation paths, also ride on the verdict itself.
    /// </summary>
    /// <param name="verdict">The verdict a judge run returned.</param>
    /// <returns>The judged generation and green-subset fork, or nulls when the verdict carries neither.</returns>
    internal (Generation? Generation, Solution? GreenSubsetSolution, IReadOnlyList<RepoPath>? GreenSubsetTouched) JudgedExtrasOf(JudgeVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        return _judged.TryGetValue(verdict, out var extras)
            ? (extras.Generation, extras.GreenSubsetSolution, extras.GreenSubsetTouched)
            : (null, null, null);
    }

    /// <param name="candidates">The candidates to score, with the names their verdicts are ranked under.</param>
    /// <param name="mode">Whether to race or combine the candidates.</param>
    /// <param name="budget">How many candidates the call scores and how many bytes of diff it holds.</param>
    /// <param name="cancellationToken">Cancels the scoring.</param>
    public Task<JudgeVerdict> RunAsync(IReadOnlyList<JudgeCandidate> candidates, JudgeMode mode, JudgeBudget budget, CancellationToken cancellationToken) =>
        RunAsync(candidates, mode, budget, bisect: false, cancellationToken);

    /// <param name="candidates">The candidates to score, with the names their verdicts are ranked under.</param>
    /// <param name="mode">Whether to race or combine the candidates.</param>
    /// <param name="budget">How many candidates the call scores and how many bytes of diff it holds.</param>
    /// <param name="bisect">True to split a combine into the maximal green subset and the failing candidates, in memory.</param>
    /// <param name="cancellationToken">Cancels the scoring.</param>
    public Task<JudgeVerdict> RunAsync(IReadOnlyList<JudgeCandidate> candidates, JudgeMode mode, JudgeBudget budget, bool bisect, CancellationToken cancellationToken) =>
        RunAsync(candidates, mode, budget, bisect, worktreeRoots: null, cancellationToken);

    /// <summary>
    ///     Scores the candidates against one worktree's overlay. <paramref name="worktreeRoots"/> names, per
    ///     candidate, the worktree its diff came from, or null for a patch file judged against this repository's
    ///     primary worktree. A set naming more than one worktree is refused before anything is scored: a diff
    ///     from one worktree applied to another's files would score files that are not the candidate's.
    /// </summary>
    /// <param name="candidates">The candidates to score, with the names their verdicts are ranked under.</param>
    /// <param name="mode">Whether to race or combine the candidates.</param>
    /// <param name="budget">How many candidates the call scores and how many bytes of diff it holds.</param>
    /// <param name="bisect">True to split a combine into the maximal green subset and the failing candidates, in memory.</param>
    /// <param name="worktreeRoots">One worktree root per candidate, or null throughout for patch files.</param>
    /// <param name="cancellationToken">Cancels the scoring.</param>
    /// <param name="contracts">The cross-stack contract index for the judged generation, or null when none was built. When present, stale DTO, artifact, or generated-client triples refuse clean instead of scoring clean.</param>
    /// <exception cref="FuseException">The candidates name different worktrees, or a root is not a worktree of this repository.</exception>
    public async Task<JudgeVerdict> RunAsync(
        IReadOnlyList<JudgeCandidate> candidates,
        JudgeMode mode,
        JudgeBudget budget,
        bool bisect,
        IReadOnlyList<string?>? worktreeRoots,
        CancellationToken cancellationToken,
        ContractIndex? contracts = null)
    {
        ThrowWhenPastBounds(candidates, budget);
        var (judgeRoot, overlay) = await ResolveWorktreeAsync(candidates, worktreeRoots, cancellationToken).ConfigureAwait(false);
        var prepared = candidates.Select(candidate => Prepare(candidate, judgeRoot, _frontend is not null)).ToList();
        var touched = prepared.SelectMany(p => p.Files).SelectMany(f => f.Target is { } target ? new[] { f.Path, target } : new[] { f.Path }).Distinct().ToList();
        var generation = overlay is not null
            ? await overlay.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false)
            : await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        generation = await EnsureTouchLoadedAsync(generation, touched, overlay, cancellationToken).ConfigureAwait(false);
        var bases = await ForkChecker.ReadBasesAsync(generation, touched, cancellationToken).ConfigureAwait(false);
        FillFrontendBases(bases, touched);
        var sessionWriters = _sessions?.WritersOf(touched) ?? new Dictionary<RepoPath, IReadOnlySet<string>>();
        var introduced = new IntroducedErrors(_workspace, _innerParallelism);
        var reacher = new ChangeReach(_workspace, _innerParallelism);
        var binding = new CandidateBinding(_workspace, introduced, _innerParallelism);
        try
        {
            return mode == JudgeMode.Combine
                ? await CombineAsync(prepared, judgeRoot, sessionWriters, generation, bases, introduced, reacher, binding, bisect, contracts, cancellationToken).ConfigureAwait(false)
                : await RaceAsync(prepared, judgeRoot, sessionWriters, generation, bases, introduced, reacher, binding, contracts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            introduced.ReleaseBaseline();
        }
    }

    /// <summary>
    ///     The root and overlay one candidate set judges against: the primary worktree when no candidate names a
    ///     root or every candidate names this repository's primary root, the single named worktree's overlay when
    ///     they all name the same other worktree of this repository.
    /// </summary>
    /// <exception cref="FuseException">The candidates name different worktrees, roots do not line up with candidates, or a root belongs to another repository.</exception>
    private async Task<(RepoRoot Root, WorktreeOverlay? Overlay)> ResolveWorktreeAsync(
        IReadOnlyList<JudgeCandidate> candidates,
        IReadOnlyList<string?>? worktreeRoots,
        CancellationToken cancellationToken)
    {
        if (worktreeRoots is null || candidates.Count == 0)
            return (_root, null);
        if (worktreeRoots.Count != candidates.Count)
            throw new FuseException(ErrorCode.InvalidPath, "one worktree root must be named per candidate; name them again");

        var comparer = StringComparer.FromComparison(_root.PathComparison);
        string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        List<string> effective;
        try
        {
            effective = worktreeRoots
                .Select(root => string.IsNullOrWhiteSpace(root) ? Normalize(_root.Path) : Normalize(root))
                .ToList();
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FuseException(ErrorCode.InvalidPath, "a worktree root named for the candidates is not a valid path; name the worktree again");
        }
        var distinct = effective.Distinct(comparer).ToList();
        if (distinct.Count > 1)
        {
            var named = string.Join(", ", candidates.Zip(effective, (candidate, root) => $"'{candidate.Name}' from '{root}'"));
            throw new FuseException(ErrorCode.InvalidPath, $"the candidates come from different worktrees ({named}); judge candidates from one worktree at a time");
        }

        var single = distinct[0];
        if (PathRules.SamePath(single, _root.Path))
            return (_root, null);

        RepoRoot? targetRoot;
        try
        {
            targetRoot = RepoRoot.Find(single);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FuseException(ErrorCode.InvalidPath, $"'{single}' is not a valid worktree path; name the worktree again");
        }

        if (targetRoot is null)
            throw new FuseException(ErrorCode.InvalidPath, $"'{single}' is not inside a git worktree; name a worktree of this repository");

        var overlay = _workspace.GetWorktree(targetRoot);
        if (overlay is not null)
            return (targetRoot, overlay);
        try
        {
            overlay = await _workspace.RegisterWorktreeAsync(targetRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            throw new FuseException(ErrorCode.InvalidPath, $"'{single}' belongs to a different repository; name a worktree of this repository");
        }

        return (targetRoot, overlay);
    }

    /// <summary>Scores each candidate on its own fork and ranks the verdicts.</summary>
    private async Task<JudgeVerdict> RaceAsync(
        IReadOnlyList<PreparedCandidate> prepared,
        RepoRoot judgeRoot,
        IReadOnlyDictionary<RepoPath, IReadOnlySet<string>> sessionWriters,
        Generation generation,
        IReadOnlyDictionary<RepoPath, string?> bases,
        IntroducedErrors introduced,
        ChangeReach reacher,
        CandidateBinding binding,
        ContractIndex? contracts,
        CancellationToken cancellationToken)
    {
        var verdicts = new CandidateScore[prepared.Count];
        await Parallel.ForEachAsync(
            prepared.Select((candidate, index) => (candidate, index)),
            new ParallelOptions { MaxDegreeOfParallelism = IntroducedErrors.ResolveInnerParallelism(_innerParallelism), CancellationToken = cancellationToken },
            async (item, ct) =>
            {
                verdicts[item.index] = await RaceOneAsync(item.candidate, judgeRoot, sessionWriters, generation, bases, introduced, reacher, binding, contracts, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

        var ranked = verdicts
            .OrderBy(v => v.ConflictReason is not null)
            .ThenBy(v => v.Compiles ? 0 : 1)
            .ThenBy(v => v.ErrorCount)
            .ThenBy(v => v.SurfaceBreaks)
            .ThenBy(v => v.Name, StringComparer.Ordinal)
            .Select((verdict, index) => verdict with { Rank = index + 1 })
            .ToList();
        var winner = ranked.FirstOrDefault(v => v.ConflictReason is null);
        var clean = ranked.Count == 0 || (winner is not null && winner.ErrorCount == 0);
        _workspace.Log($"judge: race scored {prepared.Count} candidate(s), winner {(winner is null ? "none" : winner.Name)}");
        var verdict = new JudgeVerdict("race", clean, RaceSummary(prepared.Count, ranked, winner), winner?.Name, [.. ranked], []);
        _judged.Add(verdict, new JudgedExtras(generation, null, null));
        return verdict;
    }

    /// <summary>Scores one candidate: its fork's introduced errors, or why its patch does not apply.</summary>
    private async Task<CandidateScore> RaceOneAsync(
        PreparedCandidate prepared,
        RepoRoot judgeRoot,
        IReadOnlyDictionary<RepoPath, IReadOnlySet<string>> sessionWriters,
        Generation generation,
        IReadOnlyDictionary<RepoPath, string?> bases,
        IntroducedErrors introduced,
        ChangeReach reacher,
        CandidateBinding binding,
        ContractIndex? contracts,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        if (prepared.Conflict is not null)
            return Conflicted(prepared.Spec.Name, prepared.Conflict, timer);
        var buffers = new Dictionary<RepoPath, string?>(bases);
        if (TryApply(prepared, buffers) is { } conflict)
            return Conflicted(prepared.Spec.Name, conflict, timer);
        var affectedPaths = prepared.Files.SelectMany(f => f.Target is { } target ? new[] { f.Path, target } : new[] { f.Path }).ToList();
        var affectedIds = AffectedIds(generation, affectedPaths);
        var unsummarized = ViewSummaryApplicator.UnsummarizeForProjects(generation.Current, generation.SourceCurrent, affectedIds);
        var unsummarizedBaseline = ViewSummaryApplicator.UnsummarizeForProjects(generation.Baseline, generation.SourceBaseline, affectedIds);
        var (fork, touched) = await ForkChecker.ForkAsync(unsummarized, generation.Graph, CSharpBuffers(buffers), cancellationToken).ConfigureAwait(false);
        var owned = touched.Where(p => generation.Graph.OwnersOf(p).Count > 0).ToList();
        var (errors, reach, breaks) = await ForkChecker.CheckForkAsync(fork, generation with { Baseline = unsummarizedBaseline }, owned, introduced, reacher, binding, cancellationToken, _innerParallelism).ConfigureAwait(false);
        var (frontendErrors, frontendUnverifiable) = await FrontendErrorsForAsync([prepared], buffers, judgeRoot, generation, cancellationToken).ConfigureAwait(false);
        if (frontendUnverifiable is not null)
            return Conflicted(prepared.Spec.Name, frontendUnverifiable, timer);
        errors.AddRange(frontendErrors);
        var ordered = errors.Distinct().OrderBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Line).ThenBy(e => e.Column).ToList();
        if (ordered.Count == 0)
        {
            var stale = StaleConflictsOf(contracts, [prepared], judgeRoot);
            if (stale.Count > 0)
                return Conflicted(prepared.Spec.Name, stale[0], timer);
        }

        var writers = WriterMap([prepared], sessionWriters);
        var reported = CauseLines.Attach(ordered, reach, judgeRoot, owned, writers).Take(MaxReportedErrors).Select(Score).ToArray();
        return new CandidateScore(
            prepared.Spec.Name,
            Rank: 0,
            Compiles: ordered.Count == 0,
            ErrorCount: ordered.Count,
            AnalyzerErrorCount: ordered.Count(e => e.FromAnalyzer),
            SurfaceBreaks: breaks,
            ElapsedMs: timer.ElapsedMilliseconds,
            Errors: reported);
    }

    /// <summary>
    ///     Applies every candidate to one fork in order, reporting overlaps, and checks the fork once. An overlap
    ///     the patches cannot apply textually is offered to the Roslyn three-way merger first. A combine that
    ///     introduces errors over at least two candidates is bisected in memory, as is any combine the caller
    ///     bisects explicitly, and the checked fork rides on the verdict for shadow testing.
    /// </summary>
    private async Task<JudgeVerdict> CombineAsync(
        IReadOnlyList<PreparedCandidate> prepared,
        RepoRoot judgeRoot,
        IReadOnlyDictionary<RepoPath, IReadOnlySet<string>> sessionWriters,
        Generation generation,
        IReadOnlyDictionary<RepoPath, string?> bases,
        IntroducedErrors introduced,
        ChangeReach reacher,
        CandidateBinding binding,
        bool bisect,
        ContractIndex? contracts,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var buffers = new Dictionary<RepoPath, string?>(bases);
        var claims = new Dictionary<RepoPath, List<ClaimedRange>>();
        var creators = new Dictionary<RepoPath, string>();
        var conflictByIndex = new Dictionary<int, CandidateScore>();
        for (var i = 0; i < prepared.Count; i++)
        {
            var conflict = prepared[i].Conflict;
            if (conflict is null)
            {
                var trial = new Dictionary<RepoPath, string?>(buffers);
                conflict = await ApplyWithMergeAsync(prepared[i], trial, bases, claims, creators, judgeRoot, cancellationToken).ConfigureAwait(false);
                if (conflict is null)
                {
                    buffers = trial;
                    ClaimRanges(prepared[i], claims, creators);
                }
            }

            if (conflict is not null)
                conflictByIndex[i] = Conflicted(prepared[i].Spec.Name, conflict, timer);
        }

        var combinedPaths = prepared.SelectMany(p => p.Files.SelectMany(f => f.Target is { } target ? new[] { f.Path, target } : new[] { f.Path })).ToList();
        var combinedIds = AffectedIds(generation, combinedPaths);
        var combinedBase = ViewSummaryApplicator.UnsummarizeForProjects(generation.Current, generation.SourceCurrent, combinedIds);
        var combinedBaseline = ViewSummaryApplicator.UnsummarizeForProjects(generation.Baseline, generation.SourceBaseline, combinedIds);
        var (fork, touched) = await ForkChecker.ForkAsync(combinedBase, generation.Graph, CSharpBuffers(buffers), cancellationToken).ConfigureAwait(false);
        var owned = touched.Where(p => generation.Graph.OwnersOf(p).Count > 0).ToList();
        var (errors, reach, breaks) = await ForkChecker.CheckForkAsync(fork, generation with { Baseline = combinedBaseline }, owned, introduced, reacher, binding, cancellationToken, _innerParallelism).ConfigureAwait(false);
        var applied = prepared.Where((_, index) => !conflictByIndex.ContainsKey(index)).ToList();
        var (frontendErrors, frontendUnverifiable) = await FrontendErrorsForAsync(applied, buffers, judgeRoot, generation, cancellationToken).ConfigureAwait(false);
        errors.AddRange(frontendErrors);
        var ordered = errors.Distinct().OrderBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Line).ThenBy(e => e.Column).ToList();
        var reported = CauseLines.Attach(ordered, reach, judgeRoot, owned, WriterMap(prepared, sessionWriters)).Take(MaxReportedErrors).Select(Score).ToArray();
        var ranked = new List<CandidateScore>(prepared.Count);
        for (var i = 0; i < prepared.Count; i++)
        {
            if (conflictByIndex.TryGetValue(i, out var conflicted))
            {
                ranked.Add(conflicted with { Rank = i + 1 });
                continue;
            }

            if (frontendUnverifiable is not null)
            {
                ranked.Add(Conflicted(prepared[i].Spec.Name, frontendUnverifiable, timer) with { Rank = i + 1 });
                continue;
            }

            ranked.Add(new CandidateScore(
                prepared[i].Spec.Name,
                Rank: i + 1,
                Compiles: ordered.Count == 0,
                ErrorCount: ordered.Count,
                AnalyzerErrorCount: ordered.Count(e => e.FromAnalyzer),
                SurfaceBreaks: breaks,
                ElapsedMs: timer.ElapsedMilliseconds,
                Errors: reported));
        }

        var mergeConflicts = ranked.Where(v => v.ConflictReason is not null).Select(v => $"{v.Name}: {v.ConflictReason}").ToArray();
        var staleConflicts = StaleConflictsOf(contracts, applied, judgeRoot);
        var conflicts = mergeConflicts.Concat(staleConflicts).ToArray();
        var clean = ordered.Count == 0 && conflicts.Length == 0;
        _workspace.Log($"judge: combine scored {prepared.Count} candidate(s), {conflicts.Length} conflict(s)");
        BisectOutcome? bisectOutcome = null;
        if (prepared.Count > 0 && (bisect || (prepared.Count >= 2 && ordered.Count > 0) || staleConflicts.Count > 0))
        {
            bisectOutcome = await DeltaBisector.BisectAsync(
                [.. prepared.Select(candidate => candidate.Spec.Name)],
                (names, ct) => EvaluateSubsetAsync(ResolveSubset(prepared, names), judgeRoot, generation, bases, introduced, reacher, binding, contracts, ct),
                cancellationToken).ConfigureAwait(false);
            _workspace.Log($"judge: combine bisect green {bisectOutcome.GreenSubset.Count} candidate(s), failing {bisectOutcome.FailingCandidates.Count}");
        }

        // A bisect that split off a proper green subset keeps that subset's own fork beside the verdict, beside
        // the judged generation, so a caller can shadow-test or land exactly the green subset. The touched paths
        // ride on the verdict itself; the generation and the fork solution stay in the weak table above.
        Solution? greenFork = null;
        IReadOnlyList<RepoPath>? greenTouched = null;
        if (bisectOutcome is not null && bisectOutcome.GreenSubset.Count > 0 && bisectOutcome.GreenSubset.Count < prepared.Count)
        {
            (greenFork, greenTouched) = await TryGreenForkAsync(ResolveSubset(prepared, bisectOutcome.GreenSubset), judgeRoot, generation, bases, contracts, cancellationToken).ConfigureAwait(false);
            if (greenFork is null)
                greenTouched = null;
        }

        var verdict = new JudgeVerdict("combine", clean, CombineSummary(prepared.Count, ordered.Count, conflicts.Length), null, [.. ranked], conflicts, bisectOutcome, fork, owned, greenTouched);

        _judged.Add(verdict, new JudgedExtras(generation, greenFork, greenTouched));
        return verdict;
    }

    /// <summary>Forks exactly one subset's candidates, or answers no fork when a candidate in it does not apply.</summary>
    private async Task<(Solution? Fork, List<RepoPath> Owned)> TryGreenForkAsync(
        IReadOnlyList<PreparedCandidate> subset,
        RepoRoot judgeRoot,
        Generation generation,
        IReadOnlyDictionary<RepoPath, string?> bases,
        ContractIndex? contracts,
        CancellationToken cancellationToken)
    {
        if (StaleConflictsOf(contracts, subset, judgeRoot).Count > 0)
            return (null, []);
        var buffers = new Dictionary<RepoPath, string?>(bases);
        var claims = new Dictionary<RepoPath, List<ClaimedRange>>();
        var creators = new Dictionary<RepoPath, string>();
        foreach (var candidate in subset)
        {
            if (candidate.Conflict is not null)
                return (null, []);
            if (await ApplyWithMergeAsync(candidate, buffers, bases, claims, creators, judgeRoot, cancellationToken).ConfigureAwait(false) is not null)
                return (null, []);
            ClaimRanges(candidate, claims, creators);
        }

        var paths = subset.SelectMany(p => p.Files.SelectMany(f => f.Target is { } target ? new[] { f.Path, target } : new[] { f.Path })).ToList();
        var ids = AffectedIds(generation, paths);
        var combinedBase = ViewSummaryApplicator.UnsummarizeForProjects(generation.Current, generation.SourceCurrent, ids);
        var (fork, touched) = await ForkChecker.ForkAsync(combinedBase, generation.Graph, CSharpBuffers(buffers), cancellationToken).ConfigureAwait(false);
        var owned = touched.Where(p => generation.Graph.OwnersOf(p).Count > 0).ToList();
        foreach (var (path, text) in buffers)
        {
            if (IsFrontendFile(path) && !string.Equals(text, bases.GetValueOrDefault(path), StringComparison.Ordinal) && !owned.Contains(path))
                owned.Add(path);
        }

        return (fork, owned);
    }

    /// <summary>Checks one subset of the candidates on its own fork for the bisect: clean when it applies and introduces no error, else the first conflict or error.</summary>
    private async Task<(bool Clean, string? FirstError)> EvaluateSubsetAsync(
        IReadOnlyList<PreparedCandidate> subset,
        RepoRoot judgeRoot,
        Generation generation,
        IReadOnlyDictionary<RepoPath, string?> bases,
        IntroducedErrors introduced,
        ChangeReach reacher,
        CandidateBinding binding,
        ContractIndex? contracts,
        CancellationToken cancellationToken)
    {
        var buffers = new Dictionary<RepoPath, string?>(bases);
        var claims = new Dictionary<RepoPath, List<ClaimedRange>>();
        var creators = new Dictionary<RepoPath, string>();
        foreach (var candidate in subset)
        {
            if (candidate.Conflict is not null)
                return (false, candidate.Conflict);
            var conflict = await ApplyWithMergeAsync(candidate, buffers, bases, claims, creators, judgeRoot, cancellationToken).ConfigureAwait(false);
            if (conflict is not null)
                return (false, conflict);
            ClaimRanges(candidate, claims, creators);
        }

        if (subset.Count == 0)
            return (true, null);
        if (StaleConflictsOf(contracts, subset, judgeRoot) is { Count: > 0 } stale)
            return (false, stale[0]);
        var paths = subset.SelectMany(p => p.Files.SelectMany(f => f.Target is { } target ? new[] { f.Path, target } : new[] { f.Path })).ToList();
        var ids = AffectedIds(generation, paths);
        var combinedBase = ViewSummaryApplicator.UnsummarizeForProjects(generation.Current, generation.SourceCurrent, ids);
        var combinedBaseline = ViewSummaryApplicator.UnsummarizeForProjects(generation.Baseline, generation.SourceBaseline, ids);
        var (fork, touched) = await ForkChecker.ForkAsync(combinedBase, generation.Graph, CSharpBuffers(buffers), cancellationToken).ConfigureAwait(false);
        var owned = touched.Where(p => generation.Graph.OwnersOf(p).Count > 0).ToList();
        var (errors, _, _) = await ForkChecker.CheckForkAsync(fork, generation with { Baseline = combinedBaseline }, owned, introduced, reacher, binding, cancellationToken, _innerParallelism).ConfigureAwait(false);
        if (errors.Count == 0)
        {
            var (frontendErrors, frontendUnverifiable) = await FrontendErrorsForAsync(subset, buffers, judgeRoot, generation, cancellationToken).ConfigureAwait(false);
            if (frontendUnverifiable is not null)
                return (false, frontendUnverifiable);
            if (frontendErrors.Count > 0)
            {
                var firstFrontend = frontendErrors.Distinct().OrderBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Line).ThenBy(e => e.Column).First();
                return (false, firstFrontend.ToString());
            }

            return (true, null);
        }

        var first = errors.Distinct().OrderBy(e => e.Path, StringComparer.Ordinal).ThenBy(e => e.Line).ThenBy(e => e.Column).First();
        return (false, first.ToString());
    }

    /// <summary>
    ///     The named stale-contract conflicts for one candidate set: every path a candidate diff touches, scorable
    ///     source or not (an OpenAPI artifact update is not a source file but still clears a stale artifact), read
    ///     against the index. Empty when no index was supplied or the touched paths keep the triple current.
    /// </summary>
    /// <param name="contracts">The contract index, or null when none was built.</param>
    /// <param name="candidates">The candidates whose diffs the conflicts answer for.</param>
    /// <param name="judgeRoot">The root the diff paths resolve against.</param>
    private static IReadOnlyList<string> StaleConflictsOf(
        ContractIndex? contracts,
        IReadOnlyList<PreparedCandidate> candidates,
        RepoRoot judgeRoot)
    {
        if (contracts is null || candidates.Count == 0)
            return [];

        var touched = new HashSet<RepoPath>();
        foreach (var candidate in candidates)
        {
            foreach (var file in candidate.Files)
            {
                touched.Add(file.Path);
                if (file.Target is { } target)
                    touched.Add(target);
            }

            var (patches, parseError) = UnifiedDiff.Parse(candidate.Spec.Diff);
            if (parseError is not null)
                continue;
            foreach (var patch in patches)
            {
                foreach (var raw in new[] { patch.Path, patch.NewPath })
                {
                    if (raw == "/dev/null" || raw.Length == 0)
                        continue;
                    try
                    {
                        var path = judgeRoot.PathOf(raw);
                        if (judgeRoot.Contains(path.Absolute))
                            touched.Add(path);
                    }
                    catch (Exception e) when (e is ArgumentException or PathTooLongException)
                    {
                    }
                }
            }
        }

        return touched.Count == 0 ? [] : contracts.StaleContractConflicts(touched);
    }

    /// <summary>The prepared candidates a named subset holds, in candidate order, each name taken as many times as the subset names it.</summary>
    private static List<PreparedCandidate> ResolveSubset(IReadOnlyList<PreparedCandidate> prepared, IReadOnlyList<string> names)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in names)
            counts[name] = counts.GetValueOrDefault(name) + 1;
        var subset = new List<PreparedCandidate>();
        foreach (var candidate in prepared)
        {
            if (counts.TryGetValue(candidate.Spec.Name, out var remaining) && remaining > 0)
            {
                subset.Add(candidate);
                counts[candidate.Spec.Name] = remaining - 1;
            }
        }

        return subset;
    }

    /// <summary>
    ///     Parses one candidate diff into the source files it touches, or the reason it cannot be scored. A diff
    ///     that touches a file which changes how the project builds (a project file) or a binary source file
    ///     conflicts the whole candidate: scoring the rest as if that file were unchanged could call the
    ///     candidate clean when it is not.
    /// </summary>
    private static PreparedCandidate Prepare(JudgeCandidate candidate, RepoRoot root, bool includeFrontend)
    {
        var (patches, parseError) = UnifiedDiff.Parse(candidate.Diff);
        if (parseError is not null)
            return new PreparedCandidate(candidate, [], parseError);

        foreach (var patch in patches)
        {
            foreach (var path in new[] { patch.OldPath, patch.NewPath })
            {
                if (path != "/dev/null" && PathRules.IsProjectFile(path))
                    return new PreparedCandidate(candidate, [], $"the diff touches '{path}', which the judge cannot be scored in memory; remove it from the candidate and judge the rest");
            }
        }

        foreach (var line in candidate.Diff.Split('\n'))
        {
            if (!line.StartsWith("Binary files ", StringComparison.Ordinal))
                continue;
            foreach (var path in BinaryStubPaths(line))
            {
                if (PathRules.IsProjectFile(path) || PathRules.IsSource(path) || (includeFrontend && PathRules.IsFrontendSource(path)))
                    return new PreparedCandidate(candidate, [], $"the diff touches '{path}', which the judge cannot be scored in memory; remove it from the candidate and judge the rest");
            }
        }

        var files = new List<PatchedFile>();
        foreach (var patch in patches)
        {
            if (!PathRules.IsSource(patch.Path) && !(includeFrontend && PathRules.IsFrontendSource(patch.Path)))
                continue;
            RepoPath path;
            RepoPath? target;
            try
            {
                path = root.PathOf(patch.Path);
                target = !patch.IsNew && !patch.IsDeleted && patch.NewPath != patch.OldPath ? root.PathOf(patch.NewPath) : null;
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException)
            {
                return new PreparedCandidate(candidate, [], $"'{patch.Path}' is not a valid path: {e.Message}");
            }

            if (!root.Contains(path.Absolute) || (target is not null && !root.Contains(target.Value.Absolute)))
                continue;
            files.Add(new PatchedFile(patch, path, target));
        }

        // A candidate with no scorable file would check an unchanged fork and win with no errors; it conflicts instead.
        if (files.Count == 0)
            return new PreparedCandidate(candidate, [], "the diff touches no source file in this repository");
        return new PreparedCandidate(candidate, files, null);
    }

    /// <summary>The paths a git binary stub names, without their <c>a/</c> and <c>b/</c> prefixes and without <c>/dev/null</c>.</summary>
    private static IEnumerable<string> BinaryStubPaths(string line)
    {
        var body = line["Binary files ".Length..];
        var differ = body.EndsWith(" differ", StringComparison.Ordinal) ? body[..^" differ".Length] : body;
        var split = differ.IndexOf(" and ", StringComparison.Ordinal);
        if (split < 0)
            yield break;
        foreach (var part in new[] { differ[..split], differ[(split + " and ".Length)..] })
        {
            var path = part.StartsWith("a/", StringComparison.Ordinal) || part.StartsWith("b/", StringComparison.Ordinal) ? part[2..] : part;
            if (path.Length > 0 && path != "/dev/null")
                yield return path;
        }
    }

    /// <summary>
    ///     The writer map for one fork: each applied candidate wrote the files it touches under its own name,
    ///     joined with the sessions that wrote the working tree's files. A cause file exactly one writer wrote
    ///     names that writer as the <c>CausedBy</c> of the errors it causes; a file several writers wrote names none.
    /// </summary>
    private static Dictionary<RepoPath, IReadOnlySet<string>> WriterMap(
        IEnumerable<PreparedCandidate> applied,
        IReadOnlyDictionary<RepoPath, IReadOnlySet<string>> sessionWriters)
    {
        var map = new Dictionary<RepoPath, HashSet<string>>();
        foreach (var candidate in applied)
        {
            if (candidate.Conflict is not null)
                continue;
            foreach (var file in candidate.Files)
            {
                AddWriter(map, file.Path, candidate.Spec.Name);
                if (file.Target is { } target)
                    AddWriter(map, target, candidate.Spec.Name);
            }
        }

        foreach (var (path, writers) in sessionWriters)
        {
            foreach (var writer in writers)
                AddWriter(map, path, writer);
        }

        var result = new Dictionary<RepoPath, IReadOnlySet<string>>(map.Count);
        foreach (var (path, writers) in map)
            result[path] = writers;
        return result;
    }

    /// <summary>Adds one writer to one path's writer set.</summary>
    private static void AddWriter(Dictionary<RepoPath, HashSet<string>> map, RepoPath path, string writer)
    {
        if (!map.TryGetValue(path, out var writers))
            map[path] = writers = new HashSet<string>(StringComparer.Ordinal);
        writers.Add(writer);
    }

    /// <summary>Refuses a request past the candidate bounds, before anything is parsed.</summary>
    /// <exception cref="FuseException">The request names too many candidates, or too many bytes of diff.</exception>
    private static void ThrowWhenPastBounds(IReadOnlyList<JudgeCandidate> candidates, JudgeBudget budget)
    {
        if (candidates.Count > budget.MaxCandidates)
            throw new FuseException(ErrorCode.InvalidPath, $"the {candidates.Count} candidates named are more than the {budget.MaxCandidates} a judge call scores; name fewer");
        long totalBytes = 0;
        foreach (var candidate in candidates)
        {
            var bytes = Encoding.UTF8.GetByteCount(candidate.Diff);
            if (bytes > budget.MaxDiffBytes)
                throw new FuseException(ErrorCode.InvalidPath, $"the diff of '{candidate.Name}' holds {bytes} bytes, more than the {budget.MaxDiffBytes / (1024 * 1024)} MB a candidate holds; shorten the diff");
            totalBytes += bytes;
            if (totalBytes > budget.MaxTotalDiffBytes)
                throw new FuseException(ErrorCode.InvalidPath, $"the candidates hold {totalBytes} bytes of diff, more than the {budget.MaxTotalDiffBytes / (1024 * 1024)} MB a judge call scores; name fewer or shorten the diffs");
        }
    }

    /// <summary>The projects that own <paramref name="paths"/> and their transitive dependents, as the unsummarized view holds them, so a fork binds them from source.</summary>
    private static HashSet<ProjectId> AffectedIds(Generation generation, IReadOnlyList<RepoPath> paths)
    {
        var owners = paths.SelectMany(generation.Graph.OwnersOf).DistinctBy(n => n.Path).ToList();
        var dependents = owners.SelectMany(generation.Graph.DependentsOf).DistinctBy(n => n.Path).ToList();
        var ids = new HashSet<ProjectId>();
        foreach (var node in owners.Concat(dependents))
        {
            foreach (var project in RepoWorkspace.ProjectsFor(generation.SourceCurrent, node))
                ids.Add(project.Id);
        }

        return ids;
    }

    /// <summary>Pins a generation with the touched files' owners and their dependents loaded, so every fork binds from it. An overlay generation loads through its own overlay; the primary through the workspace.</summary>
    private async Task<Generation> EnsureTouchLoadedAsync(Generation generation, IReadOnlyList<RepoPath> touched, WorktreeOverlay? overlay, CancellationToken cancellationToken)
    {
        var owners = touched.SelectMany(generation.Graph.OwnersOf).DistinctBy(n => n.Path).ToList();
        if (owners.Count == 0)
            return generation;
        var dependents = owners.SelectMany(generation.Graph.DependentsOf).DistinctBy(n => n.Path).Where(n => !owners.Any(o => o.Path == n.Path)).ToList();
        var load = owners.Concat(dependents);
        return overlay is not null
            ? await overlay.EnsureLoadedAndPinAsync(load, cancellationToken).ConfigureAwait(false)
            : await _workspace.EnsureLoadedAndPinAsync(load, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Applies one candidate's patches to the buffers, or names why they do not apply.</summary>
    /// <returns>The conflict reason, or null when every patch applied.</returns>
    private static string? TryApply(PreparedCandidate prepared, Dictionary<RepoPath, string?> buffers)
    {
        foreach (var file in prepared.Files)
        {
            if (ApplyOneFile(file, buffers) is { } conflict)
                return conflict;
        }

        return null;
    }

    /// <summary>Applies one file patch to the buffers, or names why it does not apply.</summary>
    /// <returns>The conflict reason, or null when the patch applied.</returns>
    private static string? ApplyOneFile(PatchedFile file, Dictionary<RepoPath, string?> buffers)
    {
        var patch = file.Patch;
        var current = buffers[file.Path];
        if (patch.IsNew)
        {
            if (current is not null)
                return $"{file.Path.Relative} is created by the patch but is already in the tree";
            var created = UnifiedDiff.ApplyToText("", patch);
            switch (created)
            {
                case PatchResult.Conflicted conflicted:
                    return conflicted.Reason;
                case PatchResult.Applied applied:
                    buffers[file.Path] = applied.Text;
                    break;
                default:
                    throw new UnreachableException($"a patch result is applied or conflicted, not {created.GetType().Name}");
            }

            return null;
        }

        if (current is null)
        {
            if (patch.IsDeleted)
                return null;
            return $"{file.Path.Relative} is changed by the patch but is not in the tree";
        }

        if (file.Target is { } target)
        {
            var renamed = UnifiedDiff.ApplyToText(current, patch);
            switch (renamed)
            {
                case PatchResult.Conflicted conflicted:
                    return conflicted.Reason;
                case PatchResult.Applied applied:
                    buffers[file.Path] = null;
                    buffers[target] = applied.Text;
                    break;
                default:
                    throw new UnreachableException($"a patch result is applied or conflicted, not {renamed.GetType().Name}");
            }

            return null;
        }

        if (patch.IsDeleted)
        {
            if (UnifiedDiff.ApplyToText(current, patch) is PatchResult.Conflicted deleteConflict)
                return deleteConflict.Reason;
            buffers[file.Path] = null;
            return null;
        }

        var appliedText = UnifiedDiff.ApplyToText(current, patch);
        switch (appliedText)
        {
            case PatchResult.Conflicted conflicted:
                return conflicted.Reason;
            case PatchResult.Applied applied:
                buffers[file.Path] = applied.Text;
                break;
            default:
                throw new UnreachableException($"a patch result is applied or conflicted, not {appliedText.GetType().Name}");
        }

        return null;
    }

    /// <summary>
    ///     Applies one candidate to the buffers: each file patch textually first, and a file whose hunks overlap an
    ///     earlier candidate's, or whose patch no longer matches the merged text, through the three-way merger of
    ///     its base, merged and incoming texts: the Roslyn merger for C# files, the frontend backend's merge for
    ///     frontend files.
    /// </summary>
    /// <returns>The conflict reason, or null when every file applied or merged.</returns>
    private async Task<string?> ApplyWithMergeAsync(
        PreparedCandidate prepared,
        Dictionary<RepoPath, string?> buffers,
        IReadOnlyDictionary<RepoPath, string?> bases,
        IReadOnlyDictionary<RepoPath, List<ClaimedRange>> claims,
        IReadOnlyDictionary<RepoPath, string> creators,
        RepoRoot judgeRoot,
        CancellationToken cancellationToken)
    {
        foreach (var file in prepared.Files)
        {
            var overlap = FindFileOverlap(file, claims, creators);
            var beforePath = buffers[file.Path];
            var beforeTarget = file.Target is { } target ? buffers[target] : null;
            var conflict = ApplyOneFile(file, buffers);
            if (conflict is null && overlap is null)
                continue;
            buffers[file.Path] = beforePath;
            if (file.Target is { } restoreTarget)
                buffers[restoreTarget] = beforeTarget;
            var merged = await TrySemanticMergeAsync(file, buffers, bases, overlap ?? conflict!, judgeRoot, cancellationToken).ConfigureAwait(false);
            if (merged is not null)
                return merged;
        }

        return null;
    }

    /// <summary>
    ///     Merges one file patch the textual apply could not, from the file's base text, the text merged so far and
    ///     the text the patch makes on its own, or keeps the fallback reason when the merger declines: a created
    ///     or deleted file, a file that is not C#, a file an earlier candidate brought in, or two patches that
    ///     change the same member.
    /// </summary>
    /// <returns>null when the merged text stands in the buffers, else the conflict reason to report.</returns>
    private async Task<string?> TrySemanticMergeAsync(
        PatchedFile file,
        Dictionary<RepoPath, string?> buffers,
        IReadOnlyDictionary<RepoPath, string?> bases,
        string fallbackReason,
        RepoRoot judgeRoot,
        CancellationToken cancellationToken)
    {
        if (file.Patch.IsNew || file.Patch.IsDeleted)
            return fallbackReason;
        var isCSharp = file.Path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        var isFrontend = _frontend is not null && IsFrontendFile(file.Path);
        if (!isCSharp && !isFrontend)
            return fallbackReason;
        if (!bases.TryGetValue(file.Path, out var baseText) || baseText is null)
            return fallbackReason;
        var mergedSoFar = buffers[file.Path] ?? (file.Target is { } target ? buffers[target] : null);
        if (mergedSoFar is null)
            return fallbackReason;
        var single = new Dictionary<RepoPath, string?> { [file.Path] = baseText };
        if (file.Target is { } singleTarget)
            single[singleTarget] = bases[singleTarget];
        if (ApplyOneFile(file, single) is not null)
            return fallbackReason;
        if (single[file.Target ?? file.Path] is not { } incomingText)
            return fallbackReason;
        if (string.Equals(incomingText, mergedSoFar, StringComparison.Ordinal))
            return null;
        if (isFrontend)
        {
            var frontendMerged = await _frontend!.MergeThreeWayAsync(judgeRoot, file.Target ?? file.Path, baseText, mergedSoFar, incomingText, cancellationToken).ConfigureAwait(false);
            if (!frontendMerged.Merged || frontendMerged.MergedContent is null)
                return frontendMerged.ConflictReason is { Length: > 0 } frontendReason ? $"{fallbackReason}: {frontendReason}" : fallbackReason;
            if (file.Target is { } frontendTarget)
            {
                buffers[file.Path] = null;
                buffers[frontendTarget] = frontendMerged.MergedContent;
            }
            else
            {
                buffers[file.Path] = frontendMerged.MergedContent;
            }

            return null;
        }

        var result = AstThreeWayMerger.TryMerge(baseText, mergedSoFar, incomingText, file.Path.Relative);
        if (!result.Merged || result.Text is null)
            return result.ConflictReason is { Length: > 0 } reason ? $"{fallbackReason}: {reason}" : fallbackReason;
        if (file.Target is { } mergeTarget)
        {
            buffers[file.Path] = null;
            buffers[mergeTarget] = result.Text;
        }
        else
        {
            buffers[file.Path] = result.Text;
        }

        return null;
    }

    /// <summary>Names the earlier candidate the file patch's hunks overlap, or null when it touches nothing claimed.</summary>
    private static string? FindFileOverlap(PatchedFile file, IReadOnlyDictionary<RepoPath, List<ClaimedRange>> claims, IReadOnlyDictionary<RepoPath, string> creators)
    {
        if (creators.TryGetValue(file.Path, out var creator))
            return $"hunks overlap {creator} in {file.Path.Relative}";
        if (file.Target is { } target && creators.TryGetValue(target, out var targetCreator))
            return $"hunks overlap {targetCreator} in {target.Relative}";
        if (!claims.TryGetValue(file.Path, out var ranges))
            return null;
        foreach (var hunk in file.Patch.Hunks)
        {
            var start = hunk.OldStart;
            var end = hunk.OldStart + Math.Max(hunk.OldCount, 1);
            foreach (var range in ranges)
            {
                if (start < range.End && range.Start < end)
                    return $"hunks overlap {range.Owner} in {file.Path.Relative}";
            }
        }

        return null;
    }

    /// <summary>Claims the candidate's hunk ranges and created files, so a later candidate that touches them conflicts.</summary>
    private static void ClaimRanges(PreparedCandidate candidate, Dictionary<RepoPath, List<ClaimedRange>> claims, Dictionary<RepoPath, string> creators)
    {
        foreach (var file in candidate.Files)
        {
            if (file.Target is { } target)
                creators[target] = candidate.Spec.Name;
            if (file.Patch.IsNew)
            {
                creators[file.Path] = candidate.Spec.Name;
                continue;
            }

            if (!claims.TryGetValue(file.Path, out var ranges))
                claims[file.Path] = ranges = [];
            if (file.Patch.IsDeleted)
            {
                ranges.Add(new ClaimedRange(0, int.MaxValue, candidate.Spec.Name));
                continue;
            }

            foreach (var hunk in file.Patch.Hunks)
                ranges.Add(new ClaimedRange(hunk.OldStart, hunk.OldStart + Math.Max(hunk.OldCount, 1), candidate.Spec.Name));
        }
    }

    /// <summary>True for a frontend source path: TypeScript, JavaScript, a Svelte component, or a Svelte rune module.</summary>
    /// <param name="path">The path to name.</param>
    /// <returns>True when the path is a frontend source.</returns>
    private static bool IsFrontendFile(RepoPath path) => PathRules.IsFrontendSource(path.Absolute);

    /// <summary>The buffers a Roslyn fork holds: every entry but the frontend files, which no solution document holds.</summary>
    /// <param name="buffers">The merged candidate texts.</param>
    /// <returns>The non-frontend buffer entries.</returns>
    private static Dictionary<RepoPath, string?> CSharpBuffers(Dictionary<RepoPath, string?> buffers) =>
        buffers.Where(pair => !IsFrontendFile(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);

    /// <summary>
    ///     Fills the base text of each touched frontend file no view holds, from disk at its path (already under
    ///     the root the candidates judge against), so a frontend patch applies and merges against the text it was
    ///     diffed from. A file the tree does not hold (a candidate's new file) keeps a null base.
    /// </summary>
    /// <param name="bases">The base texts read from the generation's views.</param>
    /// <param name="touched">Every path a candidate touches.</param>
    private static void FillFrontendBases(Dictionary<RepoPath, string?> bases, IReadOnlyList<RepoPath> touched)
    {
        foreach (var path in touched)
        {
            if (!IsFrontendFile(path) || bases.GetValueOrDefault(path) is not null)
                continue;
            try
            {
                if (File.Exists(path.Absolute))
                    bases[path] = File.ReadAllText(path.Absolute).Replace("\r\n", "\n", StringComparison.Ordinal);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
    }

    /// <summary>
    ///     The introduced frontend errors of one judged subset, checked through the backend with the merged buffers
    ///     as overlays. A subset touching no frontend file, or judged without a backend, holds no frontend errors.
    ///     When the backend names a missing prerequisite and checked nothing, the subset is unverifiable instead:
    ///     scoring it clean would call a frontend change verified when nothing checked it.
    /// </summary>
    /// <param name="subset">The candidates whose merged buffers are checked.</param>
    /// <param name="buffers">The merged candidate texts.</param>
    /// <param name="judgeRoot">The root the candidates judge against.</param>
    /// <param name="generation">The generation whose graph names the frontend roots.</param>
    /// <param name="cancellationToken">Cancels the backend check.</param>
    /// <returns>The frontend errors, or the unverifiable reason when the backend could not check.</returns>
    private async Task<(List<CompilerError> Errors, string? Unverifiable)> FrontendErrorsForAsync(
        IReadOnlyList<PreparedCandidate> subset,
        Dictionary<RepoPath, string?> buffers,
        RepoRoot judgeRoot,
        Generation generation,
        CancellationToken cancellationToken)
    {
        if (_frontend is null)
            return ([], null);

        var files = subset
            .SelectMany(candidate => candidate.Files)
            .SelectMany(file => file.Target is { } target ? new[] { file.Path, target } : new[] { file.Path })
            .Where(IsFrontendFile)
            .Distinct()
            .ToList();
        if (files.Count == 0)
            return ([], null);

        var overlays = new Dictionary<RepoPath, string?>();
        foreach (var file in files)
            overlays[file] = buffers.GetValueOrDefault(file);
        var result = await _frontend.CheckFilesAsync(judgeRoot, generation.Graph, files, overlays, cancellationToken).ConfigureAwait(false);
        if (result.FilesChecked == 0 && result.PrerequisiteAdvisory is { Length: > 0 } advisory)
            return ([], advisory);
        return ([.. result.Errors], null);
    }

    /// <summary>The verdict for a candidate whose patch does not apply.</summary>
    private static CandidateScore Conflicted(string name, string reason, Stopwatch timer) =>
        new(name, Rank: 0, Compiles: false, ErrorCount: 0, ConflictReason: reason) { ElapsedMs = timer.ElapsedMilliseconds };

    /// <summary>One introduced error as the judge scores it, with the cause to print under it.</summary>
    private static CandidateScore.ScoredError Score(IntroducedError error)
    {
        var cause = error.Cause;
        CandidateScore.ScoredCause? scored = cause switch
        {
            Cause.Changed changed => new CandidateScore.ScoredCause(Removed: false, changed.Declaration),
            Cause.Removed removed => new CandidateScore.ScoredCause(Removed: true, removed.Declaration),
            null => null,
            _ => throw new UnreachableException($"a cause is changed or removed, not {cause.GetType().Name}"),
        };
        return new CandidateScore.ScoredError(
            error.Error.Path,
            error.Error.Line,
            error.Error.Column,
            error.Error.Id,
            error.Error.Message,
            error.Error.FromAnalyzer,
            scored,
            error.IsCauseLeftOut)
        {
            GeneratedFile = error.GeneratedFile,
            CausedBy = error.CausedBy,
        };
    }

    /// <summary>The one-line verdict over a race.</summary>
    private static string RaceSummary(int count, List<CandidateScore> ranked, CandidateScore? winner)
    {
        string summary;
        if (ranked.Count == 0)
        {
            summary = "no candidates to judge";
        }
        else if (winner is null)
        {
            summary = $"no candidate applied: {ConflictsPhrase(count)}";
        }
        else
        {
            summary = winner.ErrorCount == 0
                ? $"best of {count}: {winner.Name} compiles with no errors introduced"
                : $"best of {count}: {winner.Name} introduces {ErrorsPhrase(winner.ErrorCount)}";
            var conflicts = ranked.Count(v => v.ConflictReason is not null);
            if (conflicts > 0)
                summary += $", {ConflictsPhrase(conflicts)}";
        }

        return summary;
    }

    /// <summary>The one-line verdict over a combine.</summary>
    private static string CombineSummary(int count, int errors, int conflicts)
    {
        if (count == 0)
            return "no candidates to judge";
        var summary = errors == 0
            ? $"combined {count - conflicts} of {count} with no errors introduced"
            : $"combined {count - conflicts} of {count} introduces {ErrorsPhrase(errors)}";
        if (conflicts > 0)
            summary += $", {ConflictsPhrase(conflicts)}";
        return summary;
    }

    private static string ErrorsPhrase(int count) => count == 1 ? "1 error" : $"{count} errors";

    private static string ConflictsPhrase(int count) => count == 1 ? "1 conflict" : $"{count} conflicts";

    /// <summary>One candidate with its diff parsed: the source files it touches, or why it cannot be scored.</summary>
    private sealed record PreparedCandidate(JudgeCandidate Spec, IReadOnlyList<PatchedFile> Files, string? Conflict);

    /// <summary>One file patch with its paths resolved: the file it reads and, for a rename, the file it writes.</summary>
    private sealed record PatchedFile(UnifiedDiff.FilePatch Patch, RepoPath Path, RepoPath? Target);

    /// <summary>Old-file lines one candidate's hunks hold, half open, so a later candidate that touches them conflicts.</summary>
    private readonly record struct ClaimedRange(int Start, int End, string Owner);

    /// <summary>What one verdict was judged against: its generation and its green subset's fork, when the bisect split one off.</summary>
    /// <param name="Generation">The generation the verdict's forks were checked against.</param>
    /// <param name="GreenSubsetSolution">The fork holding exactly the bisect green subset, or null when no proper green subset was split off.</param>
    /// <param name="GreenSubsetTouched">The paths the green subset fork holds changed, beside its solution.</param>
    private sealed record JudgedExtras(Generation Generation, Solution? GreenSubsetSolution, IReadOnlyList<RepoPath>? GreenSubsetTouched);
}
