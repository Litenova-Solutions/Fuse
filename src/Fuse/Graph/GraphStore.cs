using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Paths;
using Microsoft.Build.Evaluation;
namespace Fuse.Graph;

/// <summary>
///     The stored project graph: the evaluated projects kept under the shared directory, which is keyed by the
///     git common directory, so every worktree and every engine on the same inputs reads the graph another engine
///     evaluated instead of evaluating again. The key covers the project files, and the stored form covers every
///     evaluation input (each project file and the imports inside the repository), so a changed project file or
///     import misses and evaluates again. A missing, unreadable or stale stored graph is no graph at all: the
///     caller evaluates, which always answers as the stored form would.
/// </summary>
internal static partial class GraphStore
{
    /// <summary>The stored form's version. A stored graph of another version is left unread.</summary>
    private const int FormatVersion = 4;

    /// <summary>The inputs key under which the resolved SDK and MSBuild version hash is stored; it names no file.</summary>
    internal const string SdkInputKey = "sdk-version";

    /// <summary>The prefix a stored absolute path carries when it sits outside the repository, so a relative path never reads as one.</summary>
    private const string AbsolutePrefix = "fuse-absolute:";

    /// <summary>The files MSBuild imports without a project naming them, whose appearing or disappearing changes an evaluation as an import does.</summary>
    private static readonly string[] AutoImportNames = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"];

    /// <summary>The directory the stored graphs of every worktree of one repository share, under the shared directory.</summary>
    public static string DirectoryFor(string sharedStateDirectory) => LocalState.GraphDirectory(sharedStateDirectory);

