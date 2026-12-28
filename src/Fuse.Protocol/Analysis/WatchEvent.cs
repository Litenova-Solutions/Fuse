using System.Diagnostics;
using System.Text.Json.Serialization;
using Fuse.Protocol.Check;
namespace Fuse.Protocol.Analysis;

/// <summary>
///     One event streamed by <c>fuse watch --all --json</c> or <c>fuse watch --session &lt;name&gt;</c> over the
///     engine pipe as checks finish or frozen contract surfaces change. Each case carries only the fields its kind
///     reports; <see cref="Line"/> carries the one serialized shape every NDJSON line keeps.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(CheckUpdated), nameof(CheckUpdated))]
[JsonDerivedType(typeof(SessionUpdated), nameof(SessionUpdated))]
[JsonDerivedType(typeof(GuardViolated), nameof(GuardViolated))]
[JsonDerivedType(typeof(Reloaded), nameof(Reloaded))]
[JsonDerivedType(typeof(Heartbeat), nameof(Heartbeat))]
[JsonDerivedType(typeof(Waiting), nameof(Waiting))]
[JsonDerivedType(typeof(Gap), nameof(Gap))]
[JsonDerivedType(typeof(SessionBegan), nameof(SessionBegan))]
[JsonDerivedType(typeof(SessionEnded), nameof(SessionEnded))]
internal abstract record WatchEvent
{
    private WatchEvent()
    {
    }

    /// <summary>Monotonic sequence number assigned by the watch hub (0 when synthetic or outside a hub stream).</summary>
    public long Seq { get; init; }

    /// <summary>Event kind (<c>check</c>, <c>session</c>, <c>guard_violation</c>, <c>reload</c>, <c>heartbeat</c>, <c>waiting</c>, <c>gap</c>, <c>session_began</c> or <c>session_ended</c>).</summary>
    public abstract string EventType { get; }

    /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
    public abstract string? Session { get; init; }

    /// <summary>Human-readable summary line for the event, or null when the event has none.</summary>
    public abstract string? Message { get; init; }

    /// <summary>UTC timestamp when the event was emitted.</summary>
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    ///     This event as the one serialized shape a <c>fuse watch --json</c> line prints, so every line keeps the
    ///     property names, order and omitted or null properties it always had.
    /// </summary>
    internal Line ToLine() => this switch
    {
        CheckUpdated updated => new Line("check", updated.Session, updated.WorktreeRoot, updated.Generation, updated.Tree, updated.ErrorCount, updated.Errors, Message: updated.Message, Seq: Seq) { Timestamp = Timestamp },
        SessionUpdated updated => new Line("session", updated.Session, Generation: updated.Generation, Tree: updated.Tree, ErrorCount: updated.ErrorCount, Errors: updated.Errors, Seq: Seq) { Timestamp = Timestamp },
        GuardViolated violated => new Line("guard_violation", violated.Session, violated.WorktreeRoot, violated.Generation, violated.Tree, GuardName: violated.GuardName, ViolatedPattern: violated.ViolatedPattern, Declaration: violated.Declaration, Message: violated.Message, Seq: Seq) { Timestamp = Timestamp },
        Reloaded reloaded => new Line("reload", reloaded.Session, reloaded.WorktreeRoot, Message: reloaded.Message, Seq: Seq) { Timestamp = Timestamp },
        Heartbeat heartbeat => new Line("heartbeat", heartbeat.Session, heartbeat.WorktreeRoot, Message: heartbeat.Message, Seq: Seq) { Timestamp = Timestamp },
        Waiting waiting => new Line("waiting", waiting.Session, Message: waiting.Message, Seq: Seq) { Timestamp = Timestamp },
        Gap gap => new Line("gap", gap.Session, Message: gap.Message, Seq: Seq, DroppedCount: gap.DroppedCount) { Timestamp = Timestamp },
        SessionBegan began => new Line("session_began", began.Session, began.WorktreeRoot, Message: began.Message, Seq: Seq, Patterns: began.Patterns, Pid: began.Pid) { Timestamp = Timestamp },
        SessionEnded ended => new Line("session_ended", ended.Session, ended.WorktreeRoot, Message: ended.Message, Seq: Seq, Reason: ended.Reason) { Timestamp = Timestamp },
        _ => throw new UnreachableException($"unhandled watch event type {GetType().Name}"),
    };

