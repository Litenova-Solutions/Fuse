namespace Fuse.Protocol.Swarm;

/// <summary>
///     Wire response payload for all <c>fuse plan</c> engine operations (<c>compile</c>, <c>validate</c>, <c>status</c>,
///     <c>claim</c>, <c>release</c>, <c>verify</c>, <c>land</c>, and <c>teardown</c>).
/// </summary>
/// <param name="Kind">Report kind (<c>compiled</c>, <c>validated</c>, <c>status</c>, <c>claimed</c>, <c>released</c>, <c>verified</c>, <c>landed</c>, <c>torn_down</c>).</param>
/// <param name="PlanId">Plan identifier.</param>
/// <param name="BaseHeadOid">Base HEAD commit OID when the plan was compiled.</param>
/// <param name="IntegrationOid">Current integration commit OID on <c>refs/fuse-plans/&lt;planId&gt;</c> (or base HEAD before the first land).</param>
/// <param name="TreeHash">Canonical scoped tree hash.</param>
/// <param name="Workers">Target concurrency of the plan.</param>
/// <param name="Valid">True when validation succeeded with zero errors (for <c>validate</c> and <c>compile</c>).</param>
/// <param name="Slices">Compiled slices with their current ledger states.</param>
/// <param name="CutEdges">Cut dependency edges from SCC splitting.</param>
/// <param name="UnownedFiles">Scoped files not owned by any slice.</param>
/// <param name="ValidationErrors">Overlap, pattern, or DAG errors found during validation.</param>
/// <param name="Claim">Claimed slice lease details when <paramref name="Kind"/> is <c>claimed</c>.</param>
/// <param name="Message">Optional single-line summary.</param>
internal sealed record PlanReport(
    string Kind,
    string PlanId,
    string BaseHeadOid = "",
    string IntegrationOid = "",
    string TreeHash = "",
    int Workers = 0,
    bool Valid = true,
    PlanReport.SliceEntry[]? Slices = null,
    PlanReport.CutEdgeEntry[]? CutEdges = null,
    string[]? UnownedFiles = null,
    string[]? ValidationErrors = null,
    PlanReport.ClaimEntry? Claim = null,
    string? Message = null)
{
    /// <summary>Compiled slices with their current ledger states.</summary>
    public SliceEntry[] Slices { get; init; } = Slices ?? [];

    /// <summary>Cut dependency edges from SCC splitting.</summary>
    public CutEdgeEntry[] CutEdges { get; init; } = CutEdges ?? [];

    /// <summary>Scoped files not owned by any slice.</summary>
    public string[] UnownedFiles { get; init; } = UnownedFiles ?? [];

    /// <summary>Validation errors found by <c>plan validate</c>.</summary>
    public string[] ValidationErrors { get; init; } = ValidationErrors ?? [];

    /// <summary>One compiled slice and its live ledger state.</summary>
    public sealed record SliceEntry(
        string SliceId,
        string StableKey,
        int Wave,
        string Role,
        int Cost,
        string Status,
        string[]? Dependencies = null,
        string[]? OwnedFiles = null,
        string[]? CompressedPatterns = null,
        string[]? Projects = null,
        string? SlotName = null,
        string? WorktreePath = null,
        string? SessionName = null,
        int? Pid = null,
        string[]? ReworkErrors = null,
        string[]? ConflictPartners = null,
        string[]? LandedDeps = null)
    {
        /// <summary>Upstream slice ids.</summary>
        public string[] Dependencies { get; init; } = Dependencies ?? [];

        /// <summary>Exact repository-relative paths owned by this slice.</summary>
        public string[] OwnedFiles { get; init; } = OwnedFiles ?? [];

        /// <summary>Directory-compressed glob patterns for this slice.</summary>
        public string[] CompressedPatterns { get; init; } = CompressedPatterns ?? [];

        /// <summary>Owning .NET projects or frontend packages.</summary>
        public string[] Projects { get; init; } = Projects ?? [];

        /// <summary>Errors recorded on the latest rework event.</summary>
        public string[] ReworkErrors { get; init; } = ReworkErrors ?? [];

        /// <summary>Conflicting slice ids recorded on the latest rework event.</summary>
        public string[] ConflictPartners { get; init; } = ConflictPartners ?? [];

        /// <summary>Upstream dependencies landed since claim.</summary>
        public string[] LandedDeps { get; init; } = LandedDeps ?? [];
    }

    /// <summary>One cut dependency edge serialized on the wire.</summary>
    public sealed record CutEdgeEntry(string FromPath, string ToPath, string Reason);

    /// <summary>Details of a newly claimed slice returned by <c>fuse plan next</c>.</summary>
    public sealed record ClaimEntry(
        string SliceId,
        int Wave,
        string Role,
        string SlotName,
        string WorktreePath,
        string SessionName,
        string ClaimBaseOid,
        string[]? OwnedFiles = null,
        string[]? CompressedPatterns = null,
        BriefReport? Brief = null)
    {
        /// <summary>Owned files for the claimed slice.</summary>
        public string[] OwnedFiles { get; init; } = OwnedFiles ?? [];

        /// <summary>Compressed patterns registered for the claimed slice.</summary>
        public string[] CompressedPatterns { get; init; } = CompressedPatterns ?? [];
    }
}
