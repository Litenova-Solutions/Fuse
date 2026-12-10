using System.Text.Json;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Operations;
using Fuse.Operations.Build;
using Fuse.Operations.Check;
using Fuse.Operations.Session;
using Fuse.Operations.Test;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Transport;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
namespace Fuse.Mcp;

/// <summary>
///     <c>fuse mcp</c>: a stdio MCP server with five tools for MCP hosts that cannot run hooks or shell commands. Each
///     tool returns the same text the CLI prints, without the tree stamp the command line carries; an answer Fuse could
///     not give is marked with <c>isError</c>.
/// </summary>
internal static class McpCommand
{
    internal static readonly Tool[] Tools =
    [
        new()
        {
            Name = "fuse_check",
            Title = "Check C# changes",
            Description = "Compiler and analyzer errors the working tree has and HEAD does not: in the named files, or in every changed file when none are named, and in the files of dependent projects that use a changed declaration. Run after editing C# files. Once Fuse has loaded the repository it answers much faster than dotnet build.",
            InputSchema = Schema("""{"type":"object","properties":{"files":{"type":"array","items":{"type":"string"},"description":"Files to check, absolute or relative to the repository root. Omit to check every file that differs from HEAD."},"max_errors":{"type":"integer","description":"Show at most this many errors (default 20)."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_test",
            Title = "Run affected tests",
            Description = "Runs the tests affected by the working-tree changes and reports only failures. Set all=true to run every test, or failed=true to rerun the tests that failed last time.",
            InputSchema = Schema("""{"type":"object","properties":{"all":{"type":"boolean","description":"Run every test instead of the affected ones."},"failed":{"type":"boolean","description":"Rerun the tests that failed in the last recorded run instead of the affected ones."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_build",
            Title = "Build",
            Description = "Runs dotnet build and reports its errors.",
            InputSchema = Schema("""{"type":"object","properties":{"target":{"type":"string","description":"Project or solution to build. Omit to build what dotnet build picks in the repository root."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_inspect",
            Title = "Outline, find references, brief, or partition",
            Description = "Outlines the declarations in files, directories, or globs, finds a symbol's definitions, implementations, and references, builds a byte-budgeted context brief for a worker slice, or partitions files into conflict-free parallel worker slices. Set mode to outline for paths with an optional project and types_only, to refs for at or symbol with optional implementations and max_refs, to brief for paths with an optional budget, or to partition for optional paths and workers.",
            InputSchema = Schema("""{"type":"object","properties":{"mode":{"type":"string","enum":["outline","refs","brief","partition"],"description":"What to read: outline for declarations, refs for a symbol's definitions, implementations, and references, brief for a worker slice's context pack, partition for conflict-free parallel worker slices."},"paths":{"type":"array","items":{"type":"string"},"description":"Files, directories, or glob patterns to outline (outline mode), the files a worker slice owns (brief mode), or files to partition (partition mode; omit for the whole repository)."},"project":{"type":"string","description":"Project name or .csproj path to outline (outline mode)."},"types_only":{"type":"boolean","description":"Outline one line per declared type instead of the full skeleton (outline mode)."},"at":{"type":"string","description":"Symbol location as path:line:col with a 1-based line and column (refs mode)."},"symbol":{"type":"string","description":"Qualified type or member name to find (refs mode)."},"implementations":{"type":"boolean","description":"Expand implementations, overrides, and derived types (refs mode)."},"max_refs":{"type":"integer","description":"Show at most this many references (refs mode)."},"budget":{"type":"integer","description":"Maximum brief size in bytes, 2048 to 131072 (brief mode; default 16384)."},"workers":{"type":"integer","description":"Maximum parallel worker slices per wave, 1 to 64 (partition mode; default 8)."}},"required":["mode"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_refactor",
            Title = "Preview or apply a refactoring",
            Description = "Plans a rename, move, adjust_namespaces, fix_usings, or batch refactoring, or deterministic auto-fixes for introduced compiler errors, and previews it, or applies it when apply is true. A plan is applied only when it is clean. Set diff to carry the unified diff.",
            InputSchema = Schema("""{"type":"object","properties":{"operation":{"type":"string","enum":["rename","move","adjust_namespaces","fix_usings","batch","autofix"],"description":"The refactoring or auto-fix to plan."},"apply":{"type":"boolean","description":"Apply the clean plan to the working tree instead of previewing it (default false)."},"diff":{"type":"boolean","description":"Carry the unified diff after the summary (default false)."},"at":{"type":"string","description":"Symbol location as path:line:col with a 1-based line and column (rename)."},"symbol":{"type":"string","description":"Qualified type or member name to rename (rename)."},"file":{"type":"string","description":"Path of a file declaring one type to rename (rename)."},"to":{"type":"string","description":"The new name (rename) or the destination file or directory (move)."},"paths":{"type":"array","items":{"type":"string"},"description":"Source paths (move), files, directories, or glob patterns to adjust (adjust_namespaces, fix_usings), or files to auto-fix (autofix; omit for every changed file in scope)."},"keep_file_name":{"type":"boolean","description":"Keep the declaring file's name when it matches the old type name (rename)."},"overloads":{"type":"boolean","description":"Rename every overload of the symbol (rename)."},"in_comments":{"type":"boolean","description":"Rename the name in comments too (rename)."},"no_namespace":{"type":"boolean","description":"Keep the moved files' namespaces instead of rewriting them to the destination's (move)."},"operations":{"type":"array","items":{"type":"object"},"description":"Ordered rename, move, adjust_namespaces, and fix_usings steps in the wire's JSON shape, run as one transaction (batch)."},"session":{"type":"string","description":"Session whose files to auto-fix and check for ownership conflicts (autofix; omit to use FUSE_SESSION)."}},"required":["operation"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
    ];

    public static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "fuse", Version = EngineVersion.Product },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }),
                CallToolHandler = async (request, ct) => await CallWithProgressAsync(request, ct).ConfigureAwait(false),
            },
        };
        // The transport reads through Console.In, which follows the console input code page rather than UTF-8, so a path
        // with a non-ASCII character would arrive as different characters. Every host writes UTF-8 over stdio.
        Console.InputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var server = McpServer.Create(new StdioServerTransport("fuse"), options);
        await using var serverLifetime = server.ConfigureAwait(false);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Answers one tool call with its server, for the repository that contains the server's working directory.</summary>
    /// <remarks>
    ///     A <c>fuse_check</c> file that is empty, not a string or not a path is refused with the <c>InvalidPath</c> message
    ///     and <c>isError</c>, before anything is sent to the engine. A <c>max_errors</c> that is no count of 1 to
    ///     100000 is refused the same way, as is a <c>fuse_test</c> call with both <c>all</c> and <c>failed</c>.
    /// </remarks>
    /// A Busy answer is sent as a progress notification on the call's progress token before its final answer.
    private static async Task<CallToolResult> CallWithProgressAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
    {
        IProgress<ProgressNotificationValue>? progress = null;
        if (request.Params?.ProgressToken is { } token)
            progress = new SessionProgress(request.Server, token);
        return await CallAsync(request.Params, Environment.CurrentDirectory, cancellationToken, progress).ConfigureAwait(false);
    }

    /// <summary>Answers one tool call for the repository that contains <paramref name="workingDirectory"/>, reporting a Busy answer to <paramref name="progress"/> before its final answer when it is given one.</summary>
    /// <remarks>
    ///     A <c>fuse_inspect</c> call without a <c>mode</c> of <c>outline</c>, <c>refs</c>, <c>brief</c> or
    ///     <c>partition</c>, and a <c>fuse_refactor</c> call without a known <c>operation</c>, is refused with the
    ///     message that names it and <c>isError</c>, before anything is sent to the engine.
    /// </remarks>
    internal static async Task<CallToolResult> CallAsync(CallToolRequestParams? request, string workingDirectory, CancellationToken cancellationToken, IProgress<ProgressNotificationValue>? progress = null)
    {
        var root = RepoRoot.Find(workingDirectory);
        if (root is null)
            return Text($"fuse: {ErrorMessages.NotARepository}", isError: true);
        var arguments = request?.Arguments ?? new Dictionary<string, JsonElement>();
        OperationResult result;
        EngineResponse? answered = null;
        switch (request?.Name)
        {
            case "fuse_check":
                IReadOnlyList<string>? files = null;
                if (arguments.TryGetValue("files", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    var named = list.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString() : null);
                    (files, var refusal) = CheckOperation.ResolveFiles(named, f => root.PathOf(f).Absolute);
                    if (refusal is not null)
                        return Text(refusal.Text, isError: true);
                }

                var maxErrors = 0;
                if (arguments.TryGetValue("max_errors", out var cap))
                {
                    if (cap.ValueKind != JsonValueKind.Number || !cap.TryGetInt32(out maxErrors) || maxErrors < 1 || maxErrors > CheckArguments.MaxErrorsLimit)
                        return Text($"fuse: max_errors takes a count of 1 to {CheckArguments.MaxErrorsLimit}", isError: true);
                }

                // FUSE_SESSION names the caller's session in its environment, as a hook names one in its payload: with files
                // it credits them to the session, and without files it answers for that session alone.
                (result, answered) = await CheckOperation.RunAsync(
                    root,
                    new CheckInvocation(
                        Files: files,
                        Session: SessionId.TryParse(SessionOperation.EnvironmentSession, out var checkSession) ? checkSession : null,
                        WaitForLoad: true,
                        CompilationWideAnalyzers: true,
                        Limit: ErrorLimit.FromCount(maxErrors),
                        Json: false,
                        IncludeTreeStamp: false,
                        IncludeNonCSharp: true,
                        Brief: false,
                        InteractiveFast: false),
                    TimeSpan.FromMinutes(10),
                    cancellationToken).ConfigureAwait(false);
                break;
            case "fuse_test":
                var all = arguments.TryGetValue("all", out var flag) && flag.ValueKind == JsonValueKind.True;
                var failed = arguments.TryGetValue("failed", out var retry) && retry.ValueKind == JsonValueKind.True;
                if (all && failed)
                    return Text("fuse: failed reruns the tests that failed last time and cannot be combined with all; set only one of them", isError: true);
                result = await TestOperation.RunAsync(new TestInvocation(root, root.Path, [], all, SessionOperation.EnvironmentSession, null, failed, false, false, ErrorLimit.FromCount(TestOperation.DefaultMaxFailures)), cancellationToken).ConfigureAwait(false);
                break;
            case "fuse_build":
                var target = arguments.TryGetValue("target", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                result = await BuildOperation.RunAsync(root, root.Path, target is null ? [] : [target], cancellationToken).ConfigureAwait(false);
                break;
            case "fuse_inspect":
                result = await McpInspectHandler.CallAsync(new Dictionary<string, JsonElement>(arguments), root, cancellationToken).ConfigureAwait(false);
                break;
            case "fuse_refactor":
                result = await McpRefactorHandler.CallAsync(new Dictionary<string, JsonElement>(arguments), root, cancellationToken).ConfigureAwait(false);
                break;
            default:
                return Text($"fuse: unknown tool {request?.Name}; the tools are fuse_check, fuse_test, fuse_build, fuse_inspect and fuse_refactor", isError: true);
        }

        // A Busy answer goes out as progress first, with its position and estimate in its message, so a host
        // shows why the call waits before it reads the final error.
        if (progress is not null && BusyProgress(result, answered) is { } busyProgress)
            progress.Report(busyProgress);
        return Text(result.Text, isError: result.Outcome == Outcome.Unanswered);
    }

    /// <summary>
    ///     The progress a Busy answer is sent as, or null when <paramref name="result"/> is no Busy answer: its
    ///     message, which names the queue position and the estimated wait. A check carries its engine answer, so
    ///     its code decides; a test or a build answer is read from the Busy wording every surface prints.
    /// </summary>
    internal static ProgressNotificationValue? BusyProgress(OperationResult result, EngineResponse? answered)
    {
        if (result.Outcome != Outcome.Unanswered)
            return null;
        string? message = answered switch
        {
            EngineResponse.Unanswered { Code: ErrorCode.Busy } unanswered => unanswered.Message,
            EngineResponse.Busy busy => ErrorMessages.Busy(busy.Position, busy.EstimatedWaitMs),
            _ => result.Text.Contains("the engine is busy:", StringComparison.Ordinal) ? result.Text : null,
        };
        if (message is null)
            return null;
        if (message.StartsWith("fuse: ", StringComparison.Ordinal))
            message = message["fuse: ".Length..];
        return new ProgressNotificationValue { Progress = 0, Message = message };
    }

    private static CallToolResult Text(string text, bool isError) =>
        new() { Content = [new TextContentBlock { Text = text }], IsError = isError };

    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Sends each progress value to the client as a progress notification for the request's token, without waiting for it.</summary>
    private sealed class SessionProgress : IProgress<ProgressNotificationValue>
    {
        private readonly McpSession _session;
        private readonly ProgressToken _token;

        public SessionProgress(McpSession session, ProgressToken token)
        {
            _session = session;
            _token = token;
        }

        public void Report(ProgressNotificationValue value) => _ = _session.NotifyProgressAsync(_token, value, null, CancellationToken.None);
    }
}
