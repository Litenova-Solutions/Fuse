using Fuse.Dotnet.Processes;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Telemetry;
namespace Fuse.Graph;

/// <summary>
///     Evaluates the repository's project graph: lists the files git knows about in one listing, skips the project
///     files discovery refuses, reads the stored graph when the project files and their imports are as they were
///     when it was stored, and otherwise evaluates every kept project with <see cref="MsBuildProjectEvaluator"/>
///     and stores the result when no evaluation input changed while MSBuild read the projects.
/// </summary>
internal sealed class RepoGraphEvaluator
{
    private readonly FrontendDiscovery _frontendDiscovery;
    private readonly MsBuildProjectEvaluator _projectEvaluator;

    public RepoGraphEvaluator()
        : this(
            new FrontendDiscovery(
                new FrontendManifestReader(),
                new FrontendConfigDiscovery(new FrontendManifestReader(), new FrontendArtifactDiscovery()),
                new FrontendArtifactDiscovery()),
            new MsBuildProjectEvaluator())
    {
    }

    private RepoGraphEvaluator(FrontendDiscovery frontendDiscovery, MsBuildProjectEvaluator projectEvaluator)
    {
        _frontendDiscovery = frontendDiscovery;
        _projectEvaluator = projectEvaluator;
    }

    /// <summary>
    ///     Every project file git knows about that discovery keeps, evaluated with <paramref name="log"/> receiving
    ///     one line per skipped project; without it the line goes to the engine log file.
    /// </summary>
    internal async Task<RepoGraph> EvaluateAsync(RepoRoot root, Action<string>? log, CancellationToken cancellationToken)
    {
        // One listing answers for the whole cold start: the project files, the source files an evaluation left
        // out, and the auto-imports the stored graph keys on, instead of a directory walk per question. -z gives
        // one NUL-separated path per file, exactly as it is on disk; without it git C-quotes a path that holds a
        // quote, a backslash or a control character, and the two are not the same string.
        var listing = await ProcessRunner.RunAsync(
            "git",
            ["--no-optional-locks", "-c", "core.quotepath=off", "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
            root.Path,
            cancellationToken).ConfigureAwait(false);
        if (listing.ExitCode != 0)
            throw new FuseException(ErrorCode.LoadFailed, $"git cannot list the repository's files ({listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()}); see `git status`");
        var listed = listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var ignore = FuseIgnore.Read(root);
        var candidates = listed
            .Where(relative => relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(root.PathOf)
            .Where(p => File.Exists(p.Absolute))
            .Distinct()
            .ToList();
        var listedSources = listed
            .Where(PathRules.IsSource)
            .Select(root.PathOf)
            .Where(p => File.Exists(p.Absolute))
            .Distinct()
            .ToList();
        var paths = new List<RepoPath>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var reason = ReasonToSkip(root, ignore, candidate);
            if (reason is null)
            {
                paths.Add(candidate);
                continue;
            }

            var line = $"skipped {candidate.Relative}: {reason}";
            if (log is not null)
            {
                log(line);
                continue;
            }

            try
            {
                new EngineLog(root.StateDirectory).Write(line);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        var frontendRoots = _frontendDiscovery.Discover(root, listed, ignore);

        // Registered before the stored graph is read too: the workspace loads projects through MSBuild either way.
        MsBuildSetup.EnsureRegistered();
        if (GraphStore.TryLoad(root, paths, frontendRoots) is { } stored)
            return stored;
        // The evaluation inputs are hashed before the evaluation and again after it. An input that changed while
        // MSBuild was reading the projects can leave the graph torn between two evaluations, so it is not stored.
        var before = GraphStore.SnapshotInputs(root, paths, listed);
        var graph = _projectEvaluator.Evaluate(root, paths, listedSources, frontendRoots, cancellationToken);
        if (before is not null
            && GraphStore.SnapshotInputs(root, [.. graph.Projects.Select(p => p.Path)], listed) is { } after
            && GraphStore.SnapshotMatches(before, after))
            GraphStore.Store(root, graph);
        return graph;
    }

    private string? ReasonToSkip(RepoRoot root, FuseIgnore ignore, RepoPath candidate)
    {
        if (ignore.Ignores(candidate))
            return "matched .fuseignore";
        if (RepoProbe.IsTemplateProject(root, candidate))
            return "template project with .template.config";
        if (RepoProbe.IsTokenizedProject(candidate))
            return "unrestored placeholder project";
        return null;
    }
}
