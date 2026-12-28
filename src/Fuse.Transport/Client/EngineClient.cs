using System.Collections.Concurrent;
using System.IO.Pipes;
using System.IO.Pipelines;
using PipeOptions = System.IO.Pipes.PipeOptions;
using System.Net.Sockets;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Repo.Tracking;
namespace Fuse.Client;

/// <summary>
///     Sends requests to the repository's engine, starting the engine when none is running. Every request travels as
///     one UTF-8 line written straight into the pipe writer's buffers and is answered as one line read through a
///     bounded <see cref="PipeLineReader"/> at the response limit; an answer cut off by the connection closing is told
///     apart from a clean close, and both are answered as a retryable Unanswered once the retries this request allows
///     are spent. Busy answers are retried inside the request's own wait with a delay staggered by queue position
///     (<see cref="Backoff"/>), Restart answers wait for the matching engine, and an Unanswered marked retryable is
///     sent again. The batch session (<see cref="RunBatchSessionAsync"/>) keeps one connection for many requests sent
///     concurrently, correlating each answer by the echoed <see cref="EngineResponse.RequestId"/>.
/// </summary>
internal sealed class EngineClient : IEngineTransport
{
    private EngineClient()
    {
    }

    /// <summary>The transport that talks to the engine over its pipe, for a type that takes an <see cref="IEngineTransport"/>.</summary>
    public static IEngineTransport Default { get; } = new EngineClient();

    /// <summary>Creates a persistent multiplexed transport reusing one pipe session per repository root.</summary>
    public static PersistentEngineTransport CreatePersistentTransport() => new();

    /// <inheritdoc/>
    Task<EngineResponse> IEngineTransport.SendAsync(RepoRoot root, EngineRequest request, TimeSpan timeout, Action<EngineResponse.Busy>? onBusy, CancellationToken cancellationToken) =>
        SendAsync(root, request, timeout, cancellationToken, onBusy);

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long a pipe existence answer is kept, so a round trip that asks twice in quick succession enumerates the pipes once.</summary>
    private static readonly long PipeExistsCacheMs = 100;

    /// <summary>How long the listener probe waits for a socket connect before it stops distinguishing: past it, the probe cannot tell and keeps the caller's behavior.</summary>
    private static readonly TimeSpan PipeProbeTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly ConcurrentDictionary<string, (bool Exists, long ExpiresAt)> PipeExistence = new(StringComparer.Ordinal);

    private static int _counter;

    /// <summary>
    ///     Names the request for the engine's log. The process id keeps two clients apart, the counter keeps two requests
    ///     from one client apart, so a line in <c>engine.log</c> can be matched to the call that produced it.
    /// </summary>
    public static string NextRequestId() => $"{Environment.ProcessId}-{Interlocked.Increment(ref _counter)}";

