using System.Collections.Concurrent;
using System.Diagnostics;
using Fuse.Check.Analyzers;
using Fuse.Check.Candidates;
using Fuse.Check.Diagnostics;
using Fuse.Check.Model;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Microsoft.CodeAnalysis;
namespace Fuse.Check.Pipeline;

/// <summary>
///     Stage two of a check: binds the resolved targets and everything a declaration change can reach. The owning
///     projects load, the targets bind (on member body spans alone when the fast path applies, whole files
///     otherwise), and the projects of changed additional files bind whole. Targets with declaration changes send
///     the check on to their dependents: coverage of the reached projects recovers or restarts the check, the
///     reach names the candidates, and the candidates bind. With no declaration change nothing else can gain an
///     error, and the binding ends at the targets. A frontend-only scope binds nothing here.
/// </summary>
internal sealed class CompilationDiagnosticRunner
{
    private readonly RepoWorkspace _workspace;
    private readonly IntroducedErrors _introduced;
    private readonly ChangeReach _reach;
    private readonly CandidateBinding _candidates;
    private readonly SpanChecker _spanChecker;

    /// <param name="workspace">The repository's projects and views, loaded and pinned here.</param>
    /// <param name="introduced">Binds files and projects and keeps the errors HEAD does not have.</param>
    /// <param name="reach">Finds declaration changes and what they reach.</param>
    /// <param name="candidates">Binds the files a reach names.</param>
    /// <param name="spanChecker">Binds edited member body spans on the interactive fast path.</param>
    public CompilationDiagnosticRunner(RepoWorkspace workspace, IntroducedErrors introduced, ChangeReach reach, CandidateBinding candidates, SpanChecker spanChecker)
    {
        _workspace = workspace;
        _introduced = introduced;
        _reach = reach;
        _candidates = candidates;
        _spanChecker = spanChecker;
    }

    /// <summary>Shared syntax token index warmed by checks and reused by navigation and refactoring.</summary>
    internal SyntaxTokenIndex TokenIndex => _reach.TokenIndex;

    /// <summary>Updates the whole-project candidate limit from the engine ceiling and workspace size.</summary>
    internal void UpdateWholeProjectLimit(int threshold) => _candidates.UpdateWholeProjectLimit(threshold);

    /// <summary>Binds the targets and candidates of <paramref name="resolved"/>; on a frontend-only scope, binds nothing.</summary>
    /// <param name="resolved">The scope the resolver settled.</param>
    /// <param name="options">The fast-path control: bind edited member body spans alone when set.</param>
    /// <param name="phases">Collects how long each binding phase took.</param>
    /// <param name="context">The check's own counts, timings and analyzer report.</param>
    /// <param name="cancellationToken">Cancels the binding.</param>
    /// <returns>Every introduced error bound in C#, with the reach and counts the filter answers from.</returns>
    /// <exception cref="CoverageRestartException">A reached project was missing from the pinned generation and the writer published one holding it; the check restarts on it.</exception>
    public async Task<RunnerResult> RunAsync(ResolvedScope resolved, CheckOptions options, PhaseTimes phases, CheckContext context, CancellationToken cancellationToken)
    {
        if (resolved.IsFrontendOnly)
        {
            return new RunnerResult
            {
                Generation = resolved.Generation,
                Errors = [],
                Reach = new Reach.None(),
                FilesChecked = 0,
                WholeProjects = false,
                WholeProjectCauses = [],
                DependentsCount = 0,
                DeclarationsChangedIn = [],
                ChangedTargetsCount = 0,
                TargetsMs = 0,
                BindParts = (0, 0, 0, 0),
                Timer = Stopwatch.StartNew(),
                IsFrontendOnly = true,
            };
        }

        var generation = resolved.Generation;
        var loading = phases.Start();
        var owners = CheckScopeResolver.OwnersOf(generation.Graph, resolved.Targets);
        owners.AddRange(resolved.AdditionalOwners.Where(owner => !owners.Any(known => known.Path == owner.Path)));
        generation = await _workspace.EnsureLoadedAndPinAsync(owners, cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Load, loading);
        if (resolved.AdditionalOwners.Count > 0)
            _introduced.InvalidateAdditionalOwners(resolved.AdditionalOwners, generation);

        var timer = Stopwatch.StartNew();
        var errors = new List<CompilerError>();
        List<RepoPath> surfaceCheckTargets;
        if (options.InteractiveFast)
        {
            var spanErrors = new ConcurrentBag<CompilerError>();
            var fallbackTargets = new ConcurrentBag<RepoPath>();
            await Parallel.ForEachAsync(
                resolved.Targets,
                new ParallelOptions { MaxDegreeOfParallelism = _introduced.InnerParallelism, CancellationToken = cancellationToken },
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
            errors = await _introduced.InFilesAsync(resolved.Targets, generation, context, cancellationToken).ConfigureAwait(false);
            surfaceCheckTargets = [.. resolved.Targets];
        }

        // The owning projects bind whole, so an analyzer error the edited content causes is reported wherever
        // it is located: in a source the analyzer names or in the additional file itself.
        if (resolved.AdditionalOwners.Count > 0)
        {
            foreach (var owner in resolved.AdditionalOwners)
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
        var changedIn = CheckScopeResolver.OwnersOf(generation.Graph, changedTargets);
        var dependents = new List<ProjectNode>();
        Reach reach = new Reach.None();
        var filesChecked = resolved.Targets.Count;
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
            var bound = await _candidates.BindAsync(reach, reached, resolved.Targets, generation, context, cancellationToken).ConfigureAwait(false);
            phases.Add(Phase.BindCandidates, binding);
            errors.AddRange(bound.Errors);
            filesChecked = bound.FilesChecked;
            wholeProjects = bound.CheckedWholeProjects;
            if (wholeProjects)
                wholeCauses.AddRange(bound.WholeProjectCauses);
        }

        return new RunnerResult
        {
            Generation = generation,
            Errors = errors,
            Reach = reach,
            FilesChecked = filesChecked,
            WholeProjects = wholeProjects,
            WholeProjectCauses = wholeCauses,
            DependentsCount = dependents.Count,
            DeclarationsChangedIn = [.. changedIn.Select(p => p.Name)],
            ChangedTargetsCount = changedTargets.Count,
            TargetsMs = targetsMs,
            BindParts = parts,
            Timer = timer,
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
    ///     The reached projects with no project in one of the views. A project counts when each view holds at least one
    ///     project built from it: a multi-targeted project is built into one per framework.
    /// </summary>
    internal static IReadOnlyList<ProjectNode> Uncovered(IReadOnlyList<ProjectNode> reached, Solution current, Solution baseline) =>
        [.. reached.Where(node => !RepoWorkspace.ProjectsFor(current, node).Any() || !RepoWorkspace.ProjectsFor(baseline, node).Any())];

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
            new ParallelOptions { MaxDegreeOfParallelism = _introduced.InnerParallelism, CancellationToken = cancellationToken },
            async (path, ct) =>
            {
                if (await _reach.HasDeclarationChangeAsync(path, generation, ct).ConfigureAwait(false))
                    changed.Add(path);
            }).ConfigureAwait(false);
        return [.. changed.OrderBy(p => p.Relative, StringComparer.Ordinal)];
    }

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

    /// <summary>The writer published a newer generation that holds a project the pinned one lacked, so this attempt stops and the check restarts on it.</summary>
    internal sealed class CoverageRestartException : Exception
    {
    }
}
