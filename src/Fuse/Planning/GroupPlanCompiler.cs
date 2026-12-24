using Fuse.Identity;
using Fuse.Planning.Model;
namespace Fuse.Planning;

/// <summary>
///     Compiles grouped plans (<c>fuse plan compile --granularity project|folder</c>) directly from scoped file
///     paths and project membership, without the Roslyn semantic graph pass <see cref="PlanCompiler.Compile"/>
///     runs: a project slice owns every scoped file under its project directory, and a folder slice owns one
///     feature-folder group of a project (or a balanced packing of several groups when a project has more
///     groups than workers). Wave numbers come purely from project-to-project reference depth among the scoped
///     projects, so independent projects all land in Wave 0 and a compile over tens of thousands of files stays
///     a path walk. Generated files are filtered out of scope unless <c>includeGenerated</c> keeps them.
/// </summary>
internal static class GroupPlanCompiler
{
    private static readonly string[] GeneratedSuffixes =
        [".generated.cs", ".g.i.cs", ".g.cs", ".generated.ts", ".Designer.cs"];

    /// <summary>
    ///     True when <paramref name="path"/> names a generated file by suffix: <c>.generated.cs</c>, <c>.g.cs</c>,
    ///     <c>.g.i.cs</c>, <c>.generated.ts</c>, or <c>.Designer.cs</c>, compared ignoring case on the file name.
    /// </summary>
    /// <param name="path">The repository-relative path.</param>
    /// <returns>True for a generated file.</returns>
    public static bool IsGeneratedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        return GeneratedSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     One evaluated project as grouping needs it: its display name, the directory that holds its project
    ///     file, the project file path itself, and the project file paths it references.
    /// </summary>
    /// <param name="Name">The project name slices carry.</param>
    /// <param name="Directory">The repository-relative directory holding the project file, empty for the repository root.</param>
    /// <param name="ProjectPath">The repository-relative project file path.</param>
    /// <param name="References">The project file paths this project references.</param>
    internal sealed record ProjectInfo(
        string Name,
        string Directory,
        string ProjectPath,
        IReadOnlyList<string>? References = null)
    {
        /// <summary>The project file paths this project references.</summary>
        public IReadOnlyList<string> References { get; init; } = References ?? [];
    }

    /// <summary>
    ///     Compiles <paramref name="scopedFiles"/> at project granularity: one slice per project holding every
    ///     scoped file under the project directory (the project file included); files no project directory
    ///     holds group by their top directory segment. A project's wave is its reference depth among the scoped
    ///     projects, and each slice depends on the slices of the projects it references.
    /// </summary>
    /// <param name="scopedFiles">Every scoped repository-relative file.</param>
    /// <param name="projects">The evaluated projects, or null for no projects.</param>
    /// <param name="baseHeadOid">The HEAD commit the plan is based at.</param>
    /// <param name="workers">The plan's target concurrency (1 to <see cref="PlanLimits.MaxWorkers"/>).</param>
    /// <param name="planId">The plan identifier, or null to derive one.</param>
    /// <param name="authoredSpecHash">Optional hash of an authored specification the plan was compiled from.</param>
    /// <param name="includeGenerated">True to keep generated files in scope; false filters them out.</param>
    /// <returns>The compiled plan.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Workers outside the decided bound.</exception>
    /// <exception cref="InvalidOperationException">The plan exceeds a decided bound or a slice cannot be compressed.</exception>
    public static CompiledPlan CompileProject(
        IReadOnlyList<string> scopedFiles,
        IReadOnlyList<ProjectInfo>? projects,
        string baseHeadOid,
        int workers,
        string? planId = null,
        string? authoredSpecHash = null,
        bool includeGenerated = false)
    {
        var prepared = Prepare(scopedFiles, projects, includeGenerated, workers);
        var units = GroupUnits(prepared);
        var waves = ComputeWaves(units);
        var drafts = units
            .Select(unit => new SliceDraft(unit.Files, unit.Wave(waves), unit.Name, unit.Key, unit.Dependencies))
            .ToArray();
        return Build(drafts, prepared.Scoped, baseHeadOid, workers, planId, authoredSpecHash);
    }

