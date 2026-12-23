using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     What one continuous swarm run did: the plan, the runners it tried, how wide it fanned out and how wide it
///     actually ran, how long it took, how many slices verified, landed and reworked, and which slices it gave up on.
/// </summary>
/// <param name="PlanId">The plan the run worked.</param>
/// <param name="Runners">The runner tokens in the order the run tried them.</param>
/// <param name="MaxWorkers">The worker bound the run resolved.</param>
/// <param name="PeakConcurrency">The most workers that ran at once.</param>
/// <param name="ElapsedMs">How long the run took, in milliseconds.</param>
/// <param name="VerifiedSlices">How many slices verification passed.</param>
/// <param name="LandedSlices">How many slices landed on the integration ref.</param>
/// <param name="ReworkedSlices">How many slices were retried after a failure or a rejected verification.</param>
/// <param name="EscalatedSlices">The slices the run gave up on, in the order they were abandoned.</param>
internal sealed record SwarmRunReport(
    string PlanId,
    string[] Runners,
    int MaxWorkers,
    int PeakConcurrency,
    long ElapsedMs,
    int VerifiedSlices,
    int LandedSlices,
    int ReworkedSlices,
    SwarmRunReport.EscalatedSlice[] EscalatedSlices)
{
    /// <summary>One slice the run gave up on: its attempts, why it was abandoned, the diagnostics that blamed it, and its worker log.</summary>
    /// <param name="SliceId">The slice identifier.</param>
    /// <param name="Attempts">How many worker attempts the slice took.</param>
    /// <param name="Reason">Why the run abandoned the slice.</param>
    /// <param name="Errors">The diagnostics that blamed the last attempt, when any were recorded.</param>
    /// <param name="LogPath">The last attempt's worker log.</param>
    internal sealed record EscalatedSlice(string SliceId, int Attempts, string Reason, string[] Errors, string LogPath);

    /// <summary>Renders the run as text lines: the counts, the peak concurrency, the runners, then each escalated slice.</summary>
    /// <returns>The text, without a trailing newline.</returns>
    internal string RenderText()
    {
        var text = new StringBuilder();
        text.Append($"fuse swarm run {PlanId}: {VerifiedSlices} verified, {LandedSlices} landed, {ReworkedSlices} reworked, {EscalatedSlices.Length} escalated");
        text.Append($" ({PeakConcurrency} of {MaxWorkers} worker(s), {DurationText()} s)");
        text.Append($"\n  runners: {string.Join(", ", Runners)}");
        foreach (var slice in EscalatedSlices)
        {
            text.Append($"\n  escalated: {slice.SliceId} after {slice.Attempts} attempt(s): {slice.Reason}");
            foreach (var error in slice.Errors)
                text.Append($"\n    {error}");
            if (slice.LogPath.Length > 0)
                text.Append($"\n    log: {slice.LogPath}");
        }

        return text.ToString();
    }

    /// <summary>Renders the run as the JSON object <c>--json</c> prints.</summary>
    /// <returns>The JSON text.</returns>
    internal string RenderJson()
    {
        var escalated = new JsonArray();
        foreach (var slice in EscalatedSlices)
        {
            escalated.Add((JsonNode)new JsonObject
            {
                ["sliceId"] = slice.SliceId,
                ["attempts"] = slice.Attempts,
                ["reason"] = slice.Reason,
                ["errors"] = new JsonArray([.. slice.Errors.Select(error => (JsonNode)JsonValue.Create(error)!)]),
                ["logPath"] = slice.LogPath,
            });
        }

        var report = new JsonObject
        {
            ["planId"] = PlanId,
            ["runners"] = new JsonArray([.. Runners.Select(runner => (JsonNode)JsonValue.Create(runner)!)]),
            ["maxWorkers"] = MaxWorkers,
            ["peakConcurrency"] = PeakConcurrency,
            ["elapsedMs"] = ElapsedMs,
            ["verifiedSlices"] = VerifiedSlices,
            ["landedSlices"] = LandedSlices,
            ["reworkedSlices"] = ReworkedSlices,
            ["escalatedSlices"] = escalated,
        };
        return report.ToJsonString();
    }

    /// <summary>The elapsed time as the display rule prints it: two decimals below 10 s, one decimal from 10 s.</summary>
    /// <returns>The seconds, without a unit.</returns>
    private string DurationText()
    {
        var seconds = ElapsedMs / 1000.0;
        return seconds < 10
            ? seconds.ToString("0.00", CultureInfo.InvariantCulture)
            : seconds.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
