using Fuse.Check.Candidates;
using Fuse.Check.Model;
using Fuse.Contracts.Model;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Testing.Selection;
using Fuse.Workspace.Generations;
namespace Fuse.Inspection;

/// <summary>Builds the project, candidate file, and affected test report returned by <c>fuse impact</c>.</summary>
internal static class ChangeImpact
{
    /// <summary>Reports the reach and test selection for the named paths, or for every changed file when none are named.</summary>
    /// <param name="workspace">The warm workspace that loads the reached projects.</param>
    /// <param name="generation">The pinned generation whose graph resolves the paths.</param>
    /// <param name="paths">Paths to report the reach of, or empty for every changed file.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <param name="contracts">The cross-stack contract index for the generation, or null when none was built. When present, affected files grow along cross-stack edges that intersect the requested paths and the summary counts the intersecting edges.</param>
    public static async Task<ImpactAssessment> BuildAsync(
        RepoWorkspace workspace,
        Generation generation,
        string[] paths,
        CancellationToken cancellationToken,
        ContractIndex? contracts = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = RequestedPaths(workspace, generation, paths);
        if (requested.Length == 0)
            return new ImpactAssessment(Summary: SummaryOf(0, 0));

        var broadPath = requested.Any(IsBroadPath);
        var repositoryWide = requested.Any(IsRepositoryWidePath);
        var owners = OwnersOf(generation.Graph, requested);
        var reached = ReachedProjects(generation.Graph, owners, repositoryWide);
        if (!broadPath && reached.Count > 0)
            generation = await workspace.EnsureLoadedAndPinAsync(reached, cancellationToken).ConfigureAwait(false);

        var graph = generation.Graph;
        owners = OwnersOf(graph, requested);
        reached = ReachedProjects(graph, owners, repositoryWide);
        var reach = broadPath
            ? null
            : await new ChangeReach(workspace).ReachAsync(requested, reached, generation, cancellationToken).ConfigureAwait(false);
        var (selection, _) = await new TestSelector(workspace, TimeProvider.System)
            .SelectAsync(requested, generation, cancellationToken).ConfigureAwait(false);

        var affectedFiles = broadPath
            ? RelativeFiles(reached.SelectMany(project => project.Sources))
            : RelativeFiles(FilesOf(reach));
        var crossStackEdges = 0;
        if (contracts is not null && contracts.Edges.Count > 0)
        {
            var seed = new HashSet<string>(requested.Select(path => path.Relative), StringComparer.OrdinalIgnoreCase);
            seed.UnionWith(affectedFiles);
            var expanded = CrossStackFilesOf(contracts, seed, out crossStackEdges);
            if (expanded.Count > 0)
                affectedFiles = [.. affectedFiles.Concat(expanded).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }

        var affectedProjects = NamesOf(reached);
        var affectedTests = broadPath
            ? NamesOf(reached.Where(project => project.IsTest))
            : NamesOf(selection.Selections.Keys.Select(graph.Find).OfType<ProjectNode>());
        var broadReach = broadPath || reach is Reach.Broad;
        return new ImpactAssessment(
            InputPaths: [.. requested.Select(path => path.Relative)],
            OwningProjects: NamesOf(owners),
            AffectedProjects: affectedProjects,
            AffectedFiles: affectedFiles,
            AffectedTestProjects: affectedTests,
            BroadReach: broadReach,
            Summary: SummaryOf(affectedProjects.Length, affectedTests.Length, crossStackEdges));
    }

    private static RepoPath[] RequestedPaths(RepoWorkspace workspace, Generation generation, string[] paths)
    {
        var requested = paths.Length == 0
            ? generation.Changed.Concat(generation.NonSources)
            : paths.Select(workspace.Root.PathOfNamed);
        return [.. requested.Distinct().OrderBy(path => path.Relative, StringComparer.Ordinal)];
    }

    private static List<ProjectNode> OwnersOf(RepoGraph graph, IReadOnlyList<RepoPath> paths) =>
        [.. paths.SelectMany(path => OwnersOf(graph, path)).DistinctBy(project => project.Path)
            .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)];

    private static IReadOnlyList<ProjectNode> OwnersOf(RepoGraph graph, RepoPath path)
    {
        if (PathRules.IsSource(path.Absolute))
            return graph.OwnersOf(path);
        if (PathRules.IsProjectFile(path.Absolute))
            return [.. graph.Projects.Where(project => project.EvaluationInputs.Contains(path))];
        if (graph.NonSourceOwnersOf(path).Count > 0)
            return graph.NonSourceOwnersOf(path);
        return graph.ContainingProject(path) is { } project ? [project] : [];
    }

    private static List<ProjectNode> ReachedProjects(RepoGraph graph, IReadOnlyList<ProjectNode> owners, bool repositoryWide)
    {
        if (repositoryWide)
            return [.. graph.Projects.OrderBy(project => project.Path.Relative, StringComparer.Ordinal)];
        return [.. owners.Concat(owners.SelectMany(graph.DependentsOf)).DistinctBy(project => project.Path)
            .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)];
    }

    private static IEnumerable<RepoPath> FilesOf(Reach? reach) => reach switch
    {
        Reach.Broad broad => broad.Files,
        Reach.Precise precise => precise.Causes.Keys,
        _ => [],
    };

    private static string[] RelativeFiles(IEnumerable<RepoPath> paths) =>
        [.. paths.Select(path => path.Relative).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static string[] NamesOf(IEnumerable<ProjectNode> projects) =>
        [.. projects.OrderBy(project => project.Path.Relative, StringComparer.Ordinal).Select(project => project.Name)];

    private static bool IsBroadPath(RepoPath path) => PathRules.IsProjectFile(path.Absolute) || IsSolution(path.Absolute);

    private static bool IsRepositoryWidePath(RepoPath path)
    {
        if (IsSolution(path.Absolute))
            return true;
        var name = Path.GetFileName(path.Absolute);
        return name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSolution(string path) =>
        path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The files a cross-stack edge reaches from <paramref name="seed"/> paths: following every edge whose source
    ///     or target is seeded to its other end until no edge adds a file. <paramref name="edgeCount"/> counts the
    ///     edges that intersect the grown set.
    /// </summary>
    private static HashSet<string> CrossStackFilesOf(ContractIndex contracts, HashSet<string> seed, out int edgeCount)
    {
        var reached = new HashSet<string>(seed, StringComparer.OrdinalIgnoreCase);
        var frontier = new HashSet<string>(seed, StringComparer.OrdinalIgnoreCase);
        while (frontier.Count > 0)
        {
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var edge in contracts.Edges)
            {
                if (frontier.Contains(edge.SourcePath) && reached.Add(edge.TargetPath))
                    next.Add(edge.TargetPath);
                if (frontier.Contains(edge.TargetPath) && reached.Add(edge.SourcePath))
                    next.Add(edge.SourcePath);
            }

            frontier = next;
        }

        edgeCount = contracts.Edges.Count(edge => reached.Contains(edge.SourcePath) && reached.Contains(edge.TargetPath));
        reached.ExceptWith(seed);
        return reached;
    }

    private static string SummaryOf(int projects, int tests, int crossStackEdges = 0) =>
        crossStackEdges > 0
            ? $"{projects} affected project(s), {tests} affected test project(s), {crossStackEdges} cross-stack edge(s)"
            : $"{projects} affected project(s), {tests} affected test project(s)";
}
