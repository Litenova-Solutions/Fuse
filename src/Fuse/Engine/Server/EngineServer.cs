using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fuse.Check.Diagnostics;
using Fuse.Engine.Routing;
using Fuse.Engine.Scheduling;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Telemetry;
using Fuse.Testing.Caching;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
using Fuse.Workspace.Views;
namespace Fuse.Engine.Server;

/// <summary>
///     The engine process: one per repository root, guarded by a named mutex. It answers one request per pipe
///     connection, a batch of requests on one connection, or a stream of watch events on one connection. It returns
///     its free memory once idle for <see cref="IdleClock.ReleaseAfter"/>, and exits after
///     <see cref="IdleClock.ExitAfter"/> without requests, after it drains for a client of another build, or when the
///     repository disappears. When another engine needs memory, the engine that has been idle the longest leaves after the shortened idle instead, and comes back from the stored graph.
/// </summary>
internal static class EngineServer
{
    /// <summary>
    ///     How long a draining engine waits for the requests it serves to finish before it exits. Below the client's 15 s
    ///     start window, so the mismatched client starts a matching engine within its wait.
    /// </summary>
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     The one budget the shutdown waits run under together, inside <see cref="DrainGrace"/>: the idle watch and
    ///     the router's background waits finish concurrently within it, or the engine exits anyway.
    /// </summary>
    private static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    ///     How long a served request waits on Unix for the client to read its answer before the disconnect watch is
    ///     cancelled, where the pipe is a socket a cancel would reset; Windows pipes need no tail.
    /// </summary>
    private static readonly TimeSpan UnixLingerTail = TimeSpan.FromSeconds(5);

    private static readonly string RequestIdProperty = JsonNamingPolicy.CamelCase.ConvertName(nameof(EngineRequest.RequestId));

