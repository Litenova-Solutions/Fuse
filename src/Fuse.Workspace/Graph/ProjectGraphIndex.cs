using Fuse.Paths;
namespace Fuse.Graph;

/// <summary>
///     The indexes over one evaluated graph's projects: which project owns each source file, which projects each
///     project references are held by, and the precomputed reachability between projects. Built once from the
///     project list; every answer a <see cref="RepoGraph"/> gives about ownership or reachability reads here.
/// </summary>
internal sealed class ProjectGraphIndex
{
    private readonly Dictionary<RepoPath, ProjectNode> _byPath;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _owners;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _directDependents;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _nonSourceOwners;
    private readonly Dictionary<RepoPath, List<ProjectNode>> _additionalFileOwners;
    private readonly HashSet<RepoPath> _excludedSources;
    private readonly ProjectDirectoryTrie _directoryTrie;
    private readonly GraphReachability _reachability;

    public ProjectGraphIndex(IReadOnlyList<ProjectNode> projects)
    {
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

        _directoryTrie = new ProjectDirectoryTrie(projects);
        _reachability = new GraphReachability(projects, _byPath, _directDependents);
    }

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
        var best = _directoryTrie.DeepestContaining(path);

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
        var best = _directoryTrie.DeepestContaining(path);
        return best is null || PathRules.IsBuildOutput(best.Directory.Absolute, path.Absolute) ? null : best;
    }

    /// <summary>Every project that references <paramref name="project"/>, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> DependentsOf(ProjectNode project) => _reachability.DependentsOf(project);

    /// <summary><paramref name="project"/> and every project it references, directly or transitively.</summary>
    public IReadOnlyList<ProjectNode> ClosureOf(ProjectNode project) => _reachability.ClosureOf(project);

    /// <summary>True when the closure of the project at <paramref name="from"/> holds the project at <paramref name="to"/>.</summary>
    internal bool ClosureReaches(int from, int to) => _reachability.ClosureReaches(from, to);

    /// <summary>True when the dependents of the project at <paramref name="from"/> hold the project at <paramref name="to"/>.</summary>
    internal bool DependentsReach(int from, int to) => _reachability.DependentsReach(from, to);
}
