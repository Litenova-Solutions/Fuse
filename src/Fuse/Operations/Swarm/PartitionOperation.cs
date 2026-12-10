using Fuse.Client;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
namespace Fuse.Operations.Swarm;

/// <summary>
///     <c>fuse partition [paths...] [--workers &lt;n&gt;] [--emit-sessions &lt;file&gt;] [--emit-guards &lt;file&gt;] [--json]</c>:
///     asks the engine for conflict-free worker slices and topological waves over the scoped paths, or the full
///     repository, prints the plan, and writes the sessions and guards files the caller named on the client.
/// </summary>
internal static class PartitionOperation
{
    /// <summary>Parses <paramref name="args"/> and runs the partition they name.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The rendered partition, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        return PartitionArguments.Parse(args) switch
        {
            ParseResult<PartitionArguments>.Parsed parsed => await RunAsync(root, parsed.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<PartitionArguments>.Refused refused => new OperationResult(Outcome.Unanswered, refused.Message),
            _ => throw new InvalidOperationException("a parse names no other outcome"),
        };
    }

    /// <summary>Sends <paramref name="args"/> to the engine, writes the named emit files, and renders the partition.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The rendered partition and its emit lines, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, PartitionArguments args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        var paths = new List<string>(args.Paths.Count);
        foreach (var path in args.Paths)
        {
            try
            {
                paths.Add(Path.GetFullPath(path));
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                return new OperationResult(Outcome.Unanswered, $"fuse: \"{path}\" named in the partition is not a valid path");
            }
        }

        var request = new EngineRequest.Partition(new PartitionRequest([.. paths], args.Workers));
        var response = await EngineClient.SendAsync(root, request, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.PartitionAnswered answered)
            return OperationResult.Unanswered(response, "partition report");

        var report = answered.Report;
        var wrote = new List<string>();
        if (args.EmitSessions is not null)
        {
            var lines = PartitionRenderer.SessionsTsvOf(report);
            if (WriteEmitFile(args.EmitSessions, lines) is { } refusal)
                return new OperationResult(Outcome.Unanswered, refusal);
            wrote.Add($"wrote sessions file {args.EmitSessions} ({lines.Length} line(s))");
        }

        if (args.EmitGuards is not null)
        {
            var lines = PartitionRenderer.GuardsTsvOf(report);
            if (WriteEmitFile(args.EmitGuards, lines) is { } refusal)
                return new OperationResult(Outcome.Unanswered, refusal);
            wrote.Add($"wrote guards file {args.EmitGuards} ({lines.Length} line(s))");
        }

        var result = PartitionRenderer.Render(report, args.Json);
        if (args.Json || wrote.Count == 0)
            return result;
        return new OperationResult(result.Outcome, result.Text + string.Concat(wrote.Select(line => "\n" + line)));
    }

    /// <summary>
    ///     Writes <paramref name="lines"/> to <paramref name="path"/>, one per line, or names the refusal when the
    ///     file cannot be written. An empty plan writes an empty file, so a stale emit file never survives a call.
    /// </summary>
    /// <param name="path">The file to write.</param>
    /// <param name="lines">The lines to write.</param>
    /// <returns>The refusal to print, or null when the file was written.</returns>
    internal static string? WriteEmitFile(string path, IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        try
        {
            File.WriteAllText(path, lines.Count == 0 ? "" : string.Join("\n", lines) + "\n");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"fuse: cannot write \"{path}\"; name a writable file path";
        }
    }
}
