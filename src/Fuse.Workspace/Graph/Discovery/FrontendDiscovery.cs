using Fuse.Paths;
using Fuse.Repo.Tracking;
namespace Fuse.Graph;

/// <summary>
///     Discovers the frontend packages git lists: one root per kept <c>package.json</c>, with its manifest read by
///     <see cref="FrontendManifestReader"/>, its leaf configurations and workspace globs found by
///     <see cref="FrontendConfigDiscovery"/>, and its OpenAPI artifacts by <see cref="FrontendArtifactDiscovery"/>.
///     A package under a <c>.fuseignore</c> pattern or a generated folder is not a root, except that a SvelteKit
///     <c>.svelte-kit/tsconfig.json</c> beside a package is read from disk. Discovery reads files and writes nothing.
/// </summary>
internal sealed class FrontendDiscovery
{
    private readonly FrontendManifestReader _manifestReader;
    private readonly FrontendConfigDiscovery _configDiscovery;
    private readonly FrontendArtifactDiscovery _artifacts;

    public FrontendDiscovery(
        FrontendManifestReader manifestReader,
        FrontendConfigDiscovery configDiscovery,
        FrontendArtifactDiscovery artifacts)
    {
        _manifestReader = manifestReader;
        _configDiscovery = configDiscovery;
        _artifacts = artifacts;
    }

    /// <summary>
    ///     The frontend packages git lists: one root per kept <c>package.json</c>, with its manifest read, its leaf
    ///     configurations expanded, and its tools named. A package under a <c>.fuseignore</c> pattern or a generated
    ///     folder (<c>node_modules</c>, <c>dist</c>, <c>.next</c>, <c>.svelte-kit</c>) is not a root, except that a
    ///     SvelteKit <c>.svelte-kit/tsconfig.json</c> beside a package is read from disk, as the watcher ignores that
    ///     folder while the checker still needs its types. Discovery reads files and writes nothing; a manifest or
    ///     configuration that does not read leaves the package with the defaults it can prove.
    /// </summary>
    internal List<FrontendNode> Discover(RepoRoot root, string[] listed, FuseIgnore ignore)
    {
        RepoPath? Kept(string relative, bool mustExist)
        {
            var path = root.PathOf(relative);
            return (!mustExist || File.Exists(path.Absolute)) && !ignore.Ignores(path) && !RepoProbe.HasIgnoredSegment(relative) ? path : null;
        }

        var packages = new List<RepoPath>();
        foreach (var relative in listed)
        {
            if (_artifacts.FileNameOf(relative).Equals("package.json", StringComparison.OrdinalIgnoreCase) && Kept(relative, mustExist: true) is { } package)
                packages.Add(package);
        }

        packages.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        packages = [.. packages.DistinctBy(p => p.Relative, StringComparer.Ordinal)];
        if (packages.Count == 0)
            return [];

        var packageDirs = packages.Select(p => root.PathOf(Path.GetDirectoryName(p.Absolute)!)).ToList();
        RepoPath? NearestPackageDirectory(RepoPath path)
        {
            RepoPath? best = null;
            foreach (var directory in packageDirs)
            {
                if ((path == directory || path.IsUnder(directory))
                    && (best is null || directory.Relative.Length > best.Value.Relative.Length))
                    best = directory;
            }

            return best;
        }

        var tsConfigCandidates = new List<RepoPath>();
        foreach (var relative in listed)
        {
            var name = _artifacts.FileNameOf(relative);
            if ((name.StartsWith("tsconfig", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                 || name.Equals("jsconfig.json", StringComparison.OrdinalIgnoreCase))
                && Kept(relative, mustExist: true) is { } candidate)
                tsConfigCandidates.Add(candidate);
        }

        // The one disk exception to the ignored folders: SvelteKit generates this file and users never commit it.
        foreach (var directory in packageDirs)
        {
            var generated = Path.Combine(directory.Absolute, ".svelte-kit", "tsconfig.json");
            if (File.Exists(generated))
            {
                var candidate = root.PathOf(generated);
                if (!tsConfigCandidates.Contains(candidate))
                    tsConfigCandidates.Add(candidate);
            }
        }

        var svelteComponents = new List<RepoPath>();
        var openApiCandidates = new List<RepoPath>();
        foreach (var relative in listed)
        {
            var name = _artifacts.FileNameOf(relative);
            var isComponent = name.EndsWith(".svelte", StringComparison.OrdinalIgnoreCase);
            var looksLikeDocument = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                                     || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                                     || name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);
            if (!isComponent && !(looksLikeDocument && !PathRules.IsFrontendProjectFile(name)))
                continue;
            if (Kept(relative, mustExist: true) is { } candidate)
            {
                if (isComponent)
                    svelteComponents.Add(candidate);
                else
                    openApiCandidates.Add(candidate);
            }
        }

        var roots = new List<FrontendNode>(packages.Count);
        for (var i = 0; i < packages.Count; i++)
        {
            var package = packages[i];
            var directory = packageDirs[i];
            var manifest = _manifestReader.ParseJsonObject(package.Absolute);
            var dependencies = _manifestReader.DependencyNames(manifest);
            var scripts = _manifestReader.ScriptsOf(manifest);
            var leaves = _configDiscovery.LeafTsConfigs(root, [.. tsConfigCandidates.Where(c => NearestPackageDirectory(c) == directory)]);
            var configNames = _artifacts.ConfigFileNames(listed, directory);
            var svelteConfigText = string.Join("\n", configNames
                .Where(n => n.StartsWith("svelte.config.", StringComparison.OrdinalIgnoreCase))
                .Select(n => _artifacts.ReadTextSafe(Path.Combine(directory.Absolute, n))));
            roots.Add(new FrontendNode
            {
                RootDirectory = directory,
                PackageJsonPath = package,
                Name = _manifestReader.JsonString(manifest?["name"]) is { Length: > 0 } declaredName ? declaredName : directory.FileName,
                PackageManager = _manifestReader.PackageManagerOf(root, directory, manifest),
                TsConfigPaths = leaves,
                WorkspaceGlobs = _configDiscovery.WorkspaceGlobsOf(root, directory, manifest),
                HasTypeScript = dependencies.Contains("typescript") || leaves.Count > 0,
                HasSvelte = dependencies.Contains("svelte")
                            || configNames.Any(n => n.StartsWith("svelte.config.", StringComparison.OrdinalIgnoreCase))
                            || svelteComponents.Any(c => NearestPackageDirectory(c) == directory),
                HasSvelteKit = dependencies.Contains("@sveltejs/kit")
                               || svelteConfigText.Contains("@sveltejs/kit", StringComparison.Ordinal),
                HasEslint = dependencies.Contains("eslint") || dependencies.Contains("@eslint/js")
                            || configNames.Any(n => n.StartsWith("eslint.config.", StringComparison.OrdinalIgnoreCase)
                                                    || n.StartsWith(".eslintrc", StringComparison.OrdinalIgnoreCase)),
                TestRunner = _manifestReader.TestRunnerOf(dependencies, scripts),
                TypeCheckScript = _manifestReader.FirstScript(scripts, "typecheck", "type-check", "check"),
                TestScript = scripts.ContainsKey("test") ? "test" : null,
                LintScript = scripts.ContainsKey("lint") ? "lint" : null,
                OpenApiArtifacts = _artifacts.OpenApiArtifactsOf(directory, openApiCandidates, NearestPackageDirectory),
            });
        }

        return roots;
    }
}
