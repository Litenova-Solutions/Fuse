using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Fuse.Engine.Routing;
using Fuse.Failures;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Telemetry;
namespace Fuse.Engine.Server;

/// <summary>
///     Serves one pipe connection: it reads request frames, handles each request concurrently with answers
///     correlated by request id, writes the answers, and streams watch subscriptions. The connection's
///     reader is its only reader while requests run, so the stream ending is the disconnect signal for
///     every request in flight.
/// </summary>
internal sealed class PipeConnectionHandler
{
    private static readonly string RequestIdProperty = JsonNamingPolicy.CamelCase.ConvertName(nameof(EngineRequest.RequestId));

    private readonly RequestRouter _router;
    private readonly IdleClock _clock;
    private readonly EngineLog _log;
    private readonly WatchStreamResponder _watch;

    /// <summary>Creates the handler over the router and idle clock.</summary>
    /// <param name="router">The request router that answers requests.</param>
    /// <param name="hub">The watch hub watch streams subscribe to.</param>
    /// <param name="clock">The idle clock each served request begins and ends on.</param>
    /// <param name="log">The engine log.</param>
    public PipeConnectionHandler(RequestRouter router, WatchHub hub, IdleClock clock, EngineLog log)
    {
        _router = router;
        _clock = clock;
        _log = log;
        _watch = new WatchStreamResponder(hub, clock, log);
    }

    internal async Task ServeAsync(NamedPipeServerStream pipe, CancellationTokenSource shutdown, CancellationTokenSource acceptStop)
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
                _clock.Begin();
                try
                {
                    using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                    EngineResponse response;
                    try
                    {
                        response = await _router.HandleAsync(request, requestCancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        response = new EngineResponse.Unanswered(ErrorCode.Timeout, "the request is cancelled");
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // The boundary before the scheduler: a failure the router did not answer still answers.
                        _log.Write($"request failed: {e}");
                        response = new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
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
                        if (await _router.TryReleaseWorktreeAsync(request.WorktreeRoot).ConfigureAwait(false))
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
                    _clock.End();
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
                        _log.Write($"request line could not be read: {e.Message}");
                        try
                        {
                            await WriteResponseAsync(new EngineResponse.Unanswered(ErrorCode.Internal, $"the request could not be read (details in {_log.FilePath})"), CancellationToken.None).ConfigureAwait(false);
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
                        _log.Write("request line was cut off by the client disconnecting; closing the connection");
                        break;
                    }

                    _clock.Touch();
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
                            _log.Write($"client build {buildId ?? "(none)"} differs; draining for {ProcessPathOf(frame.Bytes)} so the client can start a matching engine");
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
                        _log.Write($"request line could not be read: {e.Message}");
                        try
                        {
                            await WriteResponseAsync(new EngineResponse.Unanswered(ErrorCode.Internal, $"the request could not be read (details in {_log.FilePath})"), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception writeError) when (writeError is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                        }

                        break;
                    }

                    if (request is EngineRequest.WatchStream watch)
                    {
                        await _watch.StreamAsync(reader, WriteResponseAsync, watch, shutdown).ConfigureAwait(false);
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
                _log.Write($"request failed: {e}");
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
    ///     The process path of the client that sent <paramref name="frame"/>, or "(unknown)". The request id starts with
    ///     the client's process id, which names the process while it runs.
    /// </summary>
    private static string ProcessPathOf(ReadOnlyMemory<byte> frame)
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
}
