using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Telemetry;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers the plan ledger operations over the persistent plan store: reporting status after crash
///     reconciliation, and recording claims, releases, verification outcomes, lands, and teardowns as
///     fsynced ledger events. A claim answers the slice's brief built from the warm generation. The ledger
///     lives in local state, never in the repository.
/// </summary>
internal sealed class PlanLifecycleRequestHandler : IEngineRequestHandler
{
    private readonly PlanRouteContext _context;

    /// <summary>Creates the handler over the shared plan context.</summary>
    /// <param name="context">The shared plan context.</param>
    public PlanLifecycleRequestHandler(PlanRouteContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public bool CanHandle(EngineRequest request) => request is EngineRequest.PlanStatus
        or EngineRequest.PlanClaim
        or EngineRequest.PlanRelease
        or EngineRequest.PlanRecordVerify
        or EngineRequest.PlanRecordLand
        or EngineRequest.PlanTeardown;

    /// <inheritdoc />
    public async Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken) => request switch
    {
        EngineRequest.PlanStatus status => await StatusAsync(status, cancellationToken).ConfigureAwait(false),
        EngineRequest.PlanClaim claim => await ClaimAsync(claim, cancellationToken).ConfigureAwait(false),
        EngineRequest.PlanRelease release => await ReleaseAsync(release, cancellationToken).ConfigureAwait(false),
        EngineRequest.PlanRecordVerify verify => await RecordVerifyAsync(verify, cancellationToken).ConfigureAwait(false),
        EngineRequest.PlanRecordLand land => await RecordLandAsync(land, cancellationToken).ConfigureAwait(false),
        EngineRequest.PlanTeardown teardown => await TeardownAsync(teardown, cancellationToken).ConfigureAwait(false),
        _ => throw new InvalidOperationException($"the plan lifecycle handler cannot answer {request.GetType().Name}"),
    };

