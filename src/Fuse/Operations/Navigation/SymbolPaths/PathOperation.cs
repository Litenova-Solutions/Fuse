using Fuse.Client;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Graph;
using Fuse.Protocol.Requests;
namespace Fuse.Operations.Navigation.SymbolPaths;

/// <summary>Asks the engine for shortest directed call and dependency paths between two symbols.</summary>
internal static class PathOperation
{
    /// <summary>Runs <c>fuse path</c>: sends the request to the engine and renders its <see cref="SymbolPathReport"/>.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed path arguments.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The rendered answer, or the engine's refusal when either symbol could not be resolved.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, PathArguments args, CancellationToken cancellationToken)
    {
        var spec = new SymbolPathRequest(args.FromSymbol, args.ToSymbol, args.MaxDepth, args.MaxPaths, args.Kinds);
        var response = await EngineClient.SendAsync(root, new EngineRequest.SymbolPath(spec), TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.SymbolPathAnswered answered)
            return OperationResult.Unanswered(response, "symbol paths");
        return PathRenderer.Render(answered.Report, args.Json);
    }
}
