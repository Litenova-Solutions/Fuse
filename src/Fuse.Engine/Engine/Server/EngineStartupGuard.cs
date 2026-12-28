using Fuse.Check.Diagnostics;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Workspace.Views;
namespace Fuse.Engine.Server;

/// <summary>
///     Guards the single engine of a repository: the persistent instance lock and named mutex that keep a
///     second engine from serving the same pipe, the stale pipe socket a killed engine left behind, the
///     hold on the engine copy this process runs from, and the cleanup of unused local state. One guard per
///     engine process.
/// </summary>
internal sealed class EngineStartupGuard
{
    private readonly EngineLog _log;

    /// <summary>Creates the guard over the engine log.</summary>
    /// <param name="log">The engine log.</param>
    public EngineStartupGuard(EngineLog log)
    {
        _log = log;
    }

    /// <summary>
    ///     Takes the single-instance lock of <paramref name="root"/>: the persistent lock file in the state
    ///     directory, then the named mutex. Null when another engine already serves the repository.
    /// </summary>
    /// <param name="root">The repository the engine serves.</param>
    /// <returns>The held instance guard, or null when another engine holds it.</returns>
    internal IDisposable? TryAcquire(RepoRoot root)
    {
        // Enforce single-instance with a persistent non-DeleteOnClose file lock (POSIX flock on Unix,
        // exclusive share on Windows). Named Mutex alone can fail to exclude concurrent engines on Linux.
        Directory.CreateDirectory(root.StateDirectory);
        var lockPath = Path.Combine(root.StateDirectory, "engine.lock");
        FileStream instanceLock;
        try
        {
            instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
        }
        catch (IOException)
        {
            return null;
        }

        var mutex = new Mutex(false, "fuse-engine-" + root.PipeName);
        try
        {
            if (!mutex.WaitOne(0))
            {
                mutex.Dispose();
                instanceLock.Dispose();
                return null;
            }
        }
        catch (AbandonedMutexException)
        {
            // An engine that exited without releasing the mutex hands it to this process.
        }

        return new InstanceGuard(instanceLock, mutex);
    }

    /// <summary>
    ///     Removes the pipe's socket file when a killed engine left it behind without closing its pipe. The mutex
    ///     above proves no other engine serves this pipe, so the file has no listener. The runtime unlinks before it
    ///     binds either way; this names the recovery in the log.
    /// </summary>
    internal void RemovePipeSocketWithoutListener(RepoRoot root)
    {
        var path = Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + root.PipeName);
        if (!File.Exists(path))
            return;
        try
        {
            File.Delete(path);
            _log.Write($"removed the pipe socket no engine listens on at {path}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Write($"could not remove the pipe socket no engine listens on at {path}: {e.Message}");
        }
    }

    /// <summary>
    ///     Holds the engine copy this engine runs from, so another engine's cleanup keeps it. Null when the lock file
    ///     cannot be written, which only lets a cleanup remove the copy once it is old.
    /// </summary>
    internal IDisposable? HoldEngineCopy()
    {
        try
        {
            return LocalState.HoldEngineCopy(AppContext.BaseDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Write($"could not mark the engine copy in use: {e.Message}");
            return null;
        }
    }

    /// <summary>Records this repository's root and removes the engine copies, the stored baselines and the state directories nothing uses.</summary>
    internal void CleanUpLocalState(RepoRoot root)
    {
        try
        {
            LocalState.RecordRoot(root);
            BaselineStore.Prune(root.SharedStateDirectory);
            SummaryCache.Prune(root.SharedStateDirectory);
            GraphStore.Prune(root.SharedStateDirectory);
            PruneStalePoolWorktrees(root.SharedStateDirectory);
            LocalState.RemoveUnusedEngineCopies(LocalState.EngineCopies, AppContext.BaseDirectory, DateTime.UtcNow);
            var removed = LocalState.RemoveStateOfMissingRepositories(LocalState.Repositories, DateTime.UtcNow);
            if (removed > 0)
                _log.Write($"removed the state of {removed} repositories that no longer exist");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Write($"cleaning up local state failed: {e.Message}");
        }
    }

    private void PruneStalePoolWorktrees(string sharedStateDirectory)
    {
        var poolDir = Path.Combine(sharedStateDirectory, "pool");
        if (!Directory.Exists(poolDir))
            return;

        var cutoff = DateTime.UtcNow.AddDays(-3);
        foreach (var entry in Directory.EnumerateDirectories(poolDir))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(entry) >= cutoff)
                    continue;
                Directory.Delete(entry, recursive: true);
                _log.Write($"pruned stale worktree pool directory {Path.GetFileName(entry)}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Skip locked or active pool directories.
            }
        }
    }

    /// <summary>The held instance lock and mutex, released together at engine stop.</summary>
    private sealed class InstanceGuard : IDisposable
    {
        private readonly FileStream _instanceLock;
        private readonly Mutex _mutex;

        /// <summary>Creates the guard over the held lock and mutex.</summary>
        /// <param name="instanceLock">The persistent lock file handle.</param>
        /// <param name="mutex">The named mutex.</param>
        public InstanceGuard(FileStream instanceLock, Mutex mutex)
        {
            _instanceLock = instanceLock;
            _mutex = mutex;
        }

        /// <summary>Releases the mutex and the lock file.</summary>
        public void Dispose()
        {
            _mutex.Dispose();
            _instanceLock.Dispose();
        }
    }
}
