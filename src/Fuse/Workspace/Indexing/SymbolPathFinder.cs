namespace Fuse.Workspace.Indexing;

/// <summary>
///     Bounded breadth-first graph traversal over <see cref="SymbolEdgeIndex"/> for multi-hop call paths
///     (<c>fuse path</c>), transitive callers (<c>fuse refs --callers --depth</c>), and transitive symbol
///     blast radius (<c>fuse impact --symbol</c>).
/// </summary>
internal static class SymbolPathFinder
{
    /// <summary>Default hop limit for <c>fuse path</c>.</summary>
    internal const int DefaultMaxDepth = 6;

    /// <summary>Maximum allowed hop limit for <c>fuse path</c>.</summary>
    internal const int MaxDepthLimit = 16;

    /// <summary>Default number of paths returned by <c>fuse path</c>.</summary>
    internal const int DefaultMaxPaths = 5;

    /// <summary>Maximum number of paths returned by <c>fuse path</c>.</summary>
    internal const int MaxPathsLimit = 25;

    /// <summary>Maximum allowed caller depth for <c>fuse refs --callers --depth</c>.</summary>
    internal const int MaxCallerDepthLimit = 8;

    /// <summary>Upper bound on explored states per query so dense or cyclic graphs terminate quickly.</summary>
    private const int MaxExploredStates = 50_000;

    /// <summary>One resolved directed path from a start symbol to a target symbol.</summary>
    /// <param name="Steps">Ordered edges forming the path.</param>
    internal sealed record FoundPath(IReadOnlyList<SymbolEdgeIndex.IndexedEdge> Steps)
    {
        /// <summary>True when every step in the path was verified by a Roslyn semantic model.</summary>
        public bool AllSemantic => Steps.All(step => step.IsSemantic);
    }

    /// <summary>One transitive caller discovered by reverse BFS.</summary>
    /// <param name="Caller">The calling symbol node.</param>
    /// <param name="Edge">The call edge from <paramref name="Caller"/> toward the inspected symbol.</param>
    /// <param name="Depth">Call depth (1 for direct callers, 2 for callers of callers, and so on).</param>
    internal sealed record TransitiveCaller(
        SymbolEdgeIndex.IndexedNode Caller,
        SymbolEdgeIndex.IndexedEdge Edge,
        int Depth);

    /// <summary>Transitive blast radius starting from one or more seed symbols.</summary>
    /// <param name="Symbols">All transitively impacted symbol nodes, excluding the seeds themselves.</param>
    /// <param name="Files">Distinct repository-relative files containing the seeds or impacted symbols.</param>
    internal sealed record BlastRadius(
        IReadOnlyList<SymbolEdgeIndex.IndexedNode> Symbols,
        IReadOnlyList<string> Files);

