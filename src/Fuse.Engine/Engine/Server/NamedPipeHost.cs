using System.IO.Pipes;
using Fuse.Engine.Routing;
using Fuse.Paths;
using Fuse.Telemetry;
namespace Fuse.Engine.Server;

/// <summary>
///     The named pipe host of one engine: it accepts pipe connections and hands each to the connection
///     handler, backs off after failed accepts, and drains the served requests when the engine drains for
///     a client of another build. The pure accept, drain, and linger helpers stand beside the host logic.
/// </summary>
internal sealed class NamedPipeHost
{
    /// <summary>
    ///     How long a draining engine waits for the requests it serves to finish before it exits. Below the client's 15 s
    ///     start window, so the mismatched client starts a matching engine within its wait.
    /// </summary>
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     How long a served request waits on Unix for the client to read its answer before the disconnect watch is
    ///     cancelled, where the pipe is a socket a cancel would reset; Windows pipes need no tail.
    /// </summary>
    private static readonly TimeSpan UnixLingerTail = TimeSpan.FromSeconds(5);

    private readonly RepoRoot _root;
    private readonly EngineLog _log;
    private readonly PipeConnectionHandler _connections;

    /// <summary>Every connection being served, so the drain waits for each. Pruned as connections end.</summary>
    private readonly List<Task> _running = [];

    /// <summary>Guards <see cref="_running"/>.</summary>
    private readonly Lock _runningLock = new();

    /// <summary>Creates the host over the engine's router, hub, and idle clock.</summary>
    /// <param name="root">The repository the engine serves.</param>
    /// <param name="log">The engine log.</param>
    /// <param name="hub">The watch hub watch streams subscribe to.</param>
    /// <param name="router">The request router that answers requests.</param>
    /// <param name="clock">The idle clock served requests run on.</param>
    public NamedPipeHost(RepoRoot root, EngineLog log, WatchHub hub, RequestRouter router, IdleClock clock)
    {
        _root = root;
        _log = log;
        _connections = new PipeConnectionHandler(router, hub, clock, log);
    }

    /// <summary>
    ///     Accepts connections until <paramref name="shutdown"/> stops the engine or <paramref name="acceptStop"/>
    ///     drains it for a client of another build, then waits for the served requests to finish.
    /// </summary>
    /// <param name="shutdown">Cancels the engine at stop.</param>
    /// <param name="acceptStop">Cancels accepting when the engine drains for another build.</param>
    internal async Task RunAsync(CancellationTokenSource shutdown, CancellationTokenSource acceptStop)
    {
        var acceptFailures = 0;
        try
        {
            while (!shutdown.IsCancellationRequested && !acceptStop.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(
                    _root.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, acceptStop.Token);
                    await pipe.WaitForConnectionAsync(waiting.Token).ConfigureAwait(false);
                    acceptFailures = 0;
                }
                catch (OperationCanceledException)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                catch (IOException e)
                {
                    _log.Write($"accept failed: {e.Message}");
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    // Exponential backoff: a broken pipe must not spin the accept loop at full speed.
                    try
                    {
                        await Task.Delay(NextAcceptBackoff(++acceptFailures), shutdown.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                var serving = _connections.ServeAsync(pipe, shutdown, acceptStop);
                lock (_runningLock)
                {
                    _running.RemoveAll(task => task.IsCompleted);
                    _running.Add(serving);
                }

                // Prune as each connection ends, not only as the next arrives, so the drain never waits on finished work.
                _ = serving.ContinueWith(
                    static (_, state) =>
                    {
                        if (state is (List<Task> tasks, Lock gate))
                        {
                            lock (gate)
                                tasks.RemoveAll(task => task.IsCompleted);
                        }
                    },
                    (_running, _runningLock),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            if (acceptStop.IsCancellationRequested && !shutdown.IsCancellationRequested)
                await DrainAsync(_running, _runningLock, _log).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The accept loop ended with the pipe; the engine stops with it.
            _log.Write($"accept loop stopped: {e.Message}");
        }
    }

    /// <summary>
    ///     Waits for the requests the engine serves to finish, at most <see cref="DrainGrace"/>. A request still going
    ///     after that is cancelled with the shutdown token when the engine exits.
    /// </summary>
    internal static async Task DrainAsync(List<Task> running, Lock runningLock, EngineLog log)
    {
        Task[] snapshot;
        lock (runningLock)
            snapshot = [.. running];
        if (snapshot.Length == 0)
            return;
        var all = Task.WhenAll(snapshot);
        if (await Task.WhenAny(all, Task.Delay(DrainGrace, CancellationToken.None)).ConfigureAwait(false) != all)
            log.Write($"drain timed out with {snapshot.Count(task => !task.IsCompleted)} requests still going; exiting");
    }

    /// <summary>The backoff after <paramref name="consecutiveFailures"/> failed accepts in a row: 50 ms doubling to an 800 ms cap.</summary>
    /// <param name="consecutiveFailures">How many accepts have failed in a row, at least 1.</param>
    internal static TimeSpan NextAcceptBackoff(int consecutiveFailures)
    {
        var exponent = Math.Min(Math.Max(0, consecutiveFailures - 1), 4);
        return TimeSpan.FromMilliseconds(50 << exponent);
    }

    /// <summary>Waits for every wait in <paramref name="waits"/> at most <paramref name="budget"/>, concurrently; true when all finished within it.</summary>
    /// <param name="waits">The waits to run together.</param>
    /// <param name="budget">How long to wait for all of them.</param>
    internal static async Task<bool> AwaitAllWithinAsync(IReadOnlyList<Task> waits, TimeSpan budget)
    {
        if (waits.Count == 0)
            return true;
        var all = Task.WhenAll(waits);
        return await Task.WhenAny(all, Task.Delay(budget, CancellationToken.None)).ConfigureAwait(false) == all;
    }

    /// <summary>How long a served request waits for the client to read its answer: <see cref="UnixLingerTail"/> on Unix, nothing on Windows.</summary>
    internal static TimeSpan ResponseLingerTail => OperatingSystem.IsWindows() ? TimeSpan.Zero : UnixLingerTail;

    /// <summary>Waits for <paramref name="disconnect"/> or the response linger tail, whichever ends first.</summary>
    /// <param name="disconnect">The disconnect watch of the served request.</param>
    internal static Task AwaitResponseTailAsync(Task disconnect) => AwaitResponseTailAsync(disconnect, ResponseLingerTail);

    /// <summary>Waits for <paramref name="disconnect"/> or <paramref name="tail"/>, whichever ends first.</summary>
    /// <param name="disconnect">The disconnect watch of the served request.</param>
    /// <param name="tail">How long to linger at most.</param>
    internal static async Task AwaitResponseTailAsync(Task disconnect, TimeSpan tail)
    {
        await Task.WhenAny(disconnect, Task.Delay(tail, CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>Marks a watch stream's start on the idle clock without counting it as a running request, so streaming never holds the engine open.</summary>
    /// <param name="state">The engine's idle clock.</param>
    internal static void WatchStreamBegan(IdleClock state) => state.Touch();
}
