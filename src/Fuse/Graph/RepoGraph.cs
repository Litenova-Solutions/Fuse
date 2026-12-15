using Fuse.Dotnet.Processes;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Telemetry;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
namespace Fuse.Graph;

/// <summary>
///     Every C# project in the repository, evaluated by MSBuild (imports, conditions and globs resolved, no targets
///     run). It answers which projects own a file and which projects depend on a project, without compiling anything.
/// </summary>
internal sealed class RepoGraph
{
    private static readonly string[] TestFrameworkPackages =
        ["xunit", "xunit.v3", "xunit.core", "NUnit", "MSTest", "MSTest.TestFramework", "Microsoft.Testing.Platform", "TUnit", "Microsoft.NET.Test.Sdk"];

    private readonly Dictionary<RepoPath, ProjectNode> _byPath;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _owners;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _directDependents;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _nonSourceOwners;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _additionalFileOwners;
    private readonly HashSet<RepoPath> _excludedSources;

    private RepoGraph(IReadOnlyList<ProjectNode> projects, IReadOnlyList<string> failures)
    {
        Projects = projects;
        Failures = failures;
        _byPath = projects.ToDictionary(p => p.Path);
        _owners = [];
        _nonSourceOwners = [];
        _additionalFileOwners = [];
        _excludedSources = [];
        _directDependents = projects.ToDictionary(p => p.Path, _ => new List<ProjectNode>());
        foreach (var project in projects)
        {
            foreach (var source in project.Sources)
            {
                if (!_owners.TryGetValue(source, out var list))
                    _owners[source] = list = [];
                list.Add(project);
            }

            foreach (var excluded in project.ExcludedSources)
                _excludedSources.Add(excluded);

            foreach (var nonSource in project.NonSources)
            {
                if (!_nonSourceOwners.TryGetValue(nonSource, out var nonSourceList))
                    _nonSourceOwners[nonSource] = nonSourceList = [];
                nonSourceList.Add(project);
            }

            foreach (var additional in project.AdditionalFiles)
            {
                if (!_additionalFileOwners.TryGetValue(additional, out var additionalList))
                    _additionalFileOwners[additional] = additionalList = [];
                additionalList.Add(project);
            }

            foreach (var reference in project.References)
            {
                if (_directDependents.TryGetValue(reference, out var dependents))
                    dependents.Add(project);
            }
        }
    }

    public IReadOnlyList<ProjectNode> Projects { get; }

    /// <summary>One line per project that could not be evaluated.</summary>
    public IReadOnlyList<string> Failures { get; }

    /// <summary>The project whose file is <paramref name="projectPath"/>, or null when no evaluated project has it.</summary>
    public ProjectNode? Find(RepoPath projectPath) => _byPath.GetValueOrDefault(projectPath);

    /// <summary>
    ///     The projects that compile <paramref name="path"/>. A file created after evaluation belongs to the deepest
    ///     project directory containing it, unless that project disables the default compile items or an evaluation
    ///     excluded the file, in which case no project owns it through the directory fallback.
    /// </summary>
    public IReadOnlyList<ProjectNode> OwnersOf(RepoPath path)
    {
        if (_owners.TryGetValue(path, out var owners))
            return owners;
        // A source that a project names as a non-source, such as a .cs file shipped as Content, is not compiled.
        // A source an evaluation left out, such as one a Compile Remove names, is not compiled either.
        if (!PathRules.IsSource(path.Absolute) || _nonSourceOwners.ContainsKey(path) || _excludedSources.Contains(path))
            return [];
        ProjectNode? best = null;
        foreach (var project in Projects)
        {
            if (path.IsUnder(project.Directory) && (best is null || project.Directory.Absolute.Length > best.Directory.Absolute.Length))
                best = project;
        }

        // A new file belongs to the deepest project directory holding it, unless it sits in build output, or that
        // project takes its compile items only as named and did not name this file.
        return best is null || !best.EnableDefaultCompileItems || PathRules.IsBuildOutput(best.Directory.Absolute, path.Absolute) ? [] : [best];
    }

