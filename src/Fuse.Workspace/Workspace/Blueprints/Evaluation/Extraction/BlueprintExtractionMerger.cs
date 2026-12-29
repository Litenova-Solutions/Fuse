using Fuse.Graph;
namespace Fuse.Workspace.Blueprints;

/// <summary>
///     Merges the parts of a parallel extraction into one capture, and partitions a large extraction set over
///     bounded parallel workspaces. A project another worker opened as a reference is captured there too, so each
///     variant is kept once, preferring a capture that names its target framework over one that only inferred it.
/// </summary>
internal sealed class BlueprintExtractionMerger
{
    /// <summary>
    ///     From this many projects in one extraction, bounded parallel workspaces run instead of one workspace
    ///     opening them in turn: each worker opens a disjoint share in its own workspace, which is the strategy
    ///     the cold-start spike (<see cref="BlueprintEvaluator.MeasureExtractionStrategiesAsync"/>) adopts for large closures,
    ///     because one shared workspace makes every open wait behind the MSBuild evaluation before it while
    ///     independent workspaces evaluate their shares at once. Below it, one workspace opens all, the winner
    ///     for small closures, where a second workspace would only repay its own creation.
    /// </summary>
    internal const int ParallelExtractionProjectThreshold = 8;

    /// <summary>How many workspaces a parallel extraction runs at most: bounded at 4, scaled by processor count.</summary>
    internal int ParallelExtractionWorkers(int projects) =>
        Math.Min(projects, Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

    internal WorkspaceBlueprintExtractor.WorkspaceExtraction Merge(IReadOnlyList<WorkspaceBlueprintExtractor.WorkspaceExtraction> parts)
    {
        var merged = new WorkspaceBlueprintExtractor.WorkspaceExtraction { TransientFailure = parts.Select(part => part.TransientFailure).FirstOrDefault(failure => failure is not null) };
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

    internal List<IReadOnlyList<ProjectNode>> Partition(IReadOnlyList<ProjectNode> projects, int workers)
    {
        var parts = new List<ProjectNode>[workers];
        for (var i = 0; i < workers; i++)
            parts[i] = [];
        for (var i = 0; i < projects.Count; i++)
            parts[i % workers].Add(projects[i]);
        return [.. parts.Where(part => part.Count > 0)];
    }
}
