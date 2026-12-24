using System.Collections.Concurrent;
using Fuse.Check.Analyzers;
using Fuse.Check.Diagnostics;
using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Check.Candidates;

/// <summary>
///     Binds the candidates a reach names and keeps their introduced errors. Past <see cref="WholeProjectThreshold"/>
///     candidates it binds whole only the reached projects that own a candidate or a target, document by document, instead. It reads the generation it is given and counts in
///     the context it is given, so bindings for different checks run at the same time without sharing either.
/// </summary>
internal sealed class CandidateBinding
{
    internal const int WholeProjectThreshold = 500;

    private int _wholeProjectThreshold = WholeProjectThreshold;

    /// <summary>The active candidate count past which whole projects are bound.</summary>
    internal int WholeProjectLimit => Volatile.Read(ref _wholeProjectThreshold);

    /// <summary>Updates the whole-project binding cutoff scaled from engine memory ceiling and tree size.</summary>
    internal void UpdateWholeProjectLimit(int threshold) => Volatile.Write(ref _wholeProjectThreshold, Math.Max(WholeProjectThreshold, threshold));

    private readonly RepoWorkspace _workspace;
    private readonly IntroducedErrors _introduced;
    private readonly Func<int>? _innerParallelism;

    public CandidateBinding(RepoWorkspace workspace, IntroducedErrors introduced, Func<int>? innerParallelism = null)
    {
        _workspace = workspace;
        _introduced = introduced;
        _innerParallelism = innerParallelism;
    }

    /// <summary>Binds what <paramref name="reach"/> names, leaving out the targets, which are already bound.</summary>
    /// <param name="reach">The files the declaration changes can break; <see cref="Reach.None"/> binds nothing.</param>
    /// <param name="reached">The projects with declaration changes and their dependents, which are bound whole past the threshold.</param>
    /// <param name="targets">The targets, which the check has bound already.</param>
    /// <param name="cancellationToken">Cancels the binding.</param>
    /// <returns>
    ///     The errors introduced in the candidates, how many source files the whole check bound (the targets included),
    ///     whether whole projects were bound, and why each reached project was bound whole. A file counts once however many
    ///     target frameworks compile it, and only when a project owns it, so the files the build generates under <c>bin</c>
    ///     and <c>obj</c> are bound but not counted.
    /// </returns>
    public Task<(List<CompilerError> Errors, int FilesChecked, bool CheckedWholeProjects, IReadOnlyList<WholeProjectCause> WholeProjectCauses)> BindAsync(
        Reach reach, IReadOnlyList<ProjectNode> reached, IReadOnlyCollection<RepoPath> targets, CancellationToken cancellationToken) =>
        BindAsync(reach, reached, targets, _workspace.PinGeneration(), new CheckContext(AnalyzerRun.Full, reuse: true), cancellationToken);

    /// <summary>Binds what <paramref name="reach"/> names in <paramref name="generation"/> for <paramref name="context"/>.</summary>
    /// <param name="reach">The files the declaration changes can break; <see cref="Reach.None"/> binds nothing.</param>
    /// <param name="reached">The projects with declaration changes and their dependents, which are bound whole past the threshold.</param>
    /// <param name="targets">The targets, which the check has bound already.</param>
    /// <param name="cancellationToken">Cancels the binding.</param>
    public async Task<(List<CompilerError> Errors, int FilesChecked, bool CheckedWholeProjects, IReadOnlyList<WholeProjectCause> WholeProjectCauses)> BindAsync(
        Reach reach, IReadOnlyList<ProjectNode> reached, IReadOnlyCollection<RepoPath> targets, Generation generation, CheckContext context, CancellationToken cancellationToken)
    {
        var candidates = new HashSet<RepoPath>(
            reach switch
            {
                Reach.Broad broad => broad.Files,
                Reach.Precise named => named.Causes.Keys,
                _ => [],
            });
        candidates.ExceptWith(targets);

        var graph = generation.Graph;
        // The candidates reuse the errors an earlier check kept for them, under the same check's counts:
        // they are not the files an edit just wrote, so the reuse key costs less than binding them again,
        // and a state a check already bound (the tree as it was before the edit, most often) answers from it.
        var binding = context.WithReuse();
        if (candidates.Count <= WholeProjectLimit)
            return (await _introduced.InFilesAsync(candidates, generation, binding, cancellationToken).ConfigureAwait(false), targets.Count + candidates.Count(c => graph.OwnersOf(c).Count > 0), false, []);

        // Past the threshold only a reached project that owns at least one candidate or target is bound whole:
        // binding a sibling that owns neither re-checks files no change in this batch can reach.
        var bound = BoundWholeProjects(reached, candidates, targets, graph);
        if (bound.Count == 0)
            return (await _introduced.InFilesAsync(candidates, generation, binding, cancellationToken).ConfigureAwait(false), targets.Count + candidates.Count(c => graph.OwnersOf(c).Count > 0), false, []);

        var bag = new ConcurrentBag<CompilerError>();
        await Parallel.ForEachAsync(
            bound,
            new ParallelOptions { MaxDegreeOfParallelism = IntroducedErrors.ResolveInnerParallelism(_innerParallelism), CancellationToken = cancellationToken },
            async (node, ct) =>
            {
                foreach (var error in await _introduced.InProjectAsync(node, generation, binding, ct).ConfigureAwait(false))
                    bag.Add(error);
            }).ConfigureAwait(false);

        var errors = bag
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .ThenBy(e => e.Line)
            .ThenBy(e => e.Column)
            .ToList();
        // The targets outside the bound projects were bound one by one, before this step.
        var files = new HashSet<RepoPath>(targets);
        foreach (var path in bound.SelectMany(n => RepoWorkspace.ProjectsFor(generation.Current, n)).SelectMany(p => p.Documents).Select(d => d.FilePath).OfType<string>())
        {
            var file = _workspace.Root.PathOf(path);
            if (graph.OwnersOf(file).Count > 0)
                files.Add(file);
        }

        return reach switch
        {
            Reach.Precise precise => (errors, files.Count, true, WholeCauses(precise, candidates, bound, targets, graph)),
            Reach.Broad broad => (errors, files.Count, true, BroadWholeCauses(broad, bound, targets, graph)),
            _ => (errors, files.Count, true, (IReadOnlyList<WholeProjectCause>)[]),
        };
    }