    /// <summary>
    ///     Compiles <paramref name="scopedFiles"/> at folder granularity: within each project, files group by
    ///     their top one or two folder segments below the project directory (root files, the project file
    ///     included, form the root group). A project with at most <paramref name="workers"/> groups gets one
    ///     slice per group; a larger project packs its groups by file count into <paramref name="workers"/>
    ///     balanced slices. Waves and dependencies follow project reference depth as in
    ///     <see cref="CompileProject"/>, and a slice depends on every slice of each project it references.
    /// </summary>
    /// <param name="scopedFiles">Every scoped repository-relative file.</param>
    /// <param name="projects">The evaluated projects, or null for no projects.</param>
    /// <param name="baseHeadOid">The HEAD commit the plan is based at.</param>
    /// <param name="workers">Maximum parallel slices one project packs into per wave (1 to <see cref="PlanLimits.MaxWorkers"/>).</param>
    /// <param name="planId">The plan identifier, or null to derive one.</param>
    /// <param name="authoredSpecHash">Optional hash of an authored specification the plan was compiled from.</param>
    /// <param name="includeGenerated">True to keep generated files in scope; false filters them out.</param>
    /// <returns>The compiled plan.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Workers outside the decided bound.</exception>
    /// <exception cref="InvalidOperationException">The plan exceeds a decided bound or a slice cannot be compressed.</exception>
    public static CompiledPlan CompileFolder(
        IReadOnlyList<string> scopedFiles,
        IReadOnlyList<ProjectInfo>? projects,
        string baseHeadOid,
        int workers,
        string? planId = null,
        string? authoredSpecHash = null,
        bool includeGenerated = false)
    {
        var prepared = Prepare(scopedFiles, projects, includeGenerated, workers);
        var units = GroupUnits(prepared);
        var waves = ComputeWaves(units);
        var drafts = new List<SliceDraft>();
        foreach (var unit in units)
        {
            var groups = FolderGroups(unit);
            var wave = unit.Wave(waves);
            if (groups.Length <= workers)
            {
                foreach (var group in groups)
                    drafts.Add(new SliceDraft(group.Files, wave, unit.Name, unit.Key, unit.Dependencies));
            }
            else
            {
                var bins = new List<string>[workers];
                var loads = new int[workers];
                for (var i = 0; i < workers; i++)
                    bins[i] = [];
                foreach (var group in groups.OrderByDescending(g => g.Files.Length).ThenBy(g => g.Key, StringComparer.Ordinal))
                {
                    var bin = 0;
                    for (var i = 1; i < workers; i++)
                    {
                        if (loads[i] < loads[bin])
                            bin = i;
                    }

                    bins[bin].AddRange(group.Files);
                    loads[bin] += group.Files.Length;
                }

                foreach (var bin in bins)
                {
                    if (bin.Count > 0)
                        drafts.Add(new SliceDraft(SortFiles(bin), wave, unit.Name, unit.Key, unit.Dependencies));
                }
            }
        }

        return Build([.. drafts], prepared.Scoped, baseHeadOid, workers, planId, authoredSpecHash);
    }

    /// <summary>Normalizes scope and projects, filters generated files, and checks the worker bound.</summary>
    /// <param name="scopedFiles">Every scoped repository-relative file.</param>
    /// <param name="projects">The evaluated projects, or null.</param>
    /// <param name="includeGenerated">True to keep generated files.</param>
    /// <param name="workers">The worker bound to check.</param>
    /// <returns>The normalized filtered scope and the projects by project file path.</returns>
    private static (string[] Scoped, Dictionary<string, ProjectInfo> Projects) Prepare(
        IReadOnlyList<string> scopedFiles,
        IReadOnlyList<ProjectInfo>? projects,
        bool includeGenerated,
        int workers)
    {
        ArgumentNullException.ThrowIfNull(scopedFiles);
        if (workers < 1 || workers > PlanLimits.MaxWorkers)
            throw new ArgumentOutOfRangeException(nameof(workers), workers, $"workers must be between 1 and {PlanLimits.MaxWorkers}");
        string[] scoped =
        [
            .. scopedFiles
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(WavePartitioner.NormalizePath)
                .Where(path => includeGenerated || !IsGeneratedPath(path))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(path => path, StringComparer.Ordinal),
        ];
        var byPath = new Dictionary<string, ProjectInfo>(StringComparer.Ordinal);
        if (projects is not null)
        {
            foreach (var project in projects)
            {
                if (project is null || string.IsNullOrWhiteSpace(project.ProjectPath))
                    continue;
                var path = WavePartitioner.NormalizePath(project.ProjectPath);
                if (!byPath.ContainsKey(path))
                    byPath[path] = project with { Directory = NormalizeDirectory(project.Directory), ProjectPath = path };
            }
        }

        return (scoped, byPath);
    }