    /// <summary>A check answer the engine published for one session, with the introduced errors on the tree it names.</summary>
    public sealed record CheckUpdated : WatchEvent
    {
        private readonly string _tree = "";
        private readonly ReportedError[] _errors = [];

        /// <summary>Event kind (<c>check</c>).</summary>
        public override string EventType => "check";

        /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line for the event, or null when the event has none.</summary>
        public override string? Message { get; init; }

        /// <summary>Worktree root path that originated the event, or null.</summary>
        public string? WorktreeRoot { get; init; }

        /// <summary>Workspace generation counter.</summary>
        public long Generation { get; init; }

        /// <summary>Tree stamp: 12 lowercase hex characters, or empty.</summary>
        public string Tree
        {
            get => _tree;
            init => _tree = value ?? "";
        }

        /// <summary>Introduced error count reported by the event.</summary>
        public int ErrorCount { get; init; }

        /// <summary>Errors included in this event.</summary>
        public ReportedError[] Errors
        {
            get => _errors;
            init => _errors = value ?? [];
        }
    }

    /// <summary>A stored session answer read from the session files while no engine streams.</summary>
    public sealed record SessionUpdated : WatchEvent
    {
        private readonly string _tree = "";
        private readonly ReportedError[] _errors = [];

        /// <summary>Event kind (<c>session</c>).</summary>
        public override string EventType => "session";

        /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line for the event, or null when the event has none.</summary>
        public override string? Message { get; init; }

        /// <summary>Workspace generation counter.</summary>
        public long Generation { get; init; }

        /// <summary>Tree stamp: 12 lowercase hex characters, or empty.</summary>
        public string Tree
        {
            get => _tree;
            init => _tree = value ?? "";
        }

        /// <summary>Introduced error count reported by the event.</summary>
        public int ErrorCount { get; init; }

        /// <summary>Errors included in this event.</summary>
        public ReportedError[] Errors
        {
            get => _errors;
            init => _errors = value ?? [];
        }
    }

    /// <summary>A frozen declaration that changed under a guard's frozen pattern.</summary>
    public sealed record GuardViolated : WatchEvent
    {
        private readonly string _tree = "";

        /// <summary>Event kind (<c>guard_violation</c>).</summary>
        public override string EventType => "guard_violation";

        /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line for the event, or null when the event has none.</summary>
        public override string? Message { get; init; }

        /// <summary>Worktree root path that originated the event, or null.</summary>
        public string? WorktreeRoot { get; init; }

        /// <summary>Workspace generation counter.</summary>
        public long Generation { get; init; }

        /// <summary>Tree stamp: 12 lowercase hex characters, or empty.</summary>
        public string Tree
        {
            get => _tree;
            init => _tree = value ?? "";
        }

        /// <summary>Name of the freeze guard that fired, or null.</summary>
        public string? GuardName { get; init; }

        /// <summary>Frozen path pattern that was modified, or null.</summary>
        public string? ViolatedPattern { get; init; }

        /// <summary>Changed declaration header on a guard violation, or null.</summary>
        public string? Declaration { get; init; }
    }

    /// <summary>A repository-wide reload the engine reports to every subscription.</summary>
    public sealed record Reloaded : WatchEvent
    {
        /// <summary>Event kind (<c>reload</c>).</summary>
        public override string EventType => "reload";

        /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line for the event, or null when the event has none.</summary>
        public override string? Message { get; init; }

