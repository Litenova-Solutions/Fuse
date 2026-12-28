using System.Runtime.CompilerServices;
using Fuse.Graph;
using Fuse.Paths;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Runs one ephemeral extraction: opens the projects through <see cref="WorkspaceBlueprintExtractor"/> with the
///     adopted strategy (sequential opens in one workspace for a small set, bounded parallel workspaces for a
///     large one), merges the parts through <see cref="BlueprintExtractionMerger"/>, and merges the capture into
///     the existing blueprint under the current key, keeping every still-valid entry of a salvage base.
/// </summary>
internal sealed class BlueprintExtractionRunner
{
    private readonly WorkspaceBlueprintExtractor _workspaceExtractor;
    private readonly BlueprintExtractionMerger _merger;

    public BlueprintExtractionRunner(WorkspaceBlueprintExtractor workspaceExtractor, BlueprintExtractionMerger merger)
    {
        _workspaceExtractor = workspaceExtractor;
        _merger = merger;
    }

    /// <summary>
    ///     Extracts compiler inputs using a short-lived <c>MSBuildWorkspace</c> and immediately disposes it
    ///     before returning. Never retained in memory.
    /// </summary>
    internal Task<BlueprintEvaluator.ExtractionOutcome> ExtractAsync(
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
    internal Task<BlueprintEvaluator.ExtractionOutcome> ExtractAsync(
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
    private void EnsureMsBuildRegistered() => MsBuildSetup.EnsureRegistered();

    /// <summary>
    ///     Extracts <paramref name="projects"/> with the adopted strategy: sequential opens in one workspace for
    ///     a small set, bounded parallel workspaces (2 to 4) for a large one. The whole-graph inputs are computed
    ///     once here when the caller did not hand them in, and merged into <paramref name="existing"/> under the
    ///     current key, keeping every still-valid entry of a salvage base.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<BlueprintEvaluator.ExtractionOutcome> OpenAndExtractAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CompilationBlueprint? existing,
        (string Key, Dictionary<string, string> InputHashes)? inputs,
        CancellationToken cancellationToken)
    {
        var computed = inputs ?? CompilationBlueprint.ComputeInputs(root, graph);
        WorkspaceBlueprintExtractor.WorkspaceExtraction extracted;
        if (projects.Count >= BlueprintExtractionMerger.ParallelExtractionProjectThreshold)
        {
            var partitions = _merger.Partition(projects, _merger.ParallelExtractionWorkers(projects.Count));
            var parts = await Task.WhenAll(partitions.Select(part => _workspaceExtractor.ExtractInWorkspaceAsync(root, graph, part, cancellationToken, projects))).ConfigureAwait(false);
            extracted = _merger.Merge(parts);
        }
        else
        {
            extracted = await _workspaceExtractor.ExtractInWorkspaceAsync(root, graph, projects, cancellationToken).ConfigureAwait(false);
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

        return new BlueprintEvaluator.ExtractionOutcome(blueprint, extracted.Failures, extracted.TransientFailure, missingVariantPaths);
    }

    /// <summary>The per-project entry hash of each captured variant, from the whole-graph input hashes already computed.</summary>
    private Dictionary<string, string> EntryHashesOf(RepoRoot root, RepoGraph graph, IReadOnlyList<CompilationBlueprint.BlueprintProject> captured, IReadOnlyDictionary<string, string>? inputs)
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
}
