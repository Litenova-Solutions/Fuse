using System.Collections.Concurrent;
using System.Diagnostics;
using Fuse.Check.Analyzers;
using Fuse.Check.Candidates;
using Fuse.Check.Diagnostics;
using Fuse.Check.Enrichment;
using Fuse.Check.Model;
using Fuse.Check.Sessions;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Identity;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Check.Pipeline;

/// <summary>
///     Reports the errors the working tree has that HEAD does not, in the targets and in every file a declaration change
///     can reach, including files in dependent projects. It composes the steps below in order and records each as a
///     <see cref="Phase"/>. It is safe to call concurrently: each call pins a <see cref="Generation"/> and holds a
///     <see cref="CheckContext"/> of its own, and the engine calls it from its scheduler reader pool, so several
///     checks run at once.
/// </summary>
/// <remarks>
///     The check grows only as far as the change requires:
///     <list type="number">
///         <item><see cref="TargetResolver"/> turns the scope into targets, and their owning projects load.</item>
///         <item><see cref="IntroducedErrors"/> binds every target and keeps the errors HEAD does not have.</item>
///         <item>
///             <see cref="ChangeReach"/> finds the targets with declaration changes. With none (a body-only edit),
///             nothing else can gain an error and the check ends there.
///         </item>
///         <item>
///             Otherwise the dependents of the projects with declaration changes load, <see cref="ChangeReach"/> turns
///             the changes into a <see cref="Reach"/>, and <see cref="CandidateBinding"/> binds what it names.
///         </item>
///         <item>
///             When the check is answered to a session, <see cref="SessionAttribution"/> leaves out the errors other
///             sessions' edits caused without it.
///         </item>
///         <item><see cref="CauseLines"/> gives each error in a candidate the declaration change that reached it.</item>
///         <item>
///             <see cref="GeneratedSource"/> names the file a build generates that declares what an error is about, which
///             may only be older than its source.
///         </item>
///     </list>
/// </remarks>
internal sealed class Checker
{
    private const int MaxReported = 200;

    /// <summary>
    ///     Past this many changed files the kept answer is skipped: hashing every file costs more than the reuse saves.
    ///     The same number as the whole-project threshold, so one number to remember.
    /// </summary>

    /// <summary>How many sessions the engine log names per check before counting the rest.</summary>
    private const int MaxLoggedSessions = 10;

    /// <summary>How many times one check restarts on a newer generation after coverage recovery, before it reports the missing project.</summary>
    private const int MaxCoverageRestarts = 2;

    private static readonly CheckResult NoTargets = new([], 0, [], [], 0, false, 0, 0, 0);

    private readonly RepoWorkspace _workspace;
    private readonly TargetResolver _targets;
    private readonly IntroducedErrors _introduced;
    private readonly ChangeReach _reach;
    private readonly CandidateBinding _candidates;
    private readonly SessionEdits _sessions;
    private readonly SessionAttribution _attribution;
    private readonly GeneratedSource _generated;
    private readonly SpanChecker _spanChecker;
    private readonly KeptCheck _kept = new();
    private readonly Func<int> _innerParallelism;
    private readonly IFrontendBackend? _frontend;

    /// <summary>Drops every kept answer, for the memory budget's shed order; a later check binds again.</summary>
    public void ClearKeptAnswers() => _kept.Clear();

    /// <summary>Shared syntax token index warmed by checks and reused by navigation and refactoring.</summary>
    internal SyntaxTokenIndex TokenIndex => _reach.TokenIndex;

    /// <summary>Shared introduced-error collector holding warm analyzer profiles and baseline store caches.</summary>
    internal IntroducedErrors Introduced => _introduced;

    /// <param name="workspace">The repository's projects and views.</param>
    /// <param name="sessions">Which sessions wrote each changed file; a check answered to a session reads it.</param>
    /// <param name="innerParallelism">Optional adaptive degree-of-parallelism provider; defaults to <see cref="Environment.ProcessorCount"/>.</param>
    /// <param name="frontend">Optional frontend backend checking the frontend files a scope covers, or null to check C# only. A repository without frontend roots never calls it.</param>
    public Checker(RepoWorkspace workspace, SessionEdits sessions, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null)
    {
        _frontend = frontend;
        _workspace = workspace;
        _innerParallelism = innerParallelism ?? (() => Environment.ProcessorCount);
        _targets = new TargetResolver(workspace);
        // One selector plans a project's analyzers for the span check and (through the collector) the file check,
        // so a plan probed on one path is not probed again on the other.
        var analyzers = new AnalyzerSelector(() => workspace.ConfigurationGeneration, workspace.Log);
        _introduced = new IntroducedErrors(workspace, _innerParallelism, analyzers);
        _reach = new ChangeReach(workspace, _innerParallelism);
        _candidates = new CandidateBinding(workspace, _introduced, _innerParallelism);
        _sessions = sessions;
        _attribution = new SessionAttribution(workspace, _introduced, sessions, _innerParallelism);
        _generated = new GeneratedSource(workspace.Root);
        _spanChecker = new SpanChecker(workspace.Root, analyzers);
    }

    /// <summary>The active changed-file cutoff past which kept answers are skipped.</summary>
    internal int KeptLimit => _kept.MaxChangedFilesLimit;

    /// <summary>Updates scaled limits across kept-answer caching and candidate binding from engine ceiling and workspace size.</summary>
    internal void UpdateLimits(long ceilingBytes, int totalCsFiles)
    {
        _kept.UpdateChangedFilesLimit(PlanLimits.KeptAnswerAt(ceilingBytes, totalCsFiles));
        _candidates.UpdateWholeProjectLimit(PlanLimits.WholeProjectAt(ceilingBytes, totalCsFiles));
    }

    /// <param name="scope">The files to check, or every change since HEAD.</param>
    /// <param name="phases">Collects how long each phase of this check took; <see cref="PhaseTimes.None"/> collects nothing.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public Task<CheckResult> CheckAsync(CheckScope scope, PhaseTimes phases, CancellationToken cancellationToken) =>
        CheckAsync(scope, null, phases, cancellationToken);

