using Fuse.Dotnet.Processes;
using Fuse.Paths;
using Fuse.Planning;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers the git reads a plan compile and ledger operations need: the HEAD commit, the tracked files,
///     the live worktrees, and the pool worktree path of a slot.
/// </summary>
internal sealed class PlanRepositoryQueries
{
    private readonly RepoRoot _root;

    /// <summary>Creates the queries for one repository.</summary>
    /// <param name="root">The repository.</param>
    public PlanRepositoryQueries(RepoRoot root)
    {
        _root = root;
    }

    /// <summary>Current HEAD commit OID from <c>git rev-parse HEAD</c>, or empty when git cannot answer.</summary>
    /// <param name="cancellationToken">Cancels git.</param>
    /// <returns>The trimmed HEAD OID, or empty.</returns>
    internal async Task<string> HeadOidAsync(CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(
            "git",
            ["--no-optional-locks", "rev-parse", "HEAD"],
            _root.Path,
            cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Output.Trim() : "";
    }

    /// <summary>Every tracked file from <c>git ls-files</c>, sorted; empty when git cannot answer.</summary>
    /// <param name="cancellationToken">Cancels git.</param>
    /// <returns>The tracked repository-relative paths.</returns>
    internal async Task<string[]> TrackedFilesAsync(CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(
            "git",
            ["--no-optional-locks", "-c", "core.quotepath=off", "ls-files", "-z"],
            _root.Path,
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return [];
        return [.. result.Output.Split('\0')
            .Select(path => WavePartitioner.NormalizePath(path))
            .Where(path => path.Length > 0)
            .OrderBy(path => path, StringComparer.Ordinal)];
    }

    /// <summary>Every live worktree path from <c>git worktree list --porcelain</c>, or null when git cannot answer.</summary>
    /// <param name="cancellationToken">Cancels git.</param>
    /// <returns>The worktree paths, or null.</returns>
    internal async Task<IReadOnlyCollection<string>?> LiveWorktreesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                "git",
                ["--no-optional-locks", "worktree", "list", "--porcelain"],
                _root.Path,
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return null;
            var paths = new List<string>();
            foreach (var line in result.Output.Split('\n'))
            {
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                    paths.Add(line["worktree ".Length..].Trim());
            }

            return paths;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>The pool worktree path of a slot under the shared state directory.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="slotName">The slot name.</param>
    /// <returns>The pool worktree path.</returns>
    internal string PoolWorktreePath(string planId, string slotName) =>
        Path.Combine(_root.SharedStateDirectory, "pool", planId, slotName);
}
