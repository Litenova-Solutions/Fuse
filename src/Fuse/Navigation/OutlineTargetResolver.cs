using Fuse.Failures;
using Fuse.Graph;
using Fuse.Navigation.Model;
using Fuse.Paths;
namespace Fuse.Navigation;

/// <summary>
/// Expands the files, directories, glob patterns and project filter of an outline scope into the C# files it
/// covers: an explicit file as named, a directory by the C# files under it, a glob matched against the working
/// tree, and a project by the C# sources its graph node compiles. Ignore rules and build output never expand. A
/// scope that would outline nothing, or more than its mode covers, is refused instead of answering empty.
/// </summary>
internal sealed class OutlineTargetResolver
{
    /// <summary>The most C# files one skeleton outline covers; past it the caller names a narrower path or passes types mode.</summary>
    public const int MaxFiles = 200;

    /// <summary>The most C# files one types-only outline covers; past it the caller names a narrower path.</summary>
    public const int MaxFilesTypesOnly = 1000;

    private readonly RepoRoot _root;
    private readonly RepoGraph _graph;

    /// <summary>Expands outline scopes against <paramref name="root"/> and <paramref name="graph"/>.</summary>
    public OutlineTargetResolver(RepoRoot root, RepoGraph graph)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        _root = root;
        _graph = graph;
    }

    /// <summary>The C# files <paramref name="scope"/> covers, de-duplicated and sorted by repository-relative path.</summary>
    /// <exception cref="FuseException">The scope names nothing, matches no C# file, or matches more than its mode covers.</exception>
    public IReadOnlyList<RepoPath> Resolve(OutlineScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        if (scope.Paths.Count == 0 && string.IsNullOrWhiteSpace(scope.Project))
            throw new FuseException(ErrorCode.InvalidPath, "outline names no file, directory, or pattern and no project; name at least one path or pass --project <name-or-path>");
        var union = new HashSet<RepoPath>();
        var explicitNonCSharp = new List<string>();
        if (!string.IsNullOrWhiteSpace(scope.Project))
            union.UnionWith(FromProject(scope.Project));
        foreach (var spec in scope.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(spec))
                throw new FuseException(ErrorCode.InvalidPath, "outline names an empty path; name each file, directory, or pattern by its path");
            if (spec.Contains('*') || spec.Contains('?'))
                union.UnionWith(FromGlob(spec));
            else if (Directory.Exists(Absolute(spec)))
                union.UnionWith(FromDirectory(spec));
            else
                AddFile(spec, union, explicitNonCSharp);
        }

        var files = union.OrderBy(p => p.Relative, StringComparer.Ordinal).ToList();
        if (files.Count == 0)
            throw NoMatch(scope, explicitNonCSharp);
        var limit = scope.Mode == OutlineMode.TypesOnly ? MaxFilesTypesOnly : MaxFiles;
        if (files.Count > limit)
            throw new FuseException(ErrorCode.InvalidPath, TooMany(files.Count, limit, scope.Mode));
        return files;
    }

    /// <summary>The C# sources of the project <paramref name="spec"/> names by project name or <c>.csproj</c> path.</summary>
    /// <exception cref="FuseException">No project matches, or the match compiles no C# file.</exception>
    private List<RepoPath> FromProject(string spec)
    {
        var name = spec.Trim();
        ProjectNode? match = null;
        foreach (var project in _graph.Projects)
        {
            if (project.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                match = project;
                break;
            }
        }

        if (match is null)
        {
            try
            {
                var wanted = _root.PathOfNamed(Absolute(name));
                foreach (var project in _graph.Projects)
                {
                    if (project.Path == wanted)
                    {
                        match = project;
                        break;
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
            }
        }

        if (match is null)
            throw new FuseException(ErrorCode.InvalidPath, $"outline names no project \"{name}\"; name a project name or a .csproj path");
        var files = match.Sources.Where(IsCSharp).ToList();
        if (files.Count == 0)
            throw new FuseException(ErrorCode.InvalidPath, $"project \"{match.Name}\" named in the outline has no C# file");
        return files;
    }

    /// <summary>The C# files under the working tree that <paramref name="spec"/> matches.</summary>
    /// <exception cref="FuseException">The pattern is not a pattern, or it matches no C# file.</exception>
    private List<RepoPath> FromGlob(string spec)
    {
        var display = Display(spec);
        if (!PathPattern.Normalize(ToRepoRelative(spec, display), out var pattern))
            throw new FuseException(ErrorCode.InvalidPath, $"\"{display}\" named in the outline is not a valid path pattern; use forward slashes, * and ? inside a segment, ** as a whole segment, no .. segment");
        var ignore = FuseIgnore.Read(_root);
        var matched = new List<RepoPath>();
        foreach (var absolute in EnumerateCSharp(_root.Path))
        {
            var path = _root.PathOf(absolute);
            if (ignore.Ignores(path))
                continue;
            if (PathPattern.Matches(pattern, path.Relative))
                matched.Add(path);
        }

        if (matched.Count == 0)
            throw new FuseException(ErrorCode.InvalidPath, $"\"{display}\" named in the outline matches no C# file in this repository");
        return matched;
    }

    /// <summary>The C# files under the directory <paramref name="spec"/> names, skipping ignore rules and build output.</summary>
    /// <exception cref="FuseException">The directory holds no C# file.</exception>
    private List<RepoPath> FromDirectory(string spec)
    {
        var absolute = Absolute(spec);
        RepoPath directory;
        try
        {
            directory = _root.PathOfNamed(absolute);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new FuseException(ErrorCode.InvalidPath, $"\"{spec}\" named in the outline is not a valid path");
        }

        if (!_root.Contains(directory.Absolute))
            throw new FuseException(ErrorCode.InvalidPath, $"\"{Display(spec)}\" named in the outline is outside this repository; name a directory inside it");
        var ignore = FuseIgnore.Read(_root);
        var matched = new List<RepoPath>();
        foreach (var file in EnumerateCSharp(directory.Absolute))
        {
            var path = _root.PathOf(file);
            if (!ignore.Ignores(path))
                matched.Add(path);
        }

        if (matched.Count == 0)
            throw new FuseException(ErrorCode.InvalidPath, $"\"{Display(spec)}\" named in the outline matches no C# file in this repository");
        return matched;
    }

    /// <summary>Adds the explicit file <paramref name="spec"/> names; a non-C# file is noted for the empty-scope refusal.</summary>
    /// <exception cref="FuseException">The path is not a path, leaves the repository, or names no file on disk.</exception>
    private void AddFile(string spec, HashSet<RepoPath> union, List<string> explicitNonCSharp)
    {
        var absolute = Absolute(spec);
        RepoPath path;
        try
        {
            path = _root.PathOfNamed(absolute);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new FuseException(ErrorCode.InvalidPath, $"\"{spec}\" named in the outline is not a valid path");
        }

        if (!_root.Contains(path.Absolute))
            throw new FuseException(ErrorCode.InvalidPath, $"\"{Display(spec)}\" named in the outline is outside this repository; name a file inside it");
        if (!IsCSharp(path))
        {
            explicitNonCSharp.Add(Display(spec));
            return;
        }

        if (!File.Exists(path.Absolute))
            throw new FuseException(ErrorCode.InvalidPath, $"\"{Display(spec)}\" named in the outline matches no C# file in this repository");
        union.Add(path);
    }

    /// <summary>True for the files the outliner can read: C# sources by extension.</summary>
    private static bool IsCSharp(RepoPath path) =>
        path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>The refusal when the scope expanded to no C# file: only non-C# files were named, or nothing matched.</summary>
    private FuseException NoMatch(OutlineScope scope, List<string> explicitNonCSharp)
    {
        if (explicitNonCSharp.Count > 0)
            return new FuseException(ErrorCode.InvalidPath, $"none of the files named in the outline is a C# file in this repository: {string.Join(", ", explicitNonCSharp.Take(5))}; name a .cs file, a directory, or a pattern");
        var named = scope.Paths.Count == 0 ? $"project \"{scope.Project?.Trim()}\"" : $"\"{Display(scope.Paths[0])}\"";
        return new FuseException(ErrorCode.InvalidPath, $"{named} named in the outline matches no C# file in this repository");
    }

    /// <summary>The refusal when the scope expanded past what its mode covers.</summary>
    private static string TooMany(int count, int limit, OutlineMode mode) =>
        mode == OutlineMode.TypesOnly
            ? $"outline matches {count} C# files, more than the {limit} a --types outline covers; name a narrower path"
            : $"outline matches {count} C# files, more than the {limit} one outline covers; name a narrower path or pass --types";

    /// <summary>Directory names pruned during recursive C# file walks.</summary>
    private static readonly string[] SkippedDirectories = [".git", "bin", "obj", "node_modules", ".vs"];

    /// <summary>The C# files under <paramref name="start"/>, pruning build output and VCS directories before descending.</summary>
    private List<string> EnumerateCSharp(string start)
    {
        var files = new List<string>();
        if (!Directory.Exists(start))
            return files;
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var directory = stack.Pop();
            IEnumerable<string> subdirectories;
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly))
                {
                    if (!PathRules.IsBuildOutput(_root.Path, file))
                        files.Add(file);
                }

                subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly);
                foreach (var sub in subdirectories)
                {
                    var name = Path.GetFileName(sub);
                    if (SkippedDirectories.Any(skip => string.Equals(skip, name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (!PathRules.IsBuildOutput(_root.Path, sub))
                        stack.Push(sub);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return files;
    }

    /// <summary><paramref name="spec"/> as an absolute path, reading a relative one from the root.</summary>
    private string Absolute(string spec)
    {
        try
        {
            return Path.GetFullPath(spec, _root.Path);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new FuseException(ErrorCode.InvalidPath, $"\"{spec}\" named in the outline is not a valid path");
        }
    }

    /// <summary><paramref name="spec"/> written repository-relative with forward slashes, for messages.</summary>
    private string Display(string spec)
    {
        try
        {
            return _root.PathOfNamed(Path.IsPathRooted(spec) ? spec : Path.Combine(_root.Path, spec)).Relative;
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException or IOException)
        {
            return spec.Replace('\\', '/');
        }
    }

    /// <summary><paramref name="spec"/>, an absolute or relative glob, as a repository-relative pattern.</summary>
    private string ToRepoRelative(string spec, string display)
    {
        if (!Path.IsPathRooted(spec))
            return spec.Replace('\\', '/');
        return PathRules.UnderRoot(_root.Path, spec) ?? display;
    }
}
