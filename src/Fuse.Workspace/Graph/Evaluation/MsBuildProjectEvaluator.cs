using Fuse.Paths;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
namespace Fuse.Graph;

/// <summary>
///     Evaluates every candidate project file with MSBuild (imports, conditions and globs resolved, no targets run),
///     one <see cref="ProjectCollection"/> per worker thread, results kept in candidate order so the graph is
///     deterministic. A project MSBuild cannot evaluate becomes one failure line and no node.
/// </summary>
internal sealed class MsBuildProjectEvaluator
{
    private readonly ProjectNodeBuilder _nodeBuilder;

    public MsBuildProjectEvaluator()
    {
        _nodeBuilder = new ProjectNodeBuilder();
    }

    internal RepoGraph Evaluate(
        RepoRoot root,
        List<RepoPath> paths,
        IReadOnlyList<RepoPath> listedSources,
        IReadOnlyList<FrontendNode> frontendRoots,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<RepoPath, ProjectNode>? salvaged = null)
    {
        // Evaluation is CPU-bound and independent per project. A ProjectCollection is not thread-safe, so each worker
        // evaluates with its own; results keep the input order so the graph is deterministic.
        var nodes = new ProjectNode?[paths.Count];
        var failures = new string?[paths.Count];
        var toEvaluate = new List<int>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            if (salvaged is not null && salvaged.TryGetValue(paths[i], out var reused))
                nodes[i] = reused;
            else
                toEvaluate.Add(i);
        }

        if (toEvaluate.Count > 0)
        {
            var collections = new System.Collections.Concurrent.ConcurrentBag<ProjectCollection>();
            using var local = new ThreadLocal<ProjectCollection>(() =>
            {
                var collection = new ProjectCollection();
                collections.Add(collection);
                return collection;
            });
            try
            {
                Parallel.ForEach(
                    toEvaluate,
                    new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
                    i =>
                    {
                        try
                        {
                            nodes[i] = EvaluateOne(root, local.Value ?? throw new InvalidOperationException("project collection is missing."), paths[i], listedSources);
                        }
                        catch (InvalidProjectFileException e)
                        {
                            failures[i] = $"{paths[i].Relative}: {e.BaseMessage}";
                        }
                    });
            }
            finally
            {
                foreach (var collection in collections)
                    collection.Dispose();
            }
        }

        return new RepoGraph([.. nodes.OfType<ProjectNode>()], [.. failures.OfType<string>()], frontendRoots);
    }

    private ProjectNode EvaluateOne(RepoRoot root, ProjectCollection collection, RepoPath path, IReadOnlyList<RepoPath> listedSources)
    {
        var outer = collection.LoadProject(path.Absolute);
        var evaluations = new List<Project> { outer };
        // A multi-targeted project's outer evaluation defines no Compile items and may condition references on the
        // target framework, so each framework's inner evaluation is read too and the results are unioned.
        if (string.IsNullOrEmpty(outer.GetPropertyValue("TargetFramework")))
        {
            foreach (var framework in outer.GetPropertyValue("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                evaluations.Add(collection.LoadProject(path.Absolute, new Dictionary<string, string> { ["TargetFramework"] = framework }, toolsVersion: null));
        }

        try
        {
            return _nodeBuilder.Build(root, evaluations, listedSources);
        }
        finally
        {
            foreach (var evaluation in evaluations)
                collection.UnloadProject(evaluation);
        }
    }
}
