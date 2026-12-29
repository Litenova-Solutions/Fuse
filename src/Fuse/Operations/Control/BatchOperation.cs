using System.Text.Json;
using Fuse.Client;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Control;

/// <summary>
///     <c>fuse batch</c>: reads NDJSON <see cref="EngineRequest"/> lines from standard input and streams NDJSON
///     <see cref="EngineResponse"/> lines to standard output over one persistent engine pipe connection, eliminating
///     per-request process spawns in orchestrator launchers. Requests dispatch concurrently, bounded by
///     <see cref="DispatchConcurrency"/>, and answers are emitted in input order from a reorder window of that bound:
///     a window's answers are held only until every request in the window has answered, so a slow answer delays only
///     its own window's emission, never memory beyond the window. The run exits 2 when any line's answer is
///     <see cref="EngineResponse.Unanswered"/>, a line that is not a readable request included, so an orchestrator
///     launching a batch sees the failure in the exit code as well as in the line.
/// </summary>
internal static class BatchOperation
{
    internal const string Usage = "usage: fuse batch (reads NDJSON EngineRequest lines on stdin, writes EngineResponse lines on stdout)";

    /// <summary>How long one batch request waits for its answer.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     How many batch requests are in flight at once, and so the largest reorder window: the smaller of 8 and the
    ///     processor count, at least 1. Eight concurrent sends saturate the engine's readers without queuing a second
    ///     backlog in this process.
    /// </summary>
    internal static int DispatchConcurrency => Math.Min(8, Math.Max(1, Environment.ProcessorCount));

    public static async Task<OperationResult> RunAsync(RepoRoot root, IReadOnlyList<string> args, TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        if (args.Count > 0)
            return new OperationResult(Outcome.Unanswered, $"fuse: batch takes no arguments\n{Usage}");

        OperationResult? result = null;
        await EngineClient.RunBatchSessionAsync(root, async send => result = await RunAsync(send, input, output, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        return result ?? new OperationResult(Outcome.Clean, "");
    }

    /// <summary>
    ///     The batch loop over <paramref name="send"/>: reads requests window by window, dispatches each window
    ///     concurrently, and writes the window's answers in input order before reading the next window.
    /// </summary>
    /// <param name="send">Sends one request and returns its answer; answers Unanswered rather than throwing for an engine failure.</param>
    /// <param name="input">The NDJSON request lines.</param>
    /// <param name="output">Where the NDJSON answers are written, in input order.</param>
    /// <param name="cancellationToken">Cancels the reads, the sends, and the writes.</param>
    internal static async Task<OperationResult> RunAsync(
        Func<EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> send,
        TextReader input,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var anyUnanswered = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            var window = new List<BatchItem>();
            while (window.Count < DispatchConcurrency && !cancellationToken.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                window.Add(Parse(line));
            }

            if (window.Count == 0)
                break;

            var answers = await Task.WhenAll(window.Select(async item =>
                item.Request is null
                    ? item.Immediate!
                    : await send(item.Request, RequestTimeout, cancellationToken).ConfigureAwait(false))).ConfigureAwait(false);

            foreach (var answer in answers)
            {
                if (answer is EngineResponse.Unanswered)
                    anyUnanswered = true;
                await output.WriteLineAsync(ProtocolJson.Serialize(answer).AsMemory(), cancellationToken).ConfigureAwait(false);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        return new OperationResult(
            anyUnanswered ? Outcome.Unanswered : Outcome.Clean,
            anyUnanswered ? "fuse: batch: at least one request was not answered" : "");
    }

    /// <summary>One window slot: the request to send, or the Unanswered its line already earned without sending.</summary>
    private sealed record BatchItem(EngineRequest? Request, EngineResponse.Unanswered? Immediate);

    /// <summary>Reads <paramref name="line"/> as a batch request, or the Unanswered a line that is not one earns in its place.</summary>
    private static BatchItem Parse(string line)
    {
        EngineRequest? request;
        try
        {
            request = ProtocolJson.ReadRequest(line);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return new BatchItem(null, new EngineResponse.Unanswered(ErrorCode.Internal, $"invalid batch request line: {e.Message}"));
        }

        return request is null
            ? new BatchItem(null, new EngineResponse.Unanswered(ErrorCode.Internal, "empty batch request"))
            : new BatchItem(request, null);
    }
}