    /// <summary>
    ///     Finds up to <paramref name="maxPaths"/> shortest cycle-free directed paths from any id in
    ///     <paramref name="fromIds"/> to any id in <paramref name="toIds"/> within <paramref name="maxDepth"/> hops.
    /// </summary>
    /// <param name="index">The symbol edge index to traverse.</param>
    /// <param name="fromIds">Canonical starting symbol ids.</param>
    /// <param name="toIds">Canonical destination symbol ids.</param>
    /// <param name="maxDepth">Maximum edges per path, clamped to 1..<see cref="MaxDepthLimit"/>.</param>
    /// <param name="maxPaths">Maximum paths to return, clamped to 1..<see cref="MaxPathsLimit"/>.</param>
    /// <param name="allowedKinds">Optional edge kind filter; when null, every edge kind is eligible.</param>
    /// <returns>Shortest paths ordered by hop count, semantic confidence, and deterministic edge order.</returns>
    public static IReadOnlyList<FoundPath> FindPaths(
        SymbolEdgeIndex index,
        IReadOnlyList<string> fromIds,
        IReadOnlyList<string> toIds,
        int maxDepth = DefaultMaxDepth,
        int maxPaths = DefaultMaxPaths,
        IReadOnlySet<SymbolEdgeKind>? allowedKinds = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(fromIds);
        ArgumentNullException.ThrowIfNull(toIds);

        var depthCap = Math.Clamp(maxDepth, 1, MaxDepthLimit);
        var pathCap = Math.Clamp(maxPaths, 1, MaxPathsLimit);
        if (fromIds.Count == 0 || toIds.Count == 0)
            return [];

        var targets = new HashSet<string>(toIds, StringComparer.Ordinal);
        var effectiveKinds = ExpandKinds(allowedKinds);
        var results = new List<FoundPath>();
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(string Current, List<SymbolEdgeIndex.IndexedEdge> Steps, HashSet<string> PathVisited)>();

        foreach (var start in fromIds.Distinct(StringComparer.Ordinal))
        {
            if (targets.Contains(start))
                continue;
            queue.Enqueue((start, [], [start]));
        }

        var explored = 0;
        while (queue.Count > 0 && results.Count < pathCap && explored < MaxExploredStates)
        {
            var (current, steps, pathVisited) = queue.Dequeue();
            explored++;
            if (steps.Count >= depthCap)
                continue;

            var outgoing = index.GetOutgoing(current)
                .Where(e => effectiveKinds is null || effectiveKinds.Contains(e.Kind))
                .OrderByDescending(e => e.IsSemantic)
                .ThenBy(e => EdgePriority(e.Kind))
                .ThenBy(e => e.FilePath, StringComparer.Ordinal)
                .ThenBy(e => e.Line)
                .ThenBy(e => e.ToId, StringComparer.Ordinal);

            foreach (var edge in outgoing)
            {
                if (pathVisited.Contains(edge.ToId))
                    continue;

                var nextSteps = new List<SymbolEdgeIndex.IndexedEdge>(steps.Count + 1);
                nextSteps.AddRange(steps);
                nextSteps.Add(edge);

                if (targets.Contains(edge.ToId))
                {
                    var signature = string.Join("->", nextSteps.Select(s => $"{s.FromId}:{s.Kind}:{s.ToId}"));
                    if (seenSignatures.Add(signature))
                    {
                        results.Add(new FoundPath(nextSteps));
                        if (results.Count >= pathCap)
                            break;
                    }

                    continue;
                }

                if (nextSteps.Count < depthCap)
                {
                    var nextVisited = new HashSet<string>(pathVisited, StringComparer.Ordinal) { edge.ToId };
                    queue.Enqueue((edge.ToId, nextSteps, nextVisited));
                }
            }
        }

        return [.. results
            .OrderBy(p => p.Steps.Count)
            .ThenByDescending(p => p.AllSemantic)
            .ThenBy(p => p.Steps[0].FilePath, StringComparer.Ordinal)
            .ThenBy(p => p.Steps[0].Line)];
    }

    /// <summary>
    ///     Finds transitive callers of <paramref name="targetIds"/> up to <paramref name="maxDepth"/> call hops.
    ///     Interface implementations and overrides are bridged transparently at zero extra call depth so callers
    ///     of an interface method appear as depth-1 callers of its implementing concrete method.
    /// </summary>
    /// <param name="index">The symbol edge index.</param>
    /// <param name="targetIds">Canonical symbol ids of the inspected callee.</param>
    /// <param name="maxDepth">Maximum call hops, clamped to 1..<see cref="MaxCallerDepthLimit"/>.</param>
    /// <param name="maxResults">Maximum caller entries returned.</param>
    /// <returns>Cycle-safe transitive callers ordered by depth, file path, and line number.</returns>
    public static IReadOnlyList<TransitiveCaller> FindTransitiveCallers(
        SymbolEdgeIndex index,
        IReadOnlyList<string> targetIds,
        int maxDepth,
        int maxResults)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(targetIds);

        var depthCap = Math.Clamp(maxDepth, 1, MaxCallerDepthLimit);
        var limit = Math.Clamp(maxResults, 1, 10_000);
        if (targetIds.Count == 0)
            return [];

        var bestDepth = new Dictionary<string, int>(StringComparer.Ordinal);
        var queue = new Queue<(string SymbolId, int Depth)>();
        foreach (var seed in targetIds.Distinct(StringComparer.Ordinal))
        {
            bestDepth[seed] = 0;
            queue.Enqueue((seed, 0));
        }

        var callers = new List<TransitiveCaller>();
        var seenEdges = new HashSet<(string FromId, string FilePath, int Line, int Column)>();
        var explored = 0;