    /// <summary>True when an evaluation left <paramref name="path"/> out of every project's compile items although it sits under a project directory.</summary>
    public bool IsExcludedSource(RepoPath path) => _excludedSources.Contains(path);


    /// <summary>The projects whose MSBuild items name <paramref name="path"/> as a non-C# file they use.</summary>
    public IReadOnlyList<ProjectNode> NonSourceOwnersOf(RepoPath path) =>
        _nonSourceOwners.TryGetValue(path, out var owners) ? owners : [];

    /// <summary>The projects that pass <paramref name="path"/> to their analyzers as an <c>AdditionalFiles</c> item.</summary>
    public IReadOnlyList<ProjectNode> AdditionalFileOwnersOf(RepoPath path) =>
        _additionalFileOwners.TryGetValue(path, out var owners) ? owners : [];

    /// <summary>True when some project passes <paramref name="path"/> to its analyzers as an <c>AdditionalFiles</c> item.</summary>
    public bool IsAdditionalFile(RepoPath path) => _additionalFileOwners.ContainsKey(path);

    /// <summary>The deepest project whose directory holds <paramref name="path"/>, or null when no project directory holds it or it sits in build output.</summary>
    public ProjectNode? ContainingProject(RepoPath path)
    {
        ProjectNode? best = null;
        foreach (var project in Projects)
        {
            if (path.IsUnder(project.Directory) && (best is null || project.Directory.Absolute.Length > best.Directory.Absolute.Length))
                best = project;
        }

        return best is null || PathRules.IsBuildOutput(best.Directory.Absolute, path.Absolute) ? null : best;
    }

    /// <summary>Every project that references <paramref name="project"/>, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> DependentsOf(ProjectNode project)
    {
        var result = new List<ProjectNode>();
        var seen = new HashSet<RepoPath> { project.Path };
        var queue = new Queue<ProjectNode>([project]);
        while (queue.Count > 0)
        {
            foreach (var dependent in _directDependents[queue.Dequeue().Path])
            {
                if (seen.Add(dependent.Path))
                {
                    result.Add(dependent);
                    queue.Enqueue(dependent);
                }
            }
        }

        return result;
    }

