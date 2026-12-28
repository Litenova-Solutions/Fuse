using System.Diagnostics;
using Fuse.Check.Sessions;
using Fuse.Engine.Server;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers the session requests without the scheduler, at once: a registration or a guard goes through its own
///     lock, and a watch subscription reads the hub's first event. None waits for initialization.
/// </summary>
internal sealed class SessionRoute
{
    private readonly SessionEdits _sessions;
    private readonly SurfaceGuardStore _guards;
    private readonly WatchHub? _watchHub;
    private readonly RepoRoot _root;
    private readonly EngineLog _log;

    internal SessionRoute(SessionEdits sessions, SurfaceGuardStore guards, WatchHub? watchHub, RepoRoot root, EngineLog log)
    {
        _sessions = sessions;
        _guards = guards;
        _watchHub = watchHub;
        _root = root;
        _log = log;
        if (watchHub is not null)
            sessions.RegistrationChanged = change => PublishRegistrationChange(watchHub, change);
    }

    /// <summary>Publishes one registration change to watchers: a begin or refresh as <see cref="WatchEvent.SessionBegan"/>, every other ending as <see cref="WatchEvent.SessionEnded"/> with its reason.</summary>
    private void PublishRegistrationChange(WatchHub hub, SessionEdits.RegistrationChange change)
    {
        if (change.Reason == SessionEdits.ReasonBegan)
        {
            hub.Publish(new WatchEvent.SessionBegan
            {
                Session = change.Session,
                WorktreeRoot = _root.Path,
                Patterns = [.. change.Patterns],
                Pid = change.Pid,
            });
        }
        else
        {
            hub.Publish(new WatchEvent.SessionEnded
            {
                Session = change.Session,
                WorktreeRoot = _root.Path,
                Reason = change.Reason,
            });
        }
    }

    /// <summary>
    ///     Answers a session registration or a session guard without the scheduler, at once: <see cref="SessionEdits"/>
    ///     applies a registration under its own lock, so a check that reads its writers under that lock sees the
    ///     registration whole or not at all. It waits for no initialization and holds no reader; neither needs the workspace.
    ///     A check answered after a registration counts its files as that session's from that answer on.
    /// </summary>
    internal Task<EngineResponse> SessionAsync(EngineRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(request switch
        {
            EngineRequest.BeginSession begin => BeginSession(begin),
            EngineRequest.BeginSessions begins => BeginSessions(begins),
            EngineRequest.RefreshSession refresh => RefreshSession(refresh),
            EngineRequest.EndSession end => EndSession(end),
            EngineRequest.SessionGuard guard => GuardSession(guard),
            EngineRequest.ListGuards => ListGuards(),
            EngineRequest.RecordSessionEdits edits => RecordSessionEdits(edits),
            _ => throw new UnreachableException($"{request.GetType().Name} is not a session request"),
        });
    }

    /// <summary>
    ///     Answers a watch subscription with its first event. The engine server streams the rest without calling here:
    ///     it subscribes to the watch hub itself and writes one line per event until the client disconnects.
    /// </summary>
    internal async Task<EngineResponse> WatchFirstAsync(EngineRequest.WatchStream watch, CancellationToken cancellationToken)
    {
        if (_watchHub is null)
            return new EngineResponse.WatchEventPushed(HeartbeatFor(watch.Scope));
        try
        {
            await foreach (var watchEvent in _watchHub.SubscribeAsync(watch.Scope, watch.ResumeAfter, watch.WorktreeRootFilter, cancellationToken).ConfigureAwait(false))
                return new EngineResponse.WatchEventPushed(watchEvent);
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }

        throw new UnreachableException("a watch subscription ends only when cancelled");
    }

