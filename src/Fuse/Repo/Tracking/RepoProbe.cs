using Fuse.Dotnet.Processes;
using Fuse.Paths;
namespace Fuse.Repo.Tracking;

/// <summary>Answers, without starting an engine, whether a repository has anything for Fuse to do.</summary>
internal static class RepoProbe
{
    /// <summary>
    ///     True when git knows at least one <c>.csproj</c> in the repository (tracked, or untracked and not ignored)
    ///     that discovery keeps: not matched by <c>.fuseignore</c>, not under a directory that holds a
    ///     <c>.template.config</c> folder, and not an unrestored placeholder project. Clients call this before starting
    ///     an engine, so a repository without C# projects costs one git call.
    /// </summary>
    public static async Task<bool> HasCSharpProjectsAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        var ignore = FuseIgnore.Read(root);
        // The index answers for tracked projects without touching the working tree; untracked ones need a scan.
        foreach (var listing in new[] { new[] { "--cached" }, ["--others", "--exclude-standard"] })
        {
            var relatives = await ListFilesAsync(root, "*.csproj", listing, cancellationToken).ConfigureAwait(false);
            if (relatives is null)
                return true; // git could not answer; let the engine report the problem.
            foreach (var relative in relatives)
            {
                var path = root.PathOf(relative);
                if (!File.Exists(path.Absolute))
                    continue;
                if (ignore.Ignores(path))
                    continue;
                if (IsTemplateProject(root, path))
                    continue;
                if (IsTokenizedProject(path))
                    continue;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     True when git knows at least one <c>package.json</c> in the repository (tracked, or untracked and not
    ///     ignored) that discovery keeps: not matched by <c>.fuseignore</c>, not under a generated folder such as
    ///     <c>node_modules</c>, and not under a directory that holds a <c>.template.config</c> folder. Clients call
    ///     this before starting an engine, so a frontend-only repository costs two git calls and no engine.
    /// </summary>
    public static async Task<bool> HasFrontendProjectsAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        var ignore = FuseIgnore.Read(root);
        foreach (var listing in new[] { new[] { "--cached" }, ["--others", "--exclude-standard"] })
        {
            var relatives = await ListFilesAsync(root, "*package.json", listing, cancellationToken).ConfigureAwait(false);
            if (relatives is null)
                return true; // git could not answer; let the engine report the problem.
            foreach (var relative in relatives)
            {
                if (!Path.GetFileName(relative).Equals("package.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (HasIgnoredSegment(relative))
                    continue;
                var path = root.PathOf(relative);
                if (!File.Exists(path.Absolute))
                    continue;
                if (ignore.Ignores(path))
                    continue;
                if (IsTemplateProject(root, path))
                    continue;
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the repository holds a C# project or a frontend package, so an engine has work to do.</summary>
    public static async Task<bool> HasAnyProjectsAsync(RepoRoot root, CancellationToken cancellationToken) =>
        await HasCSharpProjectsAsync(root, cancellationToken).ConfigureAwait(false)
        || await HasFrontendProjectsAsync(root, cancellationToken).ConfigureAwait(false);

    /// <summary>
    ///     True when a repository-relative path holds a segment discovery never enters: build output, git's own
    ///     folder, or a generated frontend folder. The file watcher ignores the same folders.
    /// </summary>
    internal static bool HasIgnoredSegment(string relative) =>
        relative.Split('/', '\\').Any(segment =>
            segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || segment.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
            || segment.Equals(".svelte-kit", StringComparison.OrdinalIgnoreCase)
            || segment.Equals(".next", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("dist", StringComparison.OrdinalIgnoreCase));

    /// <summary>The files git lists for one <paramref name="pathspec"/>, or null when git could not answer.</summary>
    private static async Task<List<string>?> ListFilesAsync(RepoRoot root, string pathspec, string[] listing, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync("git", ["--no-optional-locks", "-c", "core.quotepath=off", "ls-files", "-z", .. listing, "--", pathspec], root.Path, cancellationToken).ConfigureAwait(false);
        return result.ExitCode != 0
            ? null
            : [.. result.Output.TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries)];
    }

    /// <summary>True when <paramref name="project"/> lies under a directory that holds a <c>.template.config</c> folder, at any level up to <paramref name="root"/>.</summary>
    internal static bool IsTemplateProject(RepoRoot root, RepoPath project)
    {
        try
        {
            var current = Path.GetDirectoryName(project.Absolute);
            while (current is not null)
            {
                if (Directory.Exists(Path.Combine(current, ".template.config")))
                    return true;
                if (root.PathOf(current) == root.PathOf(root.Path))
                    break;
                current = Path.GetDirectoryName(current);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return false;
    }

    /// <summary>True when <paramref name="project"/> is unrestored and its file name or text holds a placeholder token.</summary>
    internal static bool IsTokenizedProject(RepoPath project)
    {
        try
        {
            var directory = Path.GetDirectoryName(project.Absolute);
            if (directory is null)
                return false;
            if (File.Exists(Path.Combine(directory, "obj", "project.assets.json")))
                return false;
            if (ContainsPlaceholder(project.FileName))
                return true;
            string text;
            try
            {
                text = File.ReadAllText(project.Absolute);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }

            return ContainsPlaceholder(text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool ContainsPlaceholder(string value)
    {
        for (var i = 0; i + 3 < value.Length; i++)
        {
            if (value[i] == '_' && value[i + 1] == '_')
            {
                var j = i + 2;
                while (j < value.Length && IsTokenChar(value[j]))
                    j++;
                if (j > i + 2 && j + 1 < value.Length && value[j] == '_' && value[j + 1] == '_')
                    return true;
            }

            if (value[i] == '{' && value[i + 1] == '{')
            {
                var close = value.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                    return true;
            }
        }

        return false;
    }

    private static bool IsTokenChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
}