    /// <summary>Sends <paramref name="request"/> on its own pipe connection and waits for the answer.</summary>
    /// <param name="root">The repository whose engine to use.</param>
    /// <param name="request">The request. Its build id and request id are replaced with this build's and a fresh one on every attempt, and its wait with <paramref name="timeout"/>.</param>
    /// <param name="timeout">How long to wait for the answer, retries included.</param>
    /// <param name="cancellationToken">Cancels the request; the engine stops the work when the connection closes.</param>
    /// <param name="onBusy">Called on each Busy answer the client retries; null stays silent, as hooks do.</param>
    public static async Task<EngineResponse> SendAsync(RepoRoot root, EngineRequest request, TimeSpan timeout, CancellationToken cancellationToken, Action<EngineResponse.Busy>? onBusy = null)
    {
        var sendStarted = Environment.TickCount64;
        EngineResponse.Busy? lastBusy = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var restarts = 0;
            for (var attempt = 0; ;)
            {
                PipeLineReader.Frame frame;
                try
                {
                    var stamped = Stamp(root, request, timeout);
                    var pipe = await ConnectAsync(root, deadline.Token).ConfigureAwait(false);
                    await using var pipeLifetime = pipe.ConfigureAwait(false);
                    var writer = PipeFraming.CreateWriter(pipe);
                    ProtocolJson.Serialize(writer, stamped);
                    writer.GetSpan(1)[0] = (byte)'\n';
                    writer.Advance(1);
                    if ((await writer.FlushAsync(deadline.Token).ConfigureAwait(false)).IsCompleted)
                        throw new IOException("the Fuse engine closed the connection");
                    var reader = new PipeLineReader(pipe, ProtocolLimits.MaxResponseBytes);
                    try
                    {
                        frame = await reader.ReadFrameAsync(deadline.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        reader.Complete();
                    }
                }
                catch (InvalidDataException)
                {
                    return new EngineResponse.Unanswered(ErrorCode.Internal, $"the Fuse engine sent an answer this client cannot read (the answer exceeds the {ProtocolLimits.MaxResponseBytes} byte limit; see {Path.Combine(root.StateDirectory, "engine.log")})");
                }
                catch (IOException) when (attempt < 4)
                {
                    // On Linux and macOS each pipe server instance accepts one connection and closes its socket, so a
                    // connection that arrives in between is reset. Every request is safe to send again.
                    await Task.Delay(Backoff.ForAttempt(attempt++), deadline.Token).ConfigureAwait(false);
                    continue;
                }

                if (frame.IsCleanEof)
                {
                    if (attempt < 1)
                    {
                        attempt++;
                        continue;
                    }

                    return new EngineResponse.Unanswered(ErrorCode.Internal, $"the Fuse engine closed the connection (see {Path.Combine(root.StateDirectory, "engine.log")})") { Retryable = true };
                }

                if (frame.IsTruncatedEof)
                {
                    // The answer was cut off mid-line: the engine may have been restarted or killed while writing it.
                    // The request is safe to send again, on a fresh connection to the engine that took its place.
                    if (attempt < 2)
                    {
                        await Task.Delay(Backoff.ForAttempt(attempt++), deadline.Token).ConfigureAwait(false);
                        continue;
                    }

                    return new EngineResponse.Unanswered(ErrorCode.Internal, $"the Fuse engine closed the connection in the middle of its answer (see {Path.Combine(root.StateDirectory, "engine.log")})") { Retryable = true };
                }

                var reason = Read(frame.Bytes.Span, out var response);
                if (reason is not null || response is null)
                {
                    var detail = reason ?? "the answer names no case";
                    return new EngineResponse.Unanswered(ErrorCode.Internal, $"the Fuse engine sent an answer this client cannot read ({detail}; see {Path.Combine(root.StateDirectory, "engine.log")})");
                }

                if (response is EngineResponse.Busy busy)
                {
                    // The engine refused the request at once instead of queueing it past the wait. Send it again
                    // after the staggered estimate, within this request's own wait; past the wait the answer is Busy,
                    // which the command line prints and a hook leaves silent, as it leaves every answer but a missing
                    // restore and introduced errors.
                    lastBusy = busy;
                    var remainingMs = timeout.TotalMilliseconds - (Environment.TickCount64 - sendStarted);
                    if (remainingMs <= 0)
                        return new EngineResponse.Unanswered(ErrorCode.Busy, ErrorMessages.Busy(busy.Position, busy.EstimatedWaitMs));
                    var delay = Backoff.ForBusy(busy, Random.Shared);
                    if (delay.TotalMilliseconds >= remainingMs)
                        return new EngineResponse.Unanswered(ErrorCode.Busy, ErrorMessages.Busy(busy.Position, busy.EstimatedWaitMs));
                    onBusy?.Invoke(busy);
                    await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
                    continue;
                }

                if (response is EngineResponse.Restart)
                {
                    // An engine from another build is draining; wait with backoff for the matching engine to take its
                    // place, within this request's own wait.
                    restarts++;
                    await Task.Delay(Backoff.ForRestart(restarts, Random.Shared), deadline.Token).ConfigureAwait(false);
                    continue;
                }

                if (response is EngineResponse.Unanswered { Retryable: true } && attempt < 2)
                {
                    await Task.Delay(Backoff.ForAttempt(attempt++), deadline.Token).ConfigureAwait(false);
                    continue;
                }

                return response;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (lastBusy is not null)
                return new EngineResponse.Unanswered(ErrorCode.Busy, ErrorMessages.Busy(lastBusy.Position, lastBusy.EstimatedWaitMs));
            return new EngineResponse.Unanswered(ErrorCode.Timeout, $"the Fuse engine did not answer within {timeout.TotalSeconds:0} s");
        }
        catch (FuseException e)
        {
            return new EngineResponse.Unanswered(e.Code, e.Message);
        }
        catch (IOException e)
        {
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"could not connect to the Fuse engine: {e.Message}") { Retryable = true };
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"could not start the Fuse engine: {e.Message}");
        }
    }

    /// <summary>
    ///     Reads <paramref name="utf8"/> into <paramref name="response"/> and returns why it is not a complete answer,
    ///     or null when it is one. Every case the engine answers with is named here: a frame that is not JSON, that
    ///     was cut off, that names no case this build knows, or whose answer leaves out what the client prints would
    ///     otherwise end the command with an exception instead of exit code 2.
    /// </summary>
    private static string? Read(ReadOnlySpan<byte> utf8, out EngineResponse? response)
    {
        response = null;
        try
        {
            response = ProtocolJson.ReadResponse(utf8);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException)
        {
            return e is NotSupportedException ? "the answer names no case" : "the answer is not complete JSON";
        }

        var complete = response switch
        {
            null => true,
            EngineResponse.Acknowledged => true,
            EngineResponse.CheckAnswered { Report: var report } => report is { Errors: not null, Projects: not null, DeclarationsChangedIn: not null }
                                                                    && report.Errors.All(e => e?.Error is not null),
            EngineResponse.PlanAnswered { Plan: var plan } => plan is { Runs: not null, Summary: not null }
                                                              && plan.Runs.All(r => r is { Project: not null, Name: not null, Mode: not null }),
            EngineResponse.Unanswered unanswered => unanswered.Message is not null,
            EngineResponse.Restart => true,
            EngineResponse.ChangedBuildAnswered { Plan: var changed } => changed is { BuildProjects: not null, ChangedInProjects: not null },
            EngineResponse.StatusAnswered { Engine: var engine } => engine is not null,
            EngineResponse.Busy => true,
            EngineResponse.MemoryYielded => true,
            EngineResponse.JudgeAnswered { Report: var judge } => judge is not null,
            EngineResponse.GraphAnswered { Report: var graph } => graph is not null,
            EngineResponse.ImpactAnswered { Report: var impact } => impact is not null,
            EngineResponse.WatchEventPushed { Event: var pushed } => pushed is not null,
            EngineResponse.OutlineAnswered { Report: var outline } => outline is { Files: not null },
            EngineResponse.SymbolRefsAnswered { Report: var refs } => refs is { Definitions: not null, Implementations: not null, References: not null },
            EngineResponse.SymbolPathAnswered { Report: var pathReport } => pathReport is { Paths: not null },
            EngineResponse.RefactorPlanned { Plan: var refactor } => refactor is { Moves: not null, Edits: not null, Deletes: not null, Conflicts: not null },
            EngineResponse.BuildVerified { Report: var build } => build is not null,
            EngineResponse.BriefAnswered { Report: var brief } => brief is not null,
            EngineResponse.PartitionAnswered { Report: var partition } => partition is not null,
            EngineResponse.GuardsListed { Guards: var guards } => guards is not null,
            EngineResponse.PlanReportAnswered { Report: var planReport } => planReport is not null,
            _ => true,
        };
        return complete ? null : "the answer leaves out part of the result";
    }

    /// <summary>
    ///     True when an engine's pipe exists, checked without connecting (a connection attempt waits for a
    ///     timeout). An answer is kept per pipe name for 100 ms, so a post-edit round trip and a background
    ///     post-edit's confirmation round trip enumerate the pipes at most once between them.
    /// </summary>
    internal static bool PipeExists(string name) => PipeExists(name, Environment.TickCount64);

    /// <summary>True when an engine's pipe exists, as of <paramref name="now"/> in <see cref="Environment.TickCount64"/> milliseconds.</summary>
    internal static bool PipeExists(string name, long now)
    {
        if (PipeExistence.TryGetValue(name, out var kept) && now < kept.ExpiresAt)
            return kept.Exists;
        bool exists;
        try
        {
            if (OperatingSystem.IsWindows())
                exists = Directory.EnumerateFiles(@"\\.\pipe\", name).Any();
            else
                exists = File.Exists(PipeSocketPath(name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true; // Cannot tell; try to connect.
        }

        PipeExistence[name] = (exists, now + PipeExistsCacheMs);
        return exists;
    }

    /// <summary>
    ///     The socket file .NET listens on for the pipe <paramref name="name"/> on Linux and macOS: the temp directory
    ///     with <c>CoreFxPipe_</c> before the name, as the runtime's <c>PipeStream.Unix.GetPipePath</c> builds it. It
    ///     names no file on Windows, where a pipe is not a file.
    /// </summary>
    internal static string PipeSocketPath(string name) => Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + name);

    /// <summary>
    ///     True when a process listens on the pipe's socket: the probe connects a raw socket and closes it at once,
    ///     which a live engine accepts and drops. False when the socket file is missing or the connect is refused,
    ///     because the engine was killed without closing its pipe. True on Windows, where a pipe is not a file, and
    ///     whenever the probe cannot tell, so the caller keeps its existing behavior. The connect is bounded by
    ///     <see cref="PipeProbeTimeout"/> and by <paramref name="cancellationToken"/>; a caller cancellation propagates,
    ///     a bound expiry reads as cannot-tell.
    /// </summary>
    /// <param name="name">The pipe name to probe.</param>
    /// <param name="cancellationToken">Cancels the probe; the internal bound applies on top of it.</param>
    internal static async Task<bool> PipeHasListenerAsync(string name, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return true;
        var path = PipeSocketPath(name);
        if (!File.Exists(path))
            return false;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(PipeProbeTimeout);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), bound.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return true; // The bound expired before the socket answered: cannot tell.
        }
        catch (SocketException e)
        {
            // Only a refused connect proves no process listens; anything else keeps the existing behavior.
            return e.SocketErrorCode != SocketError.ConnectionRefused;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>True when a process listens on the pipe's socket, blocking for the bounded probe; prefer <see cref="PipeHasListenerAsync"/> where an await is at hand.</summary>
    internal static bool PipeHasListener(string name) => PipeHasListenerAsync(name, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task<NamedPipeClientStream> ConnectAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        var begin = Environment.TickCount64;
        long lastStart = 0;
        if (!PipeExists(root.PipeName))
        {
            // No engine yet. Start one only where there is a C# project or a frontend package to analyze, so hooks cost almost nothing elsewhere.
            if (!await RepoProbe.HasAnyProjectsAsync(root, cancellationToken).ConfigureAwait(false))
                throw new FuseException(ErrorCode.NoProjects, ErrorMessages.NoProjects);
            EngineLauncher.Start(root.Path);
            lastStart = Environment.TickCount64;
        }

        while (true)
        {
            if (PipeExists(root.PipeName))
            {
                var pipe = new NamedPipeClientStream(".", root.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.ConnectAsync(250, cancellationToken).ConfigureAwait(false);
                    return pipe;
                }
                catch (Exception e) when (e is TimeoutException or IOException)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    if (!await PipeHasListenerAsync(root.PipeName, cancellationToken).ConfigureAwait(false) && Environment.TickCount64 - lastStart > 1500)
                    {
                        // No process listens on the pipe's socket: the engine was killed without closing its
                        // pipe. Start one as when the pipe is missing; it removes the file once it holds the
                        // root's mutex. On Windows the probe always answers true, so this changes nothing there.
                        // A redundant start is harmless: the second engine exits at once.
                        EngineLauncher.Start(root.Path);
                        lastStart = Environment.TickCount64;
                    }
                }
            }
            else if (Environment.TickCount64 - lastStart > 1500)
            {
                // No pipe: the engine is not running, or a starting engine lost the root's mutex to one that was
                // exiting. Starting again is harmless: a redundant start is single-flight per repository, and a
                // redundant engine exits at once.
                EngineLauncher.Start(root.Path);
                lastStart = Environment.TickCount64;
            }

            if (Environment.TickCount64 - begin > StartTimeout.TotalMilliseconds)
                throw new IOException($"it did not start within {StartTimeout.TotalSeconds:0} s (see {Path.Combine(root.StateDirectory, "engine.log")})");
            await Task.Delay(40, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Sends a <see cref="EngineRequest.YieldMemory"/> signal if an engine is already running for
    ///     <paramref name="root"/>, without ever starting one. Returns null when no engine runs or it cannot answer
    ///     within the short yield timeout.
    /// </summary>
    public static async Task<EngineResponse?> TryYieldMemoryAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        if (!PipeExists(root.PipeName))
            return null;
        var timeout = TimeSpan.FromSeconds(2);
        var request = Stamp(root, new EngineRequest.YieldMemory(), timeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var pipe = new NamedPipeClientStream(".", root.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await using var pipeLifetime = pipe.ConfigureAwait(false);
            await pipe.ConnectAsync(500, deadline.Token).ConfigureAwait(false);
            var writer = PipeFraming.CreateWriter(pipe);
            ProtocolJson.Serialize(writer, request);
            writer.GetSpan(1)[0] = (byte)'\n';
            writer.Advance(1);
            await writer.FlushAsync(deadline.Token).ConfigureAwait(false);
            var reader = new PipeLineReader(pipe, ProtocolLimits.MaxResponseBytes);
            PipeLineReader.Frame frame;
            try
            {
                frame = await reader.ReadFrameAsync(deadline.Token).ConfigureAwait(false);
            }
            finally
            {
                reader.Complete();
            }
            if (frame.IsCleanEof || frame.IsTruncatedEof || Read(frame.Bytes.Span, out var response) is not null)
                return null;
            return response;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Runs a sequence of sends over one persistent pipe session (reconnecting automatically when the engine
    ///     closes the connection after an answer), eliminating per-request process spawns for <c>fuse batch</c>. The
    ///     send the callback receives is safe to call concurrently; the callback bounds how many sends are in flight.
    /// </summary>
    /// <param name="onBusy">Called on each Busy answer the session retries; null stays silent, as hooks do.</param>
    public static async Task RunBatchSessionAsync(
        RepoRoot root,
        Func<Func<EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>>, Task> run,
        CancellationToken cancellationToken,
        Action<EngineResponse.Busy>? onBusy = null)
    {
        var session = new PipeSession(root);
        await using var sessionLifetime = session.ConfigureAwait(false);
        await run((req, timeout, ct) => session.SendAsync(req, timeout, ct, onBusy)).ConfigureAwait(false);
    }

    /// <summary>
    ///     Streams server-push <see cref="WatchEvent"/> messages from a running engine's pipe until
    ///     <paramref name="cancellationToken"/> is cancelled, subscribing again after a drop, for example when the
    ///     engine restarts, with <c>ResumeAfter</c> set to the last sequence number the subscription delivered.
    ///     True when cancellation ended the stream, so the caller exits; false when no engine runs or the engine does
    ///     not support push streams, so the caller falls back to polling.
    /// </summary>
    public static async Task<bool> WatchStreamAsync(
        RepoRoot root,
        EngineRequest.WatchStream request,
        Func<WatchEvent, Task> onEvent,
        CancellationToken cancellationToken)
    {
        if (!PipeExists(root.PipeName))
            return false;
        // True once an event arrived: push works, so a later drop subscribes again instead of falling back to polling.
        var supported = false;
        var restarts = 0;
        var lastSeq = request.ResumeAfter;
        while (!cancellationToken.IsCancellationRequested)
        {
            var dropped = false;
            try
            {
                if (!PipeExists(root.PipeName))
                {
                    // The engine is gone. When push never worked there is nothing to rejoin, so the caller polls;
                    // after a drop the engine may still be restarting, so wait for its pipe within the start window.
                    if (!supported)
                        return false;
                    var begin = Environment.TickCount64;
                    while (!PipeExists(root.PipeName))
                    {
                        if (Environment.TickCount64 - begin > StartTimeout.TotalMilliseconds)
                            return false;
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                var stamped = (EngineRequest.WatchStream)Stamp(root, request with { ResumeAfter = lastSeq }, TimeSpan.FromHours(24));
                var pipe = new NamedPipeClientStream(".", root.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await using var pipeLifetime = pipe.ConfigureAwait(false);
                await pipe.ConnectAsync(1000, cancellationToken).ConfigureAwait(false);
                var writer = PipeFraming.CreateWriter(pipe);
                ProtocolJson.Serialize(writer, stamped);
                writer.GetSpan(1)[0] = (byte)'\n';
                writer.Advance(1);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

                // The engine writes events back to back, so two can arrive in one read; the reader keeps the second.
                var reader = new PipeLineReader(pipe, ProtocolLimits.MaxWatchEventBytes);
                var restart = false;
                while (!cancellationToken.IsCancellationRequested && !restart)
                {
                    var frame = await reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                    if (frame.IsCleanEof || frame.IsTruncatedEof)
                        break;
                    if (Read(frame.Bytes.Span, out var response) is not null || response is null)
                        break;
                    if (response is EngineResponse.WatchEventPushed pushed)
                    {
                        supported = true;
                        restarts = 0;
                        if (pushed.Event.Seq > lastSeq)
                            lastSeq = pushed.Event.Seq;
                        await onEvent(pushed.Event).ConfigureAwait(false);
                        continue;
                    }

                    if (response is EngineResponse.Restart)
                    {
                        // An engine from another build is draining while a matching engine starts, so this
                        // subscription waits and subscribes again whatever it has read so far.
                        restarts++;
                        await Task.Delay(Backoff.ForRestart(restarts, Random.Shared), cancellationToken).ConfigureAwait(false);
                        restart = true;
                    }

                    if (response is EngineResponse.Unanswered)
                    {
                        reader.Complete();
                        return false;
                    }
                }

                reader.Complete();

                if (restart)
                    continue;
                if (cancellationToken.IsCancellationRequested)
                    return true;
                if (!supported)
                    return false;
                dropped = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return true;
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
            {
                if (cancellationToken.IsCancellationRequested)
                    return true;
                if (!supported)
                    return false;
                dropped = true;
            }

            // The stream dropped after events flowed: pause so a flap does not spin, then subscribe again.
            if (dropped)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return true;
                }
            }
        }

        return true;
    }

    private static EngineRequest Stamp(RepoRoot root, EngineRequest request, TimeSpan timeout) =>
        request with
        {
            BuildId = EngineVersion.Build,
            RequestId = NextRequestId(),
            WaitMs = (long)timeout.TotalMilliseconds,
            WorktreeRoot = request.WorktreeRoot ?? root.Path,
        };

    /// <summary>
    ///     One persistent pipe connection carrying many requests at once, for <c>fuse batch</c>: sends register under
    ///     their stamped request id, one reader loop completes each send from the answer that echoes its id, and a
    ///     dropped connection fails every send still waiting on it as a retryable drop, so each send resends within
    ///     its own wait. Sends are safe to call concurrently; writes are serialized so frames never interleave, and a
    ///     reconnect is serialized so two sends never open two connections. When the engine closes the connection
    ///     after a single answer, as it does for a one-request client, the next send reconnects.
    /// </summary>
    internal sealed class PipeSession : IAsyncDisposable
    {
        private readonly RepoRoot _root;
        private readonly SemaphoreSlim _connectLock = new(1, 1);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<string, (int Generation, TaskCompletionSource<EngineResponse> Completion)> _pending = new(StringComparer.Ordinal);
        private NamedPipeClientStream? _pipe;
        private PipeWriter? _writer;
        private PipeLineReader? _reader;
        private CancellationTokenSource? _connection;
        private Task? _readerTask;
        private int _generation;
        private volatile bool _connected;
        private bool _disposed;

        public PipeSession(RepoRoot root)
        {
            _root = root;
        }

        /// <param name="onBusy">Called on each Busy answer the session retries; null stays silent, as hooks do.</param>
        public async Task<EngineResponse> SendAsync(EngineRequest request, TimeSpan timeout, CancellationToken cancellationToken, Action<EngineResponse.Busy>? onBusy = null)
        {
            var sendStarted = Environment.TickCount64;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                var restarts = 0;
                for (var attempt = 0; ;)
                {
                    var stamped = Stamp(_root, request, timeout);
                    var completion = new TaskCompletionSource<EngineResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                    EngineResponse response;
                    try
                    {
                        var (writer, generation) = await EnsureConnectedAsync(deadline.Token).ConfigureAwait(false);
                        _pending[stamped.RequestId] = (generation, completion);
                        await _writeLock.WaitAsync(deadline.Token).ConfigureAwait(false);
                        try
                        {
                            ProtocolJson.Serialize(writer, stamped);
                            writer.GetSpan(1)[0] = (byte)'\n';
                            writer.Advance(1);
                            if ((await writer.FlushAsync(deadline.Token).ConfigureAwait(false)).IsCompleted)
                                throw new ConnectionDroppedException(false);
                        }
                        finally
                        {
                            _writeLock.Release();
                        }

                        response = await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                    }
                    catch (EngineRestartingException)
                    {
                        _pending.TryRemove(stamped.RequestId, out _);
                        restarts++;
                        await ResetConnectionAsync().ConfigureAwait(false);
                        await Task.Delay(Backoff.ForRestart(restarts, Random.Shared), deadline.Token).ConfigureAwait(false);
                        continue;
                    }
                    catch (ConnectionDroppedException dropped)
                    {
                        _pending.TryRemove(stamped.RequestId, out _);
                        if (attempt < 2)
                        {
                            await Task.Delay(Backoff.ForAttempt(attempt++), deadline.Token).ConfigureAwait(false);
                            continue;
                        }

                        return new EngineResponse.Unanswered(ErrorCode.Internal, dropped.Truncated
                            ? $"the Fuse engine closed the connection in the middle of its answer (see {Path.Combine(_root.StateDirectory, "engine.log")})"
                            : $"the Fuse engine closed the connection (see {Path.Combine(_root.StateDirectory, "engine.log")})")
                        { Retryable = true };
                    }
                    catch (InvalidDataException)
                    {
                        _pending.TryRemove(stamped.RequestId, out _);
                        return new EngineResponse.Unanswered(ErrorCode.Internal, $"the Fuse engine sent an answer this client cannot read (the answer exceeds the {ProtocolLimits.MaxResponseBytes} byte limit; see {Path.Combine(_root.StateDirectory, "engine.log")})");
                    }
                    catch (IOException e)
                    {
                        _pending.TryRemove(stamped.RequestId, out _);
                        await ResetConnectionAsync().ConfigureAwait(false);
                        if (attempt < 4)
                        {
                            await Task.Delay(Backoff.ForAttempt(attempt++), deadline.Token).ConfigureAwait(false);
                            continue;
                        }

                        return new EngineResponse.Unanswered(ErrorCode.Internal, $"could not connect to the Fuse engine: {e.Message}") { Retryable = true };
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        _pending.TryRemove(stamped.RequestId, out _);
                        return new EngineResponse.Unanswered(ErrorCode.Timeout, $"the Fuse engine did not answer within {timeout.TotalSeconds:0} s");
                    }
                    catch (OperationCanceledException)
                    {
                        _pending.TryRemove(stamped.RequestId, out _);
                        throw;
                    }

                    if (response is EngineResponse.Busy busy)
                    {
                        var remainingMs = timeout.TotalMilliseconds - (Environment.TickCount64 - sendStarted);
                        if (remainingMs <= 0)
                            return new EngineResponse.Unanswered(ErrorCode.Busy, ErrorMessages.Busy(busy.Position, busy.EstimatedWaitMs));
                        var delay = Backoff.ForBusy(busy, Random.Shared);
                        if (delay.TotalMilliseconds >= remainingMs)
                            return new EngineResponse.Unanswered(ErrorCode.Busy, ErrorMessages.Busy(busy.Position, busy.EstimatedWaitMs));
                        onBusy?.Invoke(busy);
                        await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (response is EngineResponse.Restart)
                    {
                        restarts++;
                        await ResetConnectionAsync().ConfigureAwait(false);
                        await Task.Delay(Backoff.ForRestart(restarts, Random.Shared), deadline.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (response is EngineResponse.Unanswered { Retryable: true } && attempt < 2)
                    {
                        await Task.Delay(Backoff.ForAttempt(attempt++), deadline.Token).ConfigureAwait(false);
                        continue;
                    }

                    return response;
                }
            }
            catch (FuseException e)
            {
                return new EngineResponse.Unanswered(e.Code, e.Message);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
            {
                return new EngineResponse.Unanswered(ErrorCode.Internal, $"could not start the Fuse engine: {e.Message}");
            }
        }

        /// <summary>
        ///     The live connection's writer and its generation, opening the connection when none is live. The
        ///     generation scopes every registration the reader loop may complete or fail, so a loop from a dead
        ///     connection never touches a send registered on its replacement.
        /// </summary>
        private async Task<(PipeWriter Writer, int Generation)> EnsureConnectedAsync(CancellationToken cancellationToken)
        {
            if (_connected && _writer is not null)
                return (_writer, Volatile.Read(ref _generation));
            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_connected && _writer is not null)
                    return (_writer, Volatile.Read(ref _generation));
                await ResetLockedAsync().ConfigureAwait(false);
                var pipe = await ConnectAsync(_root, cancellationToken).ConfigureAwait(false);
                _pipe = pipe;
                _writer = PipeFraming.CreateWriter(pipe);
                _reader = new PipeLineReader(pipe, ProtocolLimits.MaxResponseBytes);
                _connection = new CancellationTokenSource();
                var generation = Interlocked.Increment(ref _generation);
                _connected = true;
                _readerTask = ReadLoopAsync(_reader, generation, _connection.Token);
                return (_writer, generation);
            }
            finally
            {
                _connectLock.Release();
            }
        }

        /// <summary>Closes the current connection under the connect lock, so the next send reconnects.</summary>
        private async Task ResetConnectionAsync()
        {
            await _connectLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await ResetLockedAsync().ConfigureAwait(false);
            }
            finally
            {
                _connectLock.Release();
            }
        }

        /// <summary>
        ///     Stops the reader loop and closes the connection. The loop's exit fails every send still registered on
        ///     its generation, which is how the other sends sharing the connection learn to resend.
        /// </summary>
        private async Task ResetLockedAsync()
        {
            _connected = false;
            Interlocked.Increment(ref _generation);
            if (_connection is not null)
                await _connection.CancelAsync().ConfigureAwait(false);
            if (_readerTask is not null)
            {
                try
                {
                    await _readerTask.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The loop faults its pending sends as it exits; its own failure adds nothing to report.
                }

                _readerTask = null;
            }

            _writer?.Complete();
            _writer = null;
            _reader?.Complete();
            _reader = null;
            _connection?.Dispose();
            _connection = null;
            if (_pipe is not null)
            {
                await _pipe.DisposeAsync().ConfigureAwait(false);
                _pipe = null;
            }
        }

        /// <summary>
        ///     Completes each send from the answer that echoes its request id, until the connection ends; then fails
        ///     every send still waiting on this generation (a truncated frame distinctly, so the send reports a
        ///     cut-off answer). An answer that names no request, as Restart and a parse refusal do, completes the
        ///     one waiting send when exactly one waits, and a Restart with sends in flight fails them all as
        ///     restarting, every send then waiting for the matching engine on its own behalf.
        /// </summary>
        private async Task ReadLoopAsync(PipeLineReader reader, int generation, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var frame = await reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                    if (frame.IsCleanEof || frame.IsTruncatedEof)
                    {
                        FaultPending(generation, new ConnectionDroppedException(frame.IsTruncatedEof));
                        return;
                    }

                    var reason = Read(frame.Bytes.Span, out var response);
                    if (reason is not null || response is null)
                    {
                        var detail = reason ?? "the answer names no case";
                        CompleteUnmatched(generation, new EngineResponse.Unanswered(ErrorCode.Internal, $"the Fuse engine sent an answer this client cannot read ({detail}; see {Path.Combine(_root.StateDirectory, "engine.log")})"));
                        continue;
                    }

                    if (response is EngineResponse.Restart && response.RequestId is null)
                    {
                        FaultPending(generation, new EngineRestartingException());
                        continue;
                    }

                    if (response.RequestId is { Length: > 0 } id)
                    {
                        if (_pending.TryRemove(id, out var pending) && pending.Generation == generation)
                            pending.Completion.TrySetResult(response);
                        continue;
                    }

                    CompleteUnmatched(generation, response);
                }
            }
            catch (InvalidDataException e)
            {
                FaultPending(generation, e);
            }
            catch (Exception e) when (e is IOException or not OperationCanceledException)
            {
                FaultPending(generation, new ConnectionDroppedException(false));
            }
            finally
            {
                FaultPending(generation, new ConnectionDroppedException(false));
                if (Volatile.Read(ref _generation) == generation)
                    _connected = false;
            }
        }

        /// <summary>Completes the one send waiting on <paramref name="generation"/>, when exactly one waits, with an answer that named no request.</summary>
        private void CompleteUnmatched(int generation, EngineResponse response)
        {
            string? onlyId = null;
            foreach (var pair in _pending)
            {
                if (pair.Value.Generation != generation)
                    continue;
                if (onlyId is not null)
                    return;
                onlyId = pair.Key;
            }

            if (onlyId is not null && _pending.TryRemove(onlyId, out var pending))
                pending.Completion.TrySetResult(response);
        }

        /// <summary>Fails every send still waiting on <paramref name="generation"/> with <paramref name="failure"/>.</summary>
        private void FaultPending(int generation, Exception failure)
        {
            foreach (var pair in _pending)
            {
                if (pair.Value.Generation != generation)
                    continue;
                if (_pending.TryRemove(pair.Key, out var pending))
                    pending.Completion.TrySetException(failure);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            await ResetConnectionAsync().ConfigureAwait(false);
            _connectLock.Dispose();
            _writeLock.Dispose();
        }

        /// <summary>The connection closed or broke under a waiting send; <see cref="Truncated"/> says whether its answer was cut off mid-frame.</summary>
        private sealed class ConnectionDroppedException(bool truncated) : IOException("the Fuse engine closed the connection")
        {
            /// <summary>True when the connection ended inside the answer's frame, before its newline.</summary>
            public bool Truncated { get; } = truncated;
        }

        /// <summary>An answer of Restart reached sends in flight on the connection: the engine is draining for a matching build.</summary>
        private sealed class EngineRestartingException : Exception
        {
            public EngineRestartingException()
                : base("the Fuse engine is restarting")
            {
            }
        }
    }
}