    /// <summary><paramref name="project"/> and every project it references, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> ClosureOf(ProjectNode project)
    {
        var result = new List<ProjectNode>();
        var seen = new HashSet<RepoPath>();
        var stack = new Stack<ProjectNode>([project]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current.Path))
                continue;
            result.Add(current);
            foreach (var reference in current.References)
            {
                if (_byPath.TryGetValue(reference, out var node))
                    stack.Push(node);
            }
        }

        return result;
    }

    /// <summary>
    ///     The graph the stored form holds for <paramref name="projects"/>, for <see cref="GraphStore"/> alone.
    ///     Its owners, dependents and closures are derived as an evaluated graph's are.
    /// </summary>
    internal static RepoGraph FromStored(IReadOnlyList<ProjectNode> projects, IReadOnlyList<string> failures) =>
        new(projects, failures);

    /// <summary>
    ///     Every project file git knows about (tracked or untracked, not ignored) that discovery keeps, evaluated, or
    ///     read from the stored graph (<see cref="GraphStore"/>) when the project files and their imports are as they
    ///     were when it was stored, so a fresh engine answers without evaluating again. A project matched by
    ///     <c>.fuseignore</c>, a template project, or a tokenized placeholder project is skipped with one line in the
    ///     engine log.
    /// </summary>
    public static Task<RepoGraph> EvaluateAsync(RepoRoot root, CancellationToken cancellationToken) =>
        EvaluateAsync(root, log: null, cancellationToken);

    /// <summary>
    ///     Every project file git knows about that discovery keeps, evaluated with <paramref name="log"/> receiving
    ///     one line per skipped project; without it the line goes to the engine log file.
    /// </summary>
    public static async Task<RepoGraph> EvaluateAsync(RepoRoot root, Action<string>? log, CancellationToken cancellationToken)
    {
        // -z gives one NUL-separated path per project file, exactly as it is on disk; without it git C-quotes a path that
        // holds a quote, a backslash or a control character, and the two are not the same string.
        var listing = await ProcessRunner.RunAsync(
            "git",
            ["-c", "core.quotepath=off", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "*.csproj"],
            root.Path,
            cancellationToken).ConfigureAwait(false);
        if (listing.ExitCode != 0)
            throw new FuseException(ErrorCode.LoadFailed, $"git cannot list the repository's files ({listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()}); see `git status`");
        var ignore = FuseIgnore.Read(root);
        var candidates = listing.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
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

        // Registered before the stored graph is read too: the workspace loads projects through MSBuild either way.
        MsBuildSetup.EnsureRegistered();
        if (GraphStore.TryLoad(root, paths) is { } stored)
            return stored;
        // The evaluation inputs are hashed before the evaluation and again after it. An input that changed while
        // MSBuild was reading the projects can leave the graph torn between two evaluations, so it is not stored.
        var before = GraphStore.SnapshotInputs(root, paths);
        var graph = Evaluate(root, paths, cancellationToken);
        if (before is not null
            && GraphStore.SnapshotInputs(root, [.. graph.Projects.Select(p => p.Path)]) is { } after
            && GraphStore.SnapshotMatches(before, after))
            GraphStore.Store(root, graph);
        return graph;
    }

    private static string? ReasonToSkip(RepoRoot root, FuseIgnore ignore, RepoPath candidate)
    {
        if (ignore.Ignores(candidate))
            return "matched .fuseignore";
        if (RepoProbe.IsTemplateProject(root, candidate))
            return "template project with .template.config";
        if (RepoProbe.IsTokenizedProject(candidate))
            return "unrestored placeholder project";
        return null;
    }

    private static RepoGraph Evaluate(RepoRoot root, List<RepoPath> paths, CancellationToken cancellationToken)
    {
        // Evaluation is CPU-bound and independent per project. A ProjectCollection is not thread-safe, so each worker
        // evaluates with its own; results keep the input order so the graph is deterministic.
        var nodes = new ProjectNode?[paths.Count];
        var failures = new string?[paths.Count];
        var collections = new System.Collections.Concurrent.ConcurrentBag<ProjectCollection>();
        using var local = new ThreadLocal<ProjectCollection>(() =>
        {
            var collection = new ProjectCollection();
            collections.Add(collection);
            return collection;
        });
        try
        {
            Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken }, i =>
            {
                try
                {
                    nodes[i] = EvaluateOne(root, local.Value ?? throw new InvalidOperationException("project collection is missing."), paths[i]);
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

        return new RepoGraph([.. nodes.OfType<ProjectNode>()], [.. failures.OfType<string>()]);
    }

    private static ProjectNode EvaluateOne(RepoRoot root, ProjectCollection collection, RepoPath path)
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
            return ToNode(root, evaluations);
        }
        finally
        {
            foreach (var evaluation in evaluations)
                collection.UnloadProject(evaluation);
        }
    }

    private static ProjectNode ToNode(RepoRoot root, List<Project> evaluations)
    {
        var project = evaluations[0];
        var dir = project.DirectoryPath;
        RepoPath Full(string include) => root.PathOf(System.IO.Path.Combine(dir, include));

        var path = root.PathOf(project.FullPath);
        var sources = new HashSet<RepoPath>();
        var nonSources = new HashSet<RepoPath>();
        var additionalFiles = new HashSet<RepoPath>();
        var buildOnlyReferences = new HashSet<RepoPath>();
        var references = new HashSet<RepoPath>();
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputs = new HashSet<RepoPath> { path };
        var isTestProperty = false;
        var isTestingPlatformApplication = false;
        var enableDefaultCompileItems = true;
        var analyzerConfigItems = new HashSet<RepoPath>();
        var targetFrameworks = new List<string>();
        foreach (var evaluation in evaluations)
        {
            // The outer evaluation of a multi-targeted project names no single framework; each inner
            // evaluation names its own in TargetFramework, and a single-targeted outer evaluation names its one.
            var evaluatedFramework = evaluation.GetPropertyValue("TargetFramework").Trim();
            if (evaluatedFramework.Length > 0 && !targetFrameworks.Contains(evaluatedFramework, StringComparer.OrdinalIgnoreCase))
                targetFrameworks.Add(evaluatedFramework);
            foreach (var item in evaluation.GetItems("Compile"))
                sources.Add(Full(item.EvaluatedInclude));
            foreach (var itemType in new[] { "Content", "None", "RazorComponent", "AdditionalFiles" })
            {
                foreach (var item in evaluation.GetItems(itemType))
                {
                    if (PathRules.IsRazorSource(item.EvaluatedInclude))
                        sources.Add(Full(item.EvaluatedInclude));
                }
            }

            foreach (var item in evaluation.GetItems("EmbeddedResource"))
            {
                if (item.EvaluatedInclude.Length > 0 && !PathRules.IsRazorSource(item.EvaluatedInclude))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            foreach (var item in evaluation.GetItems("Content"))
            {
                if (item.EvaluatedInclude.Length > 0 && !PathRules.IsRazorSource(item.EvaluatedInclude))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            foreach (var item in evaluation.GetItems("AdditionalFiles"))
            {
                if (item.EvaluatedInclude.Length == 0)
                    continue;
                additionalFiles.Add(Full(item.EvaluatedInclude));
                if (!PathRules.IsRazorSource(item.EvaluatedInclude))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            foreach (var item in evaluation.GetItems("None"))
            {
                var copy = item.GetMetadataValue("CopyToOutputDirectory");
                // A None item that copies to the output is a file the project uses without compiling it. A source a
                // project names only as None, with no copy, is one it keeps without compiling: a non-source either way,
                // and the ExceptWith below keeps a file the project also compiles a source.
                if (item.EvaluatedInclude.Length > 0 && !PathRules.IsRazorSource(item.EvaluatedInclude)
                    && ((copy.Length > 0 && !copy.Equals("Never", StringComparison.OrdinalIgnoreCase)) || PathRules.IsSource(item.EvaluatedInclude)))
                    nonSources.Add(Full(item.EvaluatedInclude));
            }

            // MSBuild passes EditorConfigFiles items to the compiler as analyzerconfig arguments; a
            // project names a custom one (such as StyleRules.editorconfig) with that item type.
            foreach (var itemType in new[] { "EditorConfigFiles", "AnalyzerConfigFiles" })
            {
                foreach (var item in evaluation.GetItems(itemType))
                {
                    if (item.EvaluatedInclude.Length > 0)
                        analyzerConfigItems.Add(Full(item.EvaluatedInclude));
                }
            }

            foreach (var item in evaluation.GetItems("ProjectReference"))
            {
                if (item.GetMetadataValue("ReferenceOutputAssembly").Equals("false", StringComparison.OrdinalIgnoreCase))
                    buildOnlyReferences.Add(Full(item.EvaluatedInclude));
            }

            references.UnionWith(evaluation.GetItems("ProjectReference").Select(i => Full(i.EvaluatedInclude)));
            packages.UnionWith(evaluation.GetItems("PackageReference").Select(i => i.EvaluatedInclude));
            if (evaluation.GetPropertyValue("EnableDefaultCompileItems").Equals("false", StringComparison.OrdinalIgnoreCase))
                enableDefaultCompileItems = false;
            isTestProperty |= evaluation.GetPropertyValue("IsTestProject").Equals("true", StringComparison.OrdinalIgnoreCase);
            isTestingPlatformApplication |= evaluation.GetPropertyValue("IsTestingPlatformApplication").Equals("true", StringComparison.OrdinalIgnoreCase)
                                            && !evaluation.GetPropertyValue("UseMicrosoftTestingPlatformRunner").Equals("false", StringComparison.OrdinalIgnoreCase);
            foreach (var import in evaluation.Imports)
            {
                // Most imports are the SDK's, outside the repository; testing the spelling first keeps them from
                // costing a file system call each.
                var importPath = import.ImportedProject.FullPath;
                if (root.Contains(importPath)
                    && !importPath.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    inputs.Add(root.PathOf(importPath));
            }
        }

        // A file the project compiles is a source even when another item also names it.
        nonSources.ExceptWith(sources);
        var excludedSources = ExcludedSourcesOf(root, dir, sources, additionalFiles);
        var analyzerConfigFiles = AnalyzerConfigFilesOf(root, dir, sources, additionalFiles, analyzerConfigItems);
        var isTest = isTestProperty || packages.Any(p => TestFrameworkPackages.Contains(p, StringComparer.OrdinalIgnoreCase));
        // The project itself says whether it is a platform test application; global.json only decides how dotnet test
        // reaches it, which the client reads when it runs the plan.
        var isTestingPlatform = isTestingPlatformApplication;
        var framework = FrameworkOf(packages);
        var requiresContainerRuntime = InfraOf(packages);
        var targetPaths = evaluations.Select(e => e.GetPropertyValue("TargetPath").Trim())
            .Where(t => t.Length > 0)
            .Select(t => System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, t)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var outputType = evaluations.Select(e => e.GetPropertyValue("OutputType")).FirstOrDefault(o => o.Length > 0) ?? "";
        var isWeb = evaluations.Any(e => e.GetPropertyValue("UsingMicrosoftNETSdkWeb").Equals("true", StringComparison.OrdinalIgnoreCase));

        var assets = project.GetPropertyValue("ProjectAssetsFile");
        var runSettings = evaluations.Select(e => e.GetPropertyValue("RunSettingsFilePath").Trim()).FirstOrDefault(s => s.Length > 0);
        var projectName = System.IO.Path.GetFileNameWithoutExtension(project.FullPath);
        var rootNamespace = evaluations.Select(e => e.GetPropertyValue("RootNamespace").Trim()).FirstOrDefault(r => r.Length > 0);
        if (string.IsNullOrEmpty(rootNamespace))
            rootNamespace = SanitizeNamespace(projectName);
        return new ProjectNode
        {
            Path = path,
            Name = projectName,
            RootNamespace = rootNamespace,
            Directory = root.PathOf(dir.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)),
            References = [.. references],
            Sources = sources,
            NonSources = nonSources,
            EnableDefaultCompileItems = enableDefaultCompileItems,
            ExcludedSources = excludedSources,
            AnalyzerConfigFiles = analyzerConfigFiles,
            TargetFrameworks = targetFrameworks,
            AdditionalFiles = additionalFiles,
            PackageReferences = packages,
            BuildOnlyReferences = [.. buildOnlyReferences],
            EvaluationInputs = inputs,
            AssetsFile = Full(string.IsNullOrEmpty(assets) ? System.IO.Path.Combine("obj", "project.assets.json") : assets),
            IsTest = isTest,
            UsesTestingPlatform = isTestingPlatform,
            Framework = framework,
            RequiresContainerRuntime = requiresContainerRuntime,
            TargetPaths = targetPaths,
            RunSettings = runSettings is null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, runSettings)),
            IsExecutable = !isTest && (outputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) || outputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase) || isWeb),
        };
    }

    /// <summary>
    ///     The source files under <paramref name="directory"/> that no evaluation named as a Compile, Razor or
    ///     AdditionalFiles item, outside build output. A file a <c>Compile Remove</c> takes out is one of them, so it
    ///     never falls back to this project through its directory.
    /// </summary>
    private static List<RepoPath> ExcludedSourcesOf(RepoRoot root, string directory, HashSet<RepoPath> sources, HashSet<RepoPath> additionalFiles)
    {
        var excluded = new List<RepoPath>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (!PathRules.IsSource(file) || PathRules.IsBuildOutput(directory, file))
                    continue;
                var relative = Path.GetRelativePath(directory, file);
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s.Equals(".git", StringComparison.Ordinal)))
                    continue;
                var path = root.PathOf(file);
                if (!sources.Contains(path) && !additionalFiles.Contains(path))
                    excluded.Add(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A directory that cannot be listed contributes the files already found; the compile-items flag still
            // keeps a later file out of a project that names its sources itself.
        }

        excluded.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return excluded;
    }

    /// <summary>
    ///     The analyzer configuration files that set options for this project's sources: the ones an evaluation names,
    ///     the editorconfig and globalconfig files among its AdditionalFiles, and the <c>.editorconfig</c> and
    ///     <c>.globalconfig</c> files in the project directory, each source's directory and their ancestors up to the
    ///     repository root, which is where option lookup finds them.
    /// </summary>
    private static List<RepoPath> AnalyzerConfigFilesOf(RepoRoot root, string directory, HashSet<RepoPath> sources, HashSet<RepoPath> additionalFiles, HashSet<RepoPath> analyzerConfigItems)
    {
        var found = new HashSet<RepoPath>(analyzerConfigItems);
        foreach (var additional in additionalFiles)
        {
            var name = additional.FileName;
            if (name.Equals(".editorconfig", StringComparison.Ordinal) || name.EndsWith(".globalconfig", StringComparison.Ordinal))
                found.Add(additional);
        }

        var seenDirs = new HashSet<string>(StringComparer.Ordinal);
        void Collect(string start)
        {
            for (string? current = start; current is not null && root.Contains(current) && seenDirs.Add(current); current = Path.GetDirectoryName(current))
            {
                foreach (var name in new[] { ".editorconfig", ".globalconfig" })
                {
                    var candidate = Path.Combine(current, name);
                    if (File.Exists(candidate))
                        found.Add(root.PathOf(candidate));
                }
            }
        }

        Collect(directory);
        foreach (var source in sources)
        {
            if (Path.GetDirectoryName(source.Absolute) is { } sourceDir && root.Contains(sourceDir))
                Collect(sourceDir);
        }

        var result = found.ToList();
        result.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.Ordinal));
        return result;
    }

    /// <summary>True when <paramref name="packages"/> name a Testcontainers package, whose tests need a container runtime running.</summary>
    private static bool InfraOf(HashSet<string> packages) =>
        packages.Any(p => p.Equals("Testcontainers", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Testcontainers.", StringComparison.OrdinalIgnoreCase));

    /// <summary>The test framework <paramref name="packages"/> name, or <see cref="TestFramework.Unknown"/> when none of them is one Fuse knows.</summary>
    private static TestFramework FrameworkOf(HashSet<string> packages)
    {
        if (packages.Any(p => p.Equals("xunit.v3", StringComparison.OrdinalIgnoreCase) || p.StartsWith("xunit.v3.", StringComparison.OrdinalIgnoreCase)))
            return TestFramework.XUnit;
        if (packages.Any(p => p.Equals("TUnit", StringComparison.OrdinalIgnoreCase) || p.StartsWith("TUnit.", StringComparison.OrdinalIgnoreCase)))
            return TestFramework.TUnit;
        if (packages.Contains("MSTest") || packages.Contains("MSTest.Sdk") || packages.Contains("MSTest.TestFramework") || packages.Contains("MSTest.TestAdapter"))
            return TestFramework.MSTest;
        return packages.Contains("NUnit") || packages.Contains("NUnit3TestAdapter") ? TestFramework.NUnit : TestFramework.Unknown;
    }

    /// <summary>Sanitizes a fallback project name into a dotted C# namespace when MSBuild reports no <c>RootNamespace</c>.</summary>
    private static string SanitizeNamespace(string projectName)
    {
        var segments = projectName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var chars = segments[i].Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
            var segment = new string(chars);
            segments[i] = segment.Length > 0 && char.IsDigit(segment[0]) ? "_" + segment : segment;
        }

        return string.Join('.', segments);
    }
}
