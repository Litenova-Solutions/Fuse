using Fuse.Client;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Requests;
namespace Fuse.Operations.Navigation;

/// <summary>
///     <c>fuse outline &lt;paths...&gt; [--project &lt;name-or-path&gt;] [--types] [--json]</c>: the compact syntax-only
///     surface of the named C# files, read from parsed syntax trees without a semantic compilation.
/// </summary>
internal static class OutlineOperation
{
    /// <summary>Sends <paramref name="args"/> to the engine and renders the outline it answers with.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The outline text or JSON, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, OutlineArguments args, CancellationToken cancellationToken)
    {
        if (Refusal(args) is { } refusal)
            return new OperationResult(Outcome.Unanswered, refusal);

        var paths = new List<string>(args.Paths.Count);
        foreach (var path in args.Paths)
        {
            try
            {
                paths.Add(Path.GetFullPath(path));
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                return new OperationResult(Outcome.Unanswered, $"fuse: \"{path}\" named in the outline is not a valid path");
            }
        }

        var request = new EngineRequest.Outline(new OutlineRequest([.. paths], args.Project, args.TypesOnly));
        var response = await EngineClient.SendAsync(root, request, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.OutlineAnswered answered)
            return OperationResult.Unanswered(response, "outline report");

        return OutlineRenderer.Render(answered.Report, args.Json);
    }

    /// <summary>The line that refuses <paramref name="args"/> before anything is sent, or null when they can be sent.</summary>
    /// <param name="args">The parsed arguments.</param>
    /// <returns>The refusal to print, or null when the arguments name a target the engine can read.</returns>
    internal static string? Refusal(OutlineArguments args)
    {
        if (args.Paths.Count == 0 && args.Project is null)
            return OutlineArguments.Usage;
        if (args.Project is not null && string.IsNullOrWhiteSpace(args.Project))
            return $"fuse: --project takes a project name or .csproj path\n{OutlineArguments.Usage}";

        var limit = args.TypesOnly ? OutlineArguments.MaxTypesOnlyFiles : OutlineArguments.MaxFiles;
        if (args.Paths.Count > limit)
            return $"fuse: the outline names {args.Paths.Count} paths, more than the {limit} a call covers; name a narrower path or a glob{(args.TypesOnly ? "" : $", or use --types for up to {OutlineArguments.MaxTypesOnlyFiles} files")}";

        foreach (var path in args.Paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "fuse: a path named in the outline is empty; name each path by its path";
            if (path.Contains('\0'))
                return $"fuse: \"{path}\" named in the outline is not a valid path";
        }

        return null;
    }
}