    /// <summary>The first event of <paramref name="scope"/>'s subscription, which says the stream is up.</summary>
    private WatchEvent.Heartbeat HeartbeatFor(WatchScope scope) => scope switch
    {
        WatchScope.AllSessions => new WatchEvent.Heartbeat { WorktreeRoot = _root.Path, Message = "watching" },
        WatchScope.OneSession one => new WatchEvent.Heartbeat { Session = one.Session, WorktreeRoot = _root.Path, Message = "watching" },
        _ => throw new UnreachableException($"a watch scope is all sessions or one session, not {scope.GetType().Name}"),
    };

    /// <summary>Registers the session that <paramref name="begin"/> names.</summary>
    private EngineResponse BeginSession(EngineRequest.BeginSession begin)
    {
        try
        {
            _sessions.BeginRegistration(begin.Name, begin.Paths, begin.Pid, begin.ProcessStartTicks);
            return new EngineResponse.Acknowledged();
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"BeginSession failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
        }
    }

    /// <summary>Registers every session <paramref name="begins"/> names, atomically: one validation, one lock, one record write.</summary>
    private EngineResponse BeginSessions(EngineRequest.BeginSessions begins)
    {
        try
        {
            _sessions.BeginRegistrations(
                [.. begins.Sessions.Select(s => new SessionEdits.RegistrationSpec(s.Name, s.Paths, s.Pid, s.ProcessStartTicks))]);
            return new EngineResponse.Acknowledged();
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"BeginSessions failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
        }
    }

    /// <summary>Refreshes the registration <paramref name="refresh"/> names, restarting its 4 hours.</summary>
    private EngineResponse RefreshSession(EngineRequest.RefreshSession refresh)
    {
        try
        {
            return _sessions.RefreshRegistration(refresh.Name)
                ? new EngineResponse.Acknowledged()
                : new EngineResponse.Unanswered(ErrorCode.NoRegisteredSession, ErrorMessages.NoRegisteredSession(refresh.Name));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"RefreshSession failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
        }
    }

    /// <summary>Lists every frozen guard now registered.</summary>
    private EngineResponse.GuardsListed ListGuards() =>
        new EngineResponse.GuardsListed([.. _guards.ListGuards()]);

    /// <summary>Ends the registration that <paramref name="end"/> names.</summary>
    private EngineResponse EndSession(EngineRequest.EndSession end)
    {
        try
        {
            return _sessions.EndRegistration(end.Name)
                ? new EngineResponse.Acknowledged()
                : new EngineResponse.Unanswered(ErrorCode.NoRegisteredSession, ErrorMessages.NoRegisteredSession(end.Name));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"EndSession failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
        }
    }

    /// <summary>Applies the frozen patterns that <paramref name="guard"/> registers or removes.</summary>
    private EngineResponse GuardSession(EngineRequest.SessionGuard guard)
    {
        try
        {
            _guards.Apply(guard.Guard);
            return new EngineResponse.Acknowledged();
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"SessionGuard failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
        }
    }

    /// <summary>Credits the paths a client apply wrote on disk to <paramref name="edits"/>'s session.</summary>
    private EngineResponse RecordSessionEdits(EngineRequest.RecordSessionEdits edits)
    {
        try
        {
            if (!SessionEdits.IsValid(edits.Session))
                return new EngineResponse.Unanswered(ErrorCode.InvalidPath, ErrorMessages.InvalidSessionName(edits.Session));
            var paths = new List<RepoPath>(edits.Paths.Length);
            foreach (var named in edits.Paths)
            {
                try
                {
                    var path = _root.PathOfNamed(named);
                    if (_root.Contains(path.Absolute))
                        paths.Add(path);
                }
                catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
                {
                    return new EngineResponse.Unanswered(
                        ErrorCode.InvalidPath,
                        string.IsNullOrWhiteSpace(named) ? ErrorMessages.EmptyPath : ErrorMessages.InvalidPath(named));
                }
            }

            if (paths.Count > 0)
                _sessions.Record(edits.Session, paths);
            return new EngineResponse.Acknowledged();
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"RecordSessionEdits failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
        }
    }
}