    /// <summary>
    ///     The graph stored for <paramref name="paths"/> in <paramref name="root"/>, or null when none is stored,
    ///     when a project file or an import has changed since it was stored, or when what is stored does not read.
    ///     It evaluates nothing and loads no project.
    /// </summary>
    /// <param name="root">The repository the graph belongs to.</param>
    /// <param name="paths">The project files git knows about, as <see cref="RepoGraph"/> lists them.</param>
    public static RepoGraph? TryLoad(RepoRoot root, IReadOnlyList<RepoPath> paths, IReadOnlyList<FrontendNode>? frontendRoots = null)
    {
        try
        {
            if (KeyFor(root, paths) is not { } key)
                return null;
            var file = FileFor(root.SharedStateDirectory, key);
            if (!File.Exists(file))
                return null;
            if (JsonSerializer.Deserialize(ReadText(file), GraphJson.Default.StoredGraph) is not { } stored)
                return null;
            if (stored.Version != FormatVersion || stored.Projects is null || stored.Inputs is null)
                return null;
            if (!string.Equals(stored.Build, Build, StringComparison.Ordinal))
                return null;
            // A project file git names that the stored graph does not, or one it names that git no longer does,
            // is another graph.
            var storedPaths = stored.Projects.Select(p => p.Path).Order(StringComparer.Ordinal).ToList();
            var currentPaths = paths.Select(p => p.Relative).Order(StringComparer.Ordinal).ToList();
            if (!storedPaths.SequenceEqual(currentPaths, StringComparer.Ordinal))
                return null;
            // A file MSBuild imports without being named, created or deleted since the graph was stored, is
            // another evaluation even though no project file changed.
            var storedAuto = stored.Inputs.Keys.Where(k => AutoImportNames.Contains(Path.GetFileName(k))).Order(StringComparer.Ordinal).ToList();
            if (!storedAuto.SequenceEqual(AutoImports(root, paths), StringComparer.Ordinal))
                return null;
            // A lock file or a nuget.config that appeared since the graph was stored is another evaluation too.
            var storedLockAndConfig = stored.Inputs.Keys.Where(k => LockAndConfigNames.Contains(Path.GetFileName(k))).Order(StringComparer.Ordinal).ToList();
            if (!storedLockAndConfig.SequenceEqual(LockAndConfigFiles(root, paths), StringComparer.Ordinal))
                return null;
            // The frontend packages discovered now must be the ones stored, and every frontend input stored must
            // still be there: a package, configuration or lockfile that appeared since is another discovery.
            if (frontendRoots is not null)
            {
                if (stored.Frontend is null)
                    return null;
                var storedPackages = stored.Frontend.Select(f => f.PackageJsonPath).Order(StringComparer.Ordinal).ToList();
                var currentPackages = frontendRoots.Select(f => f.PackageJsonPath.Relative).Order(StringComparer.Ordinal).ToList();
                if (!storedPackages.SequenceEqual(currentPackages, StringComparer.Ordinal))
                    return null;
                var storedFrontendInputs = stored.Inputs.Keys.Where(IsFrontendInput).Order(StringComparer.Ordinal).ToList();
                if (!storedFrontendInputs.SequenceEqual(FrontendInputFiles(root, frontendRoots), StringComparer.Ordinal))
                    return null;
            }
            foreach (var (relative, hash) in stored.Inputs)
            {
                if (relative == SdkInputKey)
                {
                    if (!string.Equals(SdkHash(), hash, StringComparison.Ordinal))
                        return null;
                    continue;
                }

                var absolute = root.PathOf(relative).Absolute;
                if (!File.Exists(absolute) || !string.Equals(HashFile(absolute), hash, StringComparison.Ordinal))
                    return null;
            }

            var projects = new List<ProjectNode>(stored.Projects.Count);
            foreach (var project in stored.Projects)
            {
                if (!Enum.TryParse<TestFramework>(project.Framework, out var framework))
                    return null;
                projects.Add(new ProjectNode
                {
                    Path = root.PathOf(project.Path),
                    Name = project.Name,
                    RootNamespace = project.RootNamespace ?? "",
                    Directory = root.PathOf(project.Directory),
                    References = [.. project.References.Select(root.PathOf)],
                    Sources = new HashSet<RepoPath>(project.Sources.Select(root.PathOf)),
                    NonSources = new HashSet<RepoPath>(project.NonSources.Select(root.PathOf)),
                    EnableDefaultCompileItems = project.EnableDefaultCompileItems,
                    ExcludedSources = [.. (project.ExcludedSources ?? []).Select(root.PathOf)],
                    AnalyzerConfigFiles = [.. (project.AnalyzerConfigFiles ?? []).Select(root.PathOf)],
                    TargetFrameworks = project.TargetFrameworks is null ? [] : [.. project.TargetFrameworks],
                    AdditionalFiles = new HashSet<RepoPath>(project.AdditionalFiles.Select(root.PathOf)),
                    PackageReferences = new HashSet<string>(project.PackageReferences, StringComparer.OrdinalIgnoreCase),
                    BuildOnlyReferences = [.. project.BuildOnlyReferences.Select(root.PathOf)],
                    EvaluationInputs = new HashSet<RepoPath>(project.EvaluationInputs.Select(root.PathOf)),
                    AssetsFile = root.PathOf(project.AssetsFile),
                    IsTest = project.IsTest,
                    UsesTestingPlatform = project.UsesTestingPlatform,
                    Framework = framework,
                    RequiresContainerRuntime = project.RequiresContainerRuntime,
                    TargetPaths = [.. project.TargetPaths.Select(target => RestoreStoredPath(root, target))],
                    RunSettings = project.RunSettings is null ? null : RestoreStoredPath(root, project.RunSettings),
                    IsExecutable = project.IsExecutable,
                });
            }

            var frontend = new List<FrontendNode>();
            if (stored.Frontend is not null)
            {
                foreach (var storedRoot in stored.Frontend)
                {
                    frontend.Add(new FrontendNode
                    {
                        RootDirectory = root.PathOf(storedRoot.RootDirectory),
                        PackageJsonPath = root.PathOf(storedRoot.PackageJsonPath),
                        Name = storedRoot.Name,
                        PackageManager = storedRoot.PackageManager,
                        TsConfigPaths = [.. storedRoot.TsConfigPaths.Select(root.PathOf)],
                        WorkspaceGlobs = [.. storedRoot.WorkspaceGlobs.Select(root.PathOf)],
                        HasTypeScript = storedRoot.HasTypeScript,
                        HasSvelte = storedRoot.HasSvelte,
                        HasSvelteKit = storedRoot.HasSvelteKit,
                        HasEslint = storedRoot.HasEslint,
                        TestRunner = storedRoot.TestRunner,
                        TypeCheckScript = storedRoot.TypeCheckScript,
                        TestScript = storedRoot.TestScript,
                        LintScript = storedRoot.LintScript,
                        OpenApiArtifacts = [.. storedRoot.OpenApiArtifacts.Select(root.PathOf)],
                    });
                }
            }

            return RepoGraph.FromStored(projects, [], frontend);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or NullReferenceException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Stores <paramref name="graph"/> for <paramref name="root"/> under the key its project files give it, so
    ///     the next engine reads it instead of evaluating. A graph with a project that could not be evaluated is
    ///     not stored, and a write that fails is dropped: the next engine evaluates again.
    /// </summary>
    /// <param name="root">The repository the graph belongs to.</param>
    /// <param name="graph">The evaluated graph to store.</param>
    public static void Store(RepoRoot root, RepoGraph graph)
    {
        if (graph.Failures.Count > 0)
            return;
        try
        {
            var paths = graph.Projects.Select(p => p.Path).ToList();
            if (KeyFor(root, paths) is not { } key)
                return;
            var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var project in graph.Projects)
            {
                foreach (var input in project.EvaluationInputs)
                {
                    if (inputs.ContainsKey(input.Relative))
                        continue;
                    if (!File.Exists(input.Absolute))
                        return;
                    inputs[input.Relative] = HashFile(input.Absolute);
                }
            }

            foreach (var relative in AutoImports(root, paths))
            {
                if (inputs.ContainsKey(relative))
                    continue;
                var absolute = root.PathOf(relative).Absolute;
                if (File.Exists(absolute))
                    inputs[relative] = HashFile(absolute);
            }

            foreach (var relative in LockAndConfigFiles(root, paths))
            {
                if (inputs.ContainsKey(relative))
                    continue;
                var absolute = root.PathOf(relative).Absolute;
                if (File.Exists(absolute))
                    inputs[relative] = HashFile(absolute);
            }

            foreach (var relative in FrontendInputFiles(root, graph.FrontendRoots))
            {
                if (inputs.ContainsKey(relative))
                    continue;
                var absolute = root.PathOf(relative).Absolute;
                if (File.Exists(absolute))
                    inputs[relative] = HashFile(absolute);
            }

            inputs[SdkInputKey] = SdkHash();

            var stored = new StoredGraph(
                FormatVersion,
                Build,
                [.. graph.Projects.OrderBy(p => p.Path.Relative, StringComparer.Ordinal).Select(project => ToStored(root, project))],
                inputs,
                [],
                [.. graph.FrontendRoots.OrderBy(f => f.PackageJsonPath.Relative, StringComparer.Ordinal).Select(frontend => ToStoredFrontend(frontend))]);
            var file = FileFor(root.SharedStateDirectory, key);
            Write(file, JsonSerializer.Serialize(stored, GraphJson.Default.StoredGraph));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or NullReferenceException or InvalidOperationException)
        {
            // The stored graph only saves an evaluation; losing the write costs the next engine that evaluation.
        }
    }

    /// <summary>Deletes every stored key but the two most recently written, so the stored graphs stay bounded with no setting.</summary>
    /// <param name="sharedStateDirectory">The shared directory the stored graphs are kept under, as <see cref="DirectoryFor"/> names it for one repository.</param>
    public static void Prune(string sharedStateDirectory)
    {
        try
        {
            var directory = DirectoryFor(sharedStateDirectory);
            if (!System.IO.Directory.Exists(directory))
                return;
            foreach (var key in System.IO.Directory.EnumerateDirectories(directory).Select(d => (Path: d, Written: LatestWrite(d))).OrderByDescending(k => k.Written).Skip(2).ToList())
            {
                try
                {
                    System.IO.Directory.Delete(key.Path, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The build the stored form names: the Fuse build that evaluated it. An engine of another build evaluates again.</summary>
    private static string Build => typeof(GraphStore).Assembly.GetName().Version?.ToString() ?? "";

    private static StoredProject ToStored(RepoRoot root, ProjectNode project) => new(
        project.Path.Relative,
        project.Name,
        project.Directory.Relative,
        [.. project.References.Select(r => r.Relative).Order(StringComparer.Ordinal)],
        [.. project.Sources.Select(s => s.Relative).Order(StringComparer.Ordinal)],
        [.. project.NonSources.Select(s => s.Relative).Order(StringComparer.Ordinal)],
        [.. project.BuildOnlyReferences.Select(r => r.Relative).Order(StringComparer.Ordinal)],
        [.. project.EvaluationInputs.Select(i => i.Relative).Order(StringComparer.Ordinal)],
        project.AssetsFile.Relative,
        project.IsTest,
        project.UsesTestingPlatform,
        project.Framework.ToString(),
        project.RequiresContainerRuntime,
        [.. project.TargetPaths.Select(target => StorePath(root, target))],
        project.RunSettings is null ? null : StorePath(root, project.RunSettings),
        project.IsExecutable,
        [.. project.AdditionalFiles.Select(a => a.Relative).Order(StringComparer.Ordinal)],
        [.. project.PackageReferences.Order(StringComparer.OrdinalIgnoreCase)],
        project.RootNamespace,
        project.EnableDefaultCompileItems,
        [.. project.ExcludedSources.Select(s => s.Relative).Order(StringComparer.Ordinal)],
        [.. project.AnalyzerConfigFiles.Select(a => a.Relative).Order(StringComparer.Ordinal)],
        [.. project.TargetFrameworks]);

    /// <summary>One stored frontend package: every field of <see cref="FrontendNode"/>, by repository-relative path.</summary>
    private static StoredFrontend ToStoredFrontend(FrontendNode frontend) => new(
        frontend.RootDirectory.Relative,
        frontend.PackageJsonPath.Relative,
        frontend.Name,
        frontend.PackageManager,
        [.. frontend.TsConfigPaths.Select(p => p.Relative).Order(StringComparer.Ordinal)],
        [.. frontend.WorkspaceGlobs.Select(p => p.Relative).Order(StringComparer.Ordinal)],
        frontend.HasTypeScript,
        frontend.HasSvelte,
        frontend.HasSvelteKit,
        frontend.HasEslint,
        frontend.TestRunner,
        frontend.TypeCheckScript,
        frontend.TestScript,
        frontend.LintScript,
        [.. frontend.OpenApiArtifacts.Select(p => p.Relative).Order(StringComparer.Ordinal)]);

    /// <summary>True when a stored input key names a frontend project file, by its file name.</summary>
    private static bool IsFrontendInput(string relative) => PathRules.IsFrontendProjectFile(Path.GetFileName(relative));

    /// <summary>
    ///     Every file whose content decides a frontend discovery for <paramref name="roots"/>: each manifest and leaf
    ///     configuration, the frontend project files in each package directory, the workspace file and lockfiles at
    ///     or above it, and a SvelteKit generated configuration read from disk.
    /// </summary>
    private static List<string> FrontendInputFiles(RepoRoot root, IReadOnlyList<FrontendNode> roots)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var frontend in roots)
        {
            result.Add(frontend.PackageJsonPath.Relative);
            foreach (var configuration in frontend.TsConfigPaths)
                result.Add(configuration.Relative);
            try
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(frontend.RootDirectory.Absolute))
                {
                    if (PathRules.IsFrontendProjectFile(file))
                        result.Add(root.PathOf(file).Relative);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }

            for (string? current = frontend.RootDirectory.Absolute; current is not null && root.Contains(current); current = Path.GetDirectoryName(current))
            {
                foreach (var name in new[] { "pnpm-workspace.yaml", "pnpm-lock.yaml", "package-lock.json", "yarn.lock", "bun.lockb", "bun.lock" })
                {
                    var candidate = Path.Combine(current, name);
                    if (File.Exists(candidate))
                        result.Add(root.PathOf(candidate).Relative);
                }

                if (string.Equals(current, root.Path, StringComparison.Ordinal))
                    break;
            }

            var generated = Path.Combine(frontend.RootDirectory.Absolute, ".svelte-kit", "tsconfig.json");
            if (File.Exists(generated))
                result.Add(root.PathOf(generated).Relative);
        }

        var sorted = result.ToList();
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }

    /// <summary>
    ///     The key the graph of <paramref name="paths"/> is stored under: the project files, the <c>.fuseignore</c>
    ///     file, and the build, hashed. Null when a project file cannot be read, and nothing is stored or read then.
    /// </summary>
    private static string? KeyFor(RepoRoot root, IReadOnlyList<RepoPath> paths)
    {
        try
        {
            var lines = new List<string> { FormatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), Build };
            foreach (var path in paths.OrderBy(p => p.Relative, StringComparer.Ordinal))
            {
                if (!File.Exists(path.Absolute))
                    return null;
                lines.Add("project:" + path.Relative + "=" + HashFile(path.Absolute));
            }

            var ignoreFile = Path.Combine(root.Path, ".fuseignore");
            if (File.Exists(ignoreFile))
                lines.Add("fuseignore:" + HashFile(ignoreFile));

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The hash of every file that decides an evaluation of <paramref name="paths"/> in <paramref name="root"/>:
    ///     the project files, the files MSBuild imports without a project naming them, each project's lock file and
    ///     nuget.config files, and the resolved SDK and MSBuild version. Null when a project file cannot be read.
    ///     <see cref="RepoGraph"/> takes it before an evaluation and again after, and stores only when the two agree.
    /// </summary>
    internal static Dictionary<string, string>? SnapshotInputs(RepoRoot root, IReadOnlyList<RepoPath> paths, IReadOnlyList<string>? knownFiles = null)
    {
        try
        {
            var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                if (!File.Exists(path.Absolute))
                    return null;
                inputs[path.Relative] = HashFile(path.Absolute);
            }

            foreach (var relative in AutoImports(root, paths, knownFiles))
                inputs[relative] = HashFile(root.PathOf(relative).Absolute);
            foreach (var relative in LockAndConfigFiles(root, paths))
                inputs[relative] = HashFile(root.PathOf(relative).Absolute);
            if (knownFiles is not null)
            {
                foreach (var relative in knownFiles)
                {
                    if (!IsFrontendInput(relative) || inputs.ContainsKey(relative))
                        continue;
                    var absolute = root.PathOf(relative).Absolute;
                    if (File.Exists(absolute))
                        inputs[relative] = HashFile(absolute);
                }

                foreach (var relative in knownFiles.Where(r => Path.GetFileName(r).Equals("package.json", StringComparison.OrdinalIgnoreCase)))
                {
                    var directory = Path.GetDirectoryName(root.PathOf(relative).Absolute);
                    if (directory is null)
                        continue;
                    var generated = Path.Combine(directory, ".svelte-kit", "tsconfig.json");
                    if (File.Exists(generated))
                    {
                        var key = root.PathOf(generated).Relative;
                        inputs[key] = HashFile(generated);
                    }
                }
            }

            inputs[SdkInputKey] = SdkHash();
            return inputs;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>True when two input snapshots hash the same files to the same values.</summary>
    internal static bool SnapshotMatches(Dictionary<string, string> before, Dictionary<string, string> after) =>
        before.Count == after.Count && before.All(pair => after.TryGetValue(pair.Key, out var hash) && string.Equals(pair.Value, hash, StringComparison.Ordinal));

    /// <summary>The file names, beside a project file or an ancestor directory, whose content decides how its packages restore.</summary>
    private static readonly string[] LockAndConfigNames = ["packages.lock.json", "nuget.config", "NuGet.config", "NuGet.Config"];

    /// <summary>
    ///     Every lock file and nuget.config that decides an evaluation of <paramref name="paths"/>: each project's
    ///     <c>packages.lock.json</c>, and the nuget.config files in its directory and its ancestors up to the root,
    ///     by repository-relative path.
    /// </summary>
    private static List<string> LockAndConfigFiles(RepoRoot root, IReadOnlyList<RepoPath> paths)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (Path.GetDirectoryName(path.Absolute) is not { } directory || !root.Contains(directory))
                continue;
            var lockFile = Path.Combine(directory, "packages.lock.json");
            if (File.Exists(lockFile))
                result.Add(root.PathOf(lockFile).Relative);
            for (string? current = directory; current is not null && root.Contains(current); current = Path.GetDirectoryName(current))
            {
                foreach (var name in LockAndConfigNames.Skip(1))
                {
                    var candidate = Path.Combine(current, name);
                    if (File.Exists(candidate))
                        result.Add(root.PathOf(candidate).Relative);
                }
            }
        }

        var sorted = result.ToList();
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }

    /// <summary>The hash of the resolved SDK and MSBuild version an evaluation runs on.</summary>
    private static string SdkHash()
    {
        var version = string.Join(";", typeof(ProjectCollection).Assembly.GetName().Version?.ToString() ?? "", Environment.Version.ToString());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version)));
    }

