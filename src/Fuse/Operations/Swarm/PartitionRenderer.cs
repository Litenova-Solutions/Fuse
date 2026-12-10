using System.Text;
using System.Text.Json;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Swarm;

/// <summary>
///     Renders a <see cref="PartitionReport"/> as the text an orchestrator reads or as JSON, and derives the
///     sessions and guards lines a plan carries when the wire report holds none of its own.
/// </summary>
internal static class PartitionRenderer
{
    /// <summary>The name of the guarded rule every shared contract path is frozen under in the guards lines.</summary>
    internal const string ContractsGuardName = "contracts";

    /// <summary>Renders <paramref name="report"/> as JSON when <paramref name="json"/> is true, and as text otherwise.</summary>
    /// <param name="report">The partition the engine answered with.</param>
    /// <param name="json">True for the JSON report.</param>
    /// <returns>The rendered partition, which always exits clean.</returns>
    internal static OperationResult Render(PartitionReport report, bool json)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(report, ProtocolJson.Default.PartitionReport));
        return new OperationResult(Outcome.Clean, RenderText(report));
    }

    /// <summary>
    ///     The <c>name&lt;TAB&gt;pattern</c> session lines of <paramref name="report"/>: the lines the engine sent,
    ///     or one line per slice pattern derived from its waves when it sent none.
    /// </summary>
    /// <param name="report">The partition the engine answered with.</param>
    /// <returns>The session lines, each ready for <c>fuse session begin --from</c>.</returns>
    internal static string[] SessionsTsvOf(PartitionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.SessionsTsv.Length > 0)
            return report.SessionsTsv;
        return [.. report.Waves
            .SelectMany(wave => wave.Slices)
            .Where(slice => slice.Name.Length > 0)
            .SelectMany(slice => slice.Patterns
                .Where(pattern => pattern.Length > 0)
                .Select(pattern => $"{slice.Name}\t{pattern}"))];
    }

    /// <summary>
    ///     The <c>guard&lt;TAB&gt;pattern</c> freeze lines of <paramref name="report"/>: the lines the engine sent,
    ///     or one line per shared contract derived from its contract list when it sent none.
    /// </summary>
    /// <param name="report">The partition the engine answered with.</param>
    /// <returns>The guard lines for the shared contracts.</returns>
    internal static string[] GuardsTsvOf(PartitionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.GuardsTsv.Length > 0)
            return report.GuardsTsv;
        return [.. report.SharedContracts
            .Where(path => path.Length > 0)
            .Select(path => $"{ContractsGuardName}\t{path}")];
    }

    /// <summary>Renders the summary, then each wave with its slices and the files each slice owns.</summary>
    /// <param name="report">The partition the engine answered with.</param>
    /// <returns>The text, without a trailing newline.</returns>
    private static string RenderText(PartitionReport report)
    {
        var text = new StringBuilder();
        text.Append($"fuse: {(report.Summary.Length > 0 ? report.Summary : $"{report.TotalFiles} file(s) partitioned")}");
        foreach (var wave in report.Waves)
        {
            var role = wave.Role.Length > 0 ? wave.Role : wave.Wave == 0 ? "contracts" : "parallel";
            text.Append($"\nwave {wave.Wave} ({role}):");
            foreach (var slice in wave.Slices)
            {
                text.Append($"\n  {slice.Name} ({slice.Files.Length} file(s))");
                if (slice.Projects.Length > 0)
                    text.Append($" [{string.Join(", ", slice.Projects)}]");
                text.Append(':');
                foreach (var file in slice.Files)
                    text.Append($"\n    {file}");
            }
        }

        return text.ToString();
    }
}