    /// <param name="scope">The files to check, or every change since HEAD.</param>
    /// <param name="session">
    ///     The session the answer is for, or null to answer with every error. A session is told only the errors its own
    ///     edits cause, alone or together with other sessions' edits (<see cref="SessionAttribution"/>).
    /// </param>
    /// <param name="phases">Collects how long each phase of this check took; <see cref="PhaseTimes.None"/> collects nothing.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public Task<CheckResult> CheckAsync(CheckScope scope, string? session, PhaseTimes phases, CancellationToken cancellationToken) =>
        CheckAsync(scope, session, AnalyzerRun.Full, phases, cancellationToken);

    /// <param name="scope">The files to check, or every change since HEAD.</param>
    /// <param name="session">The session the answer is for, or null to answer with every error.</param>
    /// <param name="analyzers">How analyzers run on the working tree.</param>
    /// <param name="phases">Collects how long each phase of this check took; <see cref="PhaseTimes.None"/> collects nothing.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <param name="maxReported">How many errors the answer holds at most; 0 keeps the default cap.</param>
    public Task<CheckResult> CheckAsync(CheckScope scope, string? session, AnalyzerRun analyzers, PhaseTimes phases, CancellationToken cancellationToken, int maxReported = 0) =>
        CheckAsync(scope, session, analyzers, phases, CheckOptions.Default, cancellationToken, maxReported);

    /// <param name="scope">The files to check, or every change since HEAD.</param>
    /// <param name="session">The session the answer is for, or null to answer with every error.</param>
    /// <param name="analyzers">How analyzers run on the working tree.</param>
    /// <param name="phases">Collects how long each phase of this check took; <see cref="PhaseTimes.None"/> collects nothing.</param>
    /// <param name="options">Optional fast-path and repair-packet controls.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <param name="maxReported">How many errors the answer holds at most; 0 keeps the default cap.</param>
    /// <param name="pinned">
    ///     The generation the caller just synced for this request, or null to sync here. The check answers over it
    ///     instead of syncing a second time. A restart on a newer generation after coverage recovery syncs again
    ///     instead of answering from it.
    /// </param>
    public async Task<CheckResult> CheckAsync(CheckScope scope, string? session, AnalyzerRun analyzers, PhaseTimes phases, CheckOptions options, CancellationToken cancellationToken, int maxReported = 0, Generation? pinned = null)
    {
        var effectiveOptions = options ?? CheckOptions.Default;
        for (var restart = 0; ; restart++)
        {
            try
            {
                return await CheckOnceAsync(scope, session, analyzers, phases, effectiveOptions, maxReported, restart == 0 ? pinned : null, cancellationToken).ConfigureAwait(false);
            }
            catch (CoverageRestartException) when (restart < MaxCoverageRestarts)
            {
                // The writer published a generation that holds the reached project this pin lacked. The next
                // attempt pins it and answers from it alone.
            }
        }
    }

    private async Task<CheckResult> CheckOnceAsync(CheckScope scope, string? session, AnalyzerRun analyzers, PhaseTimes phases, CheckOptions options, int maxReported, Generation? pinned, CancellationToken cancellationToken)
    {
        var context = new CheckContext(analyzers, reuse: scope is CheckScope.AllChanges);
        _introduced.BeginContext(context);
        try
        {
            return await CheckOnceWithContextAsync(scope, session, analyzers, phases, options, maxReported, pinned, context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The check ends here: release this context's baseline pins so a later check reads HEAD's errors
            // from the store once no other concurrent check still pins that baseline generation.
            _introduced.ReleaseBaseline(context);
        }
    }

    private async Task<CheckResult> CheckOnceWithContextAsync(CheckScope scope, string? session, AnalyzerRun analyzers, PhaseTimes phases, CheckOptions options, int maxReported, Generation? pinned, CheckContext context, CancellationToken cancellationToken)
    {
        var syncing = phases.Start();
        IReadOnlyList<RepoPath> known = scope is CheckScope.NamedPaths scoped ? ScopeExpansion.RecentlyWritten(_workspace.Root, scoped.Named) : TargetResolver.NamedPaths(scope);
        // The caller may hand the generation it just synced for this request (pinned), and the check then answers
        // over it instead of syncing again. Without one, a check of every change confirms the changed set against
        // git here: a write the watcher has not reported yet is otherwise in no set, and the check answers over
        // files it never saw.
        var generation = pinned ?? await _workspace.SyncAndPinAsync(known, cancellationToken, confirmWithDisk: scope is CheckScope.AllChanges).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        // A file that matches HEAD again is no longer credited to the sessions that wrote it, whichever check sees it first.
        _sessions.Forget(generation.Changed);

        IReadOnlyList<string> scopedPaths = scope is CheckScope.NamedPaths namedPaths ? ScopeExpansion.DisplaySpecs(_workspace.Root, namedPaths.Named) : [];
        // A check of every change answered to a registered session starts from that session's files alone: the
        // changed files under its registration's patterns and the files the writers record credits it with. The
        // reach of declaration changes in those files into the rest of the repository stays whole, so a break the
        // session caused elsewhere is still reported. With none of its own files changed, the answer is clean.
        // The frontend files this scope covers: every changed frontend source for a check of every change, the
        // named frontend files for a file scope. Empty without a frontend backend or frontend roots, so a .NET
        // repository's check runs exactly as it did before frontend checking existed.
        var frontendFiles = FrontendFilesOf(scope, generation);
        HashSet<RepoPath>? sessionKeep = null;
        if (scope is CheckScope.AllChanges && session is not null && _sessions.RegistrationFor(session) is { } registration)
        {
            sessionKeep = SessionKeep(generation, session, registration);
            foreach (var file in frontendFiles)
            {
                if (registration.Patterns.Any(pattern => PathPattern.Matches(pattern, file.Relative)))
                    sessionKeep.Add(file);
            }

            foreach (var (path, writers) in _sessions.WritersOf(frontendFiles))
            {
                if (writers.Any(writer => _sessions.IsOwnEdit(writer, session)))
                    sessionKeep.Add(path);
            }

            if (sessionKeep.Count == 0)
                return NoTargets with { NonCSharpChanged = generation.NonSourceChanged, NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)] };
        }

        var scopedFrontendFiles = sessionKeep is null
            ? frontendFiles
            : [.. frontendFiles.Where(file => sessionKeep.Contains(file))];

