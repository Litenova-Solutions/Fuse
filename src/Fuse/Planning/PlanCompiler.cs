using Fuse.Identity;
using Fuse.Planning.Model;
namespace Fuse.Planning;

/// <summary>
///     Compiles a <see cref="PartitionPlan"/> into the immutable <see cref="CompiledPlan"/> a swarm executes:
///     slices get stable ids, wave-ordered explicit dependencies, line costs, roles, and directory-compressed
///     ownership patterns; project and manifest files join Wave 0 so every slice builds on a landed manifest;
///     scoped files no slice owns are listed explicitly as unowned. An authored slice set compiles through the
///     same validation: disjoint ownership, dependencies only on earlier waves, and compressed patterns that
///     the glob overlap prover shows disjoint between slices.
/// </summary>
internal static class PlanCompiler
{
    /// <summary>The decided maximum number of slices one plan carries.</summary>
    internal const int MaxSlicesPerPlan = 512;

    /// <summary>Slice roles a compiled slice may carry.</summary>
    internal static readonly string[] Roles = ["contracts", "backend", "frontend", "mixed", "tests"];

    /// <summary>
    ///     Compiles <paramref name="files"/> at <paramref name="workers"/> parallel slices per wave into a plan
    ///     based at <paramref name="baseHeadOid"/>. <paramref name="scopedFiles"/> names every file in the scope:
    ///     manifest files among them join Wave 0 and files no slice owns come back as unowned. A null
    ///     <paramref name="planId"/> derives one from the tree hash.
    /// </summary>
    /// <param name="files">The graph files to partition.</param>
    /// <param name="scopedFiles">Every scoped repository-relative file, or null for exactly the graph files.</param>
    /// <param name="baseHeadOid">The HEAD commit the plan is based at.</param>
    /// <param name="workers">Maximum parallel slices per wave (1 to <see cref="PlanLimits.MaxWorkers"/>).</param>
    /// <param name="planId">The plan identifier, or null to derive one.</param>
    /// <param name="authoredSpecHash">Optional hash of an authored specification the plan was compiled from.</param>
    /// <returns>The compiled plan.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Workers outside the decided bound.</exception>
    /// <exception cref="InvalidOperationException">The plan exceeds a decided bound or a slice cannot be compressed.</exception>
    public static CompiledPlan Compile(
        IReadOnlyList<WavePartitioner.FileNode> files,
        IReadOnlyList<string>? scopedFiles,
        string baseHeadOid,
        int workers,
        string? planId = null,
        string? authoredSpecHash = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (workers < 1 || workers > PlanLimits.MaxWorkers)
            throw new ArgumentOutOfRangeException(nameof(workers), workers, $"workers must be between 1 and {PlanLimits.MaxWorkers}");
        var partition = WavePartitioner.BuildCore(files, workers);
        var scoped = scopedFiles is null
            ? [.. files.Select(file => WavePartitioner.NormalizePath(file.Path))]
            : NormalizeAll(scopedFiles);
        var nodePaths = files.Select(file => WavePartitioner.NormalizePath(file.Path)).ToHashSet(StringComparer.Ordinal);
        var manifests = scoped
            .Where(path => !nodePaths.Contains(path) && IsManifestFile(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var unowned = scoped
            .Where(path => !nodePaths.Contains(path) && !manifests.Contains(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var manifestSlices = BuildManifestSlices(manifests, scoped);

        var manifestProjects = manifestSlices
            .SelectMany(manifest => manifest.Projects)
            .ToHashSet(StringComparer.Ordinal);
        var waveShift = partition.Waves.Any(wave =>
            wave.Wave == 0 && wave.Partitions.Any(slice => slice.Projects.Any(manifestProjects.Contains)))
            ? 1
            : 0;

        var drafts = new List<SliceDraft>();
        foreach (var wave in partition.Waves)
        {
            foreach (var slice in wave.Partitions)
            {
                drafts.Add(new SliceDraft(
                    wave.Wave + waveShift,
                    wave.Role == PartitionWave.ContractsRole ? "contracts" : RoleFor(slice.Files),
                    slice.Files,
                    slice.Projects,
                    slice.Cost,
                    slice.Dependencies));
            }
        }

        var ordered = drafts
            .OrderBy(draft => draft.Wave)
            .ThenBy(draft => draft.OwnedFiles.Count > 0 ? draft.OwnedFiles[0] : "", StringComparer.Ordinal)
            .ToArray();
        var sliceIds = new string[ordered.Length];
        var waveById = manifestSlices.ToDictionary(slice => slice.SliceId, slice => slice.Wave, StringComparer.Ordinal);
        var counters = new Dictionary<int, int>();
        for (var i = 0; i < ordered.Length; i++)
        {
            counters.TryGetValue(ordered[i].Wave, out var count);
            sliceIds[i] = $"w{ordered[i].Wave}-s{count + 1}";
            counters[ordered[i].Wave] = count + 1;
            waveById[sliceIds[i]] = ordered[i].Wave;
        }

        var idByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var wave in partition.Waves)
        {
            foreach (var slice in wave.Partitions)
            {
                for (var i = 0; i < ordered.Length; i++)
                {
                    if (ordered[i].OwnedFiles.SequenceEqual(slice.Files, StringComparer.Ordinal))
                    {
                        idByName[slice.Name] = sliceIds[i];
                        break;
                    }
                }
            }
        }

        var slices = new PlannedSlice[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            var draft = ordered[i];
            var dependencies = draft.DependencyNames
                .Select(name => idByName[name])
                .Concat(manifestSlices
                    .Where(manifest => manifest.Projects.Intersect(draft.Projects, StringComparer.Ordinal).Any())
                    .Select(manifest => manifest.SliceId))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => waveById[id])
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToArray();
            slices[i] = new PlannedSlice(
                sliceIds[i],
                WavePartitioner.ComputeStableKey(draft.OwnedFiles),
                draft.Wave,
                draft.Role,
                draft.Cost,
                dependencies,
                draft.OwnedFiles,
                PatternCompressor.Compress(draft.OwnedFiles, scoped),
                draft.Projects);
        }

        var all = manifestSlices.Concat(slices)
            .OrderBy(slice => slice.Wave)
            .ThenBy(slice => slice.SliceId, StringComparer.Ordinal)
            .ToArray();
        if (all.Length > MaxSlicesPerPlan)
            throw new InvalidOperationException($"the plan has {all.Length} slices, more than the decided maximum of {MaxSlicesPerPlan}; narrow the scope");
        var treeHash = partition.TreeHash.Length > 0 ? partition.TreeHash : WavePartitioner.ComputeTreeHash(files);
        var resolvedPlanId = string.IsNullOrWhiteSpace(planId) ? $"plan-{treeHash[..12]}" : planId;
        return new CompiledPlan(
            resolvedPlanId,
            baseHeadOid ?? "",
            treeHash,
            authoredSpecHash,
            workers,
            all,
            partition.CutEdges,
            unowned);
    }

    /// <summary>
    ///     Compiles an authored slice set: caller-named slices with caller-named waves and dependencies, validated
    ///     for disjoint ownership, dependencies on earlier waves only, and pairwise disjoint compressed patterns.
    /// </summary>
    /// <param name="nodes">The graph files carrying line counts and projects for the authored files.</param>
    /// <param name="scopedFiles">Every scoped repository-relative file, or null for exactly the authored files.</param>
    /// <param name="authored">The authored slices in authored order.</param>
    /// <param name="baseHeadOid">The HEAD commit the plan is based at.</param>
    /// <param name="workers">The plan's target concurrency (1 to <see cref="PlanLimits.MaxWorkers"/>).</param>
    /// <param name="planId">The plan identifier, or null to derive one.</param>
    /// <param name="authoredSpecHash">Optional hash of the authored specification.</param>
    /// <param name="caseSensitive">True when the filesystem compares path spellings ordinally.</param>
    /// <returns>The compiled plan.</returns>
    /// <exception cref="ArgumentException">The authored set is invalid; the message names the defect.</exception>
    /// <exception cref="InvalidOperationException">The plan exceeds a decided bound.</exception>
    public static CompiledPlan CompileAuthored(
        IReadOnlyList<WavePartitioner.FileNode> nodes,
        IReadOnlyList<string>? scopedFiles,
        IReadOnlyList<AuthoredSlice> authored,
        string baseHeadOid,
        int workers,
        string? planId = null,
        string? authoredSpecHash = null,
        bool caseSensitive = true)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(authored);
        if (workers < 1 || workers > PlanLimits.MaxWorkers)
            throw new ArgumentOutOfRangeException(nameof(workers), workers, $"workers must be between 1 and {PlanLimits.MaxWorkers}");
        if (authored.Count == 0)
            throw new ArgumentException("an authored plan needs at least one slice", nameof(authored));
        if (authored.Count > MaxSlicesPerPlan)
            throw new InvalidOperationException($"the authored plan has {authored.Count} slices, more than the decided maximum of {MaxSlicesPerPlan}");

        var byId = new Dictionary<string, AuthoredSlice>(StringComparer.Ordinal);
        foreach (var slice in authored)
        {
            if (string.IsNullOrWhiteSpace(slice.SliceId))
                throw new ArgumentException("every authored slice needs a slice id", nameof(authored));
            if (slice.Wave < 0)
                throw new ArgumentException($"authored slice '{slice.SliceId}' has a negative wave", nameof(authored));
            if (!Roles.Contains(slice.Role, StringComparer.Ordinal))
                throw new ArgumentException($"authored slice '{slice.SliceId}' has role '{slice.Role}', which is not one of {string.Join(", ", Roles)}", nameof(authored));
            if (!byId.TryAdd(slice.SliceId, slice))
                throw new ArgumentException($"authored slice id '{slice.SliceId}' is named twice", nameof(authored));
        }

        var comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var ownedBy = new Dictionary<string, string>(comparer);
        foreach (var slice in authored)
        {
            if (slice.OwnedFiles.Count == 0)
                throw new ArgumentException($"authored slice '{slice.SliceId}' owns no files", nameof(authored));
            foreach (var file in slice.OwnedFiles.Select(WavePartitioner.NormalizePath))
            {
                if (ownedBy.TryGetValue(file, out var owner))
                    throw new ArgumentException($"file '{file}' is owned by both '{owner}' and '{slice.SliceId}'", nameof(authored));
                ownedBy[file] = slice.SliceId;
            }
        }

        foreach (var slice in authored)
        {
            foreach (var dependency in slice.Dependencies)
            {
                if (!byId.TryGetValue(dependency, out var upstream))
                    throw new ArgumentException($"authored slice '{slice.SliceId}' depends on '{dependency}', which is not an authored slice", nameof(authored));
                if (upstream.Wave >= slice.Wave)
                    throw new ArgumentException($"authored slice '{slice.SliceId}' in wave {slice.Wave} depends on '{dependency}' in wave {upstream.Wave}, which is not an earlier wave", nameof(authored));
            }
        }

        var nodeByPath = nodes.ToDictionary(
            node => WavePartitioner.NormalizePath(node.Path),
            StringComparer.Ordinal);
        var scoped = scopedFiles is null
            ? [.. authored.SelectMany(slice => slice.OwnedFiles).Select(WavePartitioner.NormalizePath)]
            : NormalizeAll(scopedFiles);
        var ordered = authored
            .OrderBy(slice => slice.Wave)
            .ThenBy(slice => slice.SliceId, StringComparer.Ordinal)
            .ToArray();
        var slices = ordered.Select(slice =>
        {
            var owned = slice.OwnedFiles.Select(WavePartitioner.NormalizePath)
                .Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            var projects = owned
                .Select(path => nodeByPath.GetValueOrDefault(path)?.Project)
                .Where(project => !string.IsNullOrWhiteSpace(project))
                .Select(project => project!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(project => project, StringComparer.Ordinal)
                .ToArray();
            var cost = owned.Sum(path => nodeByPath.TryGetValue(path, out var node) ? WavePartitioner.CostOf(node) : 1);
            return new PlannedSlice(
                slice.SliceId,
                WavePartitioner.ComputeStableKey(owned),
                slice.Wave,
                slice.Role,
                cost,
                [.. slice.Dependencies],
                owned,
                PatternCompressor.Compress(owned, scoped),
                projects);
        }).ToArray();

        for (var i = 0; i < slices.Length; i++)
        {
            for (var j = i + 1; j < slices.Length; j++)
            {
                var overlap = GlobOverlapProver.FindOverlap(
                    slices[i].CompressedPatterns, slices[j].CompressedPatterns, caseSensitive);
                if (overlap is { } pair)
                    throw new ArgumentException($"authored slices '{slices[i].SliceId}' and '{slices[j].SliceId}' overlap on patterns '{pair.First}' and '{pair.Second}'", nameof(authored));
            }
        }

        var unowned = scoped
            .Where(path => !ownedBy.ContainsKey(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var treeHash = WavePartitioner.ComputeTreeHash(nodes);
        var resolvedPlanId = string.IsNullOrWhiteSpace(planId) ? $"plan-{treeHash[..12]}" : planId;
        return new CompiledPlan(
            resolvedPlanId,
            baseHeadOid ?? "",
            treeHash,
            authoredSpecHash,
            workers,
            slices,
            [],
            unowned);
    }

    /// <summary>
    ///     True when <paramref name="path"/> names a project or manifest file that foundations depend on: a
    ///     solution or project file, a package manifest or lockfile, a build props or targets file, or a
    ///     TypeScript configuration.
    /// </summary>
    /// <param name="path">The repository-relative path.</param>
    /// <returns>True for a manifest file.</returns>
    internal static bool IsManifestFile(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (name is "package.json" or "package-lock.json" or "pnpm-lock.yaml" or "yarn.lock" or "bun.lockb"
            or "global.json" or "Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props")
            return true;
        if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            return true;
        return name.StartsWith("tsconfig", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal);
    }

    /// <summary>
    ///     The role of an ordinary slice from its files: <c>tests</c> when every file reads as a test file,
    ///     <c>frontend</c> when every file is a frontend source, <c>mixed</c> when both kinds appear, otherwise
    ///     <c>backend</c>.
    /// </summary>
    /// <param name="ownedFiles">The slice's owned files.</param>
    /// <returns>The role word.</returns>
    internal static string RoleFor(IReadOnlyList<string> ownedFiles)
    {
        string[] frontendExtensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte"];
        bool IsFrontend(string path) => frontendExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        bool IsTest(string path)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            return name.Contains("Test", StringComparison.OrdinalIgnoreCase)
                   || path.Contains("/tests/", StringComparison.OrdinalIgnoreCase);
        }

        if (ownedFiles.Count > 0 && ownedFiles.All(IsTest))
            return "tests";
        var frontend = ownedFiles.Count(path => IsFrontend(path));
        if (frontend == ownedFiles.Count && ownedFiles.Count > 0)
            return "frontend";
        return frontend > 0 ? "mixed" : "backend";
    }

    /// <summary>
    ///     One authored slice as the plan compiler takes it: a caller-named slice with its wave, role, owned
    ///     files, and upstream slice ids.
    /// </summary>
    /// <param name="SliceId">The slice identifier dependencies name.</param>
    /// <param name="Wave">The zero-based wave.</param>
    /// <param name="Role">The slice role, one of <see cref="Roles"/>.</param>
    /// <param name="OwnedFiles">Exact repository-relative paths the slice owns.</param>
    /// <param name="Dependencies">Upstream slice ids in earlier waves.</param>
    internal sealed record AuthoredSlice(
        string SliceId,
        int Wave,
        string Role,
        IReadOnlyList<string> OwnedFiles,
        IReadOnlyList<string>? Dependencies = null)
    {
        /// <summary>Upstream slice ids.</summary>
        public IReadOnlyList<string> Dependencies { get; init; } = Dependencies ?? [];
    }

    /// <summary>The Wave 0 planned slices for <paramref name="manifests"/>: one per directory holding manifest files.</summary>
    /// <param name="manifests">The manifest paths in scope outside the graph, sorted.</param>
    /// <param name="scoped">Every scoped file, for pattern compression.</param>
    /// <returns>The Wave 0 manifest slices.</returns>
    private static PlannedSlice[] BuildManifestSlices(string[] manifests, string[] scoped)
    {
        var groups = manifests
            .GroupBy(path => path.Contains('/') ? path[..path.LastIndexOf('/')] : "")
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToArray();
        var result = new PlannedSlice[groups.Length];
        for (var i = 0; i < groups.Length; i++)
        {
            var files = groups[i].OrderBy(path => path, StringComparer.Ordinal).ToArray();
            var projects = files
                .Select(ProjectOfManifest)
                .Where(project => project.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(project => project, StringComparer.Ordinal)
                .ToArray();
            result[i] = new PlannedSlice(
                $"w0-m{i + 1}",
                WavePartitioner.ComputeStableKey(files),
                0,
                "contracts",
                files.Length,
                [],
                files,
                PatternCompressor.Compress(files, scoped),
                projects);
        }

        return result;
    }

    /// <summary>The project a manifest file names: a <c>.csproj</c> base name, or a package directory name.</summary>
    /// <param name="path">The manifest path.</param>
    /// <returns>The project name, or empty when the manifest names none.</returns>
    private static string ProjectOfManifest(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return name[..^".csproj".Length];
        if (name is "package.json" or "package-lock.json" or "pnpm-lock.yaml" or "yarn.lock" or "bun.lockb")
        {
            var slash = path.LastIndexOf('/');
            if (slash <= 0)
                return "";
            var before = path.LastIndexOf('/', slash - 1);
            return path[(before + 1)..slash];
        }

        return "";
    }

    /// <summary>The distinct normalized forms of <paramref name="paths"/> sorted ordinally.</summary>
    /// <param name="paths">Repository-relative paths as given.</param>
    /// <returns>The normalized sorted paths.</returns>
    private static string[] NormalizeAll(IEnumerable<string> paths) =>
        [.. paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(WavePartitioner.NormalizePath)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)];

    /// <summary>One unplanned slice while dependencies still name partition slices.</summary>
    /// <param name="Wave">The wave.</param>
    /// <param name="Role">The role.</param>
    /// <param name="OwnedFiles">The owned files.</param>
    /// <param name="Projects">The projects represented.</param>
    /// <param name="Cost">The line cost.</param>
    /// <param name="DependencyNames">The upstream partition slice names.</param>
    private sealed record SliceDraft(
        int Wave,
        string Role,
        IReadOnlyList<string> OwnedFiles,
        IReadOnlyList<string> Projects,
        int Cost,
        IReadOnlyList<string> DependencyNames);
}