    /// <summary>The stored form of an absolute path: its repository-relative form under the root, or the path itself behind <see cref="AbsolutePrefix"/> outside it.</summary>
    private static string StorePath(RepoRoot root, string absolute) =>
        root.Contains(absolute) ? root.PathOf(absolute).Relative : AbsolutePrefix + absolute;

    /// <summary>The absolute path a stored path names in <paramref name="root"/>.</summary>
    private static string RestoreStoredPath(RepoRoot root, string stored) =>
        stored.StartsWith(AbsolutePrefix, StringComparison.Ordinal) ? stored[AbsolutePrefix.Length..] : root.PathOf(stored).Absolute;

    /// <summary>
    ///     Every file MSBuild imports without a project naming it, by repository-relative path, outside build output,
    ///     found without walking the tree: the well-known names in each project directory of <paramref name="paths"/>
    ///     and its ancestors up to the root, which is where MSBuild looks them up (an ignored such file is found the
    ///     same way, as <c>BlueprintFiles</c> finds it), plus every matching file among <paramref name="knownFiles"/>
    ///     when the caller already listed the tree with git, so one listing answers for the whole cold start.
    /// </summary>
    private static List<string> AutoImports(RepoRoot root, IReadOnlyList<RepoPath> paths, IReadOnlyList<string>? knownFiles = null)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var seenDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            for (string? directory = Path.GetDirectoryName(path.Absolute); directory is not null && root.Contains(directory) && seenDirs.Add(directory); directory = Path.GetDirectoryName(directory))
            {
                foreach (var name in AutoImportNames)
                {
                    var candidate = Path.Combine(directory, name);
                    if (File.Exists(candidate) && !PathRules.IsBuildOutput(root.Path, candidate))
                        result.Add(root.PathOf(candidate).Relative);
                }
            }
        }

        if (knownFiles is not null)
        {
            foreach (var relative in knownFiles)
            {
                if (AutoImportNames.Contains(Path.GetFileName(relative), StringComparer.Ordinal)
                    && !PathRules.IsBuildOutput(root.Path, root.PathOf(relative).Absolute))
                    result.Add(relative);
            }
        }

        var sorted = result.ToList();
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }

    private static string FileFor(string sharedStateDirectory, string key) =>
        Path.Combine(DirectoryFor(sharedStateDirectory), key, "graph.json");

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(SharedRead.AllBytes(path)));

    /// <summary>
    ///     The text <paramref name="file"/> holds, opened for shared reading, so a write from another worktree's
    ///     engine that replaces the file does not fail the read, and the read does not fail that write.
    /// </summary>
    private static string ReadText(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    ///     Writes <paramref name="text"/> to <paramref name="file"/> through a staging file and the key directory's
    ///     write lock, as the baseline store and the summary cache write, so engines of every worktree share the
    ///     stored graph without tearing a file another engine is reading.
    /// </summary>
    private static void Write(string file, string text)
    {
        var staging = file + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
        try
        {
            var directory = Path.GetDirectoryName(file) ?? throw new InvalidOperationException("stored graph file path has no directory.");
            System.IO.Directory.CreateDirectory(directory);
            File.WriteAllText(staging, text);
            using var locked = AcquireWriteLock(directory);
            if (locked is null)
            {
                TryDelete(staging);
                return;
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(staging, file, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(50);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(staging);
        }
    }

    /// <summary>How many times a write waits for another engine's write lock before it drops the write.</summary>
    private const int WriteLockAttempts = 20;

    /// <summary>How long a write waits between write lock attempts.</summary>
    private const int WriteLockRetryMs = 50;

    /// <summary>
    ///     Takes the write lock of <paramref name="directory"/>, waiting while another engine holds it, or null when
    ///     it stays held past the wait. The operating system owns the lock, so an engine that is killed holding it
    ///     releases it at once.
    /// </summary>
    private static FileStream? AcquireWriteLock(string directory)
    {
        var path = Path.Combine(directory, "write.lock");
        for (var attempt = 0; attempt < WriteLockAttempts; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(path))
            {
                Thread.Sleep(WriteLockRetryMs);
            }
        }

        return null;
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>When the key folder was last written to, by its files or itself; a folder that cannot be read counts as the oldest.</summary>
    private static DateTime LatestWrite(string directory)
    {
        try
        {
            var latest = System.IO.Directory.GetLastWriteTimeUtc(directory);
            foreach (var file in System.IO.Directory.EnumerateFiles(directory))
            {
                var written = File.GetLastWriteTimeUtc(file);
                if (written > latest)
                    latest = written;
            }

            return latest;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>One stored project: every field of <see cref="ProjectNode"/>, by repository-relative path.</summary>
    private sealed record StoredProject(string Path, string Name, string Directory, List<string> References, List<string> Sources, List<string> NonSources, List<string> BuildOnlyReferences, List<string> EvaluationInputs, string AssetsFile, bool IsTest, bool UsesTestingPlatform, string Framework, bool RequiresContainerRuntime, List<string> TargetPaths, string? RunSettings, bool IsExecutable, List<string> AdditionalFiles, List<string> PackageReferences, string? RootNamespace = null, bool EnableDefaultCompileItems = true, List<string>? ExcludedSources = null, List<string>? AnalyzerConfigFiles = null, List<string>? TargetFrameworks = null);

    /// <summary>One stored frontend package: every field of <see cref="FrontendNode"/>, by repository-relative path.</summary>
    private sealed record StoredFrontend(string RootDirectory, string PackageJsonPath, string Name, string PackageManager, List<string> TsConfigPaths, List<string> WorkspaceGlobs, bool HasTypeScript, bool HasSvelte, bool HasSvelteKit, bool HasEslint, string TestRunner, string? TypeCheckScript, string? TestScript, string? LintScript, List<string> OpenApiArtifacts);

    /// <summary>One stored graph: its projects, its frontend packages, and the hash of every evaluation input it was evaluated from.</summary>
    private sealed record StoredGraph(int Version, string Build, List<StoredProject>? Projects, Dictionary<string, string>? Inputs, List<string>? Failures, List<StoredFrontend>? Frontend = null);

    [JsonSerializable(typeof(StoredGraph))]
    private sealed partial class GraphJson : JsonSerializerContext
    {
    }
}
