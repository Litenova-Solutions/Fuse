using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fuse.Operations.Swarm;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Plan;

/// <summary>
///     Renders a <see cref="PlanReport"/> as the text an orchestrator reads or as JSON, and renders a claim
///     (<c>fuse plan next</c>) as the slice id, worktree path, session name, owned files and brief the worker needs.
/// </summary>
internal static class PlanRenderer
{
    /// <summary>Renders <paramref name="report"/> as JSON when <paramref name="json"/> is true, and as text otherwise.</summary>
    /// <param name="report">The plan report the engine answered with.</param>
    /// <param name="json">True for the JSON report.</param>
    /// <returns>The rendered report; a validation that failed exits as problems found.</returns>
    internal static OperationResult Render(PlanReport report, bool json)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (json)
            return new OperationResult(OutcomeOf(report), JsonSerializer.Serialize(report, ProtocolJson.Default.PlanReport));
        return new OperationResult(OutcomeOf(report), RenderText(report));
    }

    /// <summary>
    ///     Renders a claim as JSON (<c>{ sliceId, worktreePath, sessionName, ownedFiles, brief }</c>) or as text lines
    ///     followed by the rendered brief, when <paramref name="brief"/> was answered.
    /// </summary>
    /// <param name="claim">The claimed slice lease.</param>
    /// <param name="brief">The brief derived from the slot overlay, or null when none was answered.</param>
    /// <param name="json">True for the JSON claim.</param>
    /// <returns>The rendered claim, which always exits clean.</returns>
    internal static OperationResult RenderClaim(PlanReport.ClaimEntry claim, BriefReport? brief, bool json)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (json)
            return new OperationResult(Outcome.Clean, ClaimJson(claim, brief).ToJsonString());
        return new OperationResult(Outcome.Clean, ClaimText(claim, brief));
    }

    /// <summary>Renders a <c>fuse plan next</c> that claimed nothing: no ready slice, or no free worktree slot.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="message">Why nothing was claimed, as one line.</param>
    /// <param name="json">True for the JSON claim shape with null fields.</param>
    /// <returns>The rendered no-claim answer, which always exits clean.</returns>
    internal static OperationResult RenderNoClaim(string planId, string message, bool json)
    {
        ArgumentNullException.ThrowIfNull(planId);
        ArgumentNullException.ThrowIfNull(message);
        if (json)
        {
            var report = new JsonObject
            {
                ["sliceId"] = null,
                ["worktreePath"] = null,
                ["sessionName"] = null,
                ["ownedFiles"] = new JsonArray(),
                ["brief"] = null,
            };
            return new OperationResult(Outcome.Clean, report.ToJsonString());
        }

        return new OperationResult(Outcome.Clean, $"fuse: plan {planId}: {message}");
    }

    /// <summary>The exit outcome of a report: a failed validation is a problem found, every other answer is clean.</summary>
    /// <param name="report">The plan report.</param>
    /// <returns>The outcome.</returns>
    private static Outcome OutcomeOf(PlanReport report) =>
        report.Kind == "validated" && (!report.Valid || report.ValidationErrors.Length > 0)
            ? Outcome.ProblemsFound
            : Outcome.Clean;

    /// <summary>The text form of a report: a header naming the plan, its bases and slice counts, then waves, cut edges, unowned files and validation errors.</summary>
    /// <param name="report">The plan report.</param>
    /// <returns>The text, without a trailing newline.</returns>
    private static string RenderText(PlanReport report)
    {
        var text = new StringBuilder();
        var headerFromMessage = false;
        if (report.Kind == "status")
        {
            text.Append($"fuse: plan {report.PlanId} status: {StatusSummary(report)}");
        }
        else if (report.Message is { Length: > 0 } message)
        {
            text.Append($"fuse: plan {report.PlanId}: {message}");
            headerFromMessage = true;
        }
        else
        {
            text.Append(HeaderOf(report));
        }

        if (report.BaseHeadOid.Length > 0)
            text.Append($"\n  base: {report.BaseHeadOid}");
        if (report.IntegrationOid.Length > 0 && !string.Equals(report.IntegrationOid, report.BaseHeadOid, StringComparison.Ordinal))
            text.Append($"\n  integration: {report.IntegrationOid}");
        if (report.TreeHash.Length > 0)
            text.Append($"\n  tree: {report.TreeHash}");

        foreach (var wave in report.Slices.GroupBy(slice => slice.Wave).OrderBy(group => group.Key))
        {
            text.Append($"\nwave {wave.Key}:");
            foreach (var slice in wave.OrderBy(slice => slice.SliceId, StringComparer.Ordinal))
                AppendSlice(text, slice);
        }

        if (report.CutEdges.Length > 0)
        {
            text.Append("\ncut edges:");
            foreach (var edge in report.CutEdges)
                text.Append($"\n  {edge.FromPath} -> {edge.ToPath} ({edge.Reason})");
        }

        if (report.UnownedFiles.Length > 0)
        {
            text.Append("\nunowned files:");
            foreach (var file in report.UnownedFiles)
                text.Append($"\n  {file}");
        }

        if (report.ValidationErrors.Length > 0)
        {
            text.Append("\nvalidation errors:");
            foreach (var error in report.ValidationErrors)
                text.Append($"\n  {error}");
        }

        if (!headerFromMessage && report.Message is { Length: > 0 } tail)
            text.Append($"\n{tail}");
        return text.ToString();
    }

    /// <summary>The header line of a report whose kind names its own summary.</summary>
    /// <param name="report">The plan report.</param>
    /// <returns>The header line.</returns>
    private static string HeaderOf(PlanReport report)
    {
        var waves = report.Slices.Select(slice => slice.Wave).Distinct().Count();
        return report.Kind switch
        {
            "compiled" => $"fuse: plan {report.PlanId} compiled: {report.Slices.Length} slice(s) in {waves} wave(s), {report.Workers} worker(s)",
            "validated" => report.Valid && report.ValidationErrors.Length == 0
                ? $"fuse: plan {report.PlanId} is valid ({report.Slices.Length} slice(s))"
                : $"fuse: plan {report.PlanId} is not valid",
            "claimed" => $"fuse: plan {report.PlanId}: no slice was claimed",
            "released" => $"fuse: plan {report.PlanId}: the slice was released",
            "verified" => $"fuse: plan {report.PlanId}: verification was recorded",
            "landed" => $"fuse: plan {report.PlanId}: slices landed at {report.IntegrationOid}",
            "torn_down" => $"fuse: plan {report.PlanId} is torn down",
            "" => $"fuse: plan {report.PlanId}",
            var kind => $"fuse: plan {report.PlanId} ({kind})",
        };
    }

    /// <summary>The per-status slice counts of a status report, in lifecycle order.</summary>
    /// <param name="report">The plan report.</param>
    /// <returns>The counts, or <c>no slices</c> for an empty plan.</returns>
    private static string StatusSummary(PlanReport report)
    {
        if (report.Slices.Length == 0)
            return "no slices";
        var order = new[] { "ready", "claimed", "verified", "rework", "landed", "pending", "invalidated" };
        var counts = new List<string>();
        foreach (var status in order)
        {
            var count = report.Slices.Count(slice => string.Equals(slice.Status, status, StringComparison.Ordinal));
            if (count > 0)
                counts.Add($"{count} {status}");
        }

        foreach (var slice in report.Slices)
        {
            if (Array.IndexOf(order, slice.Status) < 0 && counts.All(line => !line.EndsWith($" {slice.Status}", StringComparison.Ordinal)))
                counts.Add($"{report.Slices.Count(other => other.Status == slice.Status)} {slice.Status}");
        }

        return string.Join(", ", counts);
    }

    /// <summary>Appends one slice: its state, role and cost, then its files, dependencies, slot lease and rework detail.</summary>
    /// <param name="text">The text being built.</param>
    /// <param name="slice">The slice entry.</param>
    private static void AppendSlice(StringBuilder text, PlanReport.SliceEntry slice)
    {
        text.Append($"\n  {slice.SliceId} [{slice.Status}] ({slice.Role}, cost {slice.Cost})");
        if (slice.Dependencies.Length > 0)
            text.Append($"\n    depends on: {string.Join(", ", slice.Dependencies)}");
        foreach (var file in slice.OwnedFiles)
            text.Append($"\n    {file}");
        if (slice.SlotName is { Length: > 0 } slot)
        {
            text.Append($"\n    slot: {slot}");
            if (slice.WorktreePath is { Length: > 0 } worktree)
                text.Append($" at {worktree}");
            if (slice.SessionName is { Length: > 0 } session)
                text.Append($" (session {session}{(slice.Pid is { } pid ? $", pid {pid}" : "")})");
        }

        foreach (var error in slice.ReworkErrors)
            text.Append($"\n    rework error: {error}");
        if (slice.ConflictPartners.Length > 0)
            text.Append($"\n    conflict partners: {string.Join(", ", slice.ConflictPartners)}");
        if (slice.LandedDeps.Length > 0)
            text.Append($"\n    landed deps: {string.Join(", ", slice.LandedDeps)}");
    }

    /// <summary>The text form of a claim, with the brief text appended when one was answered.</summary>
    /// <param name="claim">The claimed slice lease.</param>
    /// <param name="brief">The brief derived from the slot overlay, or null.</param>
    /// <returns>The text, without a trailing newline.</returns>
    private static string ClaimText(PlanReport.ClaimEntry claim, BriefReport? brief)
    {
        var text = new StringBuilder();
        text.Append($"fuse: claimed slice {claim.SliceId} (wave {claim.Wave}, {claim.Role}) in {claim.SlotName}");
        text.Append($"\n  worktree: {claim.WorktreePath}");
        text.Append($"\n  session: {claim.SessionName}");
        if (claim.OwnedFiles.Length == 0)
        {
            text.Append("\n  owned files: none");
        }
        else
        {
            text.Append("\n  owned files:");
            foreach (var file in claim.OwnedFiles)
                text.Append($"\n    {file}");
        }

        if (brief is not null)
            text.Append('\n').Append(BriefRenderer.Render(brief, json: false).Text);
        return text.ToString();
    }

    /// <summary>The JSON form of a claim: the slice id, worktree path, session name, owned files and brief.</summary>
    /// <param name="claim">The claimed slice lease.</param>
    /// <param name="brief">The brief derived from the slot overlay, or null.</param>
    /// <returns>The JSON object.</returns>
    private static JsonObject ClaimJson(PlanReport.ClaimEntry claim, BriefReport? brief)
    {
        JsonNode? briefNode = brief is null
            ? null
            : JsonNode.Parse(JsonSerializer.Serialize(brief, ProtocolJson.Default.BriefReport));
        return new JsonObject
        {
            ["sliceId"] = claim.SliceId,
            ["worktreePath"] = claim.WorktreePath,
            ["sessionName"] = claim.SessionName,
            ["ownedFiles"] = new JsonArray([.. claim.OwnedFiles.Select(file => (JsonNode)JsonValue.Create(file)!)]),
            ["brief"] = briefNode,
        };
    }
}
