using System.Text;
using System.Text.Json;
using Fuse.Client;
using Fuse.Operations.Check;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Inspection;

/// <summary><c>fuse impact (&lt;paths...&gt; | --symbol &lt;name&gt;) [--json]</c>: the change impact radius for the named paths or symbol.</summary>
internal static class ImpactOperation
{
    internal const string ImpactUsage = "usage: fuse impact (<paths...> | --symbol <name>) [--json]";

    public static async Task<OperationResult> RunImpactAsync(RepoRoot root, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var json = false;
        string? symbol = null;
        var paths = new List<string>();
        var options = true;
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token == "--" && options)
            {
                options = false;
                continue;
            }

            if (options && token == "--json")
            {
                json = true;
                continue;
            }

            if (options && (token == "--symbol" || token.StartsWith("--symbol=", StringComparison.Ordinal)))
            {
                var value = token.Length > "--symbol".Length ? token[("--symbol".Length + 1)..] : ++i < args.Count ? args[i] : null;
                if (string.IsNullOrWhiteSpace(value))
                    return new OperationResult(Outcome.Unanswered, $"fuse: --symbol takes a qualified type or member name\n{ImpactUsage}");
                symbol = value.Trim();
                continue;
            }

            if (options && token.StartsWith("--", StringComparison.Ordinal))
                return new OperationResult(Outcome.Unanswered, $"fuse: impact takes (<paths...> | --symbol <name>) [--json]; '{token}' is not one\n{ImpactUsage}");

            paths.Add(token);
        }

        if (paths.Count == 0 && symbol is null)
            return new OperationResult(Outcome.Unanswered, ImpactUsage);
        if (paths.Count > 0 && symbol is not null)
            return new OperationResult(Outcome.Unanswered, $"fuse: impact takes paths or --symbol, not both\n{ImpactUsage}");

        string[] resolvedPaths = [];
        if (paths.Count > 0)
        {
            var (resolved, refusal) = CheckOperation.ResolveFiles(paths, Path.GetFullPath);
            if (refusal is not null)
                return refusal;
            resolvedPaths = [.. resolved];
        }

        var response = await EngineClient.SendAsync(root, new EngineRequest.Impact(resolvedPaths, symbol), TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.ImpactAnswered answered)
            return OperationResult.Unanswered(response, "impact report");

        return RenderImpact(answered.Report, json);
    }

    internal static OperationResult RenderImpact(ImpactReport report, bool json)
    {
        if (json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(report, ProtocolJson.Default.ImpactReport));

        var sb = new StringBuilder();
        sb.Append($"fuse: {(report.Summary.Length > 0 ? report.Summary : $"{report.AffectedProjects.Length} affected project(s), {report.AffectedTestProjects.Length} test project(s)")}");
        if (!string.IsNullOrWhiteSpace(report.Symbol))
            sb.Append($"\n  symbol: {report.Symbol}");
        if (report.OwningProjects.Length > 0)
            sb.Append($"\n  owning: {string.Join(", ", report.OwningProjects)}");
        if (report.AffectedProjects.Length > 0)
            sb.Append($"\n  affected projects: {string.Join(", ", report.AffectedProjects)}");
        if (report.AffectedTestProjects.Length > 0)
            sb.Append($"\n  affected tests: {string.Join(", ", report.AffectedTestProjects)}");
        if (report.AffectedSymbols is { Length: > 0 })
            sb.Append($"\n  affected symbols: {report.AffectedSymbols.Length} ({string.Join(", ", report.AffectedSymbols.Take(10))}{(report.AffectedSymbols.Length > 10 ? ", ..." : "")})");
        if (report.AffectedFiles.Length > 0)
            sb.Append($"\n  affected files: {report.AffectedFiles.Length}");
        if (report.BroadReach)
            sb.Append("\n  broad reach: true");
        if (report.FrontendRoots.Length > 0)
            sb.Append($"\n  frontend roots: {string.Join(", ", report.FrontendRoots)}");
        foreach (var edge in report.CrossStackEdges)
            sb.Append($"\n  contract {edge.SourcePath} -> {edge.TargetPath} ({edge.Relation}, {edge.Provenance}, {edge.Confidence:0.00})");
        if (report.FrontendRoots.Length > 0 || report.CrossStackEdges.Length > 0)
            sb.Append($"\n  contracts: complete={report.ContractsComplete}, artifact={report.HasCommittedArtifact}");
        if (report.AssetReferences is { Length: > 0 })
        {
            foreach (var asset in report.AssetReferences)
                sb.Append($"\n  {asset.ReferenceKind} {asset.Path}:{asset.Line} [{asset.AssetKind}] mentions {asset.MatchedSymbol}");
        }

        return new OperationResult(Outcome.Clean, sb.ToString());
    }
}
