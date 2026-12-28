using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     The transitive closure and dependents of every project, precomputed once for the life of the graph as ordered
///     lists and as bitsets over project indexes, so neither answer walks the reference graph on a request. The walk
///     that builds each list is the walk the answer used to run; a project the graph holds no node for walks the
///     reference graph on demand, as it did before the precomputation.
/// </summary>
internal sealed class GraphReachability
{
    private readonly IReadOnlyDictionary<RepoPath, ProjectNode> _byPath;
    private readonly IReadOnlyDictionary<RepoPath, List<ProjectNode>> _directDependents;
    private readonly Dictionary<RepoPath, IReadOnlyList<ProjectNode>> _closures = [];
    private readonly Dictionary<RepoPath, IReadOnlyList<ProjectNode>> _dependents = [];
    private ulong[][] _closureBits;
    private ulong[][] _dependentsBits;

    public GraphReachability(
        IReadOnlyList<ProjectNode> projects,
        IReadOnlyDictionary<RepoPath, ProjectNode> byPath,
        IReadOnlyDictionary<RepoPath, List<ProjectNode>> directDependents)
    {
        _byPath = byPath;
        _directDependents = directDependents;
        _closureBits = [];
        _dependentsBits = [];
        Compute(projects);
    }

    /// <summary>
    ///     Precomputes, once for the life of the graph, the transitive closure and dependents of every project as a
    ///     bitset over project indexes and as the ordered list the answers have always returned, so neither answer
    ///     walks the reference graph on a request. The walk that builds each list is the walk the answer used to run.
    /// </summary>
    private void Compute(IReadOnlyList<ProjectNode> projects)
    {
        var indexByPath = new Dictionary<RepoPath, int>();
        for (var i = 0; i < projects.Count; i++)
            indexByPath[projects[i].Path] = i;
        var words = (projects.Count + 63) / 64;
        var closureBits = new ulong[projects.Count][];
        var dependentsBits = new ulong[projects.Count][];
        for (var i = 0; i < projects.Count; i++)
        {
            closureBits[i] = new ulong[words];
            dependentsBits[i] = new ulong[words];
            var project = projects[i];

            var result = new List<ProjectNode>();
            var seen = new HashSet<RepoPath>();
            var stack = new Stack<ProjectNode>([project]);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (!seen.Add(current.Path))
                    continue;
                result.Add(current);
                if (indexByPath.TryGetValue(current.Path, out var at))
                    closureBits[i][at / 64] |= 1UL << (at % 64);
                foreach (var reference in current.References)
                {
                    if (_byPath.TryGetValue(reference, out var node))
                        stack.Push(node);
                }
            }

            _closures[project.Path] = result;

            var dependentResult = new List<ProjectNode>();
            var dependentSeen = new HashSet<RepoPath> { project.Path };
            var queue = new Queue<ProjectNode>([project]);
            while (queue.Count > 0)
            {
                foreach (var dependent in _directDependents[queue.Dequeue().Path])
                {
                    if (dependentSeen.Add(dependent.Path))
                    {
                        dependentResult.Add(dependent);
                        if (indexByPath.TryGetValue(dependent.Path, out var at))
                            dependentsBits[i][at / 64] |= 1UL << (at % 64);
                        queue.Enqueue(dependent);
                    }
                }
            }

            _dependents[project.Path] = dependentResult;
        }

        _closureBits = closureBits;
        _dependentsBits = dependentsBits;
    }

    /// <summary>Every project that references <paramref name="project"/>, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> DependentsOf(ProjectNode project)
    {
        if (_dependents.TryGetValue(project.Path, out var dependents))
            return dependents;
        var result = new List<ProjectNode>();
        var seen = new HashSet<RepoPath> { project.Path };
        var queue = new Queue<ProjectNode>([project]);
        while (queue.Count > 0)
        {
            foreach (var dependent in _directDependents[queue.Dequeue().Path])
            {
                if (seen.Add(dependent.Path))
                {
                    result.Add(dependent);
                    queue.Enqueue(dependent);
                }
            }
        }

        return result;
    }

    /// <summary><paramref name="project"/> and every project it references, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> ClosureOf(ProjectNode project)
    {
        if (_closures.TryGetValue(project.Path, out var closure))
            return closure;
        var result = new List<ProjectNode>();
        var seen = new HashSet<RepoPath>();
        var stack = new Stack<ProjectNode>([project]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current.Path))
                continue;
            result.Add(current);
            foreach (var reference in current.References)
            {
                if (_byPath.TryGetValue(reference, out var node))
                    stack.Push(node);
            }
        }

        return result;
    }

    /// <summary>True when the closure bitset of the project at <paramref name="from"/> holds the project at <paramref name="to"/>.</summary>
    internal bool ClosureReaches(int from, int to) =>
        from >= 0 && from < _closureBits.Length && to >= 0 && to < _closureBits.Length && (_closureBits[from][to / 64] & (1UL << (to % 64))) != 0;

    /// <summary>True when the dependents bitset of the project at <paramref name="from"/> holds the project at <paramref name="to"/>.</summary>
    internal bool DependentsReach(int from, int to) =>
        from >= 0 && from < _dependentsBits.Length && to >= 0 && to < _dependentsBits.Length && (_dependentsBits[from][to / 64] & (1UL << (to % 64))) != 0;
}
