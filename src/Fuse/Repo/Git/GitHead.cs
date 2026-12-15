namespace Fuse.Repo.Git;

/// <summary>
///     Reads the commit HEAD points at straight from the git directory, without spawning git, so every check can
///     notice a commit or branch switch for the cost of two small file reads.
/// </summary>
internal sealed class GitHead
{
    private readonly string _gitDir;
    private readonly string _commonDir;

    public GitHead(string root)
    {
        var dotGit = Path.Combine(root, ".git");
        _gitDir = dotGit;
        if (File.Exists(dotGit))
        {
            // A worktree or submodule: ".git" is a file naming the real git directory.
            var line = File.ReadAllText(dotGit).Trim();
            if (line.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                var target = line["gitdir:".Length..].Trim();
                _gitDir = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(root, target));
            }
        }

        _commonDir = _gitDir;
        var commonFile = Path.Combine(_gitDir, "commondir");
        if (File.Exists(commonFile))
        {
            var common = File.ReadAllText(commonFile).Trim();
            _commonDir = Path.GetFullPath(Path.IsPathRooted(common) ? common : Path.Combine(_gitDir, common));
        }
    }

    /// <summary>The git directory, used to ignore git's own file events.</summary>
    public string GitDirectory => _gitDir;

    /// <summary>The commit id HEAD resolves to, or null in a repository with no commits.</summary>
    public string? Read()
    {
        try
        {
            var head = File.ReadAllText(Path.Combine(_gitDir, "HEAD")).Trim();
            for (var depth = 0; depth < 5 && head.StartsWith("ref:", StringComparison.Ordinal); depth++)
            {
                var name = head["ref:".Length..].Trim();
                var resolved = ReadRef(name);
                if (resolved is null)
                    return null;
                head = resolved;
            }

            return IsObjectId(head) ? head : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="value"/> is a commit id: 40 hex characters in a SHA-1 repository, 64 in a SHA-256 one.</summary>
    private static bool IsObjectId(string value) =>
        (value.Length == 40 || value.Length == 64) && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private string? ReadRef(string name)
    {
        foreach (var dir in new[] { _gitDir, _commonDir })
        {
            var loose = Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(loose))
                return File.ReadAllText(loose).Trim();
        }

        var packed = Path.Combine(_commonDir, "packed-refs");
        if (!File.Exists(packed))
            return null;
        foreach (var rawLine in File.ReadLines(packed))
        {
            // Each line is "<object id> <ref name>"; a peeled line for an annotated tag starts with '^' instead.
            var line = rawLine.TrimEnd('\r');
            var separator = line.IndexOf(' ');
            if (separator <= 0 || !IsObjectId(line[..separator]))
                continue;
            if (string.Equals(line[(separator + 1)..], name, StringComparison.Ordinal))
                return line[..separator];
        }

        return null;
    }
}
