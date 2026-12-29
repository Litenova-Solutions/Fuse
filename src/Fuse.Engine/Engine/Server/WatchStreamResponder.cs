using Fuse.Failures;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Telemetry;
namespace Fuse.Engine.Server;

/// <summary>
///     Streams the events a watch subscription reads, one pushed event line each, until the client
///     disconnects or the engine stops. The connection reader, otherwise idle while streaming, is the
///     disconnect watch.
/// </summary>
internal sealed class WatchStreamResponder
{
    private readonly WatchHub _hub;
    private readonly IdleClock _clock;
    private readonly EngineLog _log;

    /// <summary>Creates the responder over the watch hub and idle clock.</summary>
    /// <param name="hub">The watch hub events publish to.</param>
    /// <param name="clock">The idle clock a stream start touches once.</param>
    /// <param name="log">The engine log.</param>
    public WatchStreamResponder(WatchHub hub, IdleClock clock, EngineLog log)
    {
        _hub = hub;
        _clock = clock;
        _log = log;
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
    internal async Task StreamAsync(PipeLineReader reader, Func<EngineResponse, CancellationToken, Task> write, EngineRequest.WatchStream watch, CancellationTokenSource shutdown)
    {
        // A watch stream is not a request the idle clock waits for: it touches the clock once at its start, so a
        // long-lived subscription neither holds the engine open nor counts as activity while it streams.
        _clock.Touch();
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var disconnect = WatchDisconnectAsync(reader, subscription);
        try
        {
            await foreach (var watchEvent in _hub.SubscribeAsync(watch.Scope, watch.ResumeAfter, watch.WorktreeRootFilter, subscription.Token).ConfigureAwait(false))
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
            _log.Write($"request failed: {e}");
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
    private async Task WatchDisconnectAsync(PipeLineReader reader, CancellationTokenSource subscription)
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
}
