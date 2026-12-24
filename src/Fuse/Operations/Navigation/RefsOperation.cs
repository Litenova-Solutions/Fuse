using Fuse.Client;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
namespace Fuse.Operations.Navigation;

/// <summary>Asks the engine for one symbol's definitions, implementations, overrides, derived types, and references.</summary>
internal static class RefsOperation
{
    /// <summary>
    ///     Runs <c>fuse refs</c>: sends the parsed target to the engine and renders its <see cref="SymbolRefsReport"/>.
    /// </summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The target, the reference cap, and the format.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The rendered answer, or the engine's refusal when it cannot resolve the symbol.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, RefsArguments args, CancellationToken cancellationToken)
    {
        var spec = new SymbolRefsRequest(args.Target, args.IncludeImplementations, args.MaxReferences, args.Depth, args.Callers);
        var response = await EngineClient.SendAsync(root, new EngineRequest.SymbolRefs(spec), TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.SymbolRefsAnswered answered)
            return OperationResult.Unanswered(response, "symbol references");
        return RefsRenderer.Render(ApplyKindFilter(answered.Report, args), args.Json);
    }

    /// <summary>
    ///     Keeps only the references <paramref name="args"/> asked for (<c>--callers</c> keeps the <c>call</c> kind,
    ///     <c>--kind</c> keeps its named kind), with the total counting the kept references. Definitions and
    ///     implementations are untouched. The filter runs on the client because the wire request carries no kind:
    ///     it narrows the capped answer the engine streamed, so a filtered answer may show fewer than
    ///     <c>--max</c> holds.
    /// </summary>
    /// <param name="report">The engine's answer.</param>
    /// <param name="args">The parsed arguments naming the kind filter.</param>
    /// <returns>The report with only the asked-for reference kind.</returns>
    internal static SymbolRefsReport ApplyKindFilter(SymbolRefsReport report, RefsArguments args)
    {
        var kind = args.Kind ?? (args.Callers ? "call" : null);
        if (kind is null)
            return report;
        var kept = report.References
            .Where(reference => string.Equals(reference.Kind, kind, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return report with { References = kept, TotalReferenceCount = kept.Length };
    }
}