        while (queue.Count > 0 && callers.Count < limit && explored < MaxExploredStates)
        {
            var (current, depth) = queue.Dequeue();
            explored++;

            var incoming = index.GetIncoming(current)
                .OrderByDescending(e => e.IsSemantic)
                .ThenBy(e => e.FilePath, StringComparer.Ordinal)
                .ThenBy(e => e.Line)
                .ThenBy(e => e.Column);

            foreach (var edge in incoming)
            {
                if (edge.Kind is SymbolEdgeKind.Implementation or SymbolEdgeKind.Override)
                {
                    // Bridge from concrete implementation back to interface/base declaration at the same call depth.
                    if (!bestDepth.TryGetValue(edge.FromId, out var seenBridge) || depth < seenBridge)
                    {
                        bestDepth[edge.FromId] = depth;
                        queue.Enqueue((edge.FromId, depth));
                    }

                    continue;
                }

                if (edge.Kind != SymbolEdgeKind.Call)
                    continue;

                var nextDepth = depth + 1;
                if (nextDepth > depthCap)
                    continue;

                if (seenEdges.Add((edge.FromId, edge.FilePath, edge.Line, edge.Column)))
                {
                    var node = index.GetNode(edge.FromId)
                        ?? new SymbolEdgeIndex.IndexedNode(edge.FromId, edge.FromId, edge.FromId, "symbol", "", edge.FilePath, edge.Line, edge.Column);
                    callers.Add(new TransitiveCaller(node, edge, nextDepth));
                    if (callers.Count >= limit)
                        break;
                }

                if (nextDepth < depthCap && (!bestDepth.TryGetValue(edge.FromId, out var prev) || nextDepth < prev))
                {
                    bestDepth[edge.FromId] = nextDepth;
                    queue.Enqueue((edge.FromId, nextDepth));
                }
            }
        }

        return [.. callers
            .OrderBy(c => c.Depth)
            .ThenBy(c => c.Edge.FilePath, StringComparer.Ordinal)
            .ThenBy(c => c.Edge.Line)
            .ThenBy(c => c.Edge.Column)];
    }

    /// <summary>
    ///     Computes the transitive incoming dependency closure of <paramref name="seedIds"/> across all edge kinds.
    /// </summary>
    /// <param name="index">The symbol edge index.</param>
    /// <param name="seedIds">Canonical ids of the queried symbol.</param>
    /// <param name="maxDepth">Maximum traversal hops.</param>
    /// <returns>Transitively impacted symbol nodes and their distinct repository-relative files.</returns>
    public static BlastRadius FindBlastRadius(
        SymbolEdgeIndex index,
        IReadOnlyList<string> seedIds,
        int maxDepth = DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(seedIds);

        var depthCap = Math.Clamp(maxDepth, 1, MaxDepthLimit);
        var seeds = new HashSet<string>(seedIds, StringComparer.Ordinal);
        var visited = new HashSet<string>(seeds, StringComparer.Ordinal);
        var queue = new Queue<(string SymbolId, int Depth)>();
        var files = new HashSet<string>(StringComparer.Ordinal);
        var impacted = new List<SymbolEdgeIndex.IndexedNode>();

        foreach (var seed in seeds)
        {
            queue.Enqueue((seed, 0));
            if (index.GetNode(seed) is { FilePath.Length: > 0 } seedNode)
                files.Add(seedNode.FilePath);
        }

        var explored = 0;
        while (queue.Count > 0 && explored < MaxExploredStates)
        {
            var (current, depth) = queue.Dequeue();
            explored++;
            if (depth >= depthCap)
                continue;

            foreach (var edge in index.GetIncoming(current))
            {
                if (!string.IsNullOrEmpty(edge.FilePath))
                    files.Add(edge.FilePath);

                var nextDepth = edge.Kind is SymbolEdgeKind.Implementation or SymbolEdgeKind.Override ? depth : depth + 1;
                if (nextDepth > depthCap)
                    continue;
                if (!visited.Add(edge.FromId))
                    continue;

                if (index.GetNode(edge.FromId) is { } node)
                {
                    if (!seeds.Contains(node.Id))
                        impacted.Add(node);
                    if (!string.IsNullOrEmpty(node.FilePath))
                        files.Add(node.FilePath);
                }

                queue.Enqueue((edge.FromId, nextDepth));
            }
        }

        return new BlastRadius(
            [.. impacted.OrderBy(n => n.DisplayName, StringComparer.Ordinal)],
            [.. files.OrderBy(f => f, StringComparer.Ordinal)]);
    }

    private static HashSet<SymbolEdgeKind>? ExpandKinds(IReadOnlySet<SymbolEdgeKind>? allowedKinds)
    {
        if (allowedKinds is null || allowedKinds.Count == 0)
            return null;
        var expanded = new HashSet<SymbolEdgeKind>(allowedKinds);
        if (expanded.Contains(SymbolEdgeKind.Call))
        {
            expanded.Add(SymbolEdgeKind.Implementation);
            expanded.Add(SymbolEdgeKind.Override);
        }

        return expanded;
    }

    private static int EdgePriority(SymbolEdgeKind kind) => kind switch
    {
        SymbolEdgeKind.Call => 0,
        SymbolEdgeKind.Implementation => 1,
        SymbolEdgeKind.Override => 2,
        SymbolEdgeKind.FieldOrPropertyRead => 3,
        SymbolEdgeKind.Write => 4,
        SymbolEdgeKind.TypeReference => 5,
        SymbolEdgeKind.Attribute => 6,
        _ => 7,
    };
}
