using System.Runtime.InteropServices;
using Fuse.Engine.Routing;
using Fuse.Paths;
using Fuse.Protocol.Transport;
using Fuse.Telemetry;
namespace Fuse.Engine.Server;

/// <summary>
///     The engine process composition root: one engine per repository root, guarded by the startup guard.
///     It builds the router, the idle watchdog, and the named pipe host, initializes the workspace, and
///     stops the engine when the host returns. The pipe, connection, watch, watchdog, and startup logic
///     live in their instantiated collaborators; this root keeps the earlier static helpers as delegators.
/// </summary>
internal static class EngineServer
{
    /// <summary>
    ///     The one budget the shutdown waits run under together, inside the host drain grace: the idle watch and
    ///     the router's background waits finish concurrently within it, or the engine exits anyway.
    /// </summary>
    private static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(8);

    public static async Task<int> RunAsync(string rootPath)
    {
        var root = RepoRoot.Find(rootPath);
        if (root is null)
            return 1;
        if (!OperatingSystem.IsWindows())
            _ = setsid();
        Directory.SetCurrentDirectory(root.Path);

        using var log = new EngineLog(root.StateDirectory);
        var guard = new EngineStartupGuard(log);
        using var instanceGuard = guard.TryAcquire(root);
        if (instanceGuard is null)
            return 0;

        log.Write($"engine {EngineVersion.Build} started for {root.Path} (pid {Environment.ProcessId})");
        if (!OperatingSystem.IsWindows())
            guard.RemovePipeSocketWithoutListener(root);
        using var copy = guard.HoldEngineCopy();
        _ = Task.Run(() => guard.CleanUpLocalState(root));
        using var shutdown = new CancellationTokenSource();
        // Cancelled when the engine drains for a client of another build: the accept loop stops, while the requests it
        // serves run on, linked to the shutdown token alone.
        using var acceptStop = new CancellationTokenSource();
        var hub = new WatchHub();
        using var router = new RequestRouter(root, log, hub);
        var state = new IdleClock(TimeProvider.System);
        var initTask = router.InitializeAsync(shutdown.Token);
        _ = initTask.ContinueWith(
            static (t, s) =>
            {
                if (t.IsCompletedSuccessfully && s is IdleClock clock)
                    clock.RecordLoadDuration(t.Result);
            },
            state,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var watchdog = new EngineIdleWatchdog(root, router, state, log).WatchAsync(shutdown);
        var host = new NamedPipeHost(root, log, hub, router, state);
        try
        {
            await host.RunAsync(shutdown, acceptStop).ConfigureAwait(false);
        }
        finally
        {
            await shutdown.CancelAsync().ConfigureAwait(false);
            // The router is disposed when this method returns; a background load must stop before its workspace goes.
            // The idle watch and that wait run concurrently under one budget inside the drain grace.
            var preload = router.WaitForPreloadAsync();
            if (!await AwaitAllWithinAsync([watchdog, preload], ShutdownBudget).ConfigureAwait(false))
                log.Write($"shutdown timed out after {(long)ShutdownBudget.TotalSeconds} s; exiting anyway");
            log.Write("engine stopped");
        }

        return 0;
    }

    /// <summary>Waits for the requests a draining engine serves to finish, delegating to the pipe host.</summary>
    /// <param name="running">The connections being served.</param>
    /// <param name="runningLock">Guards <paramref name="running"/>.</param>
    /// <param name="log">The engine log.</param>
    internal static Task DrainAsync(List<Task> running, Lock runningLock, EngineLog log) =>
        NamedPipeHost.DrainAsync(running, runningLock, log);

    /// <summary>The backoff after <paramref name="consecutiveFailures"/> failed accepts, delegating to the pipe host.</summary>
    /// <param name="consecutiveFailures">How many accepts have failed in a row, at least 1.</param>
    internal static TimeSpan NextAcceptBackoff(int consecutiveFailures) =>
        NamedPipeHost.NextAcceptBackoff(consecutiveFailures);

    /// <summary>Waits for every wait in <paramref name="waits"/> at most <paramref name="budget"/>, delegating to the pipe host.</summary>
    /// <param name="waits">The waits to run together.</param>
    /// <param name="budget">How long to wait for all of them.</param>
    internal static Task<bool> AwaitAllWithinAsync(IReadOnlyList<Task> waits, TimeSpan budget) =>
        NamedPipeHost.AwaitAllWithinAsync(waits, budget);

    /// <summary>How long a served request waits for the client to read its answer, delegating to the pipe host.</summary>
    internal static TimeSpan ResponseLingerTail => NamedPipeHost.ResponseLingerTail;

    /// <summary>Waits for <paramref name="disconnect"/> or the response linger tail, delegating to the pipe host.</summary>
    /// <param name="disconnect">The disconnect watch of the served request.</param>
    internal static Task AwaitResponseTailAsync(Task disconnect) => NamedPipeHost.AwaitResponseTailAsync(disconnect);

    /// <summary>Waits for <paramref name="disconnect"/> or <paramref name="tail"/>, delegating to the pipe host.</summary>
    /// <param name="disconnect">The disconnect watch of the served request.</param>
    /// <param name="tail">How long to linger at most.</param>
    internal static Task AwaitResponseTailAsync(Task disconnect, TimeSpan tail) =>
        NamedPipeHost.AwaitResponseTailAsync(disconnect, tail);

    /// <summary>Marks a watch stream's start on the idle clock, delegating to the pipe host.</summary>
    /// <param name="state">The engine's idle clock.</param>
    internal static void WatchStreamBegan(IdleClock state) => NamedPipeHost.WatchStreamBegan(state);

    [DllImport("libc")]
    private static extern int setsid();
}
