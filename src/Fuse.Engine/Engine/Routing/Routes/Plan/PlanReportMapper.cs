using Fuse.Planning;
using Fuse.Protocol.Swarm;
namespace Fuse.Engine.Routing;

/// <summary>
///     Maps a replayed plan to its wire report, with effective slice statuses. The mapping is pure, so it
///     stands as a static class beside <see cref="ResponseMapper"/>.
/// </summary>
internal static class PlanReportMapper
{
    /// <summary>The report for <paramref name="replay"/> under <paramref name="kind"/>, with effective slice statuses.</summary>
    /// <param name="kind">The report kind.</param>
    /// <param name="replay">The replayed plan.</param>
    /// <param name="message">The one-line summary.</param>
    /// <param name="valid">Whether the report validates clean.</param>
    /// <param name="errors">Validation or rework errors to carry.</param>
    /// <param name="claim">The claim entry for a claimed report.</param>
    /// <returns>The wire report.</returns>
    internal static PlanReport Build(
        string kind,
        PlanLedgerStore.PlanReplay replay,
        string message,
        bool valid = true,
        string[]? errors = null,
        PlanReport.ClaimEntry? claim = null)
    {
        var plan = replay.Plan;
        return new PlanReport(
            kind,
            plan.PlanId,
            plan.BaseHeadOid,
            replay.IntegrationOid,
            plan.TreeHash,
            plan.Workers,
            valid,
            [.. plan.Slices.Select(slice =>
            {
                var state = replay.States[slice.SliceId];
                var status = state.Status == "pending" && PlanLedgerStore.DependenciesLanded(replay, slice)
                    ? "ready"
                    : state.Status;
                return new PlanReport.SliceEntry(
                    slice.SliceId,
                    slice.StableKey,
                    slice.Wave,
                    slice.Role,
                    slice.Cost,
                    status,
                    [.. slice.Dependencies],
                    [.. slice.OwnedFiles],
                    [.. slice.CompressedPatterns],
                    [.. slice.Projects],
                    state.SlotName,
                    state.WorktreePath,
                    state.SessionName,
                    state.Pid,
                    [.. state.ReworkErrors],
                    [.. state.ConflictPartners],
                    [.. state.LandedDeps]);
            })],
            [.. plan.CutEdges.Select(edge => new PlanReport.CutEdgeEntry(edge.FromPath, edge.ToPath, edge.Reason))],
            [.. plan.UnownedFiles],
            errors ?? [],
            claim,
            message);
    }
}
