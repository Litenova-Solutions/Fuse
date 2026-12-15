using Fuse.Contracts.Model;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Workspace.Generations;
namespace Fuse.Inspection;

/// <summary>Builds the project graph, coupling clusters, and test ownership reported by <c>fuse graph</c>.</summary>
internal static class GraphAnalysis
{
    /// <summary>Builds a deterministic report from the graph in <paramref name="generation"/>.</summary>
    /// <param name="generation">The pinned generation whose graph the report reads.</param>
    /// <param name="contracts">The cross-stack contract index for the generation, or null when none was built. Frontend roots are reported either way; cross-stack edges and the committed-artifact flag come from the index.</param>
    public static ProjectGraph Build(Generation generation, ContractIndex? contracts = null)
    {
        var graph = generation.Graph;
        var projects = graph.Projects
            .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)
            .Select(project => ReportProject(graph, project))
            .ToArray();
        var owners = graph.Projects
            .Where(project => project.IsTest)
            .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)
            .Select(project => new TestCoverage(
                project.Name,
                NamesOf(graph.ClosureOf(project).Where(covered => !covered.IsTest))))
            .ToArray();

        var frontendRoots = graph.FrontendRoots
            .OrderBy(root => root.PackageJsonPath.Relative, StringComparer.Ordinal)
            .Select(root => new ProjectGraph.FrontendRoot(
                root.Name,
                root.RootDirectory.Relative,
                root.PackageJsonPath.Relative,
                root.PackageManager,
                NamesOf(root.TsConfigPaths),
                root.HasTypeScript,
                root.HasSvelte,
                root.HasSvelteKit,
                root.TestRunner,
                NamesOf(root.OpenApiArtifacts)))
            .ToArray();
        var edges = contracts is null
            ? []
            : contracts.Edges
                .OrderBy(edge => edge.SourcePath, StringComparer.Ordinal)
                .ThenBy(edge => edge.Relation, StringComparer.Ordinal)
                .ThenBy(edge => edge.TargetPath, StringComparer.Ordinal)
                .ThenBy(edge => edge.SourceKind, StringComparer.Ordinal)
                .ThenBy(edge => edge.TargetKind, StringComparer.Ordinal)
                .Select(edge => new ProjectGraph.CrossStackEdge(
                    edge.SourceKind,
                    edge.SourcePath,
                    edge.TargetKind,
                    edge.TargetPath,
                    edge.Relation,
                    edge.Provenance.ToString(),
                    edge.Confidence))
                .ToArray();

        return new ProjectGraph(
            TreeStamp.Of(generation.Changed.Select(path => (path.Relative, path.Absolute))),
            projects,
            CouplingClusters(graph),
            owners,
            frontendRoots,
            edges,
            ContractsComplete: contracts?.IsComplete ?? frontendRoots.Length == 0,
            HasCommittedArtifact: contracts?.HasCommittedArtifact ?? frontendRoots.Any(root => root.OpenApiArtifacts.Length > 0));
    }

    private static GraphProject ReportProject(RepoGraph graph, ProjectNode project) =>
        new(
            project.Name,
            project.Path.Relative,
            NamesOf(project.References.Select(graph.Find).OfType<ProjectNode>()),
            NamesOf(graph.Projects.Where(other => other.References.Contains(project.Path))),
            project.IsTest,
            Files: NamesOf(project.Sources));

    private static string[] NamesOf(IEnumerable<ProjectNode> projects) =>
        [.. projects.OrderBy(project => project.Path.Relative, StringComparer.Ordinal).Select(project => project.Name)];

    private static string[] NamesOf(IEnumerable<RepoPath> paths) =>
        [.. paths.OrderBy(path => path.Relative, StringComparer.Ordinal).Select(path => path.Relative)];

    private static ProjectCluster[] CouplingClusters(RepoGraph graph)
    {
        var projects = graph.Projects.Where(project => !project.IsTest).ToList();
        var byPath = projects.ToDictionary(project => project.Path);
        var adjacent = projects.ToDictionary(project => project.Path, _ => new HashSet<RepoPath>());
        var dependentsByReference = new Dictionary<RepoPath, List<ProjectNode>>();
        foreach (var project in projects)
        {
            foreach (var reference in project.References)
            {
                if (!byPath.TryGetValue(reference, out var dependency))
                    continue;
                adjacent[project.Path].Add(dependency.Path);
                adjacent[dependency.Path].Add(project.Path);
                if (!dependentsByReference.TryGetValue(reference, out var dependents))
                    dependentsByReference[reference] = dependents = [];
                dependents.Add(project);
            }
        }

        // Projects that reference the same dependency cannot be sliced independently of one another.
        foreach (var dependents in dependentsByReference.Values.Where(group => group.Count > 1))
        {
            var first = dependents[0];
            foreach (var other in dependents.Skip(1))
            {
                adjacent[first.Path].Add(other.Path);
                adjacent[other.Path].Add(first.Path);
            }
        }

        var visited = new HashSet<RepoPath>();
        var clusters = new List<ProjectCluster>();
        foreach (var project in projects.OrderBy(item => item.Path.Relative, StringComparer.Ordinal))
        {
            if (!visited.Add(project.Path))
                continue;
            var component = new List<ProjectNode>();
            var queue = new Queue<ProjectNode>([project]);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                component.Add(current);
                foreach (var neighbor in adjacent[current.Path].Where(visited.Add))
                    queue.Enqueue(byPath[neighbor]);
            }

            if (component.Count < 2)
                continue;
            component.Sort((left, right) => StringComparer.Ordinal.Compare(left.Path.Relative, right.Path.Relative));
            var shared = component
                .SelectMany(item => item.References)
                .GroupBy(path => path)
                .Where(group => group.Count() > 1)
                .Select(group => graph.Find(group.Key))
                .OfType<ProjectNode>()
                .OrderBy(item => item.Path.Relative, StringComparer.Ordinal)
                .Select(item => item.Name)
                .ToArray();
            clusters.Add(new ProjectCluster(
                string.Join('+', component.Select(item => item.Name)),
                NamesOf(component),
                shared));
        }

        return [.. clusters];
    }
}
