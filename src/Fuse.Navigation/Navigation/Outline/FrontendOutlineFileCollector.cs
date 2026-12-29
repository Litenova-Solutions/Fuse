using Fuse.Navigation.Model;
using Fuse.Paths;
namespace Fuse.Navigation.Outline;

/// <summary>Collects the frontend source files an outline scope names: explicit files, directories, and glob patterns, ignoring ignore rules and build output.</summary>
internal sealed class FrontendOutlineFileCollector
{
    /// <summary>Directory names pruned during recursive frontend file walks.</summary>
    private static readonly string[] SkippedDirectories = [".git", "bin", "obj", "node_modules", ".vs", ".svelte-kit", ".next", "dist"];

    /// <summary>Creates a frontend file collector. Collecting is stateless, so one value serves every outline.</summary>
    public FrontendOutlineFileCollector()
    {
    }

    /// <summary>The frontend files <paramref name="scope"/> names, de-duplicated and sorted by repository-relative path.</summary>
    internal static IReadOnlyList<RepoPath> CollectFrontendFiles(RepoRoot root, OutlineScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(scope);
        var ignore = FuseIgnore.Read(root);
        var collected = new HashSet<RepoPath>();
        List<string>? rootFiles = null;
        foreach (var spec in scope.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(spec))
                continue;
            if (spec.Contains('*') || spec.Contains('?'))
            {
                var relative = Path.IsPathRooted(spec)
                    ? PathRules.UnderRoot(root.Path, spec) ?? spec.Replace('\\', '/')
                    : spec.Replace('\\', '/');
                if (!PathPattern.Normalize(relative, out var pattern))
                    continue;
                rootFiles ??= EnumerateFrontendFiles(root.Path, root);
                foreach (var candidate in rootFiles)
                {
                    var path = root.PathOf(candidate);
                    if (!ignore.Ignores(path) && PathPattern.Matches(pattern, path.Relative))
                        collected.Add(path);
                }

                continue;
            }

            if (AbsoluteOf(root, spec) is not { } absolute || !root.Contains(absolute))
                continue;
            if (Directory.Exists(absolute))
            {
                foreach (var file in EnumerateFrontendFiles(absolute, root))
                {
                    var path = root.PathOf(file);
                    if (!ignore.Ignores(path))
                        collected.Add(path);
                }
            }
            else if (File.Exists(absolute) && PathRules.IsFrontendSource(absolute))
            {
                var path = root.PathOf(absolute);
                if (!ignore.Ignores(path))
                    collected.Add(path);
            }
        }

        return [.. collected.OrderBy(path => path.Relative, StringComparer.Ordinal)];
    }

    /// <summary><paramref name="spec"/> as an absolute path, reading a relative one from <paramref name="root"/>, or null when it is not a valid path.</summary>
    internal static string? AbsoluteOf(RepoRoot root, string spec)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            return Path.GetFullPath(spec, root.Path);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The frontend files under <paramref name="start"/>, pruning build output and dependency directories before descending.</summary>
    private static List<string> EnumerateFrontendFiles(string start, RepoRoot root)
    {
        var files = new List<string>();
        if (!Directory.Exists(start))
            return files;
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var directory = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    if (PathRules.IsFrontendSource(file) && !PathRules.IsBuildOutput(root.Path, file))
                        files.Add(file);
                }

                foreach (var sub in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(sub);
                    if (SkippedDirectories.Any(skip => string.Equals(skip, name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (!PathRules.IsBuildOutput(root.Path, sub))
                        stack.Push(sub);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return files;
    }
}