    /// <summary>Groups the prepared scope into project units plus orphan units by top directory segment.</summary>
    /// <param name="prepared">The prepared scope and projects.</param>
    /// <returns>The units in deterministic key order.</returns>
    private static Unit[] GroupUnits((string[] Scoped, Dictionary<string, ProjectInfo> Projects) prepared)
    {
        var (scoped, projects) = prepared;
        var ordered = projects.Values
            .OrderByDescending(project => project.Directory.Length)
            .ThenBy(project => project.ProjectPath, StringComparer.Ordinal)
            .ToArray();
        var groups = new Dictionary<string, Unit>(StringComparer.Ordinal);
        var keysByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in scoped)
        {
            var project = ordered.FirstOrDefault(candidate => Holds(candidate.Directory, file));
            string key;
            Unit unit;
            if (project is not null)
            {
                key = project.ProjectPath;
                keysByPath[file] = key;
                if (!groups.TryGetValue(key, out var existing))
                    groups[key] = unit = new Unit(key, DisplayName(project), project.Directory, project.ProjectPath);
                else
                    unit = existing;
            }
            else
            {
                var top = TopDirectory(file);
                key = "orphan:" + top;
                keysByPath[file] = key;
                if (!groups.TryGetValue(key, out var existing))
                    groups[key] = unit = new Unit(key, null, top, null);
                else
                    unit = existing;
            }

            unit.Files.Add(file);
        }

