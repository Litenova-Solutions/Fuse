using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Blueprints.Projects;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Extracts <see cref="CompilationBlueprint"/> snapshots in the engine process with a short-lived
///     <see cref="MSBuildWorkspace"/>, disposed before the blueprint is captured from its solution snapshot, so only
///     MSBuild's static caches and loaded assemblies stay resident.
/// </summary>
internal static class BlueprintEvaluator
{
    /// <summary>
    ///     One extraction lock per shared state directory. Concurrent extractions for the same cache would run
    ///     duplicate MSBuild sessions over the same projects and contend on MSBuild's in-process state, so each
    ///     extraction waits here and re-reads the cache after it acquires the lock, extracting only what is still
    ///     missing instead of repeating the extraction it waited for. One entry per directory seen, never removed.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _extractionLocks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Test seam: when set, called with each project's absolute path before it opens during an extraction. A
    ///     non-null return is thrown and classified exactly as if <c>OpenProjectAsync</c> had thrown it, so tests
    ///     fail one extraction transiently without waiting for a real BuildHost timeout. Tests key it on their own
    ///     repository's paths and reset it afterwards, because other tests extract in the same process.
    /// </summary>
    internal static Func<string, Exception?>? TestOpenFault { get; set; }

    // Global properties for the ephemeral extraction workspace. MSBuildWorkspace runs a CoreCompile execution
    // pass for the compiler command-line arguments, and MsCoverageReferencedPathMaps (Microsoft.CodeCoverage)
    // writes .msCoverageSourceRootsMapping_* into bin/ from it unless DisableMsCoverageReferencedPathMaps is set.
    private static readonly Dictionary<string, string> DesignTimeProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DesignTimeBuild"] = "true",
        ["BuildingProject"] = "false",
        ["SkipCompilerExecution"] = "true",
        ["ProvideCommandLineArgs"] = "true",
        ["DisableMsCoverageReferencedPathMaps"] = "true",
    };

    /// <summary>
    ///     Returns a valid <see cref="CompilationBlueprint"/> covering <paramref name="projects"/> and their closures
    ///     from the shared cache when available, or extracts missing projects ephemerally and updates the cache.
    /// </summary>
    public static async Task<ExtractionOutcome> EnsureProjectsAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyCollection<ProjectNode> projects,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var closure = ExpandClosure(graph, projects);
        var inputs = CompilationBlueprint.ComputeInputs(root, graph);
        if (TryReadValid(root, inputs) is { } hit && EntriesValidate(root, graph, hit, closure, inputs?.InputHashes))
            return new ExtractionOutcome(hit, new Dictionary<RepoPath, string>());

        var extraction = _extractionLocks.GetOrAdd(root.SharedStateDirectory, _ => new SemaphoreSlim(1, 1));
        await extraction.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // An extraction that ran while this call waited may have covered the closure already.
            var cached = TryReadValid(root, inputs);
            if (cached is not null && EntriesValidate(root, graph, cached, closure, inputs?.InputHashes))
                return new ExtractionOutcome(cached, new Dictionary<RepoPath, string>());

            // Only evaluate projects whose per-project blueprint entry no longer validates: the entry under
            // the current whole-graph key when there is one, otherwise the newest stored blueprint as the
            // salvage base, whose still-valid entries are kept and merged under the new key.
            var salvage = cached ?? CompilationBlueprint.TryReadLatest(root.SharedStateDirectory);
            var toExtract = MissingOrStaleProjects(root, graph, salvage, closure, inputs?.InputHashes);
            var unrestored = toExtract.Where(p => !File.Exists(p.AssetsFile.Absolute)).Select(p => p.Path.Relative).Distinct(StringComparer.Ordinal).ToList();
            if (unrestored.Count > 0)
                throw RestoreNeeded(unrestored);

            var started = Environment.TickCount64;
            var outcome = await ExtractAsync(root, graph, toExtract, salvage, inputs, cancellationToken).ConfigureAwait(false);
            outcome = await RetryTransientAsync(root, graph, toExtract, outcome, inputs, log, cancellationToken).ConfigureAwait(false);
            if (outcome.Blueprint is not null && outcome.Failures.Count == 0 && outcome.TransientFailure is null && outcome.MissingVariantPaths is not { Count: > 0 } && inputs is not null)
                outcome.Blueprint.TryWrite(CompilationBlueprint.FileFor(root.SharedStateDirectory, outcome.Blueprint.Key));
            log($"blueprint evaluated {toExtract.Count} project(s) in {Environment.TickCount64 - started} ms ({outcome.Failures.Count} failed)");
            return outcome;
        }
        finally
        {
            extraction.Release();
        }
    }

    /// <summary>
    ///     Extracts again the projects a transient host failure kept out of <paramref name="outcome"/>, once, with a
    ///     fresh workspace and so a fresh BuildHost. A transient report with every project captured anyway clears
    ///     without extracting again. The retry merges into the first attempt's blueprint; a transient failure the
    ///     retry also hits stays on the outcome for the caller to answer without recording.
    /// </summary>
    private static async Task<ExtractionOutcome> RetryTransientAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> attempted,
        ExtractionOutcome outcome,
        (string Key, Dictionary<string, string> InputHashes)? inputs,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var missingVariants = outcome.MissingVariantPaths is { } missing ? new HashSet<RepoPath>(missing) : [];
        if (outcome.TransientFailure is null && missingVariants.Count == 0)
            return outcome;
        // A project whose one target framework was captured counts as captured only for that variant: a
        // variant the extraction opened but did not capture retries the whole project, so the retry can
        // capture the rest alongside the one it has.
        var captured = outcome.Blueprint?.Projects.Select(p => p.Identity.ProjectPath).ToHashSet(StringComparer.Ordinal) ?? [];
        var retry = attempted.Where(p => (!captured.Contains(p.Path.Relative) || missingVariants.Contains(p.Path)) && !outcome.Failures.ContainsKey(p.Path)).ToList();
        if (retry.Count == 0)
            return outcome with { TransientFailure = null };
        cancellationToken.ThrowIfCancellationRequested();
        log($"blueprint extraction hit a transient failure, retrying {retry.Count} project(s): {FirstLine(outcome.TransientFailure ?? "a variant was not captured")}");
        var second = await ExtractAsync(root, graph, retry, outcome.Blueprint, inputs, cancellationToken).ConfigureAwait(false);
        var failures = new Dictionary<RepoPath, string>(outcome.Failures);
        foreach (var (failedPath, reason) in second.Failures)
            failures[failedPath] = reason;
        return new ExtractionOutcome(second.Blueprint ?? outcome.Blueprint, failures, second.TransientFailure, second.MissingVariantPaths);
    }

    /// <summary>Returns the shared cache's blueprint when its key and input hashes match <paramref name="inputs"/>, or null.</summary>
    private static CompilationBlueprint? TryReadValid(
        RepoRoot root,
        (string Key, Dictionary<string, string> InputHashes)? inputs)
    {
        if (inputs is not var (key, inputHashes))
            return null;
        var candidate = CompilationBlueprint.TryReadFile(CompilationBlueprint.FileFor(root.SharedStateDirectory, key));
        return candidate is not null && candidate.MatchesInputs(key, inputHashes) ? candidate : null;
    }

    /// <summary>
    ///     Returns a <see cref="CompilationBlueprint"/> covering <paramref name="projects"/> and their closures when
    ///     its compiler inputs still match this worktree's: the blueprint stored under the exact whole-graph key when
    ///     every project file of the repository is unchanged, otherwise the newest shared blueprint that still covers
    ///     and validates the closure alone. Null when neither serves the closure, so an entry a project file edit made
    ///     stale is never served.
    /// </summary>
    public static CompilationBlueprint? TryFindReusableBlueprint(RepoRoot root, RepoGraph graph, IReadOnlyCollection<ProjectNode> projects)
    {
        if (CompilationBlueprint.TryLoad(root, graph) is not { } exact)
            return TryFindPartialReusableBlueprint(root, graph, projects);
        var closure = ExpandClosure(graph, projects);
        var inputs = CompilationBlueprint.ComputeInputs(root, graph);
        return inputs is not null && EntriesValidate(root, graph, exact, closure, inputs.Value.InputHashes) ? exact : null;
    }

    /// <summary>
    ///     Returns the newest shared blueprint under <paramref name="root"/>'s state directory when its entries cover
    ///     <paramref name="projects"/> and their closures and still validate, whatever whole-graph key it was stored
    ///     under, or null. Only the closure's entries decide: a project file edited outside it, or an unrelated
    ///     project not restored in this worktree, changes no compiler input of the closure and so does not stop the
    ///     salvage.
    /// </summary>
    public static CompilationBlueprint? TryFindPartialReusableBlueprint(RepoRoot root, RepoGraph graph, IReadOnlyCollection<ProjectNode> projects)
    {
        if (CompilationBlueprint.TryReadLatest(root.SharedStateDirectory) is not { } latest)
            return null;
        var closure = ExpandClosure(graph, projects);
        if (CompilationBlueprint.ComputeInputs(root, graph) is not var (_, inputHashes))
            return null;
        return EntriesValidate(root, graph, latest, closure, inputHashes) ? latest : null;
    }

    /// <summary>
    ///     Extracts compiler inputs using a short-lived <see cref="MSBuildWorkspace"/> and immediately disposes it
    ///     before returning. Never retained in memory.
    /// </summary>
    internal static Task<ExtractionOutcome> ExtractAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CompilationBlueprint? existing,
        CancellationToken cancellationToken) =>
        ExtractAsync(root, graph, projects, existing, inputs: null, cancellationToken);

    /// <summary>
    ///     Extracts <paramref name="projects"/> ephemerally, taking the whole-graph <paramref name="inputs"/>
    ///     the caller already computed instead of computing them a second time here.
    /// </summary>
    internal static Task<ExtractionOutcome> ExtractAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CompilationBlueprint? existing,
        (string Key, Dictionary<string, string> InputHashes)? inputs,
        CancellationToken cancellationToken)
    {
        EnsureMsBuildRegistered();
        return OpenAndExtractAsync(root, graph, projects, existing, inputs, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureMsBuildRegistered() => MsBuildSetup.EnsureRegistered();

    /// <summary>
    ///     From this many projects in one extraction, bounded parallel workspaces run instead of one workspace
    ///     opening them in turn: each worker opens a disjoint share in its own workspace, which is the strategy
    ///     the cold-start spike (<see cref="MeasureExtractionStrategiesAsync"/>) adopts for large closures,
    ///     because one shared workspace makes every open wait behind the MSBuild evaluation before it while
    ///     independent workspaces evaluate their shares at once. Below it, one workspace opens all, the winner
    ///     for small closures, where a second workspace would only repay its own creation.
    /// </summary>
    private const int ParallelExtractionProjectThreshold = 8;

    /// <summary>How many workspaces a parallel extraction runs at most: bounded at 4, scaled by processor count.</summary>
    private static int ParallelExtractionWorkers(int projects) =>
        Math.Min(projects, Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

    /// <summary>One workspace extraction before merging: its captured projects and hashes, its failures, and its transient host failure.</summary>
    private sealed class WorkspaceExtraction
    {
        public List<CompilationBlueprint.BlueprintProject> Projects { get; } = [];
        public Dictionary<string, string> AssetsHashes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> KnownSources { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RepoPath> ExpectedVariantPaths { get; } = new(StringComparer.Ordinal);
        public Dictionary<RepoPath, string> Failures { get; } = [];
        public string? TransientFailure { get; set; }
    }

    private static WorkspaceExtraction MergeExtractions(IReadOnlyList<WorkspaceExtraction> parts)
    {
        var merged = new WorkspaceExtraction { TransientFailure = parts.Select(part => part.TransientFailure).FirstOrDefault(failure => failure is not null) };
        // A project another worker opened as a reference is captured there too, so each variant is kept once,
        // preferring a capture that names its target framework over one that only inferred it from a name.
        var keptVariants = new HashSet<string>(StringComparer.Ordinal);
        var keptByPath = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            foreach (var project in part.Projects)
            {
                var variant = CompilationBlueprint.VariantKey(project.Identity.ProjectPath, project.Identity.TargetFramework);
                if (keptByPath.TryGetValue(project.Identity.ProjectPath, out var at)
                    && merged.Projects[at].Identity.TargetFramework is null
                    && project.Identity.TargetFramework is not null)
                {
                    keptVariants.Remove(CompilationBlueprint.VariantKey(merged.Projects[at].Identity.ProjectPath, merged.Projects[at].Identity.TargetFramework));
                    merged.Projects[at] = project;
                    keptVariants.Add(variant);
                    continue;
                }

                if (keptVariants.Add(variant))
                {
                    keptByPath[project.Identity.ProjectPath] = merged.Projects.Count;
                    merged.Projects.Add(project);
                }
            }
            foreach (var (path, hash) in part.AssetsHashes)
                merged.AssetsHashes[path] = hash;
            foreach (var (key, sources) in part.KnownSources)
                merged.KnownSources[key] = sources;
            foreach (var (key, path) in part.ExpectedVariantPaths)
                merged.ExpectedVariantPaths[key] = path;
            foreach (var (path, reason) in part.Failures)
                merged.Failures.TryAdd(path, reason);
        }

        return merged;
    }

    private static List<IReadOnlyList<ProjectNode>> Partition(IReadOnlyList<ProjectNode> projects, int workers)
    {
        var parts = new List<ProjectNode>[workers];
        for (var i = 0; i < workers; i++)
            parts[i] = [];
        for (var i = 0; i < projects.Count; i++)
            parts[i % workers].Add(projects[i]);
        return [.. parts.Where(part => part.Count > 0)];
    }

    /// <summary>
    ///     Extracts <paramref name="projects"/> with the adopted strategy: sequential opens in one workspace for
    ///     a small set, bounded parallel workspaces (2 to 4) for a large one. The whole-graph inputs are computed
    ///     once here when the caller did not hand them in, and merged into <paramref name="existing"/> under the
    ///     current key, keeping every still-valid entry of a salvage base.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ExtractionOutcome> OpenAndExtractAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CompilationBlueprint? existing,
        (string Key, Dictionary<string, string> InputHashes)? inputs,
        CancellationToken cancellationToken)
    {
        var computed = inputs ?? CompilationBlueprint.ComputeInputs(root, graph);
        WorkspaceExtraction extracted;
        if (projects.Count >= ParallelExtractionProjectThreshold)
        {
            var partitions = Partition(projects, ParallelExtractionWorkers(projects.Count));
            var parts = await Task.WhenAll(partitions.Select(part => ExtractInWorkspaceAsync(root, graph, part, cancellationToken, projects))).ConfigureAwait(false);
            extracted = MergeExtractions(parts);
        }
        else
        {
            extracted = await ExtractInWorkspaceAsync(root, graph, projects, cancellationToken).ConfigureAwait(false);
        }

        var blueprintProjects = extracted.Projects;
        var capturedVariants = new HashSet<string>(blueprintProjects.Select(p => CompilationBlueprint.VariantKey(p.Identity.ProjectPath, p.Identity.TargetFramework)), StringComparer.Ordinal);
        var missingVariantPaths = new HashSet<RepoPath>(extracted.ExpectedVariantPaths
            .Where(kv => !capturedVariants.Contains(kv.Key))
            .Select(kv => kv.Value));

        var key = computed?.Key ?? existing?.Key ?? Guid.NewGuid().ToString("N");
        var inputHashes = computed?.InputHashes ?? existing?.InputHashes ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var entryHashes = EntryHashesOf(root, graph, blueprintProjects, inputHashes);
        var blueprint = existing is not null
            ? existing.Merge(root.Path, inputHashes, extracted.AssetsHashes, blueprintProjects, extracted.KnownSources, key, entryHashes)
            : new CompilationBlueprint(CompilationBlueprint.FormatVersion, CompilationBlueprint.CurrentBuild, key, root.Path, inputHashes, extracted.AssetsHashes, blueprintProjects, extracted.KnownSources, entryHashes);

        return new ExtractionOutcome(blueprint, extracted.Failures, extracted.TransientFailure, missingVariantPaths);
    }

    /// <summary>The per-project entry hash of each captured variant, from the whole-graph input hashes already computed.</summary>
    private static Dictionary<string, string> EntryHashesOf(RepoRoot root, RepoGraph graph, IReadOnlyList<CompilationBlueprint.BlueprintProject> captured, IReadOnlyDictionary<string, string>? inputs)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var blueprintProject in captured)
        {
            if (graph.Find(root.PathOf(blueprintProject.Identity.ProjectPath)) is { } node)
                hashes[CompilationBlueprint.VariantKey(blueprintProject.Identity.ProjectPath, blueprintProject.Identity.TargetFramework)] =
                    CompilationBlueprint.EntryHash(root, graph, node, blueprintProject.Identity.TargetFramework, inputs);
        }

        return hashes;
    }

    /// <summary>
    ///     Opens <paramref name="toOpen"/> in one ephemeral <see cref="MSBuildWorkspace"/> and captures every
    ///     project variant the workspace holds, attributing each failure to the project that was opening when
    ///     it struck. The workspace is disposed before the captures are read, so only MSBuild's static caches
    ///     stay resident.
    /// </summary>
    private static async Task<WorkspaceExtraction> ExtractInWorkspaceAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> toOpen,
        CancellationToken cancellationToken,
        IReadOnlyList<ProjectNode>? extractionSet = null)
    {
        var extracted = new WorkspaceExtraction();
        var extractionPaths = extractionSet is null ? null : new HashSet<RepoPath>(extractionSet.Select(node => node.Path));
        var failures = new ConcurrentDictionary<RepoPath, string>();
        string? transientFailure = null;
        RepoPath? currentProject = null;

        Solution? extractedSolution;
        using (var workspace = MSBuildWorkspace.Create(DesignTimeProperties))
        {
            workspace.LoadMetadataForReferencedProjects = false;
            workspace.SkipUnrecognizedProjects = true;
            workspace.RegisterWorkspaceFailedHandler(e =>
            {
                if (e.Diagnostic.Kind != WorkspaceDiagnosticKind.Failure)
                    return;
                if (LoadFailure.IsWarning(e.Diagnostic.Message))
                    return;
                if (IsTransient(e.Diagnostic.Message))
                {
                    Interlocked.CompareExchange(ref transientFailure, e.Diagnostic.Message, null);
                    return;
                }

                var matched = graph.Projects.FirstOrDefault(p => e.Diagnostic.Message.Contains(p.Path.Absolute, StringComparison.OrdinalIgnoreCase))?.Path
                    ?? currentProject;
                if (matched is { } failed)
                    failures.TryAdd(failed, e.Diagnostic.Message);
            });

            foreach (var project in toOpen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (workspace.CurrentSolution.Projects.Any(p => project.Path.Matches(p.FilePath)))
                    continue;
                currentProject = project.Path;
                try
                {
                    if (TestOpenFault?.Invoke(project.Path.Absolute) is { } fault)
                        throw fault;
                    await workspace.OpenProjectAsync(project.Path.Absolute, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException or TimeoutException)
                {
                    if (e is TimeoutException || e is IOException || IsTransient(e.Message))
                        Interlocked.CompareExchange(ref transientFailure, e.Message, null);
                    else
                        failures.TryAdd(project.Path, e.Message);
                }
            }

            extractedSolution = workspace.CurrentSolution;
        }

        foreach (var (path, reason) in failures)
            extracted.Failures[path] = reason;
        extracted.TransientFailure = transientFailure;
        foreach (var roslynProject in extractedSolution.Projects)
        {
            if (roslynProject.FilePath is null)
                continue;
            var node = graph.Find(root.PathOf(roslynProject.FilePath));
            var bp = await CaptureProjectAsync(root, extractedSolution, roslynProject, node, cancellationToken, extractionPaths).ConfigureAwait(false);
            var variantKey = CompilationBlueprint.VariantKey(
                CompilationBlueprint.StorePath(root, roslynProject.FilePath),
                bp?.Identity.TargetFramework ?? InferTargetFrameworkFromName(roslynProject.Name));
            extracted.ExpectedVariantPaths[variantKey] = node?.Path ?? root.PathOf(CompilationBlueprint.ResolvePath(root, CompilationBlueprint.StorePath(root, roslynProject.FilePath)));
            if (bp is not null)
                extracted.Projects.Add(bp);
            if (node is null)
                continue;
            if (File.Exists(node.AssetsFile.Absolute) && CompilationBlueprint.HashAssets(root, node.AssetsFile.Absolute) is { } hash)
                extracted.AssetsHashes[node.AssetsFile.Relative] = hash;
            extracted.KnownSources[variantKey] = [.. node.Sources.Select(s => s.Relative).Order(StringComparer.Ordinal)];
        }

        return extracted;
    }

    /// <summary>One measured extraction strategy of the cold-start spike: its name, its wall time, the variants it captured, filtered to the measured closure, and the failure it attributed to each project that failed.</summary>
    internal sealed record SpikeMeasurement(string Strategy, long ElapsedMs, IReadOnlyList<string> CapturedVariants, IReadOnlyDictionary<RepoPath, string> Failures);

    /// <summary>
    ///     The cold-start spike: measures four extraction strategies over the same closure of
    ///     <paramref name="projects"/> on this repository (a 24-project fixture in tests) with phase timings and
    ///     failure attribution, so the winner is a measurement rather than a guess. Sequential opens every
    ///     project in one workspace; solution-level opens every project the graph evaluated; roots-only opens
    ///     only the closure roots no other listed project references; bounded parallel workspaces (2 to 4) open
    ///     disjoint shares at once. Captured variants are filtered to the closure, so the strategies compare
    ///     like for like. Production adopts the parallel strategy past
    ///     <see cref="ParallelExtractionProjectThreshold"/> projects and sequential opens below it.
    /// </summary>
    internal static async Task<IReadOnlyList<SpikeMeasurement>> MeasureExtractionStrategiesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CancellationToken cancellationToken)
    {
        var closurePaths = new HashSet<string>(ExpandClosure(graph, projects).Select(p => p.Path.Relative), StringComparer.Ordinal);
        async Task<SpikeMeasurement> Measure(string strategy, Func<Task<WorkspaceExtraction>> run)
        {
            var started = Environment.TickCount64;
            var extracted = await run().ConfigureAwait(false);
            var variants = extracted.Projects
                .Select(p => CompilationBlueprint.VariantKey(p.Identity.ProjectPath, p.Identity.TargetFramework))
                .Where(key => closurePaths.Contains(key[..key.IndexOf('|')]))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            return new SpikeMeasurement(strategy, Environment.TickCount64 - started, variants, extracted.Failures);
        }

        var referenced = new HashSet<RepoPath>(projects.SelectMany(p => p.References));
        var roots = projects.Where(p => !referenced.Contains(p.Path)).ToList();
        return
        [
            await Measure("sequential opens", () => ExtractInWorkspaceAsync(root, graph, projects, cancellationToken, projects)).ConfigureAwait(false),
            await Measure("solution-level open", () => ExtractInWorkspaceAsync(root, graph, graph.Projects, cancellationToken, projects)).ConfigureAwait(false),
            await Measure("roots-only open", () => ExtractInWorkspaceAsync(root, graph, roots.Count > 0 ? roots : projects, cancellationToken, projects)).ConfigureAwait(false),
            await Measure("bounded parallel workspaces", async () =>
            {
                var partitions = Partition(projects, ParallelExtractionWorkers(projects.Count));
                var parts = await Task.WhenAll(partitions.Select(part => ExtractInWorkspaceAsync(root, graph, part, cancellationToken, projects))).ConfigureAwait(false);
                return MergeExtractions(parts);
            }).ConfigureAwait(false),
        ];
    }

    private static async Task<CompilationBlueprint.BlueprintProject?> CaptureProjectAsync(
        RepoRoot root,
        Solution solution,
        Project project,
        ProjectNode? node,
        CancellationToken cancellationToken,
        HashSet<RepoPath>? extractionPaths = null)
    {
        if (project.FilePath is null)
            return null;
        var projectDir = Path.GetDirectoryName(project.FilePath) ?? root.Path;

        var compile = new List<CompilationBlueprint.BlueprintDocument>();
        foreach (var doc in project.Documents)
        {
            if (string.IsNullOrEmpty(doc.FilePath))
                continue;
            string? inline = null;
            if (PathRules.IsBuildOutput(projectDir, doc.FilePath))
            {
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                inline = CompilationBlueprint.MaskRootText(root, text.ToString());
            }

            compile.Add(new CompilationBlueprint.BlueprintDocument(
                CompilationBlueprint.StorePath(root, doc.FilePath),
                [.. doc.Folders],
                inline));
        }

        var additional = new List<CompilationBlueprint.BlueprintDocument>();
        foreach (var doc in project.AdditionalDocuments)
        {
            if (string.IsNullOrEmpty(doc.FilePath))
                continue;
            string? inline = null;
            if (PathRules.IsBuildOutput(projectDir, doc.FilePath))
            {
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                inline = CompilationBlueprint.MaskRootText(root, text.ToString());
            }

            additional.Add(new CompilationBlueprint.BlueprintDocument(
                CompilationBlueprint.StorePath(root, doc.FilePath),
                [.. doc.Folders],
                inline));
        }

        var analyzerConfigs = new List<CompilationBlueprint.BlueprintDocument>();
        foreach (var doc in project.AnalyzerConfigDocuments)
        {
            if (string.IsNullOrEmpty(doc.FilePath))
                continue;
            string? inline = null;
            if (PathRules.IsBuildOutput(projectDir, doc.FilePath))
            {
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                inline = CompilationBlueprint.MaskRootText(root, text.ToString());
            }

            analyzerConfigs.Add(new CompilationBlueprint.BlueprintDocument(
                CompilationBlueprint.StorePath(root, doc.FilePath),
                [.. doc.Folders],
                inline));
        }

        var referencePaths = new List<string>();
        foreach (var reference in project.MetadataReferences)
        {
            if (reference is PortableExecutableReference pe && !string.IsNullOrEmpty(pe.FilePath))
                referencePaths.Add(CompilationBlueprint.StorePath(root, pe.FilePath));
        }

        var analyzers = new List<string>();
        foreach (var reference in project.AnalyzerReferences)
        {
            if (reference is AnalyzerFileReference file && !string.IsNullOrEmpty(file.FullPath))
                analyzers.Add(CompilationBlueprint.StorePath(root, file.FullPath));
        }

        var projectRefs = new List<CompilationBlueprint.BlueprintProjectReference>();
        foreach (var pr in project.ProjectReferences)
        {
            if (solution.GetProject(pr.ProjectId) is { FilePath: not null } target)
            {
                projectRefs.Add(new CompilationBlueprint.BlueprintProjectReference(
                    CompilationBlueprint.StorePath(root, target.FilePath),
                    target.Name,
                    [.. pr.Aliases],
                    pr.EmbedInteropTypes));
            }
        }

        // A parallel extraction opens disjoint shares in disjoint workspaces, so a reference whose target
        // another workspace opened is absent from this solution: the graph names it, and the target is part
        // of this extraction, so the captured reference is restored from the graph (aliases and interop
        // embedding default, as an unopened target has none recorded here).
        if (node is not null && extractionPaths is not null)
        {
            var capturedReferences = new HashSet<string>(projectRefs.Select(reference => reference.TargetProjectPath), StringComparer.Ordinal);
            foreach (var reference in node.References)
            {
                var stored = CompilationBlueprint.StorePath(root, reference.Absolute);
                if (extractionPaths.Contains(reference) && capturedReferences.Add(stored))
                    projectRefs.Add(new CompilationBlueprint.BlueprintProjectReference(stored, Path.GetFileNameWithoutExtension(reference.Absolute), [], false));
            }
        }

        var csharpOptions = project.CompilationOptions as CSharpCompilationOptions;
        var csharpParse = project.ParseOptions as CSharpParseOptions;
        var specific = csharpOptions is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : csharpOptions.SpecificDiagnosticOptions.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
        var features = csharpParse is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : csharpParse.Features.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        string? cryptoKeyFile = null;
        if (!string.IsNullOrEmpty(csharpOptions?.CryptoKeyFile))
        {
            // MSBuild spells the key against the project directory without normalizing (eng\..\key.snk), so it is
            // resolved first; the stored spelling then matches what the load resolves it to.
            cryptoKeyFile = CompilationBlueprint.StorePath(root, Path.GetFullPath(Path.Combine(projectDir, csharpOptions.CryptoKeyFile)));
        }

        string? tfm = null;
        if (project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.TargetFramework", out var buildTfm) && !string.IsNullOrWhiteSpace(buildTfm))
            tfm = buildTfm;
        else
            tfm = InferTargetFrameworkFromName(project.Name);
        if (string.IsNullOrWhiteSpace(tfm) && node?.TargetFrameworks is [var singleTfm])
            tfm = singleTfm;

        string? cryptoPublicKey = null;
        if (csharpOptions is not null && !csharpOptions.CryptoPublicKey.IsDefault)
            cryptoPublicKey = Convert.ToHexString(csharpOptions.CryptoPublicKey.AsSpan());

        var identity = new ProjectIdentity(
            CompilationBlueprint.StorePath(root, project.FilePath),
            project.Name,
            project.AssemblyName,
            tfm,
            node?.IsTest ?? false,
            node?.Framework ?? TestFramework.Unknown);
        var settings = new CompilerSettings(
            csharpParse is null ? [] : [.. csharpParse.PreprocessorSymbolNames],
            (csharpParse?.LanguageVersion ?? LanguageVersion.Default).ToString(),
            (csharpOptions?.OutputKind ?? OutputKind.DynamicallyLinkedLibrary).ToString(),
            (csharpOptions?.NullableContextOptions ?? NullableContextOptions.Disable).ToString(),
            csharpOptions?.AllowUnsafe ?? false,
            specific,
            (csharpOptions?.GeneralDiagnosticOption ?? ReportDiagnostic.Default).ToString(),
            csharpOptions?.WarningLevel ?? 4,
            csharpOptions?.CheckOverflow ?? false,
            csharpOptions?.Deterministic ?? true,
            (csharpOptions?.Platform ?? Platform.AnyCpu).ToString(),
            (csharpOptions?.OptimizationLevel ?? OptimizationLevel.Debug).ToString(),
            (csharpOptions?.MetadataImportOptions ?? MetadataImportOptions.Public).ToString(),
            (csharpParse?.DocumentationMode ?? DocumentationMode.Parse).ToString(),
            features,
            csharpOptions is null ? [] : [.. csharpOptions.Usings],
            csharpOptions?.ModuleName,
            csharpOptions?.MainTypeName,
            csharpOptions?.ScriptClassName,
            csharpOptions?.CryptoKeyContainer,
            csharpOptions?.DelaySign,
            cryptoPublicKey,
            csharpOptions?.StrongNameProvider?.GetType().FullName);
        var paths = new ProjectPaths(
            compile,
            referencePaths,
            analyzers,
            additional,
            analyzerConfigs,
            string.IsNullOrEmpty(project.OutputFilePath) ? null : CompilationBlueprint.StorePath(root, project.OutputFilePath),
            string.IsNullOrEmpty(project.OutputRefFilePath) ? null : CompilationBlueprint.StorePath(root, project.OutputRefFilePath),
            cryptoKeyFile);
        return new CompilationBlueprint.BlueprintProject(identity, settings, paths, new ProjectReferences(projectRefs));
    }

    private static string? InferTargetFrameworkFromName(string projectName)
    {
        var open = projectName.LastIndexOf('(');
        var close = projectName.LastIndexOf(')');
        if (open > 0 && close > open + 1 && close == projectName.Length - 1)
            return projectName[(open + 1)..close].Trim();
        return null;
    }

    private static List<ProjectNode> ExpandClosure(RepoGraph graph, IEnumerable<ProjectNode> projects)
    {
        var seen = new HashSet<RepoPath>();
        var list = new List<ProjectNode>();
        foreach (var root in projects)
        {
            foreach (var node in graph.ClosureOf(root))
            {
                if (seen.Add(node.Path))
                    list.Add(node);
            }
        }

        return list;
    }

    /// <summary>The (project path, target framework) variants <paramref name="closure"/> evaluates for: every framework a node names, and none for a node that names none.</summary>
    internal static List<(string ProjectPath, string? TargetFramework)> ExpectedVariants(IEnumerable<ProjectNode> closure) =>
        [.. closure.SelectMany(node => node.TargetFrameworks.Select(framework => (node.Path.Relative, (string?)framework)))];

    /// <summary>
    ///     True when <paramref name="blueprint"/> covers <paramref name="closure"/> and every entry it would
    ///     serve still validates against <paramref name="inputs"/>. Coverage alone is not enough: a salvage
    ///     merge stores its blueprint under the current key while keeping the entries it did not capture,
    ///     so an entry one project file edit made stale can sit under a key that matches, and serving it
    ///     would answer from the pre-edit project. A closure member with no restore output of its own is
    ///     the zero-restore worktree case, whose entry hash names the missing assets; there coverage, which
    ///     judges the assets through the stored source root, decides them, and the project files and imports
    ///     the worktree itself evaluated are compared with the stored input hashes instead.
    /// </summary>
    private static bool EntriesValidate(RepoRoot root, RepoGraph graph, CompilationBlueprint blueprint, List<ProjectNode> closure, IReadOnlyDictionary<string, string>? inputs) =>
        blueprint.Covers(root, closure, allowZeroRestore: true, expectedVariants: ExpectedVariants(closure))
        && (closure.Any(p => !File.Exists(p.AssetsFile.Absolute))
            ? UnrestoredClosureInputsMatch(blueprint, closure, inputs)
            : MissingOrStaleProjects(root, graph, blueprint, closure, inputs).Count == 0);

    /// <summary>
    ///     True when every project file, import and analyzer configuration file <paramref name="closure"/> evaluates
    ///     still hashes to what <paramref name="blueprint"/> stored for it. It decides a closure that holds an
    ///     unrestored project, whose entry hashes taken here would name its missing restore output: the restore
    ///     outputs the load serves come from the blueprint's source root, which
    ///     <see cref="CompilationBlueprint.Covers"/> already validated, so only the evaluated inputs are compared.
    /// </summary>
    private static bool UnrestoredClosureInputsMatch(CompilationBlueprint blueprint, List<ProjectNode> closure, IReadOnlyDictionary<string, string>? inputs)
    {
        if (inputs is null)
            return false;
        foreach (var node in closure)
        {
            foreach (var input in node.EvaluationInputs.Concat(node.AnalyzerConfigFiles))
            {
                var current = inputs.TryGetValue(input.Relative, out var known)
                    ? known
                    : File.Exists(input.Absolute) ? BlueprintFiles.HashFile(input.Absolute) : "missing";
                if (!blueprint.InputHashes.TryGetValue(input.Relative, out var stored) || !string.Equals(stored, current, StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     The projects of <paramref name="closure"/> whose per-project blueprint entry in <paramref name="cached"/>
    ///     is missing or no longer validates. Coverage is keyed by variant, then each variant's entry hash is
    ///     recomputed from <paramref name="inputs"/> (the whole-graph hashes the caller already computed, with the
    ///     restore output taken from its stamp cache): a project whose own file, an import, a configuration file,
    ///     its restore output, or a referenced project's file changed re-evaluates, and no other project does, so
    ///     editing one project file costs only the affected entries. A blueprint whose entries carry no hash (one
    ///     written before entry hashes) validates nothing and re-evaluates its whole closure once. Merge keeps the
    ///     variants a later extraction did not capture, so a stale entry re-extracts its project without losing
    ///     the other target frameworks.
    /// </summary>
    private static List<ProjectNode> MissingOrStaleProjects(RepoRoot root, RepoGraph graph, CompilationBlueprint? cached, List<ProjectNode> closure, IReadOnlyDictionary<string, string>? inputs)
    {
        if (cached is null)
            return closure;
        var coveredVariants = cached.Projects
            .GroupBy(p => p.Identity.ProjectPath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new HashSet<string>(g.Select(p => CompilationBlueprint.VariantKey(p.Identity.ProjectPath, p.Identity.TargetFramework)), StringComparer.Ordinal), StringComparer.Ordinal);
        var coveredPaths = new HashSet<string>(coveredVariants.Keys, StringComparer.Ordinal);
        var expectedByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (projectPath, targetFramework) in ExpectedVariants(closure))
        {
            if (!expectedByPath.TryGetValue(projectPath, out var keys))
                expectedByPath[projectPath] = keys = new HashSet<string>(StringComparer.Ordinal);
            keys.Add(CompilationBlueprint.VariantKey(projectPath, targetFramework));
        }

        var stale = new List<ProjectNode>();
        foreach (var node in closure)
        {
            var relative = node.Path.Relative;
            if (!coveredPaths.Contains(relative)
                || (expectedByPath.TryGetValue(relative, out var expectedKeys) && !expectedKeys.IsSubsetOf(coveredVariants[relative])))
            {
                stale.Add(node);
                continue;
            }

            var variantsToCheck = expectedByPath.TryGetValue(relative, out var expected) ? expected : coveredVariants[relative];
            var entryStale = variantsToCheck.Any(variant =>
            {
                if (!cached.EntryHashes.TryGetValue(variant, out var storedHash))
                    return true;
                var separator = variant.IndexOf('|');
                var targetFramework = separator >= 0 && separator + 1 < variant.Length ? variant[(separator + 1)..] : null;
                var current = CompilationBlueprint.EntryHash(root, graph, node, targetFramework, inputs);
                return !string.Equals(current, storedHash, StringComparison.Ordinal);
            });
            if (entryStale)
                stale.Add(node);
        }

        return ExpandClosureFromList(stale, closure);
    }

    private static List<ProjectNode> ExpandClosureFromList(List<ProjectNode> subset, List<ProjectNode> all)
    {
        if (subset.Count == 0)
            return [];
        var wanted = new HashSet<RepoPath>(subset.Select(p => p.Path));
        return [.. all.Where(p => wanted.Contains(p.Path))];
    }

    private static FuseException RestoreNeeded(List<string> unrestored) =>
        new(
            ErrorCode.RestoreNeeded,
            $"restore needed: run `dotnet restore {unrestored[0]}`{(unrestored.Count > 1 ? " and the same for each project listed" : "")} ({string.Join(", ", unrestored.Take(3))}{(unrestored.Count > 3 ? ", ..." : "")} not restored)");

    /// <summary>
    ///     True when <paramref name="message"/> reports the extraction host rather than the project: the BuildHost
    ///     did not respond, exited, disconnected or timed out. Such a failure is never recorded as the project's
    ///     load failure, and the extraction is tried once more. Each marker needs a non-letter-or-digit on both
    ///     sides, so a project or directory named like one (a timeout policy test) does not read as a host failure.
    /// </summary>
    internal static bool IsTransient(string message) =>
        ContainsBounded(message, "buildhost pid")
        || ContainsBounded(message, "buildhost process")
        || ContainsBounded(message, "build host")
        || ContainsBounded(message, "not responding")
        || ContainsBounded(message, "timed out")
        || ContainsBounded(message, "timeout")
        || ContainsBounded(message, "disconnected")
        || ContainsBounded(message, "disconnect");

    private static bool ContainsBounded(string message, string marker)
    {
        var index = 0;
        while ((index = message.IndexOf(marker, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(message[index - 1]);
            var end = index + marker.Length;
            var after = end == message.Length || !char.IsLetterOrDigit(message[end]);
            if (before && after)
                return true;
            index++;
        }

        return false;
    }

    private static string FirstLine(string message)
    {
        var end = message.IndexOfAny(['\r', '\n']);
        return end < 0 ? message : message[..end];
    }

    /// <summary>Result of extracting a blueprint: the blueprint (when any project loaded), per-project deterministic MSBuild load failures, the first transient host failure (when one struck), which the caller answers without recording, and the projects with a variant the extraction opened but did not capture.</summary>
    internal sealed record ExtractionOutcome(CompilationBlueprint? Blueprint, IReadOnlyDictionary<RepoPath, string> Failures, string? TransientFailure = null, IReadOnlyCollection<RepoPath>? MissingVariantPaths = null);
}
