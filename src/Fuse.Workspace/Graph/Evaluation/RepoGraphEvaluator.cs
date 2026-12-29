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

        // Fast warm-cache path: avoid MSBuildLocator SDK probing, 28k+ source File.Exists checks,
        // and full frontend manifest parsing when the stored graph matches all current inputs.
        if (GraphStore.TryLoad(root, paths, frontendRoots: null, knownFiles: listed, ignore: ignore) is { } stored)
            return stored;

        var listedSources = listed
            .Where(PathRules.IsSource)
            .Select(root.PathOf)
            .Where(p => File.Exists(p.Absolute))
            .Distinct()
            .ToList();
        var frontendRoots = _frontendDiscovery.Discover(root, listed, ignore);

        // Cache missed: register MSBuild only now and salvage unchanged projects from the newest stored graph.
        MsBuildSetup.EnsureRegistered();
        var before = GraphStore.SnapshotInputs(root, paths, listed);
        var salvage = TryBuildSalvageMap(root, paths, listedSources, before);
        var graph = _projectEvaluator.Evaluate(root, paths, listedSources, frontendRoots, cancellationToken, salvage);
        if (before is not null
            && GraphStore.SnapshotInputs(root, [.. graph.Projects.Select(p => p.Path)], listed) is { } after
            && GraphStore.SnapshotMatches(before, after))
            GraphStore.Store(root, graph);
        return graph;
    }

    private static Dictionary<RepoPath, ProjectNode>? TryBuildSalvageMap(
        RepoRoot root,
        IReadOnlyList<RepoPath> paths,
        IReadOnlyList<RepoPath> listedSources,
        Dictionary<string, string>? currentInputs)
    {
        if (currentInputs is null || GraphStore.TryReadLatestForSalvage(root) is not var (priorGraph, priorInputs))
            return null;

        var hashCache = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? GetHash(string relative)
        {
            if (currentInputs.TryGetValue(relative, out var fromSnap))
                return fromSnap;
            if (hashCache.TryGetValue(relative, out var cached))
                return cached;
            var abs = root.PathOf(relative).Absolute;
            var computed = File.Exists(abs)
                ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(SharedRead.AllBytes(abs)))
                : null;
            hashCache[relative] = computed;
            return computed;
        }

        // If any auto-import (.props/.targets/global.json) or NuGet config file appeared or changed, skip salvage so
        // every affected project re-evaluates cleanly with the new import.
        foreach (var (key, hash) in currentInputs)
        {
            var name = Path.GetFileName(key);
            if (name is "Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props" or "global.json"
                or "nuget.config" or "NuGet.config" or "NuGet.Config")
            {
                if (!priorInputs.TryGetValue(key, out var priorHash) || !string.Equals(priorHash, hash, StringComparison.Ordinal))
                    return null;
            }
        }

        var salvaged = new Dictionary<RepoPath, ProjectNode>();
        foreach (var path in paths)
        {
            var prior = priorGraph.Find(path);
            if (prior is null || prior.EvaluationInputs.Count == 0)
                continue;

            var allInputsUnchanged = true;
            foreach (var input in prior.EvaluationInputs)
            {
                if (!priorInputs.TryGetValue(input.Relative, out var priorHash)
                    || !string.Equals(GetHash(input.Relative), priorHash, StringComparison.Ordinal))
                {
                    allInputsUnchanged = false;
                    break;
                }
            }

            if (!allInputsUnchanged)
                continue;

            // Keep source set exact when a source file was added/deleted under the project directory without editing the csproj.
            if (!prior.EnableDefaultCompileItems)
            {
                salvaged[path] = prior;
                continue;
            }

            var updatedSources = new HashSet<RepoPath>();
            var projDirPrefix = prior.Directory.Absolute.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var src in listedSources)
            {
                if (!src.Absolute.StartsWith(projDirPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (PathRules.IsBuildOutput(prior.Directory.Absolute, src.Absolute))
                    continue;
                if (prior.ExcludedSources.Contains(src))
                    continue;
                // Only salvage default-compile projects that have no nested sub-project under their directory.
                updatedSources.Add(src);
            }

            // If exact source count matches prior (no nested sub-project ambiguity), salvage cleanly; otherwise let MSBuild re-evaluate.
            if (updatedSources.SetEquals(prior.Sources))
                salvaged[path] = prior;
        }

        return salvaged.Count > 0 ? salvaged : null;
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