        var targets = scope is CheckScope.NamedPaths pathScope
            ? ScopeExpansion.Expand(_workspace, generation, pathScope.Named)
            : _targets.Resolve(scope, generation, scope is CheckScope.AllChanges && session is not null ? SessionExcluded(generation, session, sessionKeep) : null);
        // An additional file an analyzer reads is no target, so a check of every change binds its owning
        // projects whole below, and an edit to one is analyzed without a restart.
        var additionalFiles = ChangedAdditionalFiles(generation);
        var additionalOwners = scope is CheckScope.AllChanges ? ChangedAdditionalOwners(generation, additionalFiles) : [];
        // Named files that are all outside every project, or not C# sources, would check nothing and read as a pass.
        // A named frontend file checks through the frontend backend instead, so it is not refused here.
        if (targets.Count == 0 && scopedFrontendFiles.Count == 0 && scope is CheckScope.Files { Paths.Count: > 0 } named)
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.NothingToCheck([.. named.Paths.Select(p => p.Relative)]));
        if (targets.Count == 0 && scopedFrontendFiles.Count == 0 && scope is CheckScope.NamedPaths)
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.NothingToCheck([.. scopedPaths]));
        if (targets.Count == 0 && additionalOwners.Count == 0 && scopedFrontendFiles.Count == 0)
            return NoTargets with { NonCSharpChanged = generation.NonSourceChanged, NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)] };
        if (targets.Count == 0 && additionalOwners.Count == 0)
            return await FrontendOnlyResultAsync(scopedFrontendFiles, sessionKeep, generation, scopedPaths, maxReported, cancellationToken).ConfigureAwait(false);

        // The sync above has folded in every edit, so what the pinned generation holds keys the answer a repeat of
        // this check gets. A check of every change answers from a kept answer only when its views hold the tree on
        // disk; an answer bound from older text is never kept under the current tree's key. Only paths whose view
        // disagrees with disk are re-patched under the writer lock.
        var fresh = true;
        if (scope is CheckScope.AllChanges && generation.Changed.Count > 0)
        {
            var (stale, unreadable) = await FindStaleChangedAsync(generation, cancellationToken).ConfigureAwait(false);
            if (stale.Count > 0)
            {
                generation = await _workspace.PatchAndPinAsync(stale, cancellationToken).ConfigureAwait(false);
                var (remainingStale, afterUnreadable) = await FindStaleChangedAsync(generation, stale, cancellationToken).ConfigureAwait(false);
                unreadable += afterUnreadable + remainingStale.Count;
            }

            if (unreadable > 0)
            {
                fresh = false;
                _workspace.Log($"check: {unreadable} changed file(s) could not be read from disk, so this answer is not kept");
            }
        }
        // Past the bound the kept answer costs more hashing than it saves; the check runs as usual. A check answered
        // to a registered session keys only by its kept files and their dependency closure, so an edit in an
        // unrelated sibling project does not stale the answer a swarm of sessions on one tree keeps re-asking for.
        List<RepoPath> changedForLimit = sessionKeep is not null
            ? KeptFilesFor(generation, sessionKeep, additionalFiles)
            : [.. generation.Changed.Concat(additionalFiles).Distinct()];
        // A changed frontend file is in neither Changed nor the analyzer configs, so the kept key hashes it
        // explicitly: editing it must stale a kept answer that carries its frontend errors.
        if (scopedFrontendFiles.Count > 0)
            changedForLimit = [.. changedForLimit.Concat(scopedFrontendFiles).Distinct()];
        string? keptKey = null;
        if (changedForLimit.Count > _kept.MaxChangedFilesLimit)
            _workspace.Log($"check: kept answer skipped, {changedForLimit.Count} changed file(s) past {_kept.MaxChangedFilesLimit}");
        else if (fresh)
        {
            List<RepoPath> keptFiles = sessionKeep is not null
                ? changedForLimit
                : [.. changedForLimit.Concat(AnalyzerConfigFilesOf(generation)).Distinct()];
            keptKey = KeptKeyFor(scope, session, analyzers, options, maxReported, generation, keptFiles);
        }
        if (keptKey is not null && _kept.TryGet(keptKey, out var kept))
        {
            _workspace.Log("check: kept answer");
            return kept;
        }

        var loading = phases.Start();
        var owners = OwnersOf(generation.Graph, targets);
        owners.AddRange(additionalOwners.Where(owner => !owners.Any(known => known.Path == owner.Path)));
        generation = await _workspace.EnsureLoadedAndPinAsync(owners, cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Load, loading);
        if (additionalOwners.Count > 0)
            _introduced.InvalidateAdditionalOwners(additionalOwners, generation);

        var timer = Stopwatch.StartNew();
        var errors = new List<CompilerError>();
        List<RepoPath> surfaceCheckTargets;
        if (options.InteractiveFast)
        {
            var spanErrors = new ConcurrentBag<CompilerError>();
            var fallbackTargets = new ConcurrentBag<RepoPath>();
            await Parallel.ForEachAsync(
                targets,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _innerParallelism()), CancellationToken = cancellationToken },
                async (target, ct) =>
                {
                    if (await _spanChecker.TryCheckFileAsync(target, generation, context, ct).ConfigureAwait(false) is { } fastErrors)
                    {
                        foreach (var error in fastErrors)
                            spanErrors.Add(error);
                    }
                    else
                    {
                        fallbackTargets.Add(target);
                    }
                }).ConfigureAwait(false);

            errors.AddRange(spanErrors);
            surfaceCheckTargets = [.. fallbackTargets];
            if (surfaceCheckTargets.Count > 0)
                errors.AddRange(await _introduced.InFilesAsync(surfaceCheckTargets, generation, context, cancellationToken).ConfigureAwait(false));
        }
        else
        {
            errors = await _introduced.InFilesAsync(targets, generation, context, cancellationToken).ConfigureAwait(false);
            surfaceCheckTargets = [.. targets];
        }

        // The owning projects bind whole, so an analyzer error the edited content causes is reported wherever
        // it is located: in a source the analyzer names or in the additional file itself.
        if (additionalOwners.Count > 0)
        {
            foreach (var owner in additionalOwners)
                errors.AddRange(await _introduced.InProjectAsync(owner, generation, context, cancellationToken).ConfigureAwait(false));
        }

        var targetsMs = timer.ElapsedMilliseconds;
        phases.Add(Phase.BindTargets, timer);
        var parts = context.TakeBindParts();
        phases.Add(Phase.BindUpdate, parts.UpdateMs);
        phases.Add(Phase.BindCompiler, parts.CompilerMs);
        phases.Add(Phase.BindAnalyzers, parts.AnalyzerMs);
        phases.Add(Phase.BindFrameworks, parts.Documents);

        // Which targets have declaration changes (syntax only), then what those changes can reach.
        var diffing = phases.Start();
        var changedTargets = await ChangedTargetsAsync(surfaceCheckTargets, generation, cancellationToken).ConfigureAwait(false);

        phases.Add(Phase.SurfaceDiff, diffing);
        var changedIn = OwnersOf(generation.Graph, changedTargets);
        var dependents = new List<ProjectNode>();
        Reach reach = new Reach.None();
        var filesChecked = targets.Count;
        var wholeProjects = false;
        var wholeCauses = new List<WholeProjectCause>();
        if (changedIn.Count > 0)
        {
            dependents = changedIn.SelectMany(generation.Graph.DependentsOf).DistinctBy(p => p.Path)
                .Where(p => !changedIn.Any(s => s.Path == p.Path))
                .ToList();
            var loadingDependents = phases.Start();
            generation = await _workspace.EnsureLoadedAndPinAsync(dependents, cancellationToken).ConfigureAwait(false);
            phases.Add(Phase.LoadDependents, loadingDependents);

            var reached = changedIn.Concat(dependents).ToList();
            var coverage = await RecoverCoverageAsync(reached, generation, cancellationToken).ConfigureAwait(false);
            var searching = phases.Start();
            reach = await _reach.ReachAsync(changedTargets, reached, generation, cancellationToken).ConfigureAwait(false);
            phases.Add(Phase.ReferenceSearch, searching);
            LogCoverage(reached, coverage, reach, generation);

            var binding = phases.Start();
            var bound = await _candidates.BindAsync(reach, reached, targets, generation, context, cancellationToken).ConfigureAwait(false);
            phases.Add(Phase.BindCandidates, binding);
            errors.AddRange(bound.Errors);
            filesChecked = bound.FilesChecked;
            wholeProjects = bound.CheckedWholeProjects;
            if (wholeProjects)
                wholeCauses.AddRange(bound.WholeProjectCauses);
        }

        var root = _workspace.Root;
        var graph = generation.Graph;
        var (frontendErrors, frontendChecked, frontendAdvisory) = await FrontendErrorsAsync(scopedFrontendFiles, generation, cancellationToken).ConfigureAwait(false);
        errors.AddRange(frontendErrors);
        filesChecked += frontendChecked;
        var ordered = errors.Distinct()
            .OrderBy(d => d.Path, StringComparer.Ordinal).ThenBy(d => d.Line).ThenBy(d => d.Column)
            .ToList();
        var leftToOthers = 0;
        var notAttributed = 0;
        if (session is not null)
        {
            var attributing = phases.Start();
            if (await _attribution.ToldAsync(ordered, session, generation, context, cancellationToken).ConfigureAwait(false) is ({ } told, var filesNotAttributed))
            {
                leftToOthers = ordered.Count - told.Count;
                notAttributed = filesNotAttributed;
                ordered = told;
                phases.Add(Phase.Attribution, attributing);
            }

            // With at most one session writing, no other session's check needs the attribution views, each
            // of which roots a solution and its compilations: a later check derives its view again and
            // answers the same.
            if (_sessions.WritersOf(generation.Changed).Values.SelectMany(sessions => sessions).Distinct(StringComparer.Ordinal).Take(2).Count() <= 1)
                await _workspace.ClearSessionViewsAsync(cancellationToken).ConfigureAwait(false);
        }

        var projects = ordered
            .Select(d => graph.OwnersOf(root.PathOf(d.Path)) is [var owner, ..] ? owner.Name : null)
            .OfType<string>()
            .Distinct()
            .ToArray();
        var (compilerMs, analyzerMs) = context.TakeTimings();
        compilerMs += parts.CompilerMs;
        analyzerMs += parts.AnalyzerMs;
        var (unfinished, leftOut) = context.TakeAnalyzerReport();
        var reused = context.TakeReused();
        _workspace.Log($"check: binding {compilerMs} ms, analyzers {analyzerMs} ms (summed over files); {targets.Count} target(s) in {targetsMs} ms, {changedTargets.Count} with declaration changes, {filesChecked} file(s) bound{(reused > 0 ? $" ({reused} with errors reused from an earlier check)" : "")}, {timer.ElapsedMilliseconds} ms total{(wholeProjects ? WholeProjectsLog(wholeCauses) : "")}{(leftToOthers > 0 ? $", {leftToOthers} error(s) left to other sessions" : "")}{(notAttributed > 0 ? $", {notAttributed} file(s) not attributed" : "")}{(unfinished > 0 ? $", analyzers unfinished in {unfinished}" : "")}{(leftOut.Count > 0 ? $", left out {string.Join(", ", leftOut)}" : "")}{SessionCounts(generation)}");
        _introduced.LogBaseline(context);
        var reported = CauseLines.Attach(ordered, reach, root, targets, FoldedWriters(generation));
        reported = [.. reported.Take(maxReported == 0 ? MaxReported : maxReported)];
        reported = await _generated.AttachAsync(generation.Current, reported, cancellationToken).ConfigureAwait(false);
        if (options.IncludeRepairBrief && reported.Count > 0)
            reported = await RepairPackets.AttachAsync(generation.Current, root, reported, cancellationToken).ConfigureAwait(false);
        var result = new CheckResult(
            reported,
            filesChecked,
            projects,
            [.. changedIn.Select(p => p.Name)],
            dependents.Count,
            wholeProjects,
            ordered.Count,
            ordered.Select(d => d.Path).Distinct(StringComparer.Ordinal).Count(),
            leftToOthers)
        {
            AnalyzersUnfinished = unfinished,
            CompilationWideLeftOut = leftOut,
            FilesNotAttributed = notAttributed,
            ScopedPaths = scopedPaths,
            WholeProjectCauses = wholeCauses,
            NonCSharpChanged = generation.NonSourceChanged,
            NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)],
        };
        // An answer taken while the frontend backend named a missing prerequisite proved nothing about the
        // frontend files, so it is not kept: the next check asks again once the prerequisite is installed.
        if (keptKey is not null && frontendAdvisory is null)
            _kept.Keep(keptKey, result);
        return result;
    }

    /// <summary>The frontend files <paramref name="scope"/> covers, or none without a backend or frontend roots.</summary>
    /// <param name="scope">The files to check, or every change since HEAD.</param>
    /// <param name="generation">The pinned generation whose changed non-sources hold the changed frontend files.</param>
    /// <returns>The frontend source files to check through the backend, in path order where the scope orders them.</returns>
    private List<RepoPath> FrontendFilesOf(CheckScope scope, Generation generation)
    {
        if (_frontend is null || generation.Graph.FrontendRoots.Count == 0)
            return [];

        return scope switch
        {
            CheckScope.AllChanges => [.. generation.NonSources.Where(path => PathRules.IsFrontendSource(path.Absolute))],
            CheckScope.Files files => [.. files.Paths.Where(path => PathRules.IsFrontendSource(path.Absolute) && File.Exists(path.Absolute))],
            CheckScope.NamedPaths named => NamedFrontendFiles(named.Named),
            _ => [],
        };
    }

    /// <summary>The explicit frontend files the named paths hold; directories and globs stay with the C# scope expansion.</summary>
    /// <param name="specs">The path specs as named.</param>
    /// <returns>The named frontend files that exist, in the order named.</returns>
    private List<RepoPath> NamedFrontendFiles(IReadOnlyList<string> specs)
    {
        var files = new List<RepoPath>();
        foreach (var spec in specs)
        {
            if (string.IsNullOrWhiteSpace(spec) || spec.Contains('*') || spec.Contains('?'))
                continue;
            RepoPath path;
            try
            {
                path = _workspace.Root.PathOfNamed(spec);
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                continue;
            }

            if (PathRules.IsFrontendSource(path.Absolute) && File.Exists(path.Absolute) && !files.Contains(path))
                files.Add(path);
        }

        return files;
    }

    /// <summary>The introduced frontend errors of <paramref name="files"/>: the type check and the lint, merged.</summary>
    /// <param name="files">The frontend files to check.</param>
    /// <param name="generation">The pinned generation whose graph names the frontend roots.</param>
    /// <param name="cancellationToken">Cancels the backend calls.</param>
    /// <returns>The errors, how many files the backend checked, and its prerequisite advisory when it named one.</returns>
    private async Task<(List<CompilerError> Errors, int FilesChecked, string? Advisory)> FrontendErrorsAsync(
        IReadOnlyList<RepoPath> files,
        Generation generation,
        CancellationToken cancellationToken)
    {
        if (_frontend is null || files.Count == 0)
            return ([], 0, null);

        var root = _workspace.Root;
        var check = await _frontend.CheckFilesAsync(root, generation.Graph, files, overlays: null, cancellationToken).ConfigureAwait(false);
        var lint = await _frontend.LintFilesAsync(root, generation.Graph, files, applyFix: false, cancellationToken).ConfigureAwait(false);
        foreach (var advisory in new[] { check.PrerequisiteAdvisory, lint.PrerequisiteAdvisory }.OfType<string>().Distinct(StringComparer.Ordinal))
            _workspace.Log($"check: frontend: {advisory}");
        foreach (var warning in check.Warnings.Concat(lint.Warnings).Distinct(StringComparer.Ordinal))
            _workspace.Log($"check: frontend: {warning}");

        var errors = new List<CompilerError>(check.Errors.Count + lint.Errors.Count);
        errors.AddRange(check.Errors);
        errors.AddRange(lint.Errors);
        return (errors, check.FilesChecked + lint.FilesChecked, check.PrerequisiteAdvisory ?? lint.PrerequisiteAdvisory);
    }

    /// <summary>Answers a check whose scope covers frontend files and no C# target, from the backend alone.</summary>
    /// <param name="files">The frontend files to check, already scoped to the session when one is registered.</param>
    /// <param name="sessionKeep">The registered session's kept files, restricting its errors, or null.</param>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="scopedPaths">The paths a scoped check was scoped to, carried onto the answer.</param>
    /// <param name="maxReported">How many errors the answer holds at most; 0 keeps the default cap.</param>
    /// <param name="cancellationToken">Cancels the backend calls.</param>
    /// <returns>The frontend-only check result.</returns>
    private async Task<CheckResult> FrontendOnlyResultAsync(
        IReadOnlyList<RepoPath> files,
        HashSet<RepoPath>? sessionKeep,
        Generation generation,
        IReadOnlyList<string> scopedPaths,
        int maxReported,
        CancellationToken cancellationToken)
    {
        var (errors, checkedCount, _) = await FrontendErrorsAsync(files, generation, cancellationToken).ConfigureAwait(false);
        var ordered = errors.Distinct()
            .OrderBy(d => d.Path, StringComparer.Ordinal).ThenBy(d => d.Line).ThenBy(d => d.Column)
            .ToList();
        if (sessionKeep is not null)
        {
            var keep = sessionKeep.Select(path => path.Relative).ToHashSet(StringComparer.Ordinal);
            ordered = [.. ordered.Where(error => keep.Contains(error.Path))];
        }

        var root = _workspace.Root;
        var graph = generation.Graph;
        var projects = ordered
            .Select(d => graph.OwnersOf(root.PathOf(d.Path)) is [var owner, ..] ? owner.Name : null)
            .OfType<string>()
            .Distinct()
            .ToArray();
        var reported = ordered
            .Take(maxReported == 0 ? MaxReported : maxReported)
            .Select(error => new IntroducedError(error))
            .ToList();
        _workspace.Log($"check: frontend only, {checkedCount} file(s) checked, {ordered.Count} error(s)");
        return new CheckResult(
            reported,
            checkedCount,
            projects,
            [],
            0,
            false,
            ordered.Count,
            ordered.Select(d => d.Path).Distinct(StringComparer.Ordinal).Count(),
            0)
        {
            ScopedPaths = scopedPaths,
            NonCSharpChanged = generation.NonSourceChanged,
            NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)],
        };
    }

    /// <summary>
    ///     Fills the store with the baseline errors of <paramref name="node"/>, one target framework at a time, for
    ///     the background warm after HEAD moved, and releases each baseline compilation it built. The first check
    ///     that needs HEAD's errors then reads the store instead of binding HEAD, and reports nothing.
    /// </summary>
    /// <returns>True when any target framework of the node has compilation-wide analyzers whose results were stored.</returns>
    public async Task<bool> WarmBaselineAsync(ProjectNode node, CancellationToken cancellationToken)
    {
        var generation = _workspace.PinGeneration();
        var context = new CheckContext(AnalyzerRun.Full, reuse: false);
        var warmed = false;
        foreach (var project in RepoWorkspace.ProjectsFor(generation.Baseline, node).ToList())
        {
            if (_workspace.PinGeneration().BaselineGeneration != generation.BaselineGeneration)
                return warmed;
            warmed |= await _introduced.FillBaselineStoreAsync(project, generation, context, cancellationToken).ConfigureAwait(false);
        }

        return warmed;
    }

    /// <summary>
    ///     Indexes the baseline documents of <paramref name="node"/>, one target framework at a time, for the
    ///     background warm, so a later reference search narrows by token instead of searching fully. A search never
    ///     waits for it: what it has not indexed yet is searched fully.
    /// </summary>
    public async Task WarmSearchIndexAsync(ProjectNode node, CancellationToken cancellationToken)
    {
        var generation = _workspace.PinGeneration();
        foreach (var project in RepoWorkspace.ProjectsFor(generation.Baseline, node).ToList())
        {
            if (_workspace.PinGeneration().BaselineGeneration != generation.BaselineGeneration)
                return;
            await _reach.WarmIndexAsync(generation.Baseline, [project], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Persists the search index when the background warm changed it.</summary>
    public void SaveSearchIndex() => _reach.SaveIndex();

    /// <summary>
    ///     The changed files a registered session's kept key hashes: its kept files, every other changed file
    ///     (sources and additional files) owned by those files' projects, the projects they reference and the
    ///     projects that reference them transitively, plus the analyzer config files of those projects. An edit
    ///     outside that closure cannot change the answer.
    /// </summary>
    internal static List<RepoPath> KeptFilesFor(Generation generation, HashSet<RepoPath> sessionKeep, IReadOnlyList<RepoPath> additionalFiles)
    {
        var graph = generation.Graph;
        var closure = new HashSet<RepoPath>();
        foreach (var owner in OwnersOf(graph, sessionKeep))
        {
            closure.Add(owner.Path);
            foreach (var referenced in graph.ClosureOf(owner))
                closure.Add(referenced.Path);
            foreach (var dependent in graph.DependentsOf(owner))
                closure.Add(dependent.Path);
        }

        bool InClosure(RepoPath path) =>
            sessionKeep.Contains(path) || graph.OwnersOf(path).Any(owner => closure.Contains(owner.Path));
        var files = new HashSet<RepoPath>();
        foreach (var path in generation.Changed)
        {
            if (InClosure(path))
                files.Add(path);
        }

        foreach (var path in additionalFiles)
        {
            if (InClosure(path))
                files.Add(path);
        }

        foreach (var project in graph.Projects)
        {
            if (!closure.Contains(project.Path))
                continue;
            foreach (var config in project.AnalyzerConfigFiles)
            {
                if (!PathRules.IsBuildOutputPath(config))
                    files.Add(config);
            }
        }

        return [.. files];
    }

    /// <summary>Every non-generated analyzer config file named by any project in <paramref name="generation"/>, in path order.</summary>
    internal static IEnumerable<RepoPath> AnalyzerConfigFilesOf(Generation generation) =>
        generation.Graph.Projects.SelectMany(p => p.AnalyzerConfigFiles).Where(config => !PathRules.IsBuildOutputPath(config)).Distinct();

    private string? KeptKeyFor(CheckScope scope, string? session, AnalyzerRun analyzers, CheckOptions options, int maxReported, Generation generation, IReadOnlyList<RepoPath> keptFiles)
    {
        var scopeKey = scope switch
        {
            CheckScope.Files files => "files:" + string.Join(",", files.Paths.Select(p => p.Relative).Order(StringComparer.Ordinal)),
            CheckScope.NamedPaths paths => "paths:" + string.Join(",", ScopeExpansion.DisplaySpecs(_workspace.Root, paths.Named).Order(StringComparer.Ordinal)),
            _ => "all",
        };
        if (options.InteractiveFast)
            scopeKey += "|fast";
        if (options.IncludeRepairBrief)
            scopeKey += "|brief";
        // A paths scope keys by its display specs, distinct from all changes and from any file list.
        // The changed additional files key it too, so an edit to one invalidates the kept answer.
        return KeptCheck.KeyFor(
            scopeKey,
            maxReported,
            session,
            analyzers.CompilationWide,
            generation.Head ?? "",
            generation.ConfigurationGeneration,
            generation.BaselineGeneration,
            _sessions.RecordsHash(),
            keptFiles.Select(path => (path.Relative, path.Absolute)));
    }

    private async Task<List<RepoPath>> ChangedTargetsAsync(List<RepoPath> targets, Generation generation, CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
            return [];
        if (targets.Count == 1)
        {
            return await _reach.HasDeclarationChangeAsync(targets[0], generation, cancellationToken).ConfigureAwait(false)
                ? [targets[0]]
                : [];
        }

        var changed = new ConcurrentBag<RepoPath>();
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _innerParallelism()), CancellationToken = cancellationToken },
            async (path, ct) =>
            {
                if (await _reach.HasDeclarationChangeAsync(path, generation, ct).ConfigureAwait(false))
                    changed.Add(path);
            }).ConfigureAwait(false);
        return [.. changed.OrderBy(p => p.Relative, StringComparer.Ordinal)];
    }

    /// <summary>
    ///     Which sessions wrote each changed file, with a stopped subagent's edits folded onto its parent session:
    ///     a stopped subagent writes no more, so its work is its parent's (<see cref="SessionEdits.IsOwnEdit"/>).
    ///     A subagent still running keeps its own name.
    /// </summary>
    private Dictionary<RepoPath, IReadOnlySet<string>> FoldedWriters(Generation generation)
    {
        var folded = new Dictionary<RepoPath, IReadOnlySet<string>>();
        foreach (var (path, writers) in _sessions.WritersOf(generation.Changed))
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var writer in writers)
            {
                var name = SessionId.DisplayNameOf(writer);
                var slash = name.IndexOf('/');
                names.Add(slash > 0 && _sessions.IsOwnEdit(writer, name[..slash]) ? name[..slash] : writer);
            }

            folded[path] = names;
        }

        return folded;
    }

    /// <summary>
    ///     The changed files a check of every change answered to <paramref name="session"/> starts from: the changed
    ///     files under <paramref name="registration"/>'s patterns and the changed files the writers record credits the
    ///     session with, by either spelling of its name.
    /// </summary>
    private HashSet<RepoPath> SessionKeep(Generation generation, string session, RegisteredSession registration) =>
        SessionKeepFiles(generation, session, registration, _sessions);

    /// <summary>
    ///     The changed files a check of every change answered to <paramref name="session"/> starts from: the changed
    ///     files under <paramref name="registration"/>'s patterns and the changed files <paramref name="sessions"/>
    ///     credits the session with, by either spelling of its name. Shared with the router's coalesce key, which
    ///     scopes by the same files.
    /// </summary>
    internal static HashSet<RepoPath> SessionKeepFiles(Generation generation, string session, RegisteredSession registration, SessionEdits sessions)
    {
        var keep = new HashSet<RepoPath>();
        foreach (var path in generation.Changed)
        {
            if (registration.Patterns.Any(pattern => PathPattern.Matches(pattern, path.Relative)))
                keep.Add(path);
        }

        foreach (var (path, writers) in sessions.WritersOf(generation.Changed))
        {
            if (writers.Any(writer => sessions.IsOwnEdit(writer, session)))
                keep.Add(path);
        }

        return keep;
    }

    /// <summary>
    ///     The files a check of every change answered to <paramref name="session"/> leaves out: with a matching
    ///     registration, every changed file outside <paramref name="sessionKeep"/>; otherwise the files only other
    ///     sessions wrote.
    /// </summary>
    private HashSet<RepoPath> SessionExcluded(Generation generation, string session, HashSet<RepoPath>? sessionKeep) =>
        sessionKeep is not null
            ? generation.Changed.Where(path => !sessionKeep.Contains(path)).ToHashSet()
            : _sessions.OnlyOtherSessionsWrote(generation.Changed, session);

    private Task<(List<RepoPath> Stale, int Unreadable)> FindStaleChangedAsync(Generation generation, CancellationToken cancellationToken) =>
        FindStaleChangedAsync(generation, generation.Changed, cancellationToken);

    private async Task<(List<RepoPath> Stale, int Unreadable)> FindStaleChangedAsync(Generation generation, IReadOnlyCollection<RepoPath> paths, CancellationToken cancellationToken)
    {
        var stale = new ConcurrentBag<RepoPath>();
        var unreadable = 0;
        await Parallel.ForEachAsync(
            paths,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _innerParallelism()), CancellationToken = cancellationToken },
            async (path, ct) =>
            {
                var status = await CheckFileFreshnessAsync(generation, path, ct).ConfigureAwait(false);
                if (status == FileFreshness.Stale)
                    stale.Add(path);
                else if (status == FileFreshness.Unreadable)
                    Interlocked.Increment(ref unreadable);
            }).ConfigureAwait(false);
        return ([.. stale], Volatile.Read(ref unreadable));
    }

    private static async Task<FileFreshness> CheckFileFreshnessAsync(Generation generation, RepoPath path, CancellationToken cancellationToken)
    {
        byte[]? bytes;
        try
        {
            bytes = File.Exists(path.Absolute) ? SharedRead.AllBytes(path.Absolute) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return FileFreshness.Unreadable;
        }

        var current = generation.Current;
        var ids = current.GetDocumentIdsWithFilePath(path.Absolute);
        // A file deleted from disk is fresh once no view holds it, and stale while one still does.
        if (bytes is null)
            return ids.IsEmpty ? FileFreshness.Fresh : FileFreshness.Stale;

        if (ids.IsEmpty)
        {
            return generation.Graph.OwnersOf(path).Any(o => RepoWorkspace.ProjectsFor(current, o).Any())
                ? FileFreshness.Stale
                : FileFreshness.Fresh;
        }

        var disk = SolutionViews.Decode(bytes);
        foreach (var id in ids)
        {
            TextDocument? document = current.GetDocument(id) ?? (TextDocument?)current.GetAdditionalDocument(id);
            if (document is not null && !(await document.GetTextAsync(cancellationToken).ConfigureAwait(false)).ContentEquals(disk))
                return FileFreshness.Stale;
        }

        return FileFreshness.Fresh;
    }

    private enum FileFreshness
    {
        Fresh,
        Stale,
        Unreadable,
    }

    /// <summary>
    ///     The reached projects with no project in one of the views. A project counts when each view holds at least one
    ///     project built from it: a multi-targeted project is built into one per framework.
    /// </summary>
    internal static IReadOnlyList<ProjectNode> Uncovered(IReadOnlyList<ProjectNode> reached, Solution current, Solution baseline) =>
        [.. reached.Where(node => !RepoWorkspace.ProjectsFor(current, node).Any() || !RepoWorkspace.ProjectsFor(baseline, node).Any())];

    /// <summary>
    ///     Makes a reached project no view holds fail the check instead of narrowing it without saying so. When the
    ///     pinned generation lacks one, it asks the writer to load it: the writer publishes a newer generation, and
    ///     this check restarts on it, so it never binds from a mix of the two. What is still missing after the writer
    ///     has had its round is reported, as is a load failure a background load recorded for a reached project.
    /// </summary>
    /// <returns>How each view held the reached projects before the writer round, or null when nothing was missing.</returns>
    /// <exception cref="FuseException">A reached project is still missing after the writer round, or failed to load.</exception>
    private async Task<string?> RecoverCoverageAsync(IReadOnlyList<ProjectNode> reached, Generation generation, CancellationToken cancellationToken)
    {
        var uncovered = Uncovered(reached, generation.Current, generation.Baseline);
        if (uncovered.Count == 0)
        {
            ThrowOnLoadFailure(reached);
            return null;
        }

        var held = HeldLine(reached, generation);
        var newer = await _workspace.EnsureLoadedAndPinAsync(uncovered, cancellationToken).ConfigureAwait(false);
        if (newer.Number == generation.Number)
            newer = await _workspace.RebuildAndPinAsync(cancellationToken).ConfigureAwait(false);
        var still = Uncovered(reached, newer.Current, newer.Baseline);
        if (still.Count > 0)
        {
            _workspace.Log($"check coverage: {held}");
            throw CoverageFailed(still[0]);
        }

        if (newer.Number != generation.Number)
            throw new CoverageRestartException();

        ThrowOnLoadFailure(reached);
        return held;
    }

    /// <summary>
    ///     Writes the coverage line for an affected check: one whose views missed a reached project, or whose precise reach
    ///     names a file on disk with no document in the current view. A check neither holds for logs nothing.
    /// </summary>
    private void LogCoverage(IReadOnlyList<ProjectNode> reached, string? coverage, Reach reach, Generation generation)
    {
        var missing = reach is Reach.Precise precise ? CandidatesWithoutDocument(precise, generation) : [];
        if (coverage is null && missing.Count == 0)
            return;
        var line = $"check coverage: {coverage ?? HeldLine(reached, generation)}";
        if (coverage is not null)
            line += "; recovered after rebuilding the views";
        if (missing.Count > 0)
            line += $"; candidates without a document: {string.Join(",", missing)}";
        _workspace.Log(line);
    }

    /// <summary>The relative paths of <paramref name="precise"/>'s candidates on disk with no document in the pinned view, in order.</summary>
    private static List<string> CandidatesWithoutDocument(Reach.Precise precise, Generation generation)
    {
        var current = generation.Current;
        return [.. precise.Causes.Keys
            .Where(path => File.Exists(path.Absolute) && current.GetDocumentIdsWithFilePath(path.Absolute).IsEmpty)
            .Select(path => path.Relative)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Which reached projects each view holds a project for, in reached order, as the coverage line names them.</summary>
    private static string HeldLine(IReadOnlyList<ProjectNode> reached, Generation generation)
    {
        var current = generation.Current;
        var baseline = generation.Baseline;
        return $"reached {CoverageNames(reached)}; current holds {CoverageNames(reached.Where(node => RepoWorkspace.ProjectsFor(current, node).Any()))}; baseline holds {CoverageNames(reached.Where(node => RepoWorkspace.ProjectsFor(baseline, node).Any()))}";
    }

    private static string CoverageNames(IEnumerable<ProjectNode> nodes) =>
        string.Join(",", nodes.Select(node => node.Name));

    private static FuseException CoverageFailed(ProjectNode node) =>
        new(ErrorCode.LoadFailed, $"could not load {node.Path.Relative}: the check reached {node.Name} but the engine's view does not hold it (the projects the view holds are named in engine.log)");

    /// <summary>Reports a load failure a background load recorded for a reached project since the check's own load.</summary>
    /// <exception cref="FuseException">A reached project failed to load.</exception>
    private void ThrowOnLoadFailure(IReadOnlyList<ProjectNode> reached)
    {
        foreach (var node in reached)
        {
            if (_workspace.LoadFailureOf(node) is { } failure)
                throw new FuseException(ErrorCode.LoadFailed, $"could not load {node.Path.Relative}: {failure}");
        }
    }

    private static string WholeCause(WholeProjectCause cause)
    {
        if (cause.ChangedFiles.Count == 0)
            return cause.Project;
        var files = string.Join(", ", cause.ChangedFiles);
        return cause.Causes.Count == 0 ? $"{cause.Project} because {files}" : $"{cause.Project} because {files} ({string.Join("; ", cause.Causes)})";
    }

    private static string WholeProjectsLog(List<WholeProjectCause> causes)
    {
        if (causes.Count == 0)
            return ", whole projects";
        // The log holds every project and file.
        return ", whole projects: " + string.Join("; ", causes.Select(WholeCause));
    }

    /// <summary>How many changed files each session wrote, most files first; empty when no session wrote any.</summary>
    private string SessionCounts(Generation generation)
    {
        var counts = _sessions.WritersOf(generation.Changed)
            .SelectMany(w => w.Value)
            .GroupBy(session => session, StringComparer.Ordinal)
            .Select(g => (Session: g.Key, Files: g.Count()))
            .OrderByDescending(c => c.Files)
            .ThenBy(c => c.Session, StringComparer.Ordinal)
            .ToList();
        if (counts.Count == 0)
            return "";
        var shown = counts.Take(MaxLoggedSessions).Select(c => $"{c.Session} {c.Files} file(s)").ToList();
        var more = counts.Count - shown.Count;
        return "; sessions: " + string.Join(", ", shown) + (more > 0 ? $", and {more} more" : "");
    }

    private static List<ProjectNode> OwnersOf(RepoGraph graph, IEnumerable<RepoPath> paths) =>
        paths.SelectMany(graph.OwnersOf).DistinctBy(p => p.Path).ToList();

    /// <summary>The additional files that differ from HEAD, in path order, which the analyzers of their owning projects read.</summary>
    internal static List<RepoPath> ChangedAdditionalFiles(Generation generation) =>
        [.. generation.NonSources.Where(generation.Graph.IsAdditionalFile).OrderBy(p => p.Relative, StringComparer.Ordinal)];

    /// <summary>The projects that pass a changed additional file to their analyzers, in path order.</summary>
    private static List<ProjectNode> ChangedAdditionalOwners(Generation generation, IReadOnlyList<RepoPath> additionalFiles) =>
        [.. additionalFiles.SelectMany(generation.Graph.AdditionalFileOwnersOf).DistinctBy(p => p.Path).OrderBy(p => p.Path.Relative, StringComparer.Ordinal)];

    /// <summary>The writer published a newer generation that holds a project the pinned one lacked, so this attempt stops and the check restarts on it.</summary>
    private sealed class CoverageRestartException : Exception
    {
    }
}
