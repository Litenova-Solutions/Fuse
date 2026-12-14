using System.Diagnostics;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Tests.Fixtures;

/// <summary>
///     One secondary git worktree of a fixture repository, created detached under the temp directory and removed
///     when disposed. It replaces the <c>RunGit</c>, cleanup and prune copies <c>HypervisorMemoryTests</c>,
///     <c>WorktreeResourceSharingTests</c> and <c>WorktreeReleaseTests</c> each kept for themselves: a test adds the
///     worktree here, optionally registers it with the workspace under test, and disposing unregisters it there
///     before the worktree directory, its git registration and its state directory are removed.
/// </summary>
internal sealed class WorktreeHarness : IDisposable
{
    private readonly List<RepoWorkspace> _registered = [];
    private bool _disposed;

    private WorktreeHarness(RepoRoot primary, string directoryPath, RepoRoot root)
    {
        Primary = primary;
        DirectoryPath = directoryPath;
        Root = root;
    }

    /// <summary>The primary worktree this worktree was added from, whose git commands create and remove it.</summary>
    public RepoRoot Primary { get; }

    /// <summary>The directory the worktree was created in.</summary>
    public string DirectoryPath { get; }

    /// <summary>The worktree as a <see cref="RepoRoot"/>, found the way the engine finds it.</summary>
    public RepoRoot Root { get; }

    /// <summary>Adds a detached worktree of <paramref name="repo"/> under a fresh temp directory named for <paramref name="name"/>.</summary>
    /// <param name="repo">The fixture repository to add the worktree from.</param>
    /// <param name="name">A short tag naming the test that owns the worktree, so a leftover directory says whose it was.</param>
    public static WorktreeHarness Add(FixtureRepo repo, string name = "") => Add(repo.Root, name);

    /// <summary>Adds a detached worktree of <paramref name="primary"/> under a fresh temp directory named for <paramref name="name"/>.</summary>
    /// <param name="primary">The primary worktree to add from.</param>
    /// <param name="name">A short tag naming the test that owns the worktree, so a leftover directory says whose it was.</param>
    public static WorktreeHarness Add(RepoRoot primary, string name = "")
    {
        var directory = NewDirectory(name);
        RunGit(primary.Path, "worktree", "add", "--detach", directory);
        var root = RepoRoot.Find(directory)
            ?? throw new InvalidOperationException($"git added a worktree at {directory} that no repository root resolves to");
        return new WorktreeHarness(primary, directory, root);
    }

    /// <summary>A fresh temp directory for a worktree, named <c>fuse-wt-</c> plus <paramref name="name"/> and a new GUID.</summary>
    /// <param name="name">A short tag naming the test that will own the directory.</param>
    public static string NewDirectory(string name = "")
    {
        if (name.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
            throw new ArgumentException($"'{name}' names a folder inside the temp directory, not a tag for one.", nameof(name));
        var prefix = name.Length == 0 ? "fuse-wt-" : $"fuse-wt-{name}-";
        return Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
    }

    /// <summary>
    ///     Registers this worktree with <paramref name="workspace"/> the way the engine registers a secondary worktree,
    ///     and remembers the workspace so disposing unregisters it there first.
    /// </summary>
    /// <param name="workspace">The hypervisor workspace this worktree belongs to.</param>
    /// <param name="cancellationToken">Cancels the registration.</param>
    public async Task<WorktreeOverlay> RegisterAsync(RepoWorkspace workspace, CancellationToken cancellationToken)
    {
        var overlay = await workspace.RegisterWorktreeAsync(Root, cancellationToken);
        _registered.Add(workspace);
        return overlay;
    }

    /// <summary>Runs git in <paramref name="workingDirectory"/> with an argument list, and returns what it printed.</summary>
    /// <param name="workingDirectory">The folder git runs in.</param>
    /// <param name="arguments">The git arguments, never a shell string.</param>
    /// <exception cref="InvalidOperationException">Git exits nonzero; the message carries its standard error and output.</exception>
    public static string RunGit(string workingDirectory, params string[] arguments)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed in {workingDirectory}:\n{stderr.Result}{stdout.Result}");
        return stdout.Result;
    }

    /// <summary>
    ///     Removes a worktree directory and its git registration, best effort: <c>git worktree remove --force</c> first,
    ///     and when git refuses, the directory itself and a prune, which is what a finally block can safely call after a
    ///     failure anywhere in a test.
    /// </summary>
    /// <param name="repoPath">The primary repository whose git registration names the worktree.</param>
    /// <param name="worktreeDirectory">The worktree directory to remove.</param>
    public static void RemoveWorktree(string repoPath, string worktreeDirectory)
    {
        if (Directory.Exists(worktreeDirectory))
        {
            try
            {
                RunGit(repoPath, "worktree", "remove", "--force", worktreeDirectory);
                return;
            }
            catch (InvalidOperationException)
            {
                DeleteWithRetries(worktreeDirectory);
            }
        }

        Prune(repoPath);
    }

    /// <summary>Drops every stale worktree registration of the repository at <paramref name="repoPath"/>, best effort.</summary>
    /// <param name="repoPath">The primary repository to prune.</param>
    public static void Prune(string repoPath)
    {
        try
        {
            RunGit(repoPath, "worktree", "prune");
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    ///     Deletes <paramref name="directory"/>, retrying while a just-released worktree's git reader still holds it.
    /// </summary>
    /// <param name="directory">The directory to delete.</param>
    /// <param name="cancellationToken">Cancels the wait between attempts.</param>
    /// <returns>True when the directory is gone, false when every attempt was refused.</returns>
    public static async Task<bool> DeleteWithRetriesAsync(string directory, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!Directory.Exists(directory))
                    return true;
                Directory.Delete(directory, recursive: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 50)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>The synchronous form of <see cref="DeleteWithRetriesAsync"/> for <see cref="Dispose"/>, which cannot await.</summary>
    /// <param name="directory">The directory to delete.</param>
    /// <returns>True when the directory is gone, false when every attempt was refused.</returns>
    public static bool DeleteWithRetries(string directory)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                if (!Directory.Exists(directory))
                    return true;
                Directory.Delete(directory, recursive: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 49)
                    return false;
                Thread.Sleep(100);
            }
        }

        return !Directory.Exists(directory);
    }

    /// <summary>
    ///     Unregisters this worktree from every workspace it registered with, removes the worktree and its git
    ///     registration, and deletes its state directory, all best effort so a dispose never fails a passing test.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var workspace in _registered)
            workspace.UnregisterWorktree(Root);
        _registered.Clear();
        RemoveWorktree(Primary.Path, DirectoryPath);
        DeleteQuietly(Root.StateDirectory);
    }

    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