        /// <summary>Worktree root path that originated the event, or null.</summary>
        public string? WorktreeRoot { get; init; }
    }

    /// <summary>The first event of a watch subscription, which says the stream is up.</summary>
    public sealed record Heartbeat : WatchEvent
    {
        /// <summary>Event kind (<c>heartbeat</c>).</summary>
        public override string EventType => "heartbeat";

        /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line for the event, or null when the event has none.</summary>
        public override string? Message { get; init; }

        /// <summary>Worktree root path that originated the event, or null.</summary>
        public string? WorktreeRoot { get; init; }
    }

    /// <summary>A watch with no stored answer yet, which keeps waiting for the first one.</summary>
    public sealed record Waiting : WatchEvent
    {
        /// <summary>Event kind (<c>waiting</c>).</summary>
        public override string EventType => "waiting";

        /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line for the event, or null when the event has none.</summary>
        public override string? Message { get; init; }
    }

    /// <summary>Indicates that one or more older events were dropped from a subscriber's bounded buffer or resume window.</summary>
    public sealed record Gap : WatchEvent
    {
        /// <summary>Event kind (<c>gap</c>).</summary>
        public override string EventType => "gap";

        /// <summary>Session name associated with the event, or null for repository-wide events.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line for the gap.</summary>
        public override string? Message { get; init; }

        /// <summary>Number of events omitted before <see cref="WatchEvent.Seq"/>.</summary>
        public int DroppedCount { get; init; }
    }

    /// <summary>Published when a writer session registration begins.</summary>
    public sealed record SessionBegan : WatchEvent
    {
        private readonly string[] _patterns = [];

        /// <summary>Event kind (<c>session_began</c>).</summary>
        public override string EventType => "session_began";

        /// <summary>Registered session display name.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line.</summary>
        public override string? Message { get; init; }

        /// <summary>Worktree root path, or null.</summary>
        public string? WorktreeRoot { get; init; }

        /// <summary>Registered path patterns.</summary>
        public string[] Patterns
        {
            get => _patterns;
            init => _patterns = value ?? [];
        }

        /// <summary>Associated OS process id, or null.</summary>
        public int? Pid { get; init; }
    }

    /// <summary>Published when a writer session registration ends explicitly, expires, or its PID exits.</summary>
    public sealed record SessionEnded : WatchEvent
    {
        /// <summary>Event kind (<c>session_ended</c>).</summary>
        public override string EventType => "session_ended";

        /// <summary>Ended session display name.</summary>
        public override string? Session { get; init; }

        /// <summary>Human-readable summary line.</summary>
        public override string? Message { get; init; }

        /// <summary>Worktree root path, or null.</summary>
        public string? WorktreeRoot { get; init; }

        /// <summary>Why the session ended (<c>ended</c>, <c>pid_exited</c>, or <c>expired</c>).</summary>
        public string? Reason { get; init; }
    }

    /// <summary>
    ///     One serialized <c>fuse watch --json</c> line: the shape every NDJSON line keeps, whatever case the event is.
    /// </summary>
    internal sealed record Line(
        string EventType,
        string? Session = null,
        string? WorktreeRoot = null,
        long Generation = 0,
        string Tree = "",
        int ErrorCount = 0,
        ReportedError[]? Errors = null,
        string? GuardName = null,
        string? ViolatedPattern = null,
        string? Declaration = null,
        string? Message = null,
        long Seq = 0,
        int? DroppedCount = null,
        string[]? Patterns = null,
        int? Pid = null,
        string? Reason = null)
    {
        /// <summary>Tree stamp: 12 lowercase hex characters, or empty.</summary>
        public string Tree { get; init; } = Tree ?? "";

        /// <summary>Errors included in this event.</summary>
        public ReportedError[] Errors { get; init; } = Errors ?? [];

        /// <summary>UTC timestamp when the event was emitted.</summary>
        public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    }
}
