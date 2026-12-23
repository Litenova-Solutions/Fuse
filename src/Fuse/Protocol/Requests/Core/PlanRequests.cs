namespace Fuse.Protocol.Requests;

internal abstract partial record EngineRequest
{
    /// <summary>Compiles and persists a conflict-free multi-agent wave plan (<c>fuse plan compile</c>).</summary>
    /// <param name="PlanId">The plan identifier, or null for the engine to derive one from the tree hash.</param>
    /// <param name="Scopes">Optional path scopes to partition; empty partitions the whole repository.</param>
    /// <param name="Workers">Maximum parallel slices per wave (1 to 256; default 4).</param>
    /// <param name="AuthoredSpecHash">Optional hash of an authored specification the plan was compiled from.</param>
    /// <param name="AuthoredSliceJson">Optional authored slice JSON specs when compiling from an authored specification.</param>
    /// <param name="Granularity">How slices group files: <c>file</c> (default), <c>project</c>, or <c>folder</c>.</param>
    /// <param name="IncludeGenerated">True to keep generated files in scope; false (default) filters them out.</param>
    public sealed record PlanCompile(
        string? PlanId = null,
        string[]? Scopes = null,
        int Workers = 4,
        string? AuthoredSpecHash = null,
        string[]? AuthoredSliceJson = null,
        string Granularity = "file",
        bool IncludeGenerated = false) : EngineRequest
    {
        /// <summary>Optional path scopes to partition; empty partitions the whole repository.</summary>
        public string[] Scopes { get; init; } = Scopes ?? [];

        /// <summary>Optional authored slice JSON specs when compiling from an authored specification.</summary>
        public string[] AuthoredSliceJson { get; init; } = AuthoredSliceJson ?? [];

        /// <summary>How slices group files: <c>file</c>, <c>project</c>, or <c>folder</c>; blank reads as <c>file</c>.</summary>
        public string Granularity { get; init; } =
            string.IsNullOrWhiteSpace(Granularity) ? "file" : Granularity.Trim().ToLowerInvariant();
    }

    /// <summary>Validates a compiled plan or authored pattern sets for glob overlaps, DAG cycles, and staleness (<c>fuse plan validate</c>).</summary>
    public sealed record PlanValidate(string PlanId) : EngineRequest
    {
        /// <summary>Plan identifier to validate.</summary>
        public string PlanId { get; init; } = PlanId ?? "";
    }

    /// <summary>Returns the current ledger status (and optional rework detail) for a plan (<c>fuse plan status</c>).</summary>
    public sealed record PlanStatus(string PlanId, string? ReworkSliceId = null) : EngineRequest
    {
        /// <summary>Plan identifier to inspect.</summary>
        public string PlanId { get; init; } = PlanId ?? "";
    }

    /// <summary>Atomically claims the next ready slice from <paramref name="PlanId"/> (<c>fuse plan next</c>).</summary>
    public sealed record PlanClaim(
        string PlanId,
        string IdempotencyKey,
        string? SlotName = null,
        string? WorktreePath = null,
        int? Pid = null,
        long? ProcessStartTicks = null,
        bool SkipBrief = false) : EngineRequest
    {
        /// <summary>Plan identifier.</summary>
        public string PlanId { get; init; } = PlanId ?? "";

        /// <summary>Caller idempotency token for safe retry.</summary>
        public string IdempotencyKey { get; init; } = IdempotencyKey ?? "";
    }

    /// <summary>Releases a claimed slice back to ready (<c>fuse plan release</c>).</summary>
    public sealed record PlanRelease(string PlanId, string SliceId, string? Reason = null) : EngineRequest
    {
        /// <summary>Plan identifier.</summary>
        public string PlanId { get; init; } = PlanId ?? "";

        /// <summary>Slice identifier to release.</summary>
        public string SliceId { get; init; } = SliceId ?? "";
    }

    /// <summary>Records verification outcome (either <c>Verified</c> or <c>ReworkQueued</c>) in the plan ledger.</summary>
    public sealed record PlanRecordVerify(
        string PlanId,
        string SliceId,
        bool Passed,
        string[]? Errors = null,
        string[]? ConflictPartners = null,
        string[]? LandedDeps = null) : EngineRequest
    {
        /// <summary>Plan identifier.</summary>
        public string PlanId { get; init; } = PlanId ?? "";

        /// <summary>Slice identifier.</summary>
        public string SliceId { get; init; } = SliceId ?? "";

        /// <summary>Errors when <see cref="Passed"/> is false.</summary>
        public string[] Errors { get; init; } = Errors ?? [];

        /// <summary>Conflicting slice ids when <see cref="Passed"/> is false.</summary>
        public string[] ConflictPartners { get; init; } = ConflictPartners ?? [];

        /// <summary>Upstream dependencies landed since claim.</summary>
        public string[] LandedDeps { get; init; } = LandedDeps ?? [];
    }

    /// <summary>Records a landed green subset commit OID on <c>refs/fuse-plans/&lt;planId&gt;</c> and unlocks downstream slices.</summary>
    public sealed record PlanRecordLand(
        string PlanId,
        string[] SliceIds,
        string NewIntegrationOid,
        string? SubsetLabel = null) : EngineRequest
    {
        /// <summary>Plan identifier.</summary>
        public string PlanId { get; init; } = PlanId ?? "";

        /// <summary>Landed slice identifiers.</summary>
        public string[] SliceIds { get; init; } = SliceIds ?? [];

        /// <summary>New integration commit OID.</summary>
        public string NewIntegrationOid { get; init; } = NewIntegrationOid ?? "";
    }

    /// <summary>Marks a plan torn down in its ledger (<c>fuse plan teardown</c>).</summary>
    public sealed record PlanTeardown(string PlanId, string? Reason = null) : EngineRequest
    {
        /// <summary>Plan identifier to tear down.</summary>
        public string PlanId { get; init; } = PlanId ?? "";
    }
}
