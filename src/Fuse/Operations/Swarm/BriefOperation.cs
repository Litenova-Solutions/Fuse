using Fuse.Client;
using Fuse.Operations.Check;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
namespace Fuse.Operations.Swarm;

/// <summary>
///     <c>fuse brief &lt;paths...&gt; [--budget &lt;bytes&gt;] [--json]</c>: one pipe round trip to the engine for the
///     compiler-distilled context pack of a worker slice, so an orchestrator can generate many briefs through
///     <c>fuse batch</c> without starting a process per slice. The client only names the paths and renders the
///     answer; the engine builds the pack read-only from its warm solution.
/// </summary>
internal static class BriefOperation
{
    /// <summary>Sends <paramref name="args"/> to the engine and renders the brief it answers with.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The brief text or JSON, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var parsed = BriefArguments.Parse([.. args]);
        if (parsed is ParseResult<BriefArguments>.Refused refused)
            return new OperationResult(Outcome.Unanswered, refused.Message);
        return await RunAsync(root, ((ParseResult<BriefArguments>.Parsed)parsed).Value, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends <paramref name="args"/> to the engine and renders the brief it answers with.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The brief text or JSON, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, BriefArguments args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        if (args.Paths.Count == 0)
            return new OperationResult(Outcome.Unanswered, BriefArguments.Usage);
        if (args.BudgetBytes is < BriefArguments.MinBudgetBytes or > BriefArguments.MaxBudgetBytes)
        {
            return new OperationResult(
                Outcome.Unanswered,
                $"fuse: --budget {args.BudgetBytes} is outside the range {BriefArguments.MinBudgetBytes} to {BriefArguments.MaxBudgetBytes} bytes\n{BriefArguments.Usage}");
        }

        var (resolved, refusal) = CheckOperation.ResolveFiles(args.Paths, Path.GetFullPath);
        if (refusal is not null)
            return refusal;

        var request = new EngineRequest.ContextBrief(new BriefRequest([.. resolved], args.BudgetBytes));
        var response = await EngineClient.SendAsync(root, request, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.BriefAnswered answered)
            return OperationResult.Unanswered(response, "brief report");

        return BriefRenderer.Render(answered.Report, args.Json);
    }
}
