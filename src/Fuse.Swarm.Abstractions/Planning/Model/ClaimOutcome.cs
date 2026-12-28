namespace Fuse.Planning.Model;

/// <summary>One claim attempt's answer: the held state and slice, or the refusal reason.</summary>
/// <param name="Claimed">True when a slice is held.</param>
/// <param name="State">The held slice state.</param>
/// <param name="Slice">The held planned slice.</param>
/// <param name="IdempotentReplay">True when the idempotency key replayed an earlier claim.</param>
/// <param name="RefusalReason">Why no slice was claimed, when refused.</param>
public sealed record ClaimOutcome(
    bool Claimed,
    PlanSliceState? State,
    PlannedSlice? Slice,
    bool IdempotentReplay,
    string? RefusalReason);
