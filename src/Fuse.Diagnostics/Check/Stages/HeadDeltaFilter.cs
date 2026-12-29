using Fuse.Check.Enrichment;
using Fuse.Check.Model;
using Fuse.Check.Sessions;
using Fuse.Identity;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
namespace Fuse.Check.Pipeline;

/// <summary>
///     Stage three of a check: shapes what the runner bound into the answer. It adds the frontend errors of the
///     scope, orders the errors, leaves out the errors other sessions' edits caused when the check answers to a
///     session, attaches each candidate error's cause and generated file, attaches repair packets when asked, caps
///     the reported errors, and keeps the answer under the resolver's key. A frontend-only scope answers from the
///     backend alone, restricted to the session's kept files when one applies. The kept answers live here, so the
///     memory budget clears them through <see cref="ClearKeptAnswers"/>.
/// </summary>
internal sealed class HeadDeltaFilter
{
    private const int MaxReported = 200;

    /// <summary>How many sessions the engine log names per check before counting the rest.</summary>
    private const int MaxLoggedSessions = 10;

    private readonly RepoWorkspace _workspace;
    private readonly SessionAttribution _attribution;
    private readonly GeneratedSource _generated;
    private readonly SessionEdits _sessions;
    private readonly IFrontendBackend? _frontend;
    private readonly KeptCheck _kept = new();
    private readonly RepairEnricher _enricher = new();

    /// <param name="workspace">The repository's projects and views.</param>
    /// <param name="attribution">Decides which errors a session is told, by whose edits caused them.</param>
    /// <param name="generated">Names the generated file a build declares what an error is about.</param>
    /// <param name="sessions">Which sessions wrote each changed file; a check answered to a session reads it.</param>
    /// <param name="frontend">The frontend backend checking the frontend files in scope, or null to check C# only.</param>
    public HeadDeltaFilter(RepoWorkspace workspace, SessionAttribution attribution, GeneratedSource generated, SessionEdits sessions, IFrontendBackend? frontend)
    {
        _workspace = workspace;
        _attribution = attribution;
        _generated = generated;
        _sessions = sessions;
        _frontend = frontend;
    }

    /// <summary>The active changed-file cutoff past which kept answers are skipped.</summary>
    internal int MaxChangedFilesLimit => _kept.MaxChangedFilesLimit;

    /// <summary>Updates the kept-answer changed-file limit from the engine ceiling and workspace size.</summary>
    internal void UpdateKeptLimit(int maxChangedFiles) => _kept.UpdateChangedFilesLimit(maxChangedFiles);

    /// <summary>Drops every kept answer, for the memory budget's shed order; a later check binds again.</summary>
    internal void ClearKeptAnswers() => _kept.Clear();

    /// <summary>The kept answer for <paramref name="key"/>, or false when nothing is kept for it.</summary>
    internal bool TryGetKept(string key, out CheckResult? result) => _kept.TryGet(key, out result);