    /// <summary>
    ///     Answers the ledger status of a plan after crash reconciliation against <c>git worktree list</c>:
    ///     expired claims and claims whose worker process or worktree is gone return to ready before the status
    ///     reads. When <see cref="EngineRequest.PlanStatus.ReworkSliceId"/> names a slice, its rework detail is
    ///     already part of its slice entry; an unknown rework slice is named in the message.
    /// </summary>
    /// <param name="request">The status request.</param>
    /// <param name="cancellationToken">Cancels the reconciliation.</param>
    /// <returns>The status report, or an unanswered refusal.</returns>
    internal async Task<EngineResponse> StatusAsync(
        EngineRequest.PlanStatus request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (await _context.ReplayOrRefuseAsync(request.PlanId, cancellationToken).ConfigureAwait(false) is null)
                return PlanRouteContext.Refused(PlanRouteContext.PlanMissingMessage(request.PlanId));
            var live = await _context.Queries.LiveWorktreesAsync(cancellationToken).ConfigureAwait(false);
            var replay = await _context.Store.ReconcileAsync(request.PlanId, live, cancellationToken).ConfigureAwait(false);
            var message = replay.TornDown
                ? $"plan '{request.PlanId}' is torn down"
                : $"{replay.Plan.Slices.Count} slice(s), {replay.States.Values.Count(state => state.Status == "landed")} landed, integration at {replay.IntegrationOid}";
            if (!string.IsNullOrWhiteSpace(request.ReworkSliceId) && !replay.States.ContainsKey(request.ReworkSliceId))
                message += $"; slice '{request.ReworkSliceId}' is not in this plan";
            return new EngineResponse.PlanReportAnswered(PlanReportMapper.Build("status", replay, message));
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan status failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return PlanRouteContext.Refused(e.Message);
        }
    }

    /// <summary>
    ///     Claims the next ready slice for the client transaction: the client already created the slot worktree
    ///     it names, the store records the claim under its idempotency key, and the answer carries the claimed
    ///     slice, its slot and worktree, its session name, its owned files, and its brief from the warm
    ///     generation. A slot the client did not name is the first free one and its worktree path follows the
    ///     pool convention under the shared state directory.
    /// </summary>
    /// <param name="request">The claim request.</param>
    /// <param name="cancellationToken">Cancels the claim and the brief.</param>
    /// <returns>The claim report, or an unanswered refusal when no slice is ready.</returns>
    internal async Task<EngineResponse> ClaimAsync(
        EngineRequest.PlanClaim request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
                return PlanRouteContext.Refused("a claim needs an idempotency key so a retry answers the same claim");
            if (await _context.ReplayOrRefuseAsync(request.PlanId, cancellationToken).ConfigureAwait(false) is null)
                return PlanRouteContext.Refused(PlanRouteContext.PlanMissingMessage(request.PlanId));
            var live = await _context.Queries.LiveWorktreesAsync(cancellationToken).ConfigureAwait(false);
            var worktreePath = request.WorktreePath;
            if (string.IsNullOrWhiteSpace(worktreePath) && !string.IsNullOrWhiteSpace(request.SlotName))
                worktreePath = _context.Queries.PoolWorktreePath(request.PlanId, request.SlotName);
            var outcome = await _context.Store.ClaimNextAsync(
                request.PlanId,
                request.IdempotencyKey,
                string.IsNullOrWhiteSpace(request.SlotName) ? null : request.SlotName,
                string.IsNullOrWhiteSpace(worktreePath) ? null : worktreePath,
                request.Pid,
                request.ProcessStartTicks,
                live,
                cancellationToken).ConfigureAwait(false);
            if (!outcome.Claimed || outcome.State is null || outcome.Slice is null)
                return PlanRouteContext.Refused(outcome.RefusalReason ?? $"no ready slice in plan '{request.PlanId}'");

            var state = outcome.State;
            var slice = outcome.Slice;
            var resolvedWorktree = string.IsNullOrWhiteSpace(state.WorktreePath)
                ? _context.Queries.PoolWorktreePath(request.PlanId, state.SlotName ?? "")
                : state.WorktreePath;
            var brief = request.SkipBrief ? null : await _context.Briefs.BriefForAsync(slice, cancellationToken).ConfigureAwait(false);
            var claim = new PlanReport.ClaimEntry(
                slice.SliceId,
                slice.Wave,
                slice.Role,
                state.SlotName ?? "",
                resolvedWorktree,
                state.SessionName ?? "",
                state.ClaimBaseOid ?? "",
                [.. slice.OwnedFiles],
                [.. slice.CompressedPatterns],
                brief);
            var replay = await _context.Store.ReplayAsync(request.PlanId, cancellationToken).ConfigureAwait(false);
            var message = outcome.IdempotentReplay
                ? $"slice '{slice.SliceId}' was already claimed under this idempotency key"
                : $"claimed slice '{slice.SliceId}' in slot '{state.SlotName}'";
            return new EngineResponse.PlanReportAnswered(PlanReportMapper.Build("claimed", replay, message, claim: claim));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return PlanRouteContext.Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan claim failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
    }

    /// <summary>Releases a claimed slice back to ready.</summary>
    /// <param name="request">The release request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The released report, or an unanswered refusal.</returns>
    internal async Task<EngineResponse> ReleaseAsync(
        EngineRequest.PlanRelease request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _context.Store.ReleaseAsync(request.PlanId, request.SliceId, request.Reason, cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(PlanReportMapper.Build(
                "released", replay, $"released slice '{request.SliceId}' in plan '{request.PlanId}'"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return PlanRouteContext.Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan release failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
    }

    /// <summary>Records a verification outcome: <c>Verified</c>, or queued rework carrying its errors.</summary>
    /// <param name="request">The verify request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The verified or rework report, or an unanswered refusal.</returns>
    internal async Task<EngineResponse> RecordVerifyAsync(
        EngineRequest.PlanRecordVerify request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _context.Store.RecordVerifyAsync(
                request.PlanId, request.SliceId, request.Passed,
                request.Errors, request.ConflictPartners, request.LandedDeps,
                cancellationToken).ConfigureAwait(false);
            return request.Passed
                ? new EngineResponse.PlanReportAnswered(PlanReportMapper.Build(
                    "verified", replay, $"slice '{request.SliceId}' verified in plan '{request.PlanId}'"))
                : new EngineResponse.PlanReportAnswered(PlanReportMapper.Build(
                    "rework_queued", replay,
                    $"slice '{request.SliceId}' needs rework: {string.Join("; ", request.Errors)}",
                    valid: false, errors: [.. request.Errors]));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return PlanRouteContext.Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan verify failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
    }

    /// <summary>Records a landed verified subset and its new integration commit.</summary>
    /// <param name="request">The land request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The landed report, or an unanswered refusal.</returns>
    internal async Task<EngineResponse> RecordLandAsync(
        EngineRequest.PlanRecordLand request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _context.Store.LandAsync(
                request.PlanId, request.SliceIds, request.NewIntegrationOid, request.SubsetLabel,
                cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(PlanReportMapper.Build(
                "landed", replay,
                $"landed {string.Join(", ", request.SliceIds)} at {request.NewIntegrationOid}"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return PlanRouteContext.Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan land failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
    }

    /// <summary>Marks a plan torn down in its ledger.</summary>
    /// <param name="request">The teardown request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The torn-down report, or an unanswered refusal.</returns>
    internal async Task<EngineResponse> TeardownAsync(
        EngineRequest.PlanTeardown request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _context.Store.TeardownAsync(request.PlanId, request.Reason, cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(PlanReportMapper.Build(
                "torn_down", replay, $"plan '{request.PlanId}' is torn down"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return PlanRouteContext.Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan teardown failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
    }
}
