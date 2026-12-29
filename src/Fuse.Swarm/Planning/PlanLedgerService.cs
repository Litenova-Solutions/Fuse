using Fuse.Planning.Model;
using Fuse.Swarm.Abstractions;
namespace Fuse.Planning;

/// <summary>The public plan ledger surface over <see cref="PlanLedgerStore"/>, returning replay views.</summary>
internal sealed class PlanLedgerService : IPlanLedger
{
    private readonly PlanLedgerStore _store;

    /// <param name="store">The persistent plan store the service delegates to.</param>
    public PlanLedgerService(PlanLedgerStore store)
    {
        _store = store;
    }

    /// <inheritdoc />
    public Task<CompiledPlan> WriteNewPlanAsync(CompiledPlan plan, CancellationToken cancellationToken = default) =>
        _store.WriteNewPlanAsync(plan, cancellationToken);

    /// <inheritdoc />
    public Task<CompiledPlan?> ReadPlanAsync(string planId, CancellationToken cancellationToken = default) =>
        _store.ReadPlanAsync(planId, cancellationToken);

    /// <inheritdoc />
    public Task<PlanLedgerEvent> AppendAsync(string planId, PlanLedgerEvent ledgerEvent, CancellationToken cancellationToken = default) =>
        _store.AppendAsync(planId, ledgerEvent, cancellationToken);

    /// <inheritdoc />
    public async Task<PlanReplayView> ReplayAsync(string planId, CancellationToken cancellationToken = default) =>
        ViewOf(await _store.ReplayAsync(planId, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public Task<ClaimOutcome> ClaimNextAsync(
        string planId,
        string idempotencyKey,
        string? slotName,
        string? worktreePath,
        int? pid,
        long? processStartTicks,
        IReadOnlyCollection<string>? liveWorktreePaths = null,
        CancellationToken cancellationToken = default) =>
        _store.ClaimNextAsync(planId, idempotencyKey, slotName, worktreePath, pid, processStartTicks, liveWorktreePaths, cancellationToken);

    /// <inheritdoc />
    public async Task<PlanReplayView> ReconcileAsync(string planId, IReadOnlyCollection<string>? liveWorktreePaths = null, CancellationToken cancellationToken = default) =>
        ViewOf(await _store.ReconcileAsync(planId, liveWorktreePaths, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<PlanReplayView> ReleaseAsync(string planId, string sliceId, string? reason = null, CancellationToken cancellationToken = default) =>
        ViewOf(await _store.ReleaseAsync(planId, sliceId, reason, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<PlanReplayView> RecordVerifyAsync(
        string planId,
        string sliceId,
        bool passed,
        IReadOnlyList<string>? errors = null,
        IReadOnlyList<string>? conflictPartners = null,
        IReadOnlyList<string>? landedDeps = null,
        CancellationToken cancellationToken = default) =>
        ViewOf(await _store.RecordVerifyAsync(planId, sliceId, passed, errors, conflictPartners, landedDeps, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<PlanReplayView> LandAsync(
        string planId,
        IReadOnlyList<string> sliceIds,
        string newIntegrationOid,
        string? subsetLabel = null,
        CancellationToken cancellationToken = default) =>
        ViewOf(await _store.LandAsync(planId, sliceIds, newIntegrationOid, subsetLabel, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<PlanReplayView> TeardownAsync(string planId, string? reason = null, CancellationToken cancellationToken = default) =>
        ViewOf(await _store.TeardownAsync(planId, reason, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public async Task<PlanReplayView> InvalidateAsync(string planId, string? reason = null, CancellationToken cancellationToken = default) =>
        ViewOf(await _store.InvalidateAsync(planId, reason, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public void Dispose() => _store.Dispose();

    private static PlanReplayView ViewOf(PlanLedgerStore.PlanReplay replay) => new()
    {
        Plan = replay.Plan,
        States = replay.States,
        IntegrationOid = replay.IntegrationOid,
        TornDown = replay.TornDown,
        LastSeq = replay.LastSeq,
        TornTailBytes = replay.TornTailBytes,
        Events = replay.Events,
    };
}
