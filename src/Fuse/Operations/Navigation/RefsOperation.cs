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
        var spec = new SymbolRefsRequest(args.Target, args.IncludeImplementations, args.MaxReferences);
        var response = await EngineClient.SendAsync(root, new EngineRequest.SymbolRefs(spec), TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.SymbolRefsAnswered answered)
            return OperationResult.Unanswered(response, "symbol references");
        return RefsRenderer.Render(answered.Report, args.Json);
    }
}