    /// <summary>Shapes <paramref name="runner"/>'s bound errors into the check answer; on a frontend-only scope, answers from the backend alone.</summary>
    /// <param name="runner">What the runner bound in C#.</param>
    /// <param name="resolved">The scope the resolver settled, carrying the scoped paths and kept key.</param>
    /// <param name="session">The session the answer is for, or null to answer with every error.</param>
    /// <param name="phases">Collects how long attribution took.</param>
    /// <param name="options">The repair-packet control.</param>
    /// <param name="maxReported">How many errors the answer holds at most; 0 keeps the default cap.</param>
    /// <param name="context">The check's own counts, timings and analyzer report.</param>
    /// <param name="cancellationToken">Cancels the backend calls and the enrichment.</param>
    /// <returns>The check result.</returns>
    public async Task<CheckResult> ApplyAsync(RunnerResult runner, ResolvedScope resolved, string? session, PhaseTimes phases, CheckOptions options, int maxReported, CheckContext context, CancellationToken cancellationToken)
    {
        if (runner.IsFrontendOnly)
            return await FrontendOnlyAsync(resolved, maxReported, cancellationToken).ConfigureAwait(false);

        var generation = runner.Generation;
        var root = _workspace.Root;
        var graph = generation.Graph;
        var (frontendErrors, frontendChecked, frontendAdvisory) = await FrontendErrorsAsync(resolved.ScopedFrontendFiles, generation, cancellationToken).ConfigureAwait(false);
        var errors = new List<CompilerError>(runner.Errors);
        errors.AddRange(frontendErrors);
        var filesChecked = runner.FilesChecked + frontendChecked;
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
        compilerMs += runner.BindParts.CompilerMs;
        analyzerMs += runner.BindParts.AnalyzerMs;
        var (unfinished, leftOut) = context.TakeAnalyzerReport();
        var reused = context.TakeReused();
        _workspace.Log($"check: binding {compilerMs} ms, analyzers {analyzerMs} ms (summed over files); {resolved.Targets.Count} target(s) in {runner.TargetsMs} ms, {runner.ChangedTargetsCount} with declaration changes, {filesChecked} file(s) bound{(reused > 0 ? $" ({reused} with errors reused from an earlier check)" : "")}, {runner.Timer.ElapsedMilliseconds} ms total{(runner.WholeProjects ? WholeProjectsLog(runner.WholeProjectCauses) : "")}{(leftToOthers > 0 ? $", {leftToOthers} error(s) left to other sessions" : "")}{(notAttributed > 0 ? $", {notAttributed} file(s) not attributed" : "")}{(unfinished > 0 ? $", analyzers unfinished in {unfinished}" : "")}{(leftOut.Count > 0 ? $", left out {string.Join(", ", leftOut)}" : "")}{SessionCounts(generation)}");
        var reported = CauseLines.Attach(ordered, runner.Reach, root, resolved.Targets, FoldedWriters(generation));
        reported = [.. reported.Take(maxReported == 0 ? MaxReported : maxReported)];
        reported = await _generated.AttachAsync(generation.Current, reported, cancellationToken).ConfigureAwait(false);
        if (options.IncludeRepairBrief && reported.Count > 0)
            reported = await _enricher.AttachAsync(generation.Current, root, reported, cancellationToken).ConfigureAwait(false);
        var result = new CheckResult(
            reported,
            filesChecked,
            projects,
            runner.DeclarationsChangedIn,
            runner.DependentsCount,
            runner.WholeProjects,
            ordered.Count,
            ordered.Select(d => d.Path).Distinct(StringComparer.Ordinal).Count(),
            leftToOthers)
        {
            AnalyzersUnfinished = unfinished,
            CompilationWideLeftOut = leftOut,
            FilesNotAttributed = notAttributed,
            ScopedPaths = resolved.ScopedPaths,
            WholeProjectCauses = runner.WholeProjectCauses,
            NonCSharpChanged = generation.NonSourceChanged,
            NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)],
        };
        // An answer taken while the frontend backend named a missing prerequisite proved nothing about the
        // frontend files, so it is not kept: the next check asks again once the prerequisite is installed.
        if (resolved.KeptKey is { } keptKey && frontendAdvisory is null)
            _kept.Keep(keptKey, result);
        return result;
    }

    /// <summary>Answers a check whose scope covers frontend files and no C# target, from the backend alone.</summary>
    /// <param name="resolved">The resolved scope, carrying the frontend files, the session's kept files and the scoped paths.</param>
    /// <param name="maxReported">How many errors the answer holds at most; 0 keeps the default cap.</param>
    /// <param name="cancellationToken">Cancels the backend calls.</param>
    /// <returns>The frontend-only check result.</returns>
    private async Task<CheckResult> FrontendOnlyAsync(ResolvedScope resolved, int maxReported, CancellationToken cancellationToken)
    {
        var generation = resolved.Generation;
        var (errors, checkedCount, _) = await FrontendErrorsAsync(resolved.ScopedFrontendFiles, generation, cancellationToken).ConfigureAwait(false);
        var ordered = errors.Distinct()
            .OrderBy(d => d.Path, StringComparer.Ordinal).ThenBy(d => d.Line).ThenBy(d => d.Column)
            .ToList();
        if (resolved.SessionKeep is { } sessionKeep)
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
            ScopedPaths = resolved.ScopedPaths,
            NonCSharpChanged = generation.NonSourceChanged,
            NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)],
        };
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

    private static string WholeCause(WholeProjectCause cause)
    {
        if (cause.ChangedFiles.Count == 0)
            return cause.Project;
        var files = string.Join(", ", cause.ChangedFiles);
        return cause.Causes.Count == 0 ? $"{cause.Project} because {files}" : $"{cause.Project} because {files} ({string.Join("; ", cause.Causes)})";
    }

    private static string WholeProjectsLog(IReadOnlyList<WholeProjectCause> causes)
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
}
