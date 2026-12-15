using System.Security.Cryptography;
using System.Text;
using Fuse.Graph;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Planning.Model;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Planning;

/// <summary>
///     Builds the type-and-file dependency graph of <c>fuse partition</c> and cuts it into conflict-free waves:
///     strongly connected components of the file-coupling graph are condensed into a DAG, an oversized component
///     is split by cutting its weakest edges (syntax-only edges first, each recorded as an explicit
///     <see cref="CutEdge"/>), shared contract files are lifted into parallel Wave 0 slices, and the remaining
///     components are list-scheduled by critical-path length weighted by line counts into topological
///     generations of at most the asked number of balanced worker slices. Every slice carries its line cost,
///     its upstream slice dependencies, and a content-derived stable key.
/// </summary>
internal static class WavePartitioner
{
    /// <summary>The least parallel worker slices per wave <c>fuse partition --workers</c> takes.</summary>
    internal const int MinWorkers = 1;

    /// <summary>The most parallel worker slices per wave <c>fuse partition --workers</c> takes.</summary>
    internal const int MaxWorkers = 64;

    /// <summary>The name of the guarded rule every shared contract path is frozen under in the guards lines.</summary>
    internal const string ContractsGuardName = "contracts";

    /// <summary>The session name of the Wave 0 contracts slice when Wave 0 holds exactly one.</summary>
    internal const string ContractsSliceName = "w0-contracts";

    /// <summary>
    ///     One file in the type-and-file dependency graph: the file, the project that owns it, whether it
    ///     declares a contract type, its line count, and the files whose declared types it references.
    /// </summary>
    /// <param name="Path">Repository-relative file path with forward slashes.</param>
    /// <param name="Project">The owning project name, or null when no project owns the file.</param>
    /// <param name="DeclaresContract">True when the file declares a contract type.</param>
    /// <param name="References">Repository-relative paths of the files this file references a declared type from.</param>
    /// <param name="Lines">Line count of the file; zero reads as one line of work.</param>
    /// <param name="SyntaxOnlyReferences">
    ///     The subset of <paramref name="References"/> a syntax-only pass found, with no semantic resolution:
    ///     the weakest edges, cut first when an oversized component must split.
    /// </param>
    internal sealed record FileNode(
        string Path,
        string? Project = null,
        bool DeclaresContract = false,
        string[]? References = null,
        int Lines = 0,
        string[]? SyntaxOnlyReferences = null)
    {
        /// <summary>Repository-relative paths of the files this file references.</summary>
        public string[] References { get; init; } = References ?? [];

        /// <summary>The references found only by a syntax pass, weakest first to cut.</summary>
        public string[] SyntaxOnlyReferences { get; init; } = SyntaxOnlyReferences ?? [];
    }