    /// <summary>
    ///     The reached projects bound whole past the threshold: those that own at least one candidate or target.
    ///     A broad reach's candidate files already lie in each broad cause's cone or in a precise change's reach,
    ///     so this filter is also the broad cone's whole-project widening.
    /// </summary>
    private static List<ProjectNode> BoundWholeProjects(
        IReadOnlyList<ProjectNode> reached, IReadOnlySet<RepoPath> candidates, IReadOnlyCollection<RepoPath> targets, RepoGraph graph)
    {
        var owning = new HashSet<RepoPath>();
        foreach (var candidate in candidates)
        {
            foreach (var owner in graph.OwnersOf(candidate))
                owning.Add(owner.Path);
        }

        foreach (var target in targets)
        {
            foreach (var owner in graph.OwnersOf(target))
                owning.Add(owner.Path);
        }

        return [.. reached.Where(n => owning.Contains(n.Path))];
    }

    /// <summary>
    ///     Why each bound project was bound whole, strictly by reach edge: the causes that reach a candidate it
    ///     owns, and the causes whose declaring file it owns, with those declaring files as the forcing files.
    ///     A bound project with no such cause names the targets it owns and nothing else.
    /// </summary>
    private static List<WholeProjectCause> WholeCauses(
        Reach.Precise precise, IReadOnlySet<RepoPath> candidates, IReadOnlyList<ProjectNode> bound, IReadOnlyCollection<RepoPath> targets, RepoGraph graph)
    {
        var causes = new List<WholeProjectCause>();
        foreach (var node in bound.OrderBy(n => n.Name, StringComparer.Ordinal))
        {
            var owned = candidates.Where(c => graph.OwnersOf(c).Any(o => o.Path == node.Path)).ToList();
            var targetsOwned = targets.Where(t => graph.OwnersOf(t).Any(o => o.Path == node.Path)).ToList();
            var reachedCauses = new HashSet<Cause>();
            foreach (var candidate in owned)
            {
                if (precise.AllCauses?.TryGetValue(candidate, out var all) == true)
                {
                    foreach (var cause in all)
                        reachedCauses.Add(cause);
                }
                else if (precise.Causes.TryGetValue(candidate, out var first))
                {
                    reachedCauses.Add(first);
                }
            }

            if (precise.CauseFiles is not null)
            {
                foreach (var (cause, origin) in precise.CauseFiles)
                {
                    if (targetsOwned.Contains(origin) || graph.OwnersOf(origin).Any(o => o.Path == node.Path))
                        reachedCauses.Add(cause);
                }
            }

            var origins = new HashSet<RepoPath>();
            foreach (var cause in reachedCauses)
            {
                if (precise.CauseFiles?.TryGetValue(cause, out var origin) == true)
                    origins.Add(origin);
            }

            if (origins.Count == 0)
            {
                foreach (var target in targetsOwned)
                    origins.Add(target);
            }

            var files = origins.Select(o => o.Relative).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var rendered = reachedCauses.Select(Render).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            causes.Add(new WholeProjectCause(node.Name, files, rendered));
        }

        return causes;
    }

    /// <summary>
    ///     Why each bound project was bound whole under a broad reach: the broad causes whose cone contains the
    ///     project, with their files. A bound project outside every broad cone (bound for a precise candidate in
    ///     the same batch) names the targets it owns and no broad cause.
    /// </summary>
    private static List<WholeProjectCause> BroadWholeCauses(
        Reach.Broad broad, IReadOnlyList<ProjectNode> bound, IReadOnlyCollection<RepoPath> targets, RepoGraph graph)
    {
        var causes = new List<WholeProjectCause>();
        foreach (var node in bound.OrderBy(n => n.Name, StringComparer.Ordinal))
        {
            var files = new HashSet<string>(StringComparer.Ordinal);
            var rendered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (file, cause) in broad.BroadCauses ?? [])
            {
                if (ChangeReach.ConePaths(graph, file, bound).Contains(node.Path))
                {
                    files.Add(file.Relative);
                    rendered.Add(Render(cause));
                }
            }

            if (files.Count == 0)
            {
                foreach (var target in targets.Where(t => graph.OwnersOf(t).Any(o => o.Path == node.Path)))
                    files.Add(target.Relative);
            }

            causes.Add(new WholeProjectCause(
                node.Name,
                [.. files.Order(StringComparer.Ordinal)],
                [.. rendered.Order(StringComparer.Ordinal)]));
        }

        return causes;
    }

    private static string Render(Cause cause) =>
        cause is Cause.Removed ? $"removed: {cause.Declaration}" : $"changed: {cause.Declaration}";
}
