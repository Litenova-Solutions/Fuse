using Fuse.Graph;
using Fuse.Paths;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     The cold-start spike: measures four extraction strategies over the same project closure with phase timings
///     and failure attribution, so the winner is a measurement rather than a guess. Sequential opens every project
///     in one workspace; solution-level opens every project the graph evaluated; roots-only opens only the closure
///     roots no other listed project references; bounded parallel workspaces open disjoint shares at once. Captured
///     variants are filtered to the closure, so the strategies compare like for like.
/// </summary>
internal sealed class ExtractionStrategyMeasurer
{
    private readonly WorkspaceBlueprintExtractor _extractor;
    private readonly BlueprintExtractionMerger _merger;
    private readonly BlueprintReuseValidator _validator;

    public ExtractionStrategyMeasurer(
        WorkspaceBlueprintExtractor extractor,
        BlueprintExtractionMerger merger,
        BlueprintReuseValidator validator)
    {
        _extractor = extractor;
        _merger = merger;
        _validator = validator;
    }

    /// <summary>
    ///     The cold-start spike: measures four extraction strategies over the same closure of
    ///     <paramref name="projects"/> on this repository (a 24-project fixture in tests) with phase timings and
    ///     failure attribution, so the winner is a measurement rather than a guess. Sequential opens every
    ///     project in one workspace; solution-level opens every project the graph evaluated; roots-only opens
    ///     only the closure roots no other listed project references; bounded parallel workspaces (2 to 4) open
    ///     disjoint shares at once. Captured variants are filtered to the closure, so the strategies compare
    ///     like for like. Production adopts the parallel strategy past
    ///     <see cref="BlueprintExtractionMerger.ParallelExtractionProjectThreshold"/> projects and sequential opens below it.
    /// </summary>
    internal async Task<IReadOnlyList<BlueprintEvaluator.SpikeMeasurement>> MeasureAsync(
        RepoRoot root,
        RepoGraph graph,
        IReadOnlyList<ProjectNode> projects,
        CancellationToken cancellationToken)
    {
        var closurePaths = new HashSet<string>(_validator.ExpandClosure(graph, projects).Select(p => p.Path.Relative), StringComparer.Ordinal);
        async Task<BlueprintEvaluator.SpikeMeasurement> Measure(string strategy, Func<Task<WorkspaceBlueprintExtractor.WorkspaceExtraction>> run)
        {
            var started = Environment.TickCount64;
            var extracted = await run().ConfigureAwait(false);
            var variants = extracted.Projects
                .Select(p => CompilationBlueprint.VariantKey(p.Identity.ProjectPath, p.Identity.TargetFramework))
                .Where(key => closurePaths.Contains(key[..key.IndexOf('|')]))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            return new BlueprintEvaluator.SpikeMeasurement(strategy, Environment.TickCount64 - started, variants, extracted.Failures);
        }

        var referenced = new HashSet<RepoPath>(projects.SelectMany(p => p.References));
        var roots = projects.Where(p => !referenced.Contains(p.Path)).ToList();
        return
        [
            await Measure("sequential opens", () => _extractor.ExtractInWorkspaceAsync(root, graph, projects, cancellationToken, projects)).ConfigureAwait(false),
            await Measure("solution-level open", () => _extractor.ExtractInWorkspaceAsync(root, graph, graph.Projects, cancellationToken, projects)).ConfigureAwait(false),
            await Measure("roots-only open", () => _extractor.ExtractInWorkspaceAsync(root, graph, roots.Count > 0 ? roots : projects, cancellationToken, projects)).ConfigureAwait(false),
            await Measure("bounded parallel workspaces", async () =>
            {
                var partitions = _merger.Partition(projects, _merger.ParallelExtractionWorkers(projects.Count));
                var parts = await Task.WhenAll(partitions.Select(part => _extractor.ExtractInWorkspaceAsync(root, graph, part, cancellationToken, projects))).ConfigureAwait(false);
                return _merger.Merge(parts);
            }).ConfigureAwait(false),
        ];
    }
}
