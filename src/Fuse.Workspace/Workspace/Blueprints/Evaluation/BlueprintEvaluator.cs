using Fuse.Graph;
using Fuse.Paths;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Extracts <see cref="CompilationBlueprint"/> snapshots in the engine process with a short-lived
///     <see cref="Microsoft.CodeAnalysis.MSBuild.MSBuildWorkspace"/>, disposed before the blueprint is captured from
///     its solution snapshot, so only MSBuild's static caches and loaded assemblies stay resident. The work lives in
///     instantiated collaborators (<see cref="BlueprintExtractor"/>, <see cref="BlueprintExtractionRunner"/>,
///     <see cref="WorkspaceBlueprintExtractor"/>, <see cref="BlueprintReuseValidator"/> and
///     <see cref="TransientFailureClassifier"/>); this type keeps the shared instances and the static entry points
///     existing callers use, so every caller extracts through one set of per-directory extraction locks.
/// </summary>
internal static class BlueprintEvaluator
{
    private static readonly BlueprintReuseValidator SharedValidator = new();
    private static readonly TransientFailureClassifier SharedTransientClassifier = new();
    private static readonly BlueprintExtractionMerger SharedMerger = new();
    private static readonly WorkspaceBlueprintExtractor SharedWorkspaceExtractor =
        new(new BlueprintProjectCapture(), SharedTransientClassifier);
    private static readonly BlueprintExtractionRunner SharedRunner = new(SharedWorkspaceExtractor, SharedMerger);
    private static readonly ExtractionStrategyMeasurer SharedMeasurer =
        new(SharedWorkspaceExtractor, SharedMerger, SharedValidator);

    /// <summary>The shared blueprint extractor every caller extracts through.</summary>
    internal static BlueprintExtractor Extractor { get; } = new(SharedValidator, SharedRunner);

    /// <summary>The shared reuse validator every caller decides blueprint reuse through.</summary>
    internal static BlueprintReuseValidator ReuseValidator => SharedValidator;

    /// <summary>The shared transient-failure classifier every caller classifies extraction messages through.</summary>
    internal static TransientFailureClassifier TransientClassifier => SharedTransientClassifier;

    /// <summary>
    ///     Test seam: when set, called with each project's absolute path before it opens during an extraction. A
    ///     non-null return is thrown and classified exactly as if <c>OpenProjectAsync</c> had thrown it, so tests
    ///     fail one extraction transiently without waiting for a real BuildHost timeout. Tests key it on their own
    ///     repository's paths and reset it afterwards, because other tests extract in the same process.
    /// </summary>
    internal static Func<string, Exception?>? TestOpenFault { get; set; }

