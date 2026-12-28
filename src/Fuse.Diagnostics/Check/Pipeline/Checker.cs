using Fuse.Check.Analyzers;
using Fuse.Check.Candidates;
using Fuse.Check.Diagnostics;
using Fuse.Check.Enrichment;
using Fuse.Check.Model;
using Fuse.Check.Sessions;
using Fuse.Diagnostics.Abstractions;
using Fuse.Graph;
using Fuse.Identity;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
namespace Fuse.Check.Pipeline;

/// <summary>
///     Reports the errors the working tree has that HEAD does not, in the targets and in every file a declaration change
///     can reach, including files in dependent projects. It composes the three stages below in order and records each
///     as a <see cref="Phase"/>. It is safe to call concurrently: each call pins a <see cref="Generation"/> and holds a
///     <see cref="CheckContext"/> of its own, and the engine calls it from its scheduler reader pool, so several
///     checks run at once. This type is the composition root and compatibility surface (the engine and the tests call
///     it directly, and it is the <see cref="ICodeChecker"/> implementation); the check itself lives in the stages.
/// </summary>
/// <remarks>
///     The check grows only as far as the change requires:
///     <list type="number">
///         <item><see cref="CheckScopeResolver"/> turns the scope into targets, and their owning projects load.</item>
///         <item><see cref="CompilationDiagnosticRunner"/> binds every target and every candidate the reach names.</item>
///         <item><see cref="HeadDeltaFilter"/> keeps the errors HEAD does not have and shapes the answer.</item>
///     </list>
/// </remarks>
internal sealed class Checker : ICodeChecker
{
    /// <summary>How many times one check restarts on a newer generation after coverage recovery, before it reports the missing project.</summary>
    private const int MaxCoverageRestarts = 2;

    private readonly RepoWorkspace _workspace;
    private readonly IntroducedErrors _introduced;
    private readonly CheckScopeResolver _resolver;
    private readonly CompilationDiagnosticRunner _runner;
    private readonly HeadDeltaFilter _filter;

    /// <param name="workspace">The repository's projects and views.</param>
    /// <param name="sessions">Which sessions wrote each changed file; a check answered to a session reads it.</param>
    /// <param name="innerParallelism">Optional adaptive degree-of-parallelism provider; defaults to <see cref="Environment.ProcessorCount"/>.</param>
    /// <param name="frontend">Optional frontend backend checking the frontend files a scope covers, or null to check C# only. A repository without frontend roots never calls it.</param>
    public Checker(RepoWorkspace workspace, SessionEdits sessions, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null)
    {
        _workspace = workspace;
        var parallelism = innerParallelism ?? (() => Environment.ProcessorCount);
        var targets = new TargetResolver(workspace);
        // One selector plans a project's analyzers for the span check and (through the collector) the file check,
        // so a plan probed on one path is not probed again on the other.
        var analyzers = new AnalyzerSelector(() => workspace.ConfigurationGeneration, workspace.Log);
        var introduced = new IntroducedErrors(workspace, parallelism, analyzers);
        var reach = new ChangeReach(workspace, parallelism);
        var candidates = new CandidateBinding(workspace, introduced, parallelism);
        var attribution = new SessionAttribution(workspace, introduced, sessions, parallelism);
        var generated = new GeneratedSource(workspace.Root);
        var spanChecker = new SpanChecker(workspace.Root, analyzers);
        _introduced = introduced;
        _resolver = new CheckScopeResolver(workspace, targets, sessions, frontend, parallelism);
        _runner = new CompilationDiagnosticRunner(workspace, introduced, reach, candidates, spanChecker);
        _filter = new HeadDeltaFilter(workspace, attribution, generated, sessions, frontend);
    }

    /// <summary>The active changed-file cutoff past which kept answers are skipped.</summary>
    internal int KeptLimit => _filter.MaxChangedFilesLimit;

    /// <summary>Shared syntax token index warmed by checks and reused by navigation and refactoring.</summary>
    internal SyntaxTokenIndex TokenIndex => _runner.TokenIndex;

    /// <summary>Shared introduced-error collector holding warm analyzer profiles and baseline store caches.</summary>
    internal IntroducedErrors Introduced => _introduced;

    /// <summary>Drops every kept answer, for the memory budget's shed order; a later check binds again.</summary>
    public void ClearKeptAnswers() => _filter.ClearKeptAnswers();

    /// <summary>Updates scaled limits across kept-answer caching and candidate binding from engine ceiling and workspace size.</summary>
    internal void UpdateLimits(long ceilingBytes, int totalCsFiles)
    {
        _filter.UpdateKeptLimit(PlanLimits.KeptAnswerAt(ceilingBytes, totalCsFiles));
        _runner.UpdateWholeProjectLimit(PlanLimits.WholeProjectAt(ceilingBytes, totalCsFiles));
    }

