namespace Fuse.Planning.Model;

/// <summary>Materialized runtime state of one slice after replaying a plan's <c>ledger.jsonl</c>.</summary>
/// <param name="SliceId">Slice identifier.</param>
/// <param name="Status">Lifecycle status (<c>pending</c>, <c>ready</c>, <c>claimed</c>, <c>verified</c>, <c>rework</c>, <c>landed</c>, <c>invalidated</c>).</param>
/// <param name="SlotName">Assigned worktree slot name when claimed or verified.</param>
/// <param name="WorktreePath">Worktree slot path when claimed or verified.</param>
/// <param name="SessionName">Registered session name when claimed.</param>
/// <param name="Pid">Claiming process id when claimed.</param>
/// <param name="ProcessStartTicks">Claiming process start stamp when claimed.</param>
/// <param name="ClaimBaseOid">Integration commit OID the claim started from.</param>
/// <param name="ExpiresUtc">Claim lease expiry in UTC.</param>
/// <param name="ReworkErrors">Errors recorded on the latest rework event.</param>
/// <param name="ConflictPartners">Conflicting slice ids recorded on the latest rework event.</param>
/// <param name="LandedDeps">Upstream dependencies landed since claim.</param>
internal sealed record PlanSliceState(
    string SliceId,
    string Status,
    string? SlotName = null,
    string? WorktreePath = null,
    string? SessionName = null,
    int? Pid = null,
    long? ProcessStartTicks = null,
    string? ClaimBaseOid = null,
    DateTimeOffset? ExpiresUtc = null,
    IReadOnlyList<string>? ReworkErrors = null,
    IReadOnlyList<string>? ConflictPartners = null,
    IReadOnlyList<string>? LandedDeps = null)
{
    /// <summary>Errors recorded on the latest rework event.</summary>
    public IReadOnlyList<string> ReworkErrors { get; init; } = ReworkErrors ?? [];

    /// <summary>Conflicting slice ids recorded on the latest rework event.</summary>
    public IReadOnlyList<string> ConflictPartners { get; init; } = ConflictPartners ?? [];

    /// <summary>Upstream dependencies landed since claim.</summary>
    public IReadOnlyList<string> LandedDeps { get; init; } = LandedDeps ?? [];
}