    /// <summary>
    ///     Partitions <paramref name="files"/> into conflict-free waves and worker slices. A file that declares a
    ///     contract type and is referenced from at least two other components is a shared contract and joins
    ///     Wave 0 in parallel contract slices; every other file joins the topological generation its
    ///     dependencies allow, and each generation is list-scheduled into at most <paramref name="workers"/>
    ///     slices. The result is deterministic for any input order.
    /// </summary>
    /// <param name="files">The files to partition, with the files each one references.</param>
    /// <param name="workers">Maximum parallel worker slices per wave (1 to 64).</param>
    /// <returns>The waves, slices, cut edges, and the sessions and guards lines for the plan.</returns>
    public static PartitionPlan Build(IReadOnlyList<FileNode> files, int workers)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (workers < MinWorkers || workers > MaxWorkers)
            throw new ArgumentOutOfRangeException(nameof(workers), workers, $"workers must be between {MinWorkers} and {MaxWorkers}");
        return BuildCore(files, workers);
    }

    /// <summary>
    ///     The partition core behind <see cref="Build"/> without the <c>fuse partition</c> worker bound, for the
    ///     plan compiler, whose worker bound is <see cref="Fuse.Identity.PlanLimits.MaxWorkers"/>.
    /// </summary>
    /// <param name="files">The files to partition.</param>
    /// <param name="workers">Maximum parallel worker slices per wave, at least 1.</param>
    /// <returns>The waves, slices, and cut edges for the plan.</returns>
    internal static PartitionPlan BuildCore(IReadOnlyList<FileNode> files, int workers)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (workers < 1)
            throw new ArgumentOutOfRangeException(nameof(workers), workers, "workers must be at least 1");
        var nodes = NormalizedNodes(files);
        var paths = nodes.Keys.OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var references = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var syntaxOnly = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var referrers = paths.ToDictionary(path => path, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var edges = nodes[path].References
                .Select(NormalizePath)
                .Where(reference => reference.Length > 0 && reference != path && nodes.ContainsKey(reference))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(reference => reference, StringComparer.Ordinal)
                .ToArray();
            references[path] = edges;
            syntaxOnly[path] = nodes[path].SyntaxOnlyReferences
                .Select(NormalizePath)
                .Where(edges.Contains)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var edge in edges)
                referrers[edge].Add(path);
        }

        var cutEdges = SplitOversized(paths, references, syntaxOnly, workers);
        foreach (var (from, to) in cutEdges.Select(edge => (edge.FromPath, edge.ToPath)))
        {
            references[from] = [.. references[from].Where(target => target != to)];
            syntaxOnly[from].Remove(to);
            referrers[to].Remove(from);
        }

        var shared = SharedContracts(paths, nodes, references, referrers);
        var waves = new List<PartitionWave>();
        if (shared.Count > 0)
            waves.Add(new PartitionWave(0, PartitionWave.ContractsRole, ContractSlices(shared, workers, nodes)));
        var remaining = paths.Where(path => !shared.Contains(path)).ToArray();
        var generations = Generations(remaining, references);
        var criticality = CriticalPaths(generations, references, nodes);
        var waveNumber = shared.Count > 0 ? 1 : 0;
        foreach (var generation in generations)
        {
            waves.Add(new PartitionWave(
                waveNumber,
                PartitionWave.ParallelRole,
                BinPack(generation, workers, waveNumber, nodes, criticality)));
            waveNumber++;
        }

        AttachDependencies(waves, references);
        var sessions = waves
            .SelectMany(wave => wave.Partitions)
            .SelectMany(slice => slice.Patterns.Select(pattern => $"{slice.Name}\t{pattern}"))
            .ToArray();
        var guards = shared.Select(path => $"{ContractsGuardName}\t{path}").ToArray();
        var sliceCount = waves.Sum(wave => wave.Partitions.Length);
        return new PartitionPlan(
            $"{paths.Length} file(s) partitioned into {waves.Count} wave(s), {sliceCount} worker slice(s), {shared.Count} shared contract(s)",
            paths.Length,
            [.. shared],
            [.. waves],
            sessions,
            guards,
            [.. cutEdges],
            [],
            ComputeTreeHash([.. nodes.Values]));
    }

    /// <summary>The line cost of one file: its line count, or one when the count is unknown.</summary>
    /// <param name="node">The file node.</param>
    /// <returns>At least one line of work.</returns>
    internal static int CostOf(FileNode node) => node.Lines > 0 ? node.Lines : 1;

    /// <summary>
    ///     The canonical hash over <paramref name="files"/>: each file contributes its path folded to lowercase
    ///     (so path case never changes the hash), its owning project, its contract flag, its line count (so line
    ///     ending style never changes the hash), and its sorted references folded the same way.
    /// </summary>
    /// <param name="files">The files to hash, in any order.</param>
    /// <returns>The lowercase hexadecimal SHA-256 hash.</returns>
    public static string ComputeTreeHash(IReadOnlyList<FileNode> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var lines = files
            .Where(file => file is not null && !string.IsNullOrWhiteSpace(file.Path))
            .Select(file => CanonicalTreeLine(file))
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();
        return HashLines(lines);
    }

    /// <summary>
    ///     The stable key of one slice: the first sixteen hexadecimal characters of the hash over its owned
    ///     paths folded to lowercase and sorted, so an unchanged file set keeps its key across recompilations
    ///     and input orders.
    /// </summary>
    /// <param name="ownedFiles">The slice's owned repository-relative paths.</param>
    /// <returns>The sixteen-character stable key.</returns>
    public static string ComputeStableKey(IEnumerable<string> ownedFiles)
    {
        ArgumentNullException.ThrowIfNull(ownedFiles);
        var lines = ownedFiles
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => NormalizePath(path).ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => $"file {path}")
            .ToArray();
        return HashLines(lines)[..16];
    }

    /// <summary>One canonical tree-hash line for <paramref name="file"/>.</summary>
    /// <param name="file">The file node.</param>
    /// <returns>Its folded path, project, contract flag, line cost, and folded sorted references.</returns>
    private static string CanonicalTreeLine(FileNode file)
    {
        var references = file.References
            .Select(reference => NormalizePath(reference).ToLowerInvariant())
            .Where(reference => reference.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(reference => reference, StringComparer.Ordinal);
        return string.Join(
            "|",
            NormalizePath(file.Path).ToLowerInvariant(),
            (file.Project ?? "").ToLowerInvariant(),
            file.DeclaresContract ? "contract" : "-",
            CostOf(file).ToString(System.Globalization.CultureInfo.InvariantCulture),
            string.Join(",", references));
    }

    /// <summary>The lowercase hexadecimal SHA-256 of <paramref name="lines"/> joined on newlines.</summary>
    /// <param name="lines">The canonical lines.</param>
    /// <returns>The hash.</returns>
    private static string HashLines(IReadOnlyList<string> lines)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines));
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static Dictionary<string, FileNode> NormalizedNodes(IReadOnlyList<FileNode> files)
    {
        var nodes = new Dictionary<string, FileNode>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Path))
                continue;
            var path = NormalizePath(file.Path);
            if (!nodes.TryGetValue(path, out var existing))
            {
                nodes[path] = file with
                {
                    Path = path,
                    References = [.. file.References],
                    SyntaxOnlyReferences = [.. file.SyntaxOnlyReferences],
                };
                continue;
            }

            // A repeated path merges, so a duplicated listing partitions as one file either way round.
            var project = existing.Project is null ? file.Project
                : file.Project is null ? existing.Project
                : string.CompareOrdinal(existing.Project, file.Project) <= 0 ? existing.Project : file.Project;
            nodes[path] = existing with
            {
                Project = project,
                DeclaresContract = existing.DeclaresContract || file.DeclaresContract,
                References = [.. existing.References.Concat(file.References)],
                Lines = Math.Max(existing.Lines, file.Lines),
                SyntaxOnlyReferences = [.. existing.SyntaxOnlyReferences.Concat(file.SyntaxOnlyReferences)],
            };
        }

        return nodes;
    }

    /// <summary>The physical line count of <paramref name="text"/>, without counting the empty sentinel after a trailing newline.</summary>
    /// <param name="text">The source text, or null when no text was loaded.</param>
    /// <returns>The line count, or 0 for empty or missing text.</returns>
    private static int LineCountOf(SourceText? text)
    {
        if (text is null || text.Length == 0)
            return 0;
        var count = text.Lines.Count;
        return count > 1 && text.Lines[count - 1].Span.Length == 0 ? count - 1 : count;
    }

    /// <summary>The path as the graph writes it: trimmed, on forward slashes.</summary>
    /// <param name="path">The path as given.</param>
    /// <returns>The normalized path.</returns>
    internal static string NormalizePath(string path) => path.Trim().Replace('\\', '/');

    /// <summary>
    ///     The cut edges that bring every strongly connected component down to the decided slice size: while a
    ///     component holds more files than <paramref name="workers"/> slices can balance (twice the worker
    ///     count, clamped to 8..64 files), its weakest internal edge is cut - a syntax-only edge before any
    ///     semantic edge, then the first edge by source and target path - and the components are recomputed.
    /// </summary>
    /// <param name="paths">Every partitioned path, sorted.</param>
    /// <param name="references">Active references by path; cut edges are removed from the caller's copy after.</param>
    /// <param name="syntaxOnly">Syntax-only references by path.</param>
    /// <param name="workers">The parallel slice count the size derives from.</param>
    /// <returns>The cut edges in the order they were cut.</returns>
    private static List<CutEdge> SplitOversized(
        IReadOnlyList<string> paths,
        Dictionary<string, string[]> references,
        Dictionary<string, HashSet<string>> syntaxOnly,
        int workers)
    {
        var limit = Math.Clamp(workers * 2, 8, 64);
        var active = paths.ToDictionary(
            path => path,
            path => references[path].ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var referrers = paths.ToDictionary(path => path, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var path in paths)
            foreach (var target in active[path])
                referrers[target].Add(path);
        var cuts = new List<CutEdge>();
        var pieces = Components([.. paths], Restrict(active, paths.ToHashSet(StringComparer.Ordinal)), referrers);
        var queue = new Queue<string[]>(pieces.Where(piece => piece.Length > limit));
        var queued = new HashSet<string>(queue.Select(piece => piece[0]), StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var piece = queue.Dequeue();
            var pieceSet = piece.ToHashSet(StringComparer.Ordinal);
            // The piece may have shrunk since it queued when an earlier cut inside it landed.
            var current = Components(piece, Restrict(active, pieceSet), RestrictReferrers(referrers, pieceSet))
                .Where(part => part.Length > limit)
                .ToArray();
            foreach (var part in current)
            {
                var partSet = part.ToHashSet(StringComparer.Ordinal);
                var candidates = part
                    .SelectMany(from => active[from].Where(partSet.Contains).Select(to => (From: from, To: to)))
                    .OrderBy(edge => syntaxOnly[edge.From].Contains(edge.To) ? 0 : 1)
                    .ThenBy(edge => edge.From, StringComparer.Ordinal)
                    .ThenBy(edge => edge.To, StringComparer.Ordinal)
                    .ToArray();
                if (candidates.Length == 0)
                    continue;
                var edge = candidates[0];
                var reason = syntaxOnly[edge.From].Contains(edge.To) ? "syntax_only" : "weakest_weight";
                cuts.Add(new CutEdge(edge.From, edge.To, reason));
                active[edge.From].Remove(edge.To);
                referrers[edge.To].Remove(edge.From);
                foreach (var sub in Components(part, Restrict(active, partSet), RestrictReferrers(referrers, partSet)))
                {
                    if (sub.Length > limit && queued.Add(sub[0]))
                        queue.Enqueue(sub);
                }
            }
        }

        return cuts;
    }

    /// <summary>The reference sets of <paramref name="within"/> restricted to that set.</summary>
    /// <param name="references">Active references by path.</param>
    /// <param name="within">The paths to keep.</param>
    /// <returns>References by path inside the set.</returns>
    private static Dictionary<string, string[]> Restrict(
        Dictionary<string, HashSet<string>> references,
        HashSet<string> within) =>
        within.ToDictionary(
            path => path,
            path => references[path].Where(within.Contains).OrderBy(target => target, StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);

    /// <summary>The referrer lists of <paramref name="within"/> restricted to that set.</summary>
    /// <param name="referrers">Referrers by path.</param>
    /// <param name="within">The paths to keep.</param>
    /// <returns>Referrers by path inside the set.</returns>
    private static Dictionary<string, List<string>> RestrictReferrers(
        Dictionary<string, List<string>> referrers,
        HashSet<string> within) =>
        within.ToDictionary(
            path => path,
            path => referrers[path].Where(within.Contains).ToList(),
            StringComparer.Ordinal);

    /// <summary>
    ///     The shared contracts among <paramref name="paths"/>: files that declare a contract type and are
    ///     referenced from at least two other strongly connected components, which is at least two clusters.
    /// </summary>
    private static SortedSet<string> SharedContracts(
        IReadOnlyList<string> paths,
        Dictionary<string, FileNode> nodes,
        IReadOnlyDictionary<string, string[]> references,
        Dictionary<string, List<string>> referrers)
    {
        var components = Components(paths, references, referrers);
        var componentOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < components.Count; i++)
            foreach (var path in components[i])
                componentOf[path] = i;

        var shared = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!nodes[path].DeclaresContract)
                continue;
            var referrerComponents = referrers[path]
                .Select(referrer => componentOf[referrer])
                .Where(component => component != componentOf[path])
                .Distinct()
                .Count();
            if (referrerComponents >= 2)
                shared.Add(path);
        }

        return shared;
    }

    /// <summary>
    ///     The Wave 0 slices holding the shared contracts in parallel: each contract file is packed greedily by
    ///     line cost into at most <paramref name="workers"/> slices, named <c>w0-contracts</c> when there is one
    ///     slice and <c>w0-contracts-1</c> upward otherwise.
    /// </summary>
    /// <param name="shared">The shared contract paths, sorted.</param>
    /// <param name="workers">Maximum parallel slices.</param>
    /// <param name="nodes">The file nodes by path.</param>
    /// <returns>The Wave 0 slices.</returns>
    private static WorkerPartition[] ContractSlices(
        SortedSet<string> shared,
        int workers,
        Dictionary<string, FileNode> nodes)
    {
        var packed = BinPack([.. shared.Select(path => new[] { path })], workers, 0, nodes, new Dictionary<string, int>());
        if (packed.Length == 1)
            return [packed[0] with { Name = ContractsSliceName }];
        return [.. packed.Select((slice, index) => slice with { Name = $"w0-contracts-{index + 1}" })];
    }

    /// <summary>One worker slice owning exactly <paramref name="files"/>, sorted, with its projects, cost, and stable key.</summary>
    /// <param name="name">The slice name.</param>
    /// <param name="files">The owned files.</param>
    /// <param name="nodes">The file nodes by path.</param>
    /// <returns>The slice.</returns>
    private static WorkerPartition Slice(string name, IEnumerable<string> files, Dictionary<string, FileNode> nodes)
    {
        var owned = files.Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var projects = owned
            .Select(path => nodes[path].Project)
            .Where(project => !string.IsNullOrWhiteSpace(project))
            .Select(project => project!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(project => project, StringComparer.Ordinal)
            .ToArray();
        var cost = owned.Sum(path => CostOf(nodes[path]));
        return new WorkerPartition(name, projects, owned, [.. owned], cost, [], ComputeStableKey(owned));
    }

    /// <summary>
    ///     The critical-path length of every component in <paramref name="generations"/>: its own line cost plus
    ///     the longest critical path of the components that depend on it, so a component heading a long chain
    ///     schedules before a leaf of the same size.
    /// </summary>
    /// <param name="generations">The topological generations in order.</param>
    /// <param name="references">Active references by path.</param>
    /// <param name="nodes">The file nodes by path.</param>
    /// <returns>Critical-path lengths keyed by each component's first path.</returns>
    private static Dictionary<string, int> CriticalPaths(
        List<string[][]> generations,
        Dictionary<string, string[]> references,
        Dictionary<string, FileNode> nodes)
    {
        var componentOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var costOfComponent = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var generation in generations)
        {
            foreach (var component in generation)
            {
                costOfComponent[component[0]] = component.Sum(path => CostOf(nodes[path]));
                foreach (var path in component)
                    componentOf[path] = component[0];
            }
        }

        var dependents = costOfComponent.Keys.ToDictionary(key => key, _ => new HashSet<string>(), StringComparer.Ordinal);
        foreach (var generation in generations)
        {
            foreach (var component in generation)
            {
                foreach (var path in component)
                {
                    foreach (var dependency in references[path])
                    {
                        if (componentOf.TryGetValue(dependency, out var target) && target != component[0])
                            dependents[target].Add(component[0]);
                    }
                }
            }
        }

        var critical = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var wave = generations.Count - 1; wave >= 0; wave--)
        {
            foreach (var component in generations[wave])
            {
                var key = component[0];
                var downstream = dependents[key].Count == 0 ? 0 : dependents[key].Max(dependent => critical[dependent]);
                critical[key] = costOfComponent[key] + downstream;
            }
        }

        return critical;
    }

    /// <summary>
    ///     Critical-path list scheduling of one generation: components go by descending critical-path length,
    ///     then descending cost, then first path, each to the slice holding the least line cost so far (creating
    ///     a slice while fewer than <paramref name="workers"/> exist), so a component is never split across
    ///     slices and the longest chain starts first.
    /// </summary>
    /// <param name="components">The generation's components.</param>
    /// <param name="workers">Maximum parallel slices.</param>
    /// <param name="wave">The wave number a slice name carries.</param>
    /// <param name="nodes">The file nodes by path.</param>
    /// <param name="criticality">Critical-path lengths by component first path.</param>
    /// <returns>The slices in creation order.</returns>
    private static WorkerPartition[] BinPack(
        IReadOnlyList<string[]> components,
        int workers,
        int wave,
        Dictionary<string, FileNode> nodes,
        Dictionary<string, int> criticality)
    {
        var ordered = components
            .OrderByDescending(component => criticality.GetValueOrDefault(component[0]))
            .ThenByDescending(component => component.Sum(path => CostOf(nodes[path])))
            .ThenBy(component => component[0], StringComparer.Ordinal);
        var slices = new List<List<string>>();
        var sliceCosts = new List<int>();
        foreach (var component in ordered)
        {
            var candidates = slices.Count + (slices.Count < workers ? 1 : 0);
            var best = 0;
            for (var i = 1; i < candidates; i++)
            {
                var costHere = i < sliceCosts.Count ? sliceCosts[i] : 0;
                var costBest = best < sliceCosts.Count ? sliceCosts[best] : 0;
                var filesHere = i < slices.Count ? slices[i].Count : 0;
                var filesBest = best < slices.Count ? slices[best].Count : 0;
                if (costHere < costBest || (costHere == costBest && filesHere < filesBest))
                    best = i;
            }

            if (best == slices.Count)
            {
                slices.Add([]);
                sliceCosts.Add(0);
            }

            slices[best].AddRange(component);
            sliceCosts[best] += component.Sum(path => CostOf(nodes[path]));
        }

        return [.. slices.Select((sliceFiles, index) => Slice($"w{wave}-slice-{index + 1}", sliceFiles, nodes))];
    }

    /// <summary>
    ///     Fills in every slice's dependencies after all slices exist: the names of the slices owning the files
    ///     its owned files reference, ordered by wave then name. A reference to a file in the same slice is no
    ///     dependency, and a dependency always names an earlier wave because the generations respected it.
    /// </summary>
    /// <param name="waves">The waves in execution order; their slices are replaced with dependency-carrying copies.</param>
    /// <param name="references">Active references by path, after oversized-component cuts.</param>
    private static void AttachDependencies(List<PartitionWave> waves, Dictionary<string, string[]> references)
    {
        var ownerOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var waveOfSlice = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var wave in waves)
        {
            foreach (var slice in wave.Partitions)
            {
                waveOfSlice[slice.Name] = wave.Wave;
                foreach (var file in slice.Files)
                    ownerOf[file] = slice.Name;
            }
        }

        for (var i = 0; i < waves.Count; i++)
        {
            var wave = waves[i];
            var updated = new WorkerPartition[wave.Partitions.Length];
            for (var s = 0; s < wave.Partitions.Length; s++)
            {
                var slice = wave.Partitions[s];
                var dependencies = slice.Files
                    .SelectMany(file => references[file])
                    .Select(target => ownerOf[target])
                    .Where(owner => owner != slice.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(owner => waveOfSlice[owner])
                    .ThenBy(owner => owner, StringComparer.Ordinal)
                    .ToArray();
                updated[s] = slice with { Dependencies = dependencies };
            }

            waves[i] = wave with { Partitions = updated };
        }
    }

    /// <summary>
    ///     The topological generations of the remaining files: a generation holds every component whose remaining
    ///     dependencies all lie in earlier generations, so no two components of one generation depend on each other.
    /// </summary>
    /// <param name="remaining">The non-contract paths, sorted.</param>
    /// <param name="references">Active references by path.</param>
    /// <returns>The generations in execution order, each a set of components.</returns>
    private static List<string[][]> Generations(string[] remaining, Dictionary<string, string[]> references)
    {
        if (remaining.Length == 0)
            return [];

        var remainingSet = remaining.ToHashSet(StringComparer.Ordinal);
        var referencesOf = remaining.ToDictionary(
            path => path,
            path => references[path].Where(remainingSet.Contains).ToArray(),
            StringComparer.Ordinal);
        var referrersOf = remaining.ToDictionary(path => path, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var path in remaining)
            foreach (var dependency in referencesOf[path])
                referrersOf[dependency].Add(path);

        var components = Components(remaining, referencesOf, referrersOf);
        var componentOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < components.Count; i++)
            foreach (var path in components[i])
                componentOf[path] = i;

        var dependencies = components.Select(_ => new HashSet<int>()).ToArray();
        var dependents = components.Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < components.Count; i++)
        {
            foreach (var path in components[i])
            {
                foreach (var dependency in referencesOf[path])
                {
                    var target = componentOf[dependency];
                    if (target != i && dependencies[i].Add(target))
                        dependents[target].Add(i);
                }
            }
        }

        var pending = dependencies.Select(set => set.Count).ToArray();
        var ready = Enumerable.Range(0, components.Count)
            .Where(index => pending[index] == 0)
            .OrderBy(index => components[index][0], StringComparer.Ordinal)
            .ToList();
        var generations = new List<string[][]>();
        var placed = new bool[components.Count];
        while (ready.Count > 0)
        {
            generations.Add([.. ready.Select(index => components[index])]);
            var next = new List<int>();
            foreach (var index in ready)
            {
                placed[index] = true;
                foreach (var dependent in dependents[index])
                {
                    if (--pending[dependent] == 0)
                        next.Add(dependent);
                }
            }

            next.Sort((left, right) => StringComparer.Ordinal.Compare(components[left][0], components[right][0]));
            ready = next;
        }

        // A condensed graph is acyclic, so nothing is left; grouping any remainder keeps every file partitioned.
        var leftover = Enumerable.Range(0, components.Count).Where(index => !placed[index]).ToArray();
        if (leftover.Length > 0)
            generations.Add([.. leftover.Select(index => components[index])]);
        return generations;
    }

    /// <summary>
    ///     The strongly connected components of the graph, each sorted, ordered by first path. Kosaraju's two
    ///     passes run on explicit stacks, so a dependency chain longer than the call stack still partitions.
    /// </summary>
    /// <param name="paths">Every path in the graph.</param>
    /// <param name="references">References by path.</param>
    /// <param name="referrers">Referrers by path.</param>
    /// <returns>The components.</returns>
    private static List<string[]> Components(
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, string[]> references,
        Dictionary<string, List<string>> referrers)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var finished = new List<string>(paths.Count);
        foreach (var start in paths)
        {
            if (visited.Contains(start))
                continue;
            var stack = new Stack<(string Path, bool Expanded)>([(start, false)]);
            while (stack.Count > 0)
            {
                var (path, expanded) = stack.Pop();
                if (expanded)
                {
                    finished.Add(path);
                    continue;
                }

                if (!visited.Add(path))
                    continue;
                stack.Push((path, true));
                foreach (var dependency in references[path])
                    stack.Push((dependency, false));
            }
        }

        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var components = new List<string[]>();
        for (var i = finished.Count - 1; i >= 0; i--)
        {
            var root = finished[i];
            if (assigned.Contains(root))
                continue;
            var component = new List<string>();
            var stack = new Stack<string>([root]);
            assigned.Add(root);
            while (stack.Count > 0)
            {
                var path = stack.Pop();
                component.Add(path);
                foreach (var referrer in referrers[path])
                {
                    if (assigned.Add(referrer))
                        stack.Push(referrer);
                }
            }

            component.Sort(StringComparer.Ordinal);
            components.Add([.. component]);
        }

        components.Sort((left, right) => StringComparer.Ordinal.Compare(left[0], right[0]));
        return components;
    }

    /// <summary>
    ///     Partitions the C# files of <paramref name="generation"/> that the scope names, or every C# file when
    ///     the scope is empty. The type-and-file graph comes from the warm workspace in the generation: each file
    ///     contributes the files whose declared types its semantic model resolves, with a syntax name pass for a
    ///     file whose project yields no semantic reference (those edges are the syntax-only ones). When a
    ///     frontend backend is given and the graph holds frontend roots, the backend's cached scan runs in
    ///     parallel and its resolved relative imports union into the same graph. A scope naming no file is
    ///     refused instead of silently partitioning nothing. The generation is read only; nothing is written.
    /// </summary>
    /// <param name="generation">The pinned generation whose source solution and project graph are partitioned.</param>
    /// <param name="scopedPaths">Files, directories, or glob patterns to partition, or null or empty for the full repository.</param>
    /// <param name="workers">Maximum parallel worker slices per wave (1 to 64).</param>
    /// <param name="cancellationToken">Cancels the semantic walk.</param>
    /// <param name="frontend">The optional frontend backend whose scan unions frontend import edges.</param>
    /// <returns>The waves, slices, and the sessions and guards lines for the scoped files.</returns>
    /// <exception cref="ArgumentException">A named scope matches no file.</exception>
    public static async Task<PartitionPlan> BuildAsync(
        Generation generation,
        IReadOnlyList<string>? scopedPaths,
        int workers,
        CancellationToken cancellationToken,
        IFrontendBackend? frontend = null)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var graph = generation.Graph;
        var all = graph.Projects
            .SelectMany(project => project.Sources)
            .Where(path => path.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .OrderBy(path => path.Relative, StringComparer.Ordinal)
            .ToArray();
        var scoped = ScopedFiles(all, scopedPaths);
        var nodesTask = FileNodesAsync(generation.SourceCurrent, scoped, graph, cancellationToken);
        var frontendTask = frontend is null || graph.FrontendRoots.Count == 0
            ? null
            : ScopedFrontendNodesAsync(frontend, generation, scopedPaths, cancellationToken);
        var nodes = await nodesTask.ConfigureAwait(false);
        if (frontendTask is not null)
        {
            var frontendNodes = await frontendTask.ConfigureAwait(false);
            nodes = UnionNodes(nodes, frontendNodes);
        }

        return Build(nodes, workers);
    }

    /// <summary>The files of <paramref name="all"/> the scopes name, refusing a scope that names nothing.</summary>
    /// <param name="all">Every candidate file, sorted.</param>
    /// <param name="scopedPaths">Files, directories, or glob patterns to keep, or null or empty for all.</param>
    /// <returns>The scoped files.</returns>
    /// <exception cref="ArgumentException">A named scope matches no file.</exception>
    internal static RepoPath[] ScopedFiles(IReadOnlyList<RepoPath> all, IReadOnlyList<string>? scopedPaths)
    {
        if (scopedPaths is null || scopedPaths.Count == 0)
            return [.. all];
        var scoped = new List<RepoPath>();
        foreach (var spec in scopedPaths)
        {
            var matches = all.Where(path => MatchesScope(path, spec)).ToArray();
            if (matches.Length == 0)
                throw new ArgumentException($"scope '{spec}' matches no files in this repository", nameof(scopedPaths));
            scoped.AddRange(matches);
        }

        return [.. scoped.Distinct().OrderBy(path => path.Relative, StringComparer.Ordinal)];
    }

    /// <summary>
    ///     True when <paramref name="spec"/> names <paramref name="file"/>: as its repository-relative file or
    ///     directory, as a glob over repository-relative paths, or as an absolute file or directory path.
    /// </summary>
    /// <param name="file">The candidate file.</param>
    /// <param name="spec">The path specification as named.</param>
    /// <returns>True when the specification covers the file.</returns>
    internal static bool MatchesScope(RepoPath file, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return false;
        var text = spec.Trim().Replace('\\', '/');
        if (text is "." or "./")
            return true;
        var rooted = text.StartsWith('/') || (text.Length > 1 && char.IsLetter(text[0]) && text[1] == ':');
        if (rooted)
        {
            var wanted = text.TrimEnd('/');
            return PathRules.SamePath(file.Absolute, wanted)
                   || PathRules.UnderRoot(wanted, file.Absolute) is not null;
        }

        return PathPattern.Matches(text.TrimEnd('/'), file.Relative);
    }

    /// <summary>
    ///     Frontend file nodes for <paramref name="files"/> from the warm backend's cached scan: each scanned file
    ///     with its package as project, its line count, its contract flag, and its relative imports resolved
    ///     against <paramref name="files"/>.
    /// </summary>
    /// <param name="frontend">The frontend backend.</param>
    /// <param name="root">The repository root.</param>
    /// <param name="graph">The project graph whose frontend roots own the files.</param>
    /// <param name="files">The frontend files to scan, in any order.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>One node per scanned frontend file.</returns>
    internal static async Task<IReadOnlyList<FileNode>> FrontendNodesAsync(
        IFrontendBackend frontend,
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<RepoPath> files,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frontend);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
            return [];
        var scans = await frontend.ScanFilesAsync(root, graph, files, cancellationToken).ConfigureAwait(false);
        var byRelative = files.ToDictionary(file => file.Relative, StringComparer.Ordinal);
        var nodes = new List<FileNode>();
        foreach (var scan in scans)
        {
            var relative = NormalizePath(scan.Path);
            var edges = new HashSet<string>(StringComparer.Ordinal);
            foreach (var import in scan.Imports)
            {
                foreach (var resolved in ResolveImport(relative, import))
                {
                    if (byRelative.ContainsKey(resolved) && resolved != relative)
                        edges.Add(resolved);
                }
            }

            var owner = graph.FrontendRoots
                .Where(package => relative.StartsWith(package.RootDirectory.Relative.TrimEnd('/') + "/", StringComparison.Ordinal))
                .OrderByDescending(package => package.RootDirectory.Relative.Length)
                .FirstOrDefault();
            nodes.Add(new FileNode(
                relative,
                owner?.Name,
                scan.DeclaresContract,
                [.. edges.OrderBy(edge => edge, StringComparer.Ordinal)],
                scan.LineCount));
        }

        return nodes;
    }

    /// <summary>
    ///     Frontend file nodes for the scoped frontend sources under the graph's frontend roots, discovered on
    ///     disk. A discovery or scan failure answers no frontend nodes instead of failing the partition: the
    ///     C# graph still partitions honestly on its own.
    /// </summary>
    /// <param name="frontend">The frontend backend.</param>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="scopedPaths">Files, directories, or glob patterns to keep, or null or empty for the full repository.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>One node per scanned frontend file, or empty when discovery or the scan fails.</returns>
    private static async Task<IReadOnlyList<FileNode>> ScopedFrontendNodesAsync(
        IFrontendBackend frontend,
        Generation generation,
        IReadOnlyList<string>? scopedPaths,
        CancellationToken cancellationToken)
    {
        try
        {
            var root = generation.Graph.Projects.Count > 0
                ? generation.Graph.Projects[0].Path.Root
                : generation.Changed.Count > 0 ? generation.Changed[0].Root : null;
            if (root is null)
                return [];
            var files = new List<RepoPath>();
            foreach (var package in generation.Graph.FrontendRoots)
            {
                foreach (var file in Directory.EnumerateFiles(package.RootDirectory.Absolute, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsFrontendSource(file))
                        continue;
                    var path = root.PathOf(file);
                    if (MatchesAnyScope(path, scopedPaths))
                        files.Add(path);
                }
            }

            return await FrontendNodesAsync(frontend, root, generation.Graph, files, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>True when <paramref name="path"/> names a frontend source file the scan reads.</summary>
    /// <param name="path">The absolute or relative path.</param>
    /// <returns>True for a TypeScript, JavaScript, or Svelte source extension outside dependency folders.</returns>
    private static bool IsFrontendSource(string path)
    {
        var normalized = NormalizePath(path);
        if (normalized.Contains("/node_modules/", StringComparison.Ordinal))
            return false;
        string[] extensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte"];
        return extensions.Any(ext => normalized.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when no scope is named or <paramref name="path"/> matches a named scope.</summary>
    /// <param name="path">The candidate file.</param>
    /// <param name="scopedPaths">The named scopes, or null or empty for all.</param>
    /// <returns>True when the path is in scope.</returns>
    private static bool MatchesAnyScope(RepoPath path, IReadOnlyList<string>? scopedPaths) =>
        scopedPaths is null || scopedPaths.Count == 0 || scopedPaths.Any(spec => MatchesScope(path, spec));

    /// <summary>
    ///     The scoped paths a relative import in <paramref name="fromRelative"/> can name: the joined path and
    ///     the same path with each frontend extension and as a folder index file.
    /// </summary>
    /// <param name="fromRelative">The importing file's repository-relative path.</param>
    /// <param name="import">The import specifier as written.</param>
    /// <returns>The candidate repository-relative paths.</returns>
    private static IEnumerable<string> ResolveImport(string fromRelative, string import)
    {
        if (!import.StartsWith("./", StringComparison.Ordinal) && !import.StartsWith("../", StringComparison.Ordinal))
            yield break;
        var directory = fromRelative.Contains('/')
            ? fromRelative[..fromRelative.LastIndexOf('/')]
            : "";
        var joined = NormalizeRelative(directory.Length == 0 ? import : directory + "/" + import);
        if (joined is null)
            yield break;
        yield return joined;
        string[] extensions = [".ts", ".tsx", ".js", ".jsx", ".svelte", ".mts", ".mjs"];
        foreach (var ext in extensions)
            yield return joined + ext;
        foreach (var ext in extensions)
            yield return joined + "/index" + ext;
    }

    /// <summary>The repository-relative form of <paramref name="path"/> with <c>.</c> and <c>..</c> segments folded, or null when it escapes the root.</summary>
    /// <param name="path">The joined relative path.</param>
    /// <returns>The folded path, or null.</returns>
    private static string? NormalizeRelative(string path)
    {
        var segments = new List<string>();
        foreach (var segment in path.Replace('\\', '/').Split('/'))
        {
            if (segment is "" or ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments.Count == 0 ? null : string.Join("/", segments);
    }

    /// <summary>Two node lists merged by path: references union, the larger line count wins, contract flags combine.</summary>
    /// <param name="first">The first list.</param>
    /// <param name="second">The second list.</param>
    /// <returns>The merged nodes ordered by path.</returns>
    private static IReadOnlyList<FileNode> UnionNodes(IReadOnlyList<FileNode> first, IReadOnlyList<FileNode> second)
    {
        var merged = new Dictionary<string, FileNode>(StringComparer.Ordinal);
        foreach (var node in first.Concat(second))
        {
            var path = NormalizePath(node.Path);
            if (!merged.TryGetValue(path, out var existing))
            {
                merged[path] = node with { Path = path };
                continue;
            }

            merged[path] = existing with
            {
                Project = existing.Project ?? node.Project,
                DeclaresContract = existing.DeclaresContract || node.DeclaresContract,
                References = [.. existing.References.Concat(node.References).Distinct(StringComparer.Ordinal)],
                Lines = Math.Max(existing.Lines, node.Lines),
                SyntaxOnlyReferences = [.. existing.SyntaxOnlyReferences.Concat(node.SyntaxOnlyReferences).Distinct(StringComparer.Ordinal)],
            };
        }

        return [.. merged.Values.OrderBy(node => node.Path, StringComparer.Ordinal)];
    }

    /// <summary>
    ///     The graph nodes of <paramref name="files"/> from <paramref name="solution"/>: each file with its owning
    ///     project, its contract flag, its line count, and the scoped files it references a declared type from.
    ///     References a semantic model resolves are full edges; references only a syntax name pass finds are also
    ///     listed as syntax-only, the weakest edges when a component must split.
    /// </summary>
    /// <param name="solution">The source solution whose documents are walked.</param>
    /// <param name="files">The scoped files to describe, in any order.</param>
    /// <param name="graph">The project graph that owns the files.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>One node per scoped file, ordered by repository-relative path.</returns>
    internal static async Task<IReadOnlyList<FileNode>> FileNodesAsync(
        Solution solution,
        IReadOnlyList<RepoPath> files,
        RepoGraph graph,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(graph);
        var scoped = files.Distinct().OrderBy(path => path.Relative, StringComparer.Ordinal).ToArray();
        if (scoped.Length == 0)
            return [];
        var scopedSet = scoped.ToHashSet();
        var byAbsolute = new Dictionary<string, RepoPath>(PathRules.FileSystemComparer);
        foreach (var file in scoped)
            byAbsolute[file.Absolute] = file;

        var documentOf = new Dictionary<RepoPath, Document>();
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not { } filePath || !byAbsolute.TryGetValue(filePath, out var owned))
                    continue;
                documentOf.TryAdd(owned, document);
            }
        }

        var roots = new Dictionary<RepoPath, SyntaxNode?>();
        var linesOf = new Dictionary<RepoPath, int>();
        foreach (var file in scoped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SyntaxTree? tree = null;
            if (documentOf.TryGetValue(file, out var document))
                tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null && File.Exists(file.Absolute))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(file.Absolute, cancellationToken).ConfigureAwait(false);
                    tree = CSharpSyntaxTree.ParseText(SourceText.From(text), path: file.Absolute, cancellationToken: cancellationToken);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    tree = null;
                }
            }

            roots[file] = tree?.GetRoot(cancellationToken);
            linesOf[file] = LineCountOf(tree?.GetText(cancellationToken));
        }

        var simpleToFiles = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var qualifiedToFiles = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var declaredByFile = new Dictionary<RepoPath, HashSet<string>>();
        var contractByFile = new Dictionary<RepoPath, bool>();
        foreach (var file in scoped)
        {
            var declared = new HashSet<string>(StringComparer.Ordinal);
            var contract = false;
            if (roots[file] is { } root)
            {
                foreach (var declaration in DeclarationsOf(root))
                {
                    var name = NameOf(declaration);
                    declared.Add(name);
                    AddTo(simpleToFiles, name, file.Relative);
                    AddTo(qualifiedToFiles, QualifiedNameOf(declaration), file.Relative);
                    contract = contract || IsContractType(declaration);
                }
            }

            declaredByFile[file] = declared;
            contractByFile[file] = contract;
        }

        var nodes = new List<FileNode>(scoped.Length);
        foreach (var file in scoped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edges = new HashSet<string>(StringComparer.Ordinal);
            var syntaxOnlyEdges = new HashSet<string>(StringComparer.Ordinal);
            if (roots[file] is { } root)
            {
                var syntax = SyntaxEdges(root, file, declaredByFile[file], simpleToFiles, qualifiedToFiles);
                HashSet<string> semantic = [];
                if (documentOf.TryGetValue(file, out var document))
                    semantic = await SemanticEdgesAsync(document, root, byAbsolute, scopedSet, cancellationToken).ConfigureAwait(false);
                edges = semantic.Count > 0 ? semantic : syntax;
                syntaxOnlyEdges = edges.Where(edge => !semantic.Contains(edge)).ToHashSet(StringComparer.Ordinal);
                edges.Remove(file.Relative);
                syntaxOnlyEdges.Remove(file.Relative);
            }

            var owner = graph.OwnersOf(file)
                .OrderBy(project => project.Path.Relative, StringComparer.Ordinal)
                .FirstOrDefault();
            var projectName = owner?.Name ?? documentOf.GetValueOrDefault(file)?.Project.Name;
            nodes.Add(new FileNode(
                file.Relative,
                projectName,
                contractByFile[file],
                [.. edges.OrderBy(edge => edge, StringComparer.Ordinal)],
                linesOf[file],
                [.. syntaxOnlyEdges.OrderBy(edge => edge, StringComparer.Ordinal)]));
        }

        return nodes;
    }

    /// <summary>Every type, enum, and delegate declaration in <paramref name="root"/>.</summary>
    /// <param name="root">The syntax root of one file.</param>
    /// <returns>The declaration nodes.</returns>
    private static IEnumerable<SyntaxNode> DeclarationsOf(SyntaxNode root) =>
        root.DescendantNodes()
            .OfType<TypeDeclarationSyntax>()
            .Concat<SyntaxNode>(root.DescendantNodes().OfType<EnumDeclarationSyntax>())
            .Concat(root.DescendantNodes().OfType<DelegateDeclarationSyntax>());

    /// <summary>The declared name of a type, enum, or delegate <paramref name="declaration"/>.</summary>
    /// <param name="declaration">The declaration node.</param>
    /// <returns>The identifier text, or an empty string for any other node.</returns>
    private static string NameOf(SyntaxNode declaration) => declaration switch
    {
        TypeDeclarationSyntax type => type.Identifier.Text,
        EnumDeclarationSyntax type => type.Identifier.Text,
        DelegateDeclarationSyntax type => type.Identifier.Text,
        _ => "",
    };

    /// <summary>
    ///     True when <paramref name="declaration"/> declares a contract type: an interface, a record, a type whose
    ///     name ends in <c>Dto</c> or <c>DTO</c>, or an abstract class another file can build on.
    /// </summary>
    /// <param name="declaration">The declaration as a syntax node.</param>
    /// <returns>True when the declaration is a contract type.</returns>
    private static bool IsContractType(SyntaxNode declaration) => declaration switch
    {
        InterfaceDeclarationSyntax => true,
        RecordDeclarationSyntax => true,
        ClassDeclarationSyntax type => type.Modifiers.Any(SyntaxKind.AbstractKeyword) || IsDtoName(type.Identifier.Text),
        TypeDeclarationSyntax type => IsDtoName(type.Identifier.Text),
        EnumDeclarationSyntax type => IsDtoName(type.Identifier.Text),
        DelegateDeclarationSyntax type => IsDtoName(type.Identifier.Text),
        _ => false,
    };

    /// <summary>True when a type name spells a data transfer object by its <c>Dto</c> or <c>DTO</c> suffix.</summary>
    /// <param name="name">The declared type name.</param>
    /// <returns>True for a DTO-named type.</returns>
    private static bool IsDtoName(string name) =>
        name.EndsWith("Dto", StringComparison.Ordinal) || name.EndsWith("DTO", StringComparison.Ordinal);

    /// <summary>The namespace-qualified name of a declaration: its enclosing namespaces and types, then its name.</summary>
    /// <param name="declaration">The declaration node inside its syntax tree.</param>
    /// <returns>The qualified name with forward dots and no spaces.</returns>
    private static string QualifiedNameOf(SyntaxNode declaration)
    {
        var parts = new List<string>();
        foreach (var ancestor in declaration.Ancestors().Reverse())
        {
            switch (ancestor)
            {
                case BaseNamespaceDeclarationSyntax namespaceDeclaration:
                    parts.Add(WithoutSpaces(namespaceDeclaration.Name.ToString()));
                    break;
                case TypeDeclarationSyntax type:
                    parts.Add(type.Identifier.Text);
                    break;
            }
        }

        parts.Add(NameOf(declaration));
        return string.Join(".", parts.Where(part => part.Length > 0));
    }

    /// <summary>Adds <paramref name="relative"/> to the file set <paramref name="map"/> holds for <paramref name="name"/>.</summary>
    /// <param name="map">The name-to-files map being built.</param>
    /// <param name="name">The simple or qualified type name.</param>
    /// <param name="relative">The declaring file path.</param>
    private static void AddTo(Dictionary<string, SortedSet<string>> map, string name, string relative)
    {
        if (name.Length == 0)
            return;
        if (!map.TryGetValue(name, out var files))
            map[name] = files = new SortedSet<string>(StringComparer.Ordinal);
        files.Add(relative);
    }

    /// <summary>
    ///     The files whose declared symbols the semantic model of <paramref name="document"/> resolves from
    ///     <paramref name="root"/>: every identifier whose symbol is declared in a scoped source file names that file.
    /// </summary>
    /// <param name="document">The document whose model binds the identifiers.</param>
    /// <param name="root">The syntax root of the same document.</param>
    /// <param name="byAbsolute">Scoped files by absolute path.</param>
    /// <param name="scoped">The scoped files whose paths an edge may name.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>The scoped files this file references, by repository-relative path.</returns>
    private static async Task<HashSet<string>> SemanticEdgesAsync(
        Document document,
        SyntaxNode root,
        Dictionary<string, RepoPath> byAbsolute,
        HashSet<RepoPath> scoped,
        CancellationToken cancellationToken)
    {
        var edges = new HashSet<string>(StringComparer.Ordinal);
        SemanticModel? model;
        try
        {
            model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return edges;
        }

        if (model is null)
            return edges;
        foreach (var node in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ISymbol? symbol;
            try
            {
                symbol = model.GetSymbolInfo(node, cancellationToken).Symbol;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                continue;
            }

            if (symbol is null or INamespaceSymbol)
                continue;
            foreach (var location in symbol.Locations)
            {
                if (!location.IsInSource || location.SourceTree?.FilePath is not { } filePath)
                    continue;
                if (byAbsolute.TryGetValue(filePath, out var declaring) && scoped.Contains(declaring))
                    edges.Add(declaring.Relative);
            }
        }

        return edges;
    }

    /// <summary>
    ///     The files a syntax name pass couples <paramref name="root"/> to: identifiers naming a declared type are
    ///     matched by qualified name where the reference spells one, and by simple name otherwise. Identifiers the
    ///     file itself declares never couple it to another file by that name.
    /// </summary>
    /// <param name="root">The syntax root to read names from.</param>
    /// <param name="self">The file the root belongs to.</param>
    /// <param name="declaredHere">The simple type names the file itself declares.</param>
    /// <param name="simpleToFiles">Simple type names to their declaring files.</param>
    /// <param name="qualifiedToFiles">Qualified type names to their declaring files.</param>
    /// <returns>The scoped files this file references, by repository-relative path.</returns>
    private static HashSet<string> SyntaxEdges(
        SyntaxNode root,
        RepoPath self,
        HashSet<string> declaredHere,
        Dictionary<string, SortedSet<string>> simpleToFiles,
        Dictionary<string, SortedSet<string>> qualifiedToFiles)
    {
        var edges = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var name = node.Identifier.Text;
            if (declaredHere.Contains(name))
                continue;
            SortedSet<string>? targets = null;
            var qualified = QualifiedReferenceOf(node);
            if (qualified is not null && qualifiedToFiles.TryGetValue(qualified, out var byQualified))
                targets = byQualified;
            else if (simpleToFiles.TryGetValue(name, out var bySimple))
                targets = bySimple;
            if (targets is null)
                continue;
            foreach (var target in targets)
            {
                if (target != self.Relative)
                    edges.Add(target);
            }
        }

        return edges;
    }

    /// <summary>The dotted text of the outermost qualified name holding <paramref name="node"/>, without spaces, or null.</summary>
    /// <param name="node">An identifier inside a possibly qualified name.</param>
    /// <returns>The qualified reference text, or null when the identifier is unqualified.</returns>
    private static string? QualifiedReferenceOf(IdentifierNameSyntax node)
    {
        QualifiedNameSyntax? outermost = null;
        foreach (var ancestor in node.Ancestors().OfType<QualifiedNameSyntax>())
            outermost = ancestor;
        return outermost is null
            ? null
            : WithoutSpaces(outermost.ToString());
    }

    /// <summary>The text with every whitespace character removed, so a qualified name compares as written.</summary>
    /// <param name="text">The text to compact.</param>
    /// <returns>The text without whitespace.</returns>
    private static string WithoutSpaces(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)));
}