        var units = groups.Values.OrderBy(unit => unit.Key, StringComparer.Ordinal).ToArray();
        var keys = groups.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var unit in units)
        {
            unit.Files.Sort(StringComparer.Ordinal);
            if (unit.ProjectPath is null)
            {
                unit.Dependencies = [];
                continue;
            }

            var info = projects[unit.ProjectPath];
            unit.Dependencies =
            [
                .. info.References
                    .Where(reference => !string.IsNullOrWhiteSpace(reference))
                    .Select(WavePartitioner.NormalizePath)
                    .Where(reference => keys.Contains(reference) && reference != unit.Key)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(reference => reference, StringComparer.Ordinal),
            ];
        }

        return units;
    }

    /// <summary>The wave of every unit: reference depth among the units, cycles broken deterministically.</summary>
    /// <param name="units">The grouped units.</param>
    /// <returns>The wave by unit key.</returns>
    private static Dictionary<string, int> ComputeWaves(IReadOnlyList<Unit> units)
    {
        var waves = new Dictionary<string, int>(StringComparer.Ordinal);
        var remaining = new HashSet<string>(units.Select(unit => unit.Key), StringComparer.Ordinal);
        var byKey = units.ToDictionary(unit => unit.Key, StringComparer.Ordinal);
        while (remaining.Count > 0)
        {
            var ready = remaining
                .Where(key => byKey[key].Dependencies.All(waves.ContainsKey))
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToArray();
            if (ready.Length == 0)
            {
                // A reference cycle among scoped projects: the smallest key takes the next wave and its
                // same-wave dependencies are dropped when slice dependencies are built.
                var key = remaining.OrderBy(k => k, StringComparer.Ordinal).First();
                waves[key] = waves.Count == 0 ? 0 : waves.Values.Max() + 1;
                remaining.Remove(key);
                continue;
            }

            foreach (var key in ready)
            {
                var deps = byKey[key].Dependencies;
                waves[key] = deps.Length == 0 ? 0 : 1 + deps.Max(dep => waves[dep]);
                remaining.Remove(key);
            }
        }

        return waves;
    }

    /// <summary>The folder groups of one unit: files by their top one or two segments below the unit directory.</summary>
    /// <param name="unit">The unit to split.</param>
    /// <returns>The groups in key order.</returns>
    private static FolderGroup[] FolderGroups(Unit unit)
    {
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in unit.Files)
        {
            var relative = unit.Directory.Length == 0
                ? file
                : file.StartsWith(unit.Directory + "/", StringComparison.Ordinal)
                    ? file[(unit.Directory.Length + 1)..]
                    : file;
            var key = FolderKey(relative);
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = [];
            list.Add(file);
        }

        return
        [
            .. groups
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new FolderGroup(group.Key, SortFiles(group.Value))),
        ];
    }

    /// <summary>The group key of <paramref name="relative"/>: empty at the unit root, else its first segment, or its first two when a third follows.</summary>
    /// <param name="relative">The path below the unit directory.</param>
    /// <returns>The group key.</returns>
    private static string FolderKey(string relative)
    {
        var first = relative.IndexOf('/');
        if (first < 0)
            return "";
        var second = relative.IndexOf('/', first + 1);
        return second < 0 ? relative[..first] : relative[..second];
    }

    /// <summary>Builds the compiled plan from slice drafts: ids per wave, dependencies on earlier waves only, compressed patterns.</summary>
    /// <param name="drafts">The slice drafts.</param>
    /// <param name="scoped">The normalized, filtered scoped files.</param>
    /// <param name="baseHeadOid">The HEAD commit the plan is based at.</param>
    /// <param name="workers">The plan's target concurrency.</param>
    /// <param name="planId">The plan identifier, or null to derive one.</param>
    /// <param name="authoredSpecHash">Optional hash of an authored specification the plan was compiled from.</param>
    /// <returns>The compiled plan.</returns>
    private static CompiledPlan Build(
        SliceDraft[] drafts,
        string[] scoped,
        string baseHeadOid,
        int workers,
        string? planId,
        string? authoredSpecHash)
    {
        if (drafts.Length > PlanCompiler.MaxSlicesPerPlan)
            throw new InvalidOperationException($"the plan has {drafts.Length} slices, more than the decided maximum of {PlanCompiler.MaxSlicesPerPlan}; narrow the scope");

        var ordered = drafts
            .OrderBy(draft => draft.Wave)
            .ThenBy(draft => draft.Files.Count > 0 ? draft.Files[0] : "", StringComparer.Ordinal)
            .ToArray();
        var ids = new string[ordered.Length];
        var waveById = new Dictionary<string, int>(StringComparer.Ordinal);
        var counters = new Dictionary<int, int>();
        for (var i = 0; i < ordered.Length; i++)
        {
            counters.TryGetValue(ordered[i].Wave, out var count);
            ids[i] = $"w{ordered[i].Wave}-s{count + 1}";
            counters[ordered[i].Wave] = count + 1;
            waveById[ids[i]] = ordered[i].Wave;
        }

        var idsByUnit = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 0; i < ordered.Length; i++)
        {
            var key = ordered[i].OwnKey;
            if (!idsByUnit.TryGetValue(key, out var list))
                idsByUnit[key] = list = [];
            list.Add(ids[i]);
        }

        var slices = new PlannedSlice[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            var draft = ordered[i];
            var dependencies = draft.DepKeys
                .SelectMany(key => idsByUnit.GetValueOrDefault(key) ?? [])
                .Where(id => waveById.TryGetValue(id, out var wave) && wave < draft.Wave)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => waveById[id])
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToArray();
            slices[i] = new PlannedSlice(
                ids[i],
                WavePartitioner.ComputeStableKey(draft.Files),
                draft.Wave,
                PlanCompiler.RoleFor(draft.Files),
                draft.Files.Count,
                dependencies,
                draft.Files,
                PatternCompressor.Compress(draft.Files, scoped),
                draft.ProjectName is null ? [] : [draft.ProjectName]);
        }

        var nodes = scoped
            .Select(file => new WavePartitioner.FileNode(file))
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
            []);
    }

    /// <summary>True when project directory <paramref name="directory"/> holds <paramref name="file"/>.</summary>
    /// <param name="directory">The normalized project directory, empty for the repository root.</param>
    /// <param name="file">The normalized file path.</param>
    /// <returns>True when the file sits under the directory.</returns>
    private static bool Holds(string directory, string file) =>
        directory.Length == 0
        || string.Equals(file, directory, StringComparison.Ordinal)
        || file.StartsWith(directory + "/", StringComparison.Ordinal);

    /// <summary>The top directory segment of <paramref name="file"/>, or empty for a root file.</summary>
    /// <param name="file">The normalized file path.</param>
    /// <returns>The top segment.</returns>
    private static string TopDirectory(string file)
    {
        var slash = file.IndexOf('/');
        return slash < 0 ? "" : file[..slash];
    }

    /// <summary>The display name of <paramref name="project"/>: its name, or the project file base name when blank.</summary>
    /// <param name="project">The project info.</param>
    /// <returns>The display name.</returns>
    private static string DisplayName(ProjectInfo project)
    {
        if (!string.IsNullOrWhiteSpace(project.Name))
            return project.Name;
        var path = project.ProjectPath;
        var name = path[(path.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    /// <summary>The normalized directory: forward slashes, no trailing slash.</summary>
    /// <param name="directory">The directory as given.</param>
    /// <returns>The normalized directory.</returns>
    private static string NormalizeDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return "";
        var normalized = WavePartitioner.NormalizePath(directory).TrimEnd('/');
        return normalized == "." ? "" : normalized;
    }

    /// <summary>The distinct files sorted ordinally.</summary>
    /// <param name="files">The files to sort.</param>
    /// <returns>The sorted distinct files.</returns>
    private static string[] SortFiles(IEnumerable<string> files) =>
        [.. files.Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal)];

    /// <summary>One unplanned slice while dependencies still name units.</summary>
    /// <param name="Files">The owned files, sorted.</param>
    /// <param name="Wave">The wave.</param>
    /// <param name="ProjectName">The owning project name, or null for an orphan group.</param>
    /// <param name="OwnKey">The key of the unit this draft belongs to.</param>
    /// <param name="DepKeys">The unit keys this draft depends on.</param>
    private sealed record SliceDraft(
        IReadOnlyList<string> Files,
        int Wave,
        string? ProjectName,
        string OwnKey,
        IReadOnlyList<string> DepKeys);

    /// <summary>One folder group inside a unit.</summary>
    /// <param name="Key">The group key.</param>
    /// <param name="Files">The owned files, sorted.</param>
    private sealed record FolderGroup(string Key, string[] Files);

    /// <summary>One project (or orphan top-directory) group of scoped files, keyed by project file path or an orphan marker.</summary>
    /// <param name="key">The unit key: the project file path, or an orphan marker.</param>
    /// <param name="projectName">The project name, or null for an orphan group.</param>
    /// <param name="directory">The directory files group under.</param>
    /// <param name="projectPath">The project file path, or null for an orphan group.</param>
    private sealed class Unit(string key, string? projectName, string directory, string? projectPath)
    {
        /// <summary>The unit key.</summary>
        public string Key { get; } = key;

        /// <summary>The project name, or null for an orphan group.</summary>
        public string? Name { get; } = projectName;

        /// <summary>The directory files group under.</summary>
        public string Directory { get; } = directory;

        /// <summary>The project file path, or null for an orphan group.</summary>
        public string? ProjectPath { get; } = projectPath;

        /// <summary>The grouped files.</summary>
        public List<string> Files { get; } = [];

        /// <summary>The unit keys this unit depends on.</summary>
        public string[] Dependencies { get; set; } = [];

        /// <summary>The wave of this unit in <paramref name="waves"/>.</summary>
        /// <param name="waves">The wave by unit key.</param>
        /// <returns>The wave.</returns>
        public int Wave(Dictionary<string, int> waves) => waves[Key];
    }
}
