using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     Every C# project in the repository, evaluated by MSBuild (imports, conditions and globs resolved, no targets
///     run). It answers which projects own a file and which projects depend on a project, without compiling anything.
///     Ownership and reachability answers read the <see cref="ProjectGraphIndex"/> built from the project list;
///     evaluation itself is <see cref="RepoGraphEvaluator"/>'s work.
/// </summary>
internal sealed class RepoGraph
{
    private readonly ProjectGraphIndex _index;

    internal RepoGraph(IReadOnlyList<ProjectNode> projects, IReadOnlyList<string> failures, IReadOnlyList<FrontendNode>? frontendRoots)
    {
        Projects = projects;
        Failures = failures;
        FrontendRoots = frontendRoots ?? [];
        _index = new ProjectGraphIndex(projects);
    }

    /// <summary>True when the closure bitset of the project at <paramref name="from"/> holds the project at <paramref name="to"/>.</summary>
    internal bool ClosureReaches(int from, int to) => _index.ClosureReaches(from, to);

    /// <summary>True when the dependents bitset of the project at <paramref name="from"/> holds the project at <paramref name="to"/>.</summary>
    internal bool DependentsReach(int from, int to) => _index.DependentsReach(from, to);

    public IReadOnlyList<ProjectNode> Projects { get; }

    /// <summary>One line per project that could not be evaluated.</summary>
    public IReadOnlyList<string> Failures { get; }

    /// <summary>Every frontend package discovery found, by its <c>package.json</c> path.</summary>
    public IReadOnlyList<FrontendNode> FrontendRoots { get; }

    /// <summary>The project whose file is <paramref name="projectPath"/>, or null when no evaluated project has it.</summary>
    public ProjectNode? Find(RepoPath projectPath) => _index.Find(projectPath);

    /// <summary>
    ///     The projects that compile <paramref name="path"/>. A file created after evaluation belongs to the deepest
    ///     project directory containing it, unless that project disables the default compile items or an evaluation
    ///     excluded the file, in which case no project owns it through the directory fallback.
    /// </summary>
    public IReadOnlyList<ProjectNode> OwnersOf(RepoPath path) => _index.OwnersOf(path);

    /// <summary>True when an evaluation left <paramref name="path"/> out of every project's compile items although it sits under a project directory.</summary>
    public bool IsExcludedSource(RepoPath path) => _index.IsExcludedSource(path);

    /// <summary>The projects whose MSBuild items name <paramref name="path"/> as a non-C# file they use.</summary>
    public IReadOnlyList<ProjectNode> NonSourceOwnersOf(RepoPath path) => _index.NonSourceOwnersOf(path);

    /// <summary>The projects that pass <paramref name="path"/> to their analyzers as an <c>AdditionalFiles</c> item.</summary>
    public IReadOnlyList<ProjectNode> AdditionalFileOwnersOf(RepoPath path) => _index.AdditionalFileOwnersOf(path);

    /// <summary>True when some project passes <paramref name="path"/> to its analyzers as an <c>AdditionalFiles</c> item.</summary>
    public bool IsAdditionalFile(RepoPath path) => _index.IsAdditionalFile(path);

    /// <summary>
    ///     The frontend packages whose directory holds <paramref name="path"/>, deepest first, so the first entry is
    ///     the package a file is checked as a member of. A file in a nested package belongs to that package and to the
    ///     workspace package above it; sharding takes the deepest.
    /// </summary>
    public IReadOnlyList<FrontendNode> FrontendOwnersOf(RepoPath path) =>
        [.. FrontendRoots.Where(root => path.IsUnder(root.RootDirectory))
            .OrderByDescending(root => root.RootDirectory.Relative.Length)];

    /// <summary>The deepest project whose directory holds <paramref name="path"/>, or null when no project directory holds it or it sits in build output.</summary>
    public ProjectNode? ContainingProject(RepoPath path) => _index.ContainingProject(path);

    /// <summary>Every project that references <paramref name="project"/>, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> DependentsOf(ProjectNode project) => _index.DependentsOf(project);

    /// <summary><paramref name="project"/> and every project it references, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> ClosureOf(ProjectNode project) => _index.ClosureOf(project);

    /// <summary>
    ///     The graph the stored form holds for <paramref name="projects"/>, for <see cref="GraphStore"/> alone.
    ///     Its owners, dependents and closures are derived as an evaluated graph's are.
    /// </summary>
    internal static RepoGraph FromStored(IReadOnlyList<ProjectNode> projects, IReadOnlyList<string> failures) =>
        new(projects, failures, null);

    /// <summary>The stored graph with its frontend packages, for <see cref="GraphStore"/> alone.</summary>
    internal static RepoGraph FromStored(IReadOnlyList<ProjectNode> projects, IReadOnlyList<string> failures, IReadOnlyList<FrontendNode> frontendRoots) =>
        new(projects, failures, frontendRoots);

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
    public static Task<RepoGraph> EvaluateAsync(RepoRoot root, Action<string>? log, CancellationToken cancellationToken) =>
        new RepoGraphEvaluator().EvaluateAsync(root, log, cancellationToken);
}