    public static async Task<int> RunAsync(string rootPath)
    {
        var root = RepoRoot.Find(rootPath);
        if (root is null)
            return 1;
        if (!OperatingSystem.IsWindows())
            _ = setsid();
        Directory.SetCurrentDirectory(root.Path);

        // Enforce single-instance with a persistent non-DeleteOnClose file lock (POSIX flock on Unix,
        // exclusive share on Windows). Named Mutex alone can fail to exclude concurrent engines on Linux.
        Directory.CreateDirectory(root.StateDirectory);
        var lockPath = Path.Combine(root.StateDirectory, "engine.lock");
        FileStream? instanceLock = null;
        try
        {
            instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
        }
        catch (IOException)
        {
            return 0;
        }

        using var holdInstanceLock = instanceLock;
        using var mutex = new Mutex(false, "fuse-engine-" + root.PipeName);
        try
        {
            if (!mutex.WaitOne(0))
                return 0;
        }
        catch (AbandonedMutexException)
        {
            // An engine that exited without releasing the mutex hands it to this process.
        }

        using var log = new EngineLog(root.StateDirectory);
        log.Write($"engine {EngineVersion.Build} started for {root.Path} (pid {Environment.ProcessId})");
        if (!OperatingSystem.IsWindows())
            RemovePipeSocketWithoutListener(root, log);
        using var copy = HoldEngineCopy(log);
        _ = Task.Run(() => CleanUpLocalState(root, log));
        using var shutdown = new CancellationTokenSource();
        // Cancelled when the engine drains for a client of another build: the accept loop stops, while the requests it
        // serves run on, linked to the shutdown token alone.
        using var acceptStop = new CancellationTokenSource();
        // Every request being served, so the drain waits for each. Pruned as requests arrive, so it holds only those.
        var running = new List<Task>();
        var runningLock = new Lock();
        var hub = new WatchHub();
        using var router = new RequestRouter(root, log, hub);
        var state = new IdleClock(TimeProvider.System);
        var initTask = router.InitializeAsync(shutdown.Token);
        _ = initTask.ContinueWith(
            static (t, s) =>
            {
                if (t.IsCompletedSuccessfully)
                    ((IdleClock)s!).RecordLoadDuration(t.Result);
            },
            state,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var watchdog = WatchIdleAsync(root, router, state, shutdown, log);
        var acceptFailures = 0;
        try
        {
            while (!shutdown.IsCancellationRequested && !acceptStop.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(
                    root.PipeName,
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
                    log.Write($"accept failed: {e.Message}");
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

                var serving = ServeAsync(pipe, router, hub, state, shutdown, acceptStop, log);
                lock (runningLock)
                {
                    running.RemoveAll(task => task.IsCompleted);
                    running.Add(serving);
                }

                // Prune as each request ends, not only as the next arrives, so the drain never waits on finished work.
                _ = serving.ContinueWith(
                    static (_, state) =>
                    {
                        var (tasks, gate) = ((List<Task>, Lock))state!;
                        lock (gate)
                            tasks.RemoveAll(task => task.IsCompleted);
                    },
                    (running, runningLock),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            if (acceptStop.IsCancellationRequested && !shutdown.IsCancellationRequested)
                await DrainAsync(running, runningLock, log).ConfigureAwait(false);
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

    /// <summary>
    ///     Removes the pipe's socket file when a killed engine left it behind without closing its pipe. The mutex
    ///     above proves no other engine serves this pipe, so the file has no listener. The runtime unlinks before it
    ///     binds either way; this names the recovery in the log.
    /// </summary>
    private static void RemovePipeSocketWithoutListener(RepoRoot root, EngineLog log)
    {
        var path = Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + root.PipeName);
        if (!File.Exists(path))
            return;
        try
        {
            File.Delete(path);
            log.Write($"removed the pipe socket no engine listens on at {path}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write($"could not remove the pipe socket no engine listens on at {path}: {e.Message}");
        }
    }

    /// <summary>
    ///     Holds the engine copy this engine runs from, so another engine's cleanup keeps it. Null when the lock file
    ///     cannot be written, which only lets a cleanup remove the copy once it is old.
    /// </summary>
    private static IDisposable? HoldEngineCopy(EngineLog log)
    {
        try
        {
            return LocalState.HoldEngineCopy(AppContext.BaseDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write($"could not mark the engine copy in use: {e.Message}");
            return null;
        }
    }

    /// <summary>Records this repository's root and removes the engine copies, the stored baselines and the state directories nothing uses.</summary>
    private static void CleanUpLocalState(RepoRoot root, EngineLog log)
    {
        try
        {
            LocalState.RecordRoot(root);
            BaselineStore.Prune(root.SharedStateDirectory);
            SummaryCache.Prune(root.SharedStateDirectory);
            GraphStore.Prune(root.SharedStateDirectory);
            LocalState.RemoveUnusedEngineCopies(LocalState.EngineCopies, AppContext.BaseDirectory, DateTime.UtcNow);
            var removed = LocalState.RemoveStateOfMissingRepositories(LocalState.Repositories, DateTime.UtcNow);
            if (removed > 0)
                log.Write($"removed the state of {removed} repositories that no longer exist");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write($"cleaning up local state failed: {e.Message}");
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, RequestRouter router, WatchHub hub, IdleClock state, CancellationTokenSource shutdown, CancellationTokenSource acceptStop, EngineLog log)
    {
        await using (pipe.ConfigureAwait(false))
        {
            // One bounded reader for the connection's frames, at the largest request kind's limit: the kind is known
            // only once the frame is read, and a judge request may carry that kind's candidate diffs. The loop below
            // is the connection's only reader while requests run, so its stream ending is the disconnect signal for
            // every request in flight: cancelling the connection token stops their work, integrated with the framing
            // instead of a competing one-byte read on the same stream. Requests are handled concurrently per
            // connection and answered in whichever order they finish, each answer echoing its request's id, so a
            // client that sends without waiting correlates by that id; a client that waits for each answer, as every
            // one-request client does, sees the same order it always saw.
            var reader = new PipeLineReader(pipe, ProtocolLimits.MaxJudgeRequestBytes);
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            var writer = PipeFraming.CreateWriter(pipe);
            using var writeLock = new SemaphoreSlim(1, 1);
            var handlers = new List<Task>();
            var handlersLock = new Lock();

            async Task WriteResponseAsync(EngineResponse response, CancellationToken cancellationToken)
            {
                await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    ProtocolJson.Serialize(writer, response);
                    writer.GetSpan(1)[0] = (byte)'\n';
                    writer.Advance(1);
                    if ((await writer.FlushAsync(cancellationToken).ConfigureAwait(false)).IsCompleted)
                        throw new IOException("the client closed the connection");
                }
                finally
                {
                    writeLock.Release();
                }
            }

            async Task HandleFrameAsync(EngineRequest request)
            {
                state.Begin();
                try
                {
                    using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                    EngineResponse response;
                    try
                    {
                        response = await router.HandleAsync(request, requestCancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        response = new EngineResponse.Unanswered(ErrorCode.Timeout, "the request is cancelled");
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // The boundary before the scheduler: a failure the router did not answer still answers.
                        log.Write($"request failed: {e}");
                        response = new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {log.FilePath})");
                    }

                    if (request.RequestId.Length > 0 && response.RequestId is null)
                        response = response with { RequestId = request.RequestId };
                    var cancelled = requestCancellation.IsCancellationRequested;
                    if (!cancelled && !connection.IsCancellationRequested)
                    {
                        try
                        {
                            await WriteResponseAsync(response, requestCancellation.Token).ConfigureAwait(false);
                        }
                        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                            await connection.CancelAsync().ConfigureAwait(false);
                            return;
                        }
                    }

                    if (request is EngineRequest.ShutDown)
                    {
                        if (await router.TryReleaseWorktreeAsync(request.WorktreeRoot).ConfigureAwait(false))
                        {
                            // The shutting-down connection named a secondary worktree this engine releases and
                            // keeps serving the others through; this connection closes with its handler.
                            await connection.CancelAsync().ConfigureAwait(false);
                            return;
                        }

                        await shutdown.CancelAsync().ConfigureAwait(false);
                        await connection.CancelAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    state.End();
                }
            }

            try
            {
                while (!connection.IsCancellationRequested && !shutdown.IsCancellationRequested)
                {
                    PipeLineReader.Frame frame;
                    try
                    {
                        frame = await reader.ReadFrameAsync(connection.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (InvalidDataException e)
                    {
                        log.Write($"request line could not be read: {e.Message}");
                        try
                        {
                            await WriteResponseAsync(new EngineResponse.Unanswered(ErrorCode.Internal, $"the request could not be read (details in {log.FilePath})"), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception writeError) when (writeError is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                        }

                        break;
                    }
                    catch (IOException)
                    {
                        // The client went away; nothing to answer.
                        break;
                    }

                    if (frame.IsCleanEof)
                        break;
                    if (frame.IsTruncatedEof)
                    {
                        log.Write("request line was cut off by the client disconnecting; closing the connection");
                        break;
                    }

                    state.Touch();
                    EngineRequest request;
                    try
                    {
                        // The build id is read before the request's case, which a client of another build may name differently or
                        // not at all, so every such client gets Restart. Restart keeps its exact minimal shape, without
                        // the request id echo, so a client of any build reads it as it always has.
                        var buildId = ProtocolJson.ReadBuildId(frame.Bytes.Span);
                        if (buildId != EngineVersion.Build)
                        {
                            // A request of 5.0.0 names its build id otherwise, so none is read from it.
                            log.Write($"client build {buildId ?? "(none)"} differs; draining for {ClientProcessPath(frame.Bytes)} so the client can start a matching engine");
                            try
                            {
                                await WriteResponseAsync(new EngineResponse.Restart(), CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception writeError) when (writeError is IOException or OperationCanceledException or ObjectDisposedException)
                            {
                            }

                            await acceptStop.CancelAsync().ConfigureAwait(false);
                            break;
                        }

                        var parsed = ProtocolJson.ReadRequest(frame.Bytes.Span);
                        if (parsed is null)
                            break;
                        request = parsed;
                    }
                    catch (JsonException e)
                    {
                        log.Write($"request line could not be read: {e.Message}");
                        try
                        {
                            await WriteResponseAsync(new EngineResponse.Unanswered(ErrorCode.Internal, $"the request could not be read (details in {log.FilePath})"), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception writeError) when (writeError is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                        }

                        break;
                    }

                    if (request is EngineRequest.WatchStream watch)
                    {
                        await StreamWatchAsync(reader, WriteResponseAsync, hub, watch, state, shutdown, log).ConfigureAwait(false);
                        continue;
                    }

                    var handler = HandleFrameAsync(request);
                    lock (handlersLock)
                    {
                        handlers.RemoveAll(task => task.IsCompleted);
                        handlers.Add(handler);
                    }
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The client went away; nothing to answer.
            }
            catch (Exception e)
            {
                log.Write($"request failed: {e}");
            }
            finally
            {
                await connection.CancelAsync().ConfigureAwait(false);
                Task[] running;
                lock (handlersLock)
                    running = [.. handlers];
                try
                {
                    await Task.WhenAll(running).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A handler faults only through what it already logged and answered as Unanswered.
                }

                reader.Complete();
                try
                {
                    writer.Complete();
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>
    ///     Streams the events a <see cref="EngineRequest.WatchStream"/> subscription reads, one
    ///     <see cref="EngineResponse.WatchEventPushed"/> line each, until the client disconnects or the engine stops.
    ///     A disconnect ends the subscription silently: the client going away is not a failure. Each event carries
    ///     the hub sequence number <see cref="WatchHub.Publish"/> stamped on it, so a client that rejoins after a
    ///     drop names the last sequence it delivered as <c>ResumeAfter</c> and the stream continues in order from
    ///     there. The connection reader, otherwise idle while streaming, is the disconnect watch: its stream
    ///     ending cancels the subscription, with no competing read on the stream.
    /// </summary>
    private static async Task StreamWatchAsync(PipeLineReader reader, Func<EngineResponse, CancellationToken, Task> write, WatchHub hub, EngineRequest.WatchStream watch, IdleClock state, CancellationTokenSource shutdown, EngineLog log)
    {
        // A watch stream is not a request the idle clock waits for: it touches the clock once at its start, so a
        // long-lived subscription neither holds the engine open nor counts as activity while it streams.
        WatchStreamBegan(state);
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var disconnect = WatchDisconnectAsync(reader, subscription);
        try
        {
            await foreach (var watchEvent in hub.SubscribeAsync(watch.Scope, watch.ResumeAfter, watch.WorktreeRootFilter, subscription.Token).ConfigureAwait(false))
            {
                if (subscription.IsCancellationRequested)
                    break;
                EngineResponse response = new EngineResponse.WatchEventPushed(watchEvent);
                if (watch.RequestId.Length > 0)
                    response = response with { RequestId = watch.RequestId };
                await write(response, subscription.Token).ConfigureAwait(false);
            }
        }
        catch (FuseException e) when (e.Code == ErrorCode.Busy)
        {
            // Too many live subscriptions: answer the refusal instead of dropping the connection silently.
            EngineResponse response = new EngineResponse.Unanswered(ErrorCode.Busy, e.Message);
            if (watch.RequestId.Length > 0)
                response = response with { RequestId = watch.RequestId };
            try
            {
                await write(response, subscription.Token).ConfigureAwait(false);
            }
            catch (Exception writeError) when (writeError is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The client went away; nothing more to stream.
        }
        catch (Exception e)
        {
            log.Write($"request failed: {e}");
        }
        finally
        {
            await subscription.CancelAsync().ConfigureAwait(false);
            await disconnect.ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     The disconnect watch of a watch stream: the next frame on the connection reader, which a watch client never
    ///     sends. The stream ending between frames, inside a frame, or with a frame against the protocol all cancel
    ///     <paramref name="subscription"/>; the watch's own cancellation, which the read observes, is swallowed.
    /// </summary>
    private static async Task WatchDisconnectAsync(PipeLineReader reader, CancellationTokenSource subscription)
    {
        try
        {
            _ = await reader.ReadFrameAsync(subscription.Token).ConfigureAwait(false);
            await subscription.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            if (!subscription.IsCancellationRequested)
                await subscription.CancelAsync().ConfigureAwait(false);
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

    /// <summary>
    ///     The process path of the client that sent <paramref name="frame"/>, or "(unknown)". The request id starts with
    ///     the client's process id, which names the process while it runs.
    /// </summary>
    private static string ClientProcessPath(ReadOnlyMemory<byte> frame)
    {
        try
        {
            using var document = JsonDocument.Parse(frame);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return "(unknown)";
            if (!document.RootElement.TryGetProperty(RequestIdProperty, out var id) || id.ValueKind != JsonValueKind.String)
                return "(unknown)";
            var text = id.GetString();
            var dash = text?.IndexOf('-') ?? -1;
            if (text is null || dash <= 0 || !int.TryParse(text.AsSpan(0, dash), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pid))
                return "(unknown)";
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName ?? "(unknown)";
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return "(unknown)";
        }
    }

    private static async Task WatchIdleAsync(RepoRoot root, RequestRouter router, IdleClock state, CancellationTokenSource shutdown, EngineLog log)
    {
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), shutdown.Token).ConfigureAwait(false);
                router.Budget.Record(root.StateDirectory, state.IdleDuration);
                if (!Directory.Exists(root.Path))
                {
                    log.Write("repository removed; exiting");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (ShouldExitForMachine(root, router, state))
                {
                    log.Write("memory: machine is short and this engine has been idle the longest; exiting");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (ShouldExitShortenedForMachine(state))
                {
                    log.Write("memory: another engine needs memory and this engine has been idle the longest; exiting after shortened idle");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (state.ShouldExit)
                {
                    log.Write("idle; exiting");
                    await shutdown.CancelAsync().ConfigureAwait(false);
                }
                else if (!router.IsLoading && state.TakeRelease())
                {
                    ReleaseMemory(log);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    ///     True when the machine runs short and this engine is the idlest on it: it records its working set, reads
    ///     every engine's record, and yields only when no busier engine would yield first.
    /// </summary>
    private static bool ShouldExitForMachine(RepoRoot root, RequestRouter router, IdleClock state)
    {
        if (state.ActiveCount > 0 || state.IdleDuration < IdleClock.ReleaseAfter)
            return false;
        router.Budget.Record(root.StateDirectory, state.IdleDuration);
        var engines = MemoryBudget.ReadMachine(Fuse.Paths.LocalState.Repositories);
        var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return MemoryBudget.ShouldExitIdlest(engines, Environment.ProcessId, total);
    }

    /// <summary>
    ///     Releases the cheaply rebuilt caches and then collects and compacts the whole heap, returning the free
    ///     memory to the operating system. A check on a large repository allocates gigabytes that the background
    ///     collector frees without returning, so an idle engine would otherwise keep the size it peaked at.
    /// </summary>
    /// <summary>
    ///     An engine leaves after the shortened idle when another engine needs memory; that decision is below.
    /// </summary>

    private static void ReleaseMemory(EngineLog log)
    {
        var before = Environment.WorkingSet;
        try
        {
            var indexes = SyntaxTokenIndex.ReleaseIdleAll();
            var edgeIndexes = SymbolEdgeIndex.ReleaseIdleAll();
            var assetIndexes = WorkspaceAssetIndex.ReleaseIdleAll();
            var slices = SliceTestCache.ReleaseIdleAll();
            var maps = DynamicTestMap.ReleaseIdleAll();
            RepoWorkspace.ReleaseIdleAll();
            log.Write($"idle release: dropped {indexes} token index entries, {edgeIndexes} symbol edge entries, {assetIndexes} asset index entries, {slices} slice cache entries and {maps} dynamic map projects");
        }
        catch (Exception e)
        {
            // The release must never stop the idle watch: the collection below still returns what is free.
            log.Write($"idle release skipped: {e.Message}");
        }

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        log.Write($"released memory: working set {before / (1024 * 1024)} MB before, {Environment.WorkingSet / (1024 * 1024)} MB after");
    }

    /// <summary>
    ///     True when another engine needs memory and this engine has been idle the longest past the shortened
    ///     idle: it leaves after <see cref="IdleClock.ExitAfterShortened"/> instead of
    ///     <see cref="IdleClock.ExitAfter"/>, and comes back fast from the stored graph and the summaries. The
    ///     working set was recorded for this tick in <see cref="WatchIdleAsync"/>, so this only reads.
    /// </summary>
    private static bool ShouldExitShortenedForMachine(IdleClock state)
    {
        if (state.ActiveCount > 0 || !state.ShouldExitShortened)
            return false;
        var engines = MemoryBudget.ReadMachine(Fuse.Paths.LocalState.Repositories);
        var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return MemoryBudget.MachineNeedsMemory(engines, total) && MemoryBudget.IsIdlest(engines, Environment.ProcessId);
    }


    [DllImport("libc")]
    private static extern int setsid();
}