    /// <summary>
    ///     Returns a valid <see cref="CompilationBlueprint"/> covering <paramref name="projects"/> and their closures
    ///     from the shared cache when available, or extracts missing projects ephemerally and updates the cache.
    /// </summary>
    public static Task<ExtractionOutcome> EnsureProjectsAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyCollection<ProjectNode> projects,
        Action<string> log,
        CancellationToken cancellationToken) =>
        Extractor.EnsureProjectsAsync(root, graph, projects, log, cancellationToken);

    /// <summary>
    ///     Returns a <see cref="CompilationBlueprint"/> covering <paramref name="projects"/> and their closures when
    ///     its compiler inputs still match this worktree's: the blueprint stored under the exact whole-graph key when
    ///     every project file of the repository is unchanged, otherwise the newest shared blueprint that still covers
    ///     and validates the closure alone. Null when neither serves the closure, so an entry a project file edit made
    ///     stale is never served.
    /// </summary>
    public static CompilationBlueprint? TryFindReusableBlueprint(RepoRoot root, RepoGraph graph, IReadOnlyCollection<ProjectNode> projects) =>
        SharedValidator.TryFindReusableBlueprint(root, graph, projects);

    /// <summary>
    ///     Returns the newest shared blueprint under <paramref name="root"/>'s state directory when its entries cover
    ///     <paramref name="projects"/> and their closures and still validate, whatever whole-graph key it was stored
    ///     under, or null. Only the closure's entries decide: a project file edited outside it, or an unrelated
    ///     project not restored in this worktree, changes no compiler input of the closure and so does not stop the
    ///     salvage.
    /// </summary>
    public static CompilationBlueprint? TryFindPartialReusableBlueprint(RepoRoot root, RepoGraph graph, IReadOnlyCollection<ProjectNode> projects) =>
        SharedValidator.TryFindPartialReusableBlueprint(root, graph, projects);

    /// <summary>
    ///     Extracts compiler inputs using a short-lived <see cref="Microsoft.CodeAnalysis.MSBuild.MSBuildWorkspace"/>
    ///     and immediately disposes it before returning. Never retained in memory.
    /// </summary>
    internal static Task<ExtractionOutcome> ExtractAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CompilationBlueprint? existing,
        CancellationToken cancellationToken) =>
        SharedRunner.ExtractAsync(root, graph, projects, existing, cancellationToken);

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
        CancellationToken cancellationToken) =>
        SharedRunner.ExtractAsync(root, graph, projects, existing, inputs, cancellationToken);

    /// <summary>
    ///     The cold-start spike: measures four extraction strategies over the same closure of
    ///     <paramref name="projects"/> on this repository (a 24-project fixture in tests) with phase timings and
    ///     failure attribution, so the winner is a measurement rather than a guess. Sequential opens every
    ///     project in one workspace; solution-level opens every project the graph evaluated; roots-only opens
    ///     only the closure roots no other listed project references; bounded parallel workspaces (2 to 4) open
    ///     disjoint shares at once. Captured variants are filtered to the closure, so the strategies compare
    ///     like for like. Production adopts the parallel strategy past
    ///     <see cref="BlueprintExtractionMerger.ParallelExtractionProjectThreshold"/> projects and sequential opens
    ///     below it.
    /// </summary>
    internal static Task<IReadOnlyList<SpikeMeasurement>> MeasureExtractionStrategiesAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CancellationToken cancellationToken) =>
        SharedMeasurer.MeasureAsync(root, graph, projects, cancellationToken);

    /// <summary>The (project path, target framework) variants a closure evaluates for: every framework a node names, and none for a node that names none.</summary>
    internal static List<(string ProjectPath, string? TargetFramework)> ExpectedVariants(IEnumerable<ProjectNode> closure) =>
        SharedValidator.ExpectedVariants(closure);

    /// <summary>
    ///     True when <paramref name="message"/> reports the extraction host rather than the project: the BuildHost
    ///     did not respond, exited, disconnected or timed out. Such a failure is never recorded as the project's
    ///     load failure, and the extraction is tried once more. Each marker needs a non-letter-or-digit on both
    ///     sides, so a project or directory named like one (a timeout policy test) does not read as a host failure.
    /// </summary>
    internal static bool IsTransient(string message) => SharedTransientClassifier.IsTransient(message);

    /// <summary>One measured extraction strategy of the cold-start spike: its name, its wall time, the variants it captured, filtered to the measured closure, and the failure it attributed to each project that failed.</summary>
    internal sealed record SpikeMeasurement(string Strategy, long ElapsedMs, IReadOnlyList<string> CapturedVariants, IReadOnlyDictionary<RepoPath, string> Failures);

    /// <summary>Result of extracting a blueprint: the blueprint (when any project loaded), per-project deterministic MSBuild load failures, the first transient host failure (when one struck), which the caller answers without recording, and the projects with a variant the extraction opened but did not capture.</summary>
    internal sealed record ExtractionOutcome(CompilationBlueprint? Blueprint, IReadOnlyDictionary<RepoPath, string> Failures, string? TransientFailure = null, IReadOnlyCollection<RepoPath>? MissingVariantPaths = null);
}
