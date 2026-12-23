using Fuse.Client;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
namespace Fuse.Operations.Navigation;

/// <summary>
///     <c>fuse find [&lt;query&gt;] [--types] [--derived &lt;baseType&gt;] [--project &lt;name&gt;] [--max &lt;n&gt;] [--json]</c>:
///     instant syntax-only symbol discovery across the repository's declared types, base types, and members, without
///     loading a semantic compilation.
/// </summary>
internal static class FindOperation
{
    /// <summary>Sends <paramref name="args"/> to the engine and renders the matches it answers with.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The matches as text or JSON, or the engine's refusal when it cannot answer.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, FindArguments args, CancellationToken cancellationToken)
    {
        var spec = new FindRequest(args.Query, args.Derived, args.Project, args.TypesOnly, args.Max, args.IncludeAll, args.AssetKinds);
        var response = await EngineClient.SendAsync(root, new EngineRequest.Find(spec), TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.FindAnswered answered)
            return OperationResult.Unanswered(response, "find report");
        return FindRenderer.Render(answered.Report, args.Json);
    }
}
