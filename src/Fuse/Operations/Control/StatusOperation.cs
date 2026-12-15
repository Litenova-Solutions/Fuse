using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Client;
using Fuse.Failures;
using Fuse.Operations.Session;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Repo.Git;
using Fuse.Repo.Tracking;
namespace Fuse.Operations.Control;

/// <summary>
///     <c>fuse status</c>: whether an engine runs for the repository, and how many files differ from HEAD with their
///     tree stamp. It never starts an engine: past a short wait it reads the tree from git instead.
/// </summary>
internal static partial class StatusOperation
{
    /// <summary>How long status waits for a running engine before it reads the tree from git instead.</summary>
    private static readonly TimeSpan EngineWait = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     The shortened idle, in minutes, after which an engine leaves when another engine needs memory. It
    ///     mirrors the engine's shortened idle, for the engine line.
    /// </summary>
    internal const int ShortenedIdleMinutes = 5;

    /// <param name="root">The repository to report on.</param>
    /// <param name="json">True for one JSON object instead of text.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    public static async Task<OperationResult> RunAsync(RepoRoot root, bool json, CancellationToken cancellationToken)
    {
        EngineStatus? engine = null;
        var silentEngine = false;
        if (EngineClient.PipeExists(root.PipeName))
        {
            engine = await AskAsync(root, cancellationToken).ConfigureAwait(false);
            // A pipe's socket file without a listener is left behind by a killed engine: no engine runs. The probe
            // runs only after the engine did not answer, because a probe connection takes the engine's waiting pipe
            // instance and would delay the request itself.
            silentEngine = engine is null && await EngineClient.PipeHasListenerAsync(root.PipeName, cancellationToken).ConfigureAwait(false);
        }

        string tree;
        int count;
        string? head;
        if (engine is not null)
        {
            tree = engine.Tree;
            count = engine.ChangedFileCount;
            head = engine.Head;
        }
        else
        {
            try
            {
                (tree, count) = await TreeStamp.ForWorkingTreeAsync(root, cancellationToken).ConfigureAwait(false);
                head = await new HeadResolver(root).ResolveAsync(null, cancellationToken).ConfigureAwait(false);
            }
            catch (FuseException e)
            {
                return new OperationResult(Outcome.Unanswered, $"fuse: {e.Message}");
            }
        }

        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<ReportedSession> sessions = engine?.Sessions ?? SessionRegistrationReader.ReadLive(root, now);
        var statusNotes = Advisories.StatusNotes(count, engine?.Limits ?? EngineLimits.Default, sessions, now);
        if (json)
        {
            var state = engine is not null ? "running" : silentEngine ? "unknown" : "stopped";
            int? memoryMB = engine is null ? null : (int)(engine.WorkingSetBytes / (1024 * 1024));
            long? memoryCeilingBytes = engine?.MemoryCeilingBytes;
            long? memoryLoadBytes = engine?.MemoryLoadBytes;
            int? inReach = engine is null ? null : engine.ChangedSourcesInReach;
            int? touched = engine is null ? null : engine.TouchedCount;
            var limits = engine?.Limits ?? EngineLimits.Default;
            var view = new StatusView(state, engine?.Pid, memoryMB, count, head, tree, inReach, touched, limits.TouchedLimit, limits.KeptAnswerAt, limits.WholeProjectAt, limits.ReloadAt, limits.ReloadAt, engine?.ReloadMs, engine?.GateHolder, memoryCeilingBytes, memoryLoadBytes, engine?.WorkingSetBytes, root.PipeName, EngineVersion.Build)
            {
                Sessions = [.. sessions],
                Advisories = [.. statusNotes],
            };
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(
                ToStatusLine(view),
                StatusJson.Default.StatusLine));
        }
        var text = new StringBuilder();
        text.Append(EngineLine(root, engine, silentEngine)).Append('\n');
        text.Append(TreeLine(count, tree, head)).Append('\n');
        text.Append(LimitsLine(engine));
        if (engine?.ReloadMs is { } reloadMs)
            text.Append('\n').Append($"fuse: last sync reload took {reloadMs} ms");
        if (sessions.Count > 0)
        {
            text.Append('\n').Append($"fuse: {sessions.Count} active session(s): {string.Join(", ", sessions.Select(session => session.Name))}");
            foreach (var session in sessions)
                text.Append('\n').Append("fuse: session ").Append(SessionListOperation.FormatLine(session, now));
        }
        foreach (var note in statusNotes)
            text.Append('\n').Append(note);
        return new OperationResult(Outcome.Clean, text.ToString());
    }

    private static string EngineLine(RepoRoot root, EngineStatus? engine, bool silentEngine)
    {
        if (engine is not null)
        {
            var line = $"fuse: engine running for {root.Path} (pid {engine.Pid}), {engine.WorkingSetBytes / (1024 * 1024)} MB of {engine.MemoryCeilingBytes / (1024 * 1024)} MB budget (GC load {engine.MemoryLoadBytes / (1024 * 1024)} MB); idle exits after 30 min, or {ShortenedIdleMinutes} min when another engine needs memory";
            return engine.GateHolder is { } holder
                ? $"{line}; {holder} holds a reader"
                : line;
        }
        if (silentEngine)
            return $"fuse: engine for {root.Path} did not answer in {(int)EngineWait.TotalSeconds} s";
        return $"fuse: no engine runs for {root.Path}; the next check starts one";
    }

    private static string TreeLine(int count, string tree, string? head) =>
        $"fuse: {count} changed file(s) since HEAD; tree {tree}" + (head is null ? "" : $"; HEAD {head[..Math.Min(12, head.Length)]}");

    private static string LimitsLine(EngineStatus? engine)
    {
        var limits = engine?.Limits ?? EngineLimits.Default;
        return engine is not null
            ? $"fuse: {engine.ChangedSourcesInReach} changed C# source(s) in a project; {engine.TouchedCount} of {limits.TouchedLimit} touched paths before projects re-evaluate; past {limits.KeptAnswerAt} changed files a check skips its kept answer; past {limits.WholeProjectAt} files in reach a check binds whole projects"
            : $"fuse: large-tree limits: past {limits.ReloadAt} changed C# sources in one sync a sync reloads projects; past {limits.KeptAnswerAt} changed files a check skips its kept answer; past {limits.WholeProjectAt} files in reach a check binds whole projects; past {limits.TouchedLimit} touched paths projects re-evaluate";
    }

    /// <summary>
    ///     Asks the running engine what the tree holds, through its pipe directly: the usual send would start an
    ///     engine when the pipe is gone, and status never starts one. It names the caller's worktree, so an engine
    ///     shared across worktrees answers for it. Null when no answer arrives in time.
    /// </summary>
    private static async Task<EngineStatus?> AskAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        try
        {
            var pipe = new NamedPipeClientStream(".", root.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await using var pipeLifetime = pipe.ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(EngineWait);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            var request = new EngineRequest.Status { BuildId = EngineVersion.Build, RequestId = EngineClient.NextRequestId(), WaitMs = (long)EngineWait.TotalMilliseconds, WorktreeRoot = root.Path };
            var bytes = Encoding.UTF8.GetBytes(ProtocolJson.Serialize(request) + "\n");
            await pipe.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
            await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
            var line = await PipeFraming.ReadLineAsync(pipe, deadline.Token).ConfigureAwait(false);
            if (line is null)
                return null;
            try
            {
                return ProtocolJson.ReadResponse(line) switch
                {
                    EngineResponse.StatusAnswered { Engine: { Tree.Length: > 0 } } answered => answered.Engine,
                    EngineResponse.Unanswered unanswered => throw new FuseException(unanswered.Code, unanswered.Message ?? "the engine did not answer"),
                    _ => null,
                };
            }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                return null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Past the wait: the tree below is read from git.
            return null;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The wire line for <paramref name="view"/>.</summary>
    private static StatusLine ToStatusLine(StatusView view) => new(view.Engine, view.Pid, view.MemoryMB, view.ChangedFiles, view.Head, view.Tree, view.ChangedSourcesInReach, view.TouchedPaths, view.TouchedLimit, view.KeptAnswerAt, view.WholeProjectAt, view.SyncReloadAt, view.ReloadAt, view.ReloadMs, view.GateHolder, view.MemoryCeilingBytes, view.MemoryLoadBytes, view.MemoryWorkingSetBytes, view.Advisories, view.PipeName, view.BuildId, view.Sessions);

    /// <summary>
    ///     One status answer: the engine, then the tree, then the limits counted as the code counts them. The documented
    ///     <c>head</c>, <c>tree</c> and <c>reloadAt</c> names stay beside the names the branch added, so a reader of either
    ///     set finds its limit.
    /// </summary>
    private sealed record StatusLine(string Engine, int? Pid, int? MemoryMB, int ChangedFiles, string? Head, string Tree, int? ChangedSourcesInReach, int? TouchedPaths, int TouchedLimit, int KeptAnswerAt, int WholeProjectAt, int SyncReloadAt, int ReloadAt, long? ReloadMs, string? GateHolder, long? MemoryCeilingBytes, long? MemoryLoadBytes, long? MemoryWorkingSetBytes, string[] Advisories, string? PipeName = null, string? BuildId = null, ReportedSession[]? Sessions = null);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(StatusLine))]
    private sealed partial class StatusJson : JsonSerializerContext
    {
    }
}