    /// <summary>The errors in <paramref name="paths"/> that HEAD does not have, as a check of those files reports them.</summary>
    /// <param name="paths">The files to check, usually the ones an agent has just edited.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The introduced errors in the named files, in report order.</returns>
    public async Task<IReadOnlyList<CompilerError>> GetDocumentDiagnosticsAsync(IReadOnlyList<RepoPath> paths, CancellationToken cancellationToken)
    {
        var result = await CheckAsync(new CheckScope.Files(paths), PhaseTimes.None, cancellationToken).ConfigureAwait(false);
        return [.. result.Errors.Select(entry => entry.Error)];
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
            catch (CompilationDiagnosticRunner.CoverageRestartException) when (restart < MaxCoverageRestarts)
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
        var resolved = await _resolver.ResolveAsync(scope, session, analyzers, phases, options, maxReported, pinned, _filter.MaxChangedFilesLimit, cancellationToken).ConfigureAwait(false);
        if (resolved.EarlyResult is { } early)
            return early;
        if (!resolved.IsFrontendOnly && resolved.KeptKey is { } keptKey && _filter.TryGetKept(keptKey, out var kept) && kept is not null)
        {
            _workspace.Log("check: kept answer");
            return kept;
        }

        var runnerResult = await _runner.RunAsync(resolved, options, phases, context, cancellationToken).ConfigureAwait(false);
        var result = await _filter.ApplyAsync(runnerResult, resolved, session, phases, options, maxReported, context, cancellationToken).ConfigureAwait(false);
        _introduced.LogBaseline(context);
        return result;
    }

    /// <summary>
    ///     Fills the store with the baseline errors of <paramref name="node"/>, one target framework at a time, for
    ///     the background warm after HEAD moved, and releases each baseline compilation it built. The first check
    ///     that needs HEAD's errors then reads the store instead of binding HEAD, and reports nothing.
    /// </summary>
    /// <returns>True when any target framework of the node has compilation-wide analyzers whose results were stored.</returns>
    public Task<bool> WarmBaselineAsync(ProjectNode node, CancellationToken cancellationToken) =>
        _runner.WarmBaselineAsync(node, cancellationToken);

    /// <summary>
    ///     Indexes the baseline documents of <paramref name="node"/>, one target framework at a time, for the
    ///     background warm, so a later reference search narrows by token instead of searching fully. A search never
    ///     waits for it: what it has not indexed yet is searched fully.
    /// </summary>
    public Task WarmSearchIndexAsync(ProjectNode node, CancellationToken cancellationToken) =>
        _runner.WarmSearchIndexAsync(node, cancellationToken);

    /// <summary>Persists the search index when the background warm changed it.</summary>
    public void SaveSearchIndex() => _runner.SaveSearchIndex();

    /// <summary>
    ///     The changed files a registered session's kept key hashes: its kept files, every other changed file
    ///     (sources and additional files) owned by those files' projects, the projects they reference and the
    ///     projects that reference them transitively, plus the analyzer config files of those projects. An edit
    ///     outside that closure cannot change the answer.
    /// </summary>
    internal static List<RepoPath> KeptFilesFor(Generation generation, HashSet<RepoPath> sessionKeep, IReadOnlyList<RepoPath> additionalFiles) =>
        CheckScopeResolver.KeptFilesFor(generation, sessionKeep, additionalFiles);

    /// <summary>Every non-generated analyzer config file named by any project in <paramref name="generation"/>, in path order.</summary>
    internal static IEnumerable<RepoPath> AnalyzerConfigFilesOf(Generation generation) =>
        CheckScopeResolver.AnalyzerConfigFilesOf(generation);

    /// <summary>
    ///     The changed files a check of every change answered to <paramref name="session"/> starts from: the changed
    ///     files under <paramref name="registration"/>'s patterns and the changed files <paramref name="sessions"/>
    ///     credits the session with, by either spelling of its name. Shared with the router's coalesce key, which
    ///     scopes by the same files.
    /// </summary>
    internal static HashSet<RepoPath> SessionKeepFiles(Generation generation, string session, RegisteredSession registration, SessionEdits sessions) =>
        CheckScopeResolver.SessionKeepFiles(generation, session, registration, sessions);

    /// <summary>The additional files that differ from HEAD, in path order, which the analyzers of their owning projects read.</summary>
    internal static List<RepoPath> ChangedAdditionalFiles(Generation generation) =>
        CheckScopeResolver.ChangedAdditionalFiles(generation);

    /// <summary>
    ///     The reached projects with no project in one of the views. A project counts when each view holds at least one
    ///     project built from it: a multi-targeted project is built into one per framework.
    /// </summary>
    internal static IReadOnlyList<ProjectNode> Uncovered(IReadOnlyList<ProjectNode> reached, Solution current, Solution baseline) =>
        CompilationDiagnosticRunner.Uncovered(reached, current, baseline);
}
