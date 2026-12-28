using Fuse.Protocol.Analysis;
namespace Fuse.Protocol.Requests;

internal abstract partial record EngineRequest
{
    /// <summary>Registers an external writer as a session for the path patterns it writes.</summary>
    /// <param name="Name">The name the launcher gives the writer.</param>
    /// <param name="Paths">Repository-relative path patterns, as the launcher named them.</param>
    public sealed record BeginSession(string Name, string[] Paths) : EngineRequest
    {
        /// <summary>The name. A line without it reads as empty, which no registration holds.</summary>
        public string Name { get; init; } = Name ?? "";

        /// <summary>
        ///     The process the registration is tied to, or null for no process. The registration ends when that process
        ///     exits, checked as registrations are read; the 4-hour expiry stays as the fallback. A line without it, or
        ///     with a value that names no process, reads as null.
        /// </summary>
        private readonly int? _pid;
        private readonly long? _processStartTicks;

        public int? Pid
        {
            get => _pid;
            init => _pid = value is > 0 ? value : null;
        }

        /// <summary>Optional process start-time stamp matching <see cref="Pid"/> so PID reuse cannot keep a dead registration alive.</summary>
        public long? ProcessStartTicks
        {
            get => _processStartTicks;
            init => _processStartTicks = value is > 0 ? value : null;
        }

        /// <summary>The patterns. A line without the list reads as one that names none.</summary>
        public string[] Paths { get; init; } = Paths ?? [];
    }

    /// <summary>Atomically registers a batch of writer sessions under one lock and one atomic store write.</summary>
    /// <param name="Sessions">The session specifications to register together.</param>
    public sealed record BeginSessions(SessionRegistrationSpec[] Sessions) : EngineRequest
    {
        /// <summary>The sessions to register. A line without them reads as empty.</summary>
        public SessionRegistrationSpec[] Sessions { get; init; } = Sessions ?? [];
    }

    /// <summary>Extends the expiry window of an existing live registration (<c>fuse session refresh &lt;name&gt;</c>).</summary>
    /// <param name="Name">The name of the registration to refresh.</param>
    public sealed record RefreshSession(string Name) : EngineRequest
    {
        /// <summary>The name. A line without it reads as empty.</summary>
        public string Name { get; init; } = Name ?? "";
    }

    /// <summary>Ends the registration an earlier begin request made.</summary>
    /// <param name="Name">The name the launcher gave the writer.</param>
    public sealed record EndSession(string Name) : EngineRequest
    {
        /// <summary>The name. A line without it reads as empty, which no registration holds.</summary>
        public string Name { get; init; } = Name ?? "";
    }

    /// <summary>
    ///     Registers or removes a frozen contract surface guard (<c>fuse session guard</c>), answered with
    ///     <see cref="EngineResponse.Acknowledged"/>.
    /// </summary>
    public sealed record SessionGuard(FreezeGuardRequest Guard) : EngineRequest;

    /// <summary>Lists all active frozen contract surface guards (<c>fuse session guard list</c>), answered with <see cref="EngineResponse.GuardsListed"/>.</summary>
    public sealed record ListGuards : EngineRequest;

    /// <summary>
    ///     Subscribes to a server-push NDJSON stream of <see cref="EngineResponse.WatchEventPushed"/> messages for one
    ///     session or for every session and guard (<c>fuse watch --all</c>).
    /// </summary>
    public sealed record WatchStream : EngineRequest
    {
        private readonly WatchScope _scope = new WatchScope.AllSessions();

        /// <summary>Which sessions to stream: every session, or one named session. A line without it reads as every session.</summary>
        public WatchScope Scope
        {
            get => _scope;
            init => _scope = value ?? new WatchScope.AllSessions();
        }

        /// <summary>Last sequence number already seen by the subscriber, or 0 for a fresh stream.</summary>
        public long ResumeAfter { get; init; }

        /// <summary>Optional canonical worktree root filter so a subscriber receives events only for that worktree.</summary>
        public string? WorktreeRootFilter { get; init; }
    }
}
