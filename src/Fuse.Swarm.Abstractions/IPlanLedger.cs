using Fuse.Planning.Model;
namespace Fuse.Swarm.Abstractions;

/// <summary>Stores compiled plans and replays their append-only ledgers so parallel workers claim slices safely.</summary>
public interface IPlanLedger : IDisposable
{
    /// <summary>Writes a new compiled plan and its opening ledger event.</summary>
    Task<CompiledPlan> WriteNewPlanAsync(CompiledPlan plan, CancellationToken cancellationToken = default);

    /// <summary>Reads one stored compiled plan, or null when no plan with that id exists.</summary>
    Task<CompiledPlan?> ReadPlanAsync(string planId, CancellationToken cancellationToken = default);

    /// <summary>Appends one event to a plan ledger and returns the stored event.</summary>
    Task<PlanLedgerEvent> AppendAsync(string planId, PlanLedgerEvent ledgerEvent, CancellationToken cancellationToken = default);

    /// <summary>Replays one plan ledger into materialized slice states.</summary>
    Task<PlanReplayView> ReplayAsync(string planId, CancellationToken cancellationToken = default);

    /// <summary>Claims the next ready slice for one worker, or reports why none is free.</summary>
    Task<ClaimOutcome> ClaimNextAsync(
        string planId,
        string idempotencyKey,
        string? slotName,
        string? worktreePath,
        int? pid,
        long? processStartTicks,
        IReadOnlyCollection<string>? liveWorktreePaths = null,
        CancellationToken cancellationToken = default);

    /// <summary>Marks claims whose worker died or whose worktree vanished as released.</summary>
    Task<PlanReplayView> ReconcileAsync(string planId, IReadOnlyCollection<string>? liveWorktreePaths = null, CancellationToken cancellationToken = default);

    /// <summary>Releases one claimed slice back to pending.</summary>
    Task<PlanReplayView> ReleaseAsync(string planId, string sliceId, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>Records the verification verdict for one claimed slice.</summary>
    Task<PlanReplayView> RecordVerifyAsync(
        string planId,
        string sliceId,
        bool passed,
        IReadOnlyList<string>? errors = null,
        IReadOnlyList<string>? conflictPartners = null,
        IReadOnlyList<string>? landedDeps = null,
        CancellationToken cancellationToken = default);

    /// <summary>Lands verified slices onto the plan integration branch.</summary>
    Task<PlanReplayView> LandAsync(
        string planId,
        IReadOnlyList<string> sliceIds,
        string newIntegrationOid,
        string? subsetLabel = null,
        CancellationToken cancellationToken = default);

    /// <summary>Tears down one plan so no further claims land.</summary>
    Task<PlanReplayView> TeardownAsync(string planId, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>Invalidates one plan after its base moved.</summary>
    Task<PlanReplayView> InvalidateAsync(string planId, string? reason = null, CancellationToken cancellationToken = default);
}
