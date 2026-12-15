namespace Fuse.Planning.Model;

/// <summary>
///     One immutable append-only event persisted as a JSON line in <c>ledger.jsonl</c> (<c>FormatVersion = 1</c>).
///     Replaying the ledger from start to finish deterministically reconstructs every slice's state and the current
///     integration commit OID.
/// </summary>
/// <param name="FormatVersion">Ledger event format version (currently 1).</param>
/// <param name="Seq">Monotonic 1-based sequence number within the plan ledger.</param>
/// <param name="Kind">Event kind (<c>Compiled</c>, <c>Claimed</c>, <c>Released</c>, <c>Verified</c>, <c>ReworkQueued</c>, <c>Landed</c>, <c>Invalidated</c>, <c>TornDown</c>).</param>
/// <param name="TimestampUtc">UTC timestamp when the event was recorded.</param>
/// <param name="SliceId">Target slice id for per-slice events, or null for plan-wide events.</param>
/// <param name="SliceIds">Slice ids for multi-slice events such as <c>Landed</c>.</param>
/// <param name="IdempotencyKey">Caller idempotency token for safe retry of claim transactions.</param>
/// <param name="SlotName">Worktree slot name (for example, <c>slot-1</c>).</param>
/// <param name="WorktreePath">Canonical filesystem path of the claimed worktree slot.</param>
/// <param name="SessionName">Registered Fuse session name bound to the claim.</param>
/// <param name="Pid">Claiming worker OS process id.</param>
/// <param name="ProcessStartTicks">Process start-time stamp guarding against PID reuse.</param>
/// <param name="ClaimBaseOid">Integration commit OID that the claimed slot was reset to.</param>
/// <param name="ExpiresUtc">UTC expiry time of a claim lease.</param>
/// <param name="NewIntegrationOid">New git commit OID on <c>refs/fuse-plans/&lt;planId&gt;</c> after landing.</param>
/// <param name="SubsetLabel">Subset label when landing a verified green subset (for example, <c>greedy-green</c>).</param>
/// <param name="Errors">Diagnostic lines attached to a <c>ReworkQueued</c> event.</param>
/// <param name="ConflictPartners">Conflicting slice ids attached to a <c>ReworkQueued</c> event.</param>
/// <param name="LandedDeps">Upstream slice ids already landed when rework was queued.</param>
/// <param name="Reason">Optional plain reason string (release, invalidation, or teardown).</param>
internal sealed record PlanLedgerEvent(
    int FormatVersion,
    long Seq,
    string Kind,
    DateTimeOffset TimestampUtc,
    string? SliceId = null,
    IReadOnlyList<string>? SliceIds = null,
    string? IdempotencyKey = null,
    string? SlotName = null,
    string? WorktreePath = null,
    string? SessionName = null,
    int? Pid = null,
    long? ProcessStartTicks = null,
    string? ClaimBaseOid = null,
    DateTimeOffset? ExpiresUtc = null,
    string? NewIntegrationOid = null,
    string? SubsetLabel = null,
    IReadOnlyList<string>? Errors = null,
    IReadOnlyList<string>? ConflictPartners = null,
    IReadOnlyList<string>? LandedDeps = null,
    string? Reason = null)
{
    /// <summary>Current append-only ledger schema version.</summary>
    public const int CurrentFormatVersion = 1;
}
