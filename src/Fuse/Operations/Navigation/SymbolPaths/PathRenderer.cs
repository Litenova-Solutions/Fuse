using System.Text;
using System.Text.Json;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Navigation.SymbolPaths;

/// <summary>Renders a <see cref="SymbolPathReport"/> as readable text or JSON.</summary>
internal static class PathRenderer
{
    /// <summary>Renders the resolved symbol paths.</summary>
    /// <param name="report">The engine's path answer.</param>
    /// <param name="json">True for the JSON object instead of text.</param>
    /// <returns>A clean result even when no path exists within the depth cap.</returns>
    internal static OperationResult Render(SymbolPathReport report, bool json)
    {
        if (json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(report, ProtocolJson.Default.SymbolPathReport));

        var sb = new StringBuilder();
        if (report.Paths.Length == 0)
        {
            sb.Append($"fuse: no path from {report.FromSymbol} to {report.ToSymbol} within depth {report.MaxDepth} ({report.ElapsedMs} ms)");
            return new OperationResult(Outcome.Clean, sb.ToString());
        }

        sb.Append($"fuse: {report.Paths.Length} path(s) from {report.FromSymbol} to {report.ToSymbol} (max depth {report.MaxDepth}, {report.ElapsedMs} ms)");
        if (report.HasSyntaxEdges)
            sb.Append(" [includes syntax fallback edges]");

        for (var i = 0; i < report.Paths.Length; i++)
        {
            var entry = report.Paths[i];
            sb.Append($"\npath {i + 1} ({entry.HopCount} hop(s), {(entry.AllSemantic ? "semantic" : "mixed")}):");
            foreach (var step in entry.Steps)
            {
                var loc = string.IsNullOrEmpty(step.Path) ? "" : $" ({step.Path}:{step.Line}:{step.Column})";
                sb.Append($"\n  {step.FromSymbol} -[{step.EdgeKind}, {step.Confidence}]-> {step.ToSymbol}{loc}");
            }
        }

        return new OperationResult(Outcome.Clean, sb.ToString());
    }
}
