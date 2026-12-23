using System.Globalization;
using System.Text.Json;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Operations;
using Fuse.Operations.Build;
using Fuse.Operations.Check;
using Fuse.Operations.Control;
using Fuse.Operations.Judge;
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
///     <c>fuse mcp</c>: a stdio MCP server with twelve tools for MCP hosts that cannot run hooks or shell commands,
///     six read-only (<c>fuse_check</c>, <c>fuse_inspect</c>, <c>fuse_refactor_preview</c>, <c>fuse_status</c>,
///     <c>fuse_judge</c>, <c>fuse_plan</c>) and six mutating (<c>fuse_test</c>, <c>fuse_build</c>,
///     <c>fuse_refactor_apply</c>, <c>fuse_session</c>, <c>fuse_gate</c>, <c>fuse_swarm</c>), so a host can
///     auto-approve the read-only tools. Each tool returns the same text the CLI prints, without the tree stamp the
///     command line carries; an answer Fuse could not give is marked with <c>isError</c>. Every call may name a
///     <c>root</c>, accepted only in the server repository or under a host-announced MCP Root, and the session-aware
///     tools may name a <c>session</c> instead of the server environment's. Arguments are validated strictly before
///     dispatch, and a call that carries a progress token reports a heartbeat while it runs.
/// </summary>
internal static class McpCommand
{
    /// <summary>How often a call with a progress token reports that it is still running.</summary>
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);

    internal static readonly Tool[] Tools =
    [
        new()
        {
            Name = "fuse_check",
            Title = "Check C# changes",
            Description = "Compiler and analyzer errors the working tree has and HEAD does not: in the named files, or in every changed file when none are named, and in the files of dependent projects that use a changed declaration. Run after editing C# files. Once Fuse has loaded the repository it answers much faster than dotnet build.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"files":{"type":"array","items":{"type":"string"},"description":"Files to check, absolute or relative to the repository root. Omit to check every file that differs from HEAD."},"max_errors":{"type":"integer","description":"Show at most this many errors (default 20)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."},"session":{"type":"string","description":"Session to answer for instead of the server environment's FUSE_SESSION."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_inspect",
            Title = "Outline, find symbols/assets, find references, trace call paths, graph, impact, brief, or partition",
            Description = "Outlines declarations, searches C# and non-C# assets (TypeScript/Svelte, YAML specs, Markdown docs, SQL migrations) without compiling, finds symbol definitions, implementations, and transitive callers, traces multi-hop call and dependency paths across interfaces, reports the project graph and test ownership, reports path or symbol blast radius including cross-asset references, builds a byte-budgeted context brief, or partitions files into conflict-free parallel slices. Set mode to outline, find, refs, path, graph, impact, brief, or partition.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"mode":{"type":"string","enum":["outline","find","refs","path","graph","impact","brief","partition"],"description":"What to read: outline for declarations, find for instant C# and non-C# asset discovery, refs for symbol definitions, implementations, and callers, path for shortest multi-hop call/dependency paths, graph for the project graph and test ownership, impact for path or symbol blast radius, brief for a worker context pack, partition for conflict-free parallel worker slices."},"paths":{"type":"array","items":{"type":"string"},"description":"Files, directories, or glob patterns to outline (outline mode), paths whose impact to report (impact mode), the files a worker slice owns (brief mode), or files to partition (partition mode; omit for the whole repository)."},"query":{"type":"string","description":"Substring or wildcard symbol or asset name to search for (find mode)."},"derived":{"type":"string","description":"Base type or interface name to list subtypes of (find mode)."},"project":{"type":"string","description":"Project name or .csproj path to filter by (outline or find mode)."},"types_only":{"type":"boolean","description":"Outline one line per declared type instead of the full skeleton (outline mode), or return only type declarations (find mode)."},"all":{"type":"boolean","description":"Search C# and all non-C# assets grouped by kind (find mode)."},"assets":{"type":"array","items":{"type":"string"},"description":"Specific non-C# asset kinds to search: ts, svelte, frontend, yaml, specs, markdown, docs, or sql (find mode)."},"max_results":{"type":"integer","description":"Maximum matches to return, 1 to 500 (find mode; default 50)."},"at":{"type":"string","description":"Symbol location as path:line:col with a 1-based line and column (refs mode)."},"symbol":{"type":"string","description":"Qualified type or member name to find (refs mode) or compute blast radius for (impact mode)."},"implementations":{"type":"boolean","description":"Expand implementations, overrides, and derived types (refs mode)."},"callers":{"type":"boolean","description":"Show only call references (refs mode)."},"depth":{"type":"integer","description":"Transitive caller depth with callers=true, 1 to 8 (refs mode; default 1)."},"kind":{"type":"string","description":"One reference kind to show: call, read, write, type, base, attribute, using, or cref (refs mode)."},"max_refs":{"type":"integer","description":"Show at most this many references (refs mode)."},"from":{"type":"string","description":"Starting symbol name or canonical id (path mode)."},"to":{"type":"string","description":"Destination symbol name or canonical id (path mode)."},"max_depth":{"type":"integer","description":"Maximum edges per path, 1 to 16 (path mode; default 6)."},"max_paths":{"type":"integer","description":"Maximum paths to return, 1 to 25 (path mode; default 5)."},"kinds":{"type":"array","items":{"type":"string"},"description":"Edge kinds to include: call, implementation, override, type, read, write, or attribute (path mode)."},"budget":{"type":"integer","description":"Maximum brief size in bytes, 2048 to 131072 (brief mode; default 16384)."},"workers":{"type":"integer","description":"Maximum parallel worker slices per wave, 1 to 64 (partition mode; default 8)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}},"required":["mode"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_refactor_preview",
            Title = "Preview a refactoring",
            Description = "Plans a rename, move, adjust_namespaces, fix_usings, or batch refactoring, or deterministic auto-fixes for introduced compiler errors, and previews it without writing anything. Set diff to carry the unified diff. To write a clean plan to the working tree, call fuse_refactor_apply instead.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"operation":{"type":"string","enum":["rename","move","adjust_namespaces","fix_usings","batch","autofix"],"description":"The refactoring or auto-fix to plan."},"diff":{"type":"boolean","description":"Carry the unified diff after the summary (default false)."},"at":{"type":"string","description":"Symbol location as path:line:col with a 1-based line and column (rename)."},"symbol":{"type":"string","description":"Qualified type or member name to rename (rename)."},"file":{"type":"string","description":"Path of a file declaring one type to rename (rename)."},"to":{"type":"string","description":"The new name (rename) or the destination file or directory (move)."},"paths":{"type":"array","items":{"type":"string"},"description":"Source paths (move), files, directories, or glob patterns to adjust (adjust_namespaces, fix_usings), or files to auto-fix (autofix; omit for every changed file in scope)."},"keep_file_name":{"type":"boolean","description":"Keep the declaring file's name when it matches the old type name (rename)."},"overloads":{"type":"boolean","description":"Rename every overload of the symbol (rename)."},"in_comments":{"type":"boolean","description":"Rename the name in comments too (rename)."},"no_namespace":{"type":"boolean","description":"Keep the moved files' namespaces instead of rewriting them to the destination's (move)."},"operations":{"type":"array","items":{"type":"object"},"description":"Ordered rename, move, adjust_namespaces, and fix_usings steps in the wire's JSON shape, run as one transaction (batch)."},"session":{"type":"string","description":"Session whose files to auto-fix and check for ownership conflicts (autofix), or whose name conflict checks answer for (other operations); omit to use FUSE_SESSION."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}},"required":["operation"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_status",
            Title = "Engine and tree status",
            Description = "Whether an engine runs for the repository, how many files differ from HEAD with their tree stamp, the engine limits, and the sessions live in it. It never starts an engine. Set json=true for one JSON object instead of text.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"json":{"type":"boolean","description":"Answer as one JSON object instead of text (default false)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_judge",
            Title = "Score candidate patches or worktrees",
            Description = "Scores the named patch files or worktree directories against the repository without writing them. Set mode to combine to merge their diffs in memory and report the combined verdict, or to race to rank each candidate. Set bisect=true with combine to isolate the candidates behind introduced errors, test=true to run the affected tests over the combined fork, and json=true for the report as JSON.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"mode":{"type":"string","enum":["combine","race"],"description":"combine merges the candidates and reports one verdict; race ranks each candidate on its own."},"targets":{"type":"array","items":{"type":"string"},"description":"Patch files or worktree directories to score, absolute or relative to the repository root."},"bisect":{"type":"boolean","description":"Isolate the candidates behind introduced errors (combine mode)."},"test":{"type":"boolean","description":"Run the affected tests over the combined fork (combine mode)."},"json":{"type":"boolean","description":"Answer with the judge report as JSON (default false)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}},"required":["mode","targets"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_plan",
            Title = "Compile, validate, or read a plan",
            Description = "Reads a multi-agent plan in its ledger: mode compile compiles a conflict-free wave plan from optional scopes and a worker count, mode validate checks a compiled plan for glob overlaps, dependency cycles, and staleness, and mode status reads a plan's ledger status, with rework detail when rework_slice_id names a slice. It never claims a slice, records a verdict or a land, or tears a plan down; fuse_swarm does those.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"mode":{"type":"string","enum":["compile","validate","status"],"description":"compile builds the plan, validate checks it, status reads its ledger."},"plan_id":{"type":"string","description":"Plan identifier. Required for validate and status; compile names the plan it builds, or omits it for the engine's name."},"scopes":{"type":"array","items":{"type":"string"},"description":"Path scopes to partition (compile mode; omit for the whole repository)."},"workers":{"type":"integer","description":"Target parallel worker slices, 1 to 256 (compile mode; default 4)."},"rework_slice_id":{"type":"string","description":"Slice whose rework detail the status carries (status mode)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}},"required":["mode"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_test",
            Title = "Run affected tests",
            Description = "Runs the tests affected by the working-tree changes and reports only failures. Set all=true to run every test, or failed=true to rerun the tests that failed last time.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"all":{"type":"boolean","description":"Run every test instead of the affected ones."},"failed":{"type":"boolean","description":"Rerun the tests that failed in the last recorded run instead of the affected ones."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."},"session":{"type":"string","description":"Session to answer for instead of the server environment's FUSE_SESSION."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_build",
            Title = "Build",
            Description = "Runs dotnet build and reports its errors.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"target":{"type":"string","description":"Project or solution to build. Omit to build what dotnet build picks in the repository root."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_refactor_apply",
            Title = "Apply a refactoring",
            Description = "Plans a rename, move, adjust_namespaces, fix_usings, or batch refactoring, or deterministic auto-fixes for introduced compiler errors, and applies it to the working tree when the plan is clean. Set diff to carry the unified diff. This tool writes files; fuse_refactor_preview previews the same plan without writing.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"operation":{"type":"string","enum":["rename","move","adjust_namespaces","fix_usings","batch","autofix"],"description":"The refactoring or auto-fix to plan and apply."},"diff":{"type":"boolean","description":"Carry the unified diff after the summary (default false)."},"at":{"type":"string","description":"Symbol location as path:line:col with a 1-based line and column (rename)."},"symbol":{"type":"string","description":"Qualified type or member name to rename (rename)."},"file":{"type":"string","description":"Path of a file declaring one type to rename (rename)."},"to":{"type":"string","description":"The new name (rename) or the destination file or directory (move)."},"paths":{"type":"array","items":{"type":"string"},"description":"Source paths (move), files, directories, or glob patterns to adjust (adjust_namespaces, fix_usings), or files to auto-fix (autofix; omit for every changed file in scope)."},"keep_file_name":{"type":"boolean","description":"Keep the declaring file's name when it matches the old type name (rename)."},"overloads":{"type":"boolean","description":"Rename every overload of the symbol (rename)."},"in_comments":{"type":"boolean","description":"Rename the name in comments too (rename)."},"no_namespace":{"type":"boolean","description":"Keep the moved files' namespaces instead of rewriting them to the destination's (move)."},"operations":{"type":"array","items":{"type":"object"},"description":"Ordered rename, move, adjust_namespaces, and fix_usings steps in the wire's JSON shape, run as one transaction (batch)."},"session":{"type":"string","description":"Session whose files to auto-fix and check for ownership conflicts (autofix), or whose name conflict checks answer for (other operations); omit to use FUSE_SESSION."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}},"required":["operation"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_session",
            Title = "Begin, list, end, refresh, or guard a session",
            Description = "Manages writer sessions in the engine: begin registers a session name for its path patterns (with an optional pid, or from_file naming a session file of name, tab and pattern lines), list lists the live sessions, end ends one, refresh restarts one's registration lifetime, guard freezes contract patterns a session's declarations must not change (freeze patterns, or unfreeze true), and guard_list lists every frozen guard. Files under a session's patterns count as that session's until it ends, its pid exits, or 4 hours pass.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"mode":{"type":"string","enum":["begin","list","end","refresh","guard","guard_list"],"description":"begin registers, list reads, end ends, refresh extends, guard freezes or unfreezes, guard_list lists the frozen guards."},"name":{"type":"string","description":"Session name (begin, end, refresh, and guard modes)."},"paths":{"type":"array","items":{"type":"string"},"description":"Path patterns the session writes (begin mode)."},"pid":{"type":"integer","description":"Process id the registration is tied to (begin mode)."},"from_file":{"type":"string","description":"Session file of name, tab and pattern lines to register from (begin mode; instead of name and paths)."},"json":{"type":"boolean","description":"List the sessions as JSON (list mode; default false)."},"freeze":{"type":"array","items":{"type":"string"},"description":"Path patterns to freeze for the session (guard mode)."},"unfreeze":{"type":"boolean","description":"Remove the session's frozen patterns (guard mode)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}},"required":["mode"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_gate",
            Title = "Check, optionally auto-fix and test",
            Description = "Runs the worker gate: checks every changed file, applies one verified auto-fix plan for the session's files when autofix=true and errors remain and checks again, and runs the affected tests when test=true and the check is clean. Set brief=true to attach a repair packet to each error, max_failures to stop the tests at that many failures, session to name the session instead of the server environment's, and json=true for one JSON object.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"session":{"type":"string","description":"Session the gate answers for; omit to use FUSE_SESSION."},"brief":{"type":"boolean","description":"Attach a repair packet to each error (default false)."},"autofix":{"type":"boolean","description":"Apply one verified auto-fix plan for the session's files when errors remain (default false)."},"test":{"type":"boolean","description":"Run the affected tests when the check is clean (default false)."},"max_failures":{"type":"integer","description":"Stop the tests at this many failures, 1 to 100000 (default from fuse test)."},"json":{"type":"boolean","description":"Answer as one JSON object instead of text (default false)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}}}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = "fuse_swarm",
            Title = "Claim, release, verify, land, or tear down a plan",
            Description = "Mutates a plan and its worktree pool: mode next claims the next ready slice, prepares its worktree slot, and returns its brief, mode release returns a claimed slice to ready and releases its slot overlay, mode verify judges the completed slices against the integration worktree and records verified or rework per slice, mode land lands the verified green subset on the integration ref (the main tree stays untouched unless apply=true, which also writes the landed files there), and mode teardown marks a plan torn down and removes its pool worktrees. fuse_plan reads the same ledger without mutating it.",
            InputSchema = Schema("""{"type":"object","additionalProperties":false,"properties":{"mode":{"type":"string","enum":["next","release","verify","land","teardown"],"description":"next claims, release frees, verify records a verdict per slice, land lands the verified subset, teardown ends the plan."},"plan_id":{"type":"string","description":"Plan identifier."},"slice_id":{"type":"string","description":"Slice identifier (release mode)."},"reason":{"type":"string","description":"Why the slice is released or the plan torn down (release and teardown modes)."},"wave":{"type":"integer","description":"Only slices in this wave are verified (verify mode)."},"budget":{"type":"integer","description":"Maximum brief size in bytes the claim carries, 2048 to 131072 (next mode)."},"apply":{"type":"boolean","description":"Also write the landed files to the main working tree (land mode; default false)."},"json":{"type":"boolean","description":"Answer as JSON instead of text where the command takes it (default false)."},"root":{"type":"string","description":"Repository root for this call, absolute or relative to the server repository. Omit for the server repository. A root outside the server repository is accepted only under a host-announced MCP Root."}},"required":["mode"]}"""),
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
    ];

    /// <summary>The names of the twelve tools, for the unknown-tool refusal.</summary>
    private static readonly HashSet<string> KnownTools = new(Tools.Select(tool => tool.Name), StringComparer.Ordinal);

    /// <summary>The twelve tool names as one list, for the unknown-tool refusal.</summary>
    private static readonly string ToolListText = BuildToolList();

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

    /// <summary>
    ///     Answers one tool call with its server, for the repository that contains the server's working directory.
    ///     When the call names a <c>root</c> outside that repository, the host's announced MCP Roots are asked for
    ///     and the root is accepted only under one of them. A Busy answer is sent as a progress notification on the
    ///     call's progress token before its final answer, and a heartbeat is sent while the call runs.
    /// </summary>
    private static async Task<CallToolResult> CallWithProgressAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
    {
        IProgress<ProgressNotificationValue>? progress = null;
        if (request.Params?.ProgressToken is { } token)
            progress = new SessionProgress(request.Server, token);
        IReadOnlyList<string>? roots = null;
        if (request.Params?.Arguments is { } arguments
            && arguments.TryGetValue("root", out var rootArg)
            && rootArg.ValueKind != JsonValueKind.Null)
        {
            roots = await AnnouncedRootsAsync(request.Server, cancellationToken).ConfigureAwait(false);
        }

        return await CallAsync(request.Params, Environment.CurrentDirectory, cancellationToken, progress, roots).ConfigureAwait(false);
    }

    /// <summary>
    ///     The directories the MCP host announces as its Roots, as local paths, or an empty list when the host
    ///     announces none or cannot answer for them. A root URI that is no file path names no directory and is left out.
    /// </summary>
    /// <param name="server">The server the host is connected through.</param>
    /// <param name="cancellationToken">Cancels the request for the roots.</param>
    /// <returns>The announced root directories.</returns>
    internal static async Task<IReadOnlyList<string>> AnnouncedRootsAsync(McpServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        try
        {
#pragma warning disable MCP9005 // Hosts still announce their roots with this request, so a root constraint needs it.
            var result = await server.RequestRootsAsync(new ListRootsRequestParams(), cancellationToken).ConfigureAwait(false);
#pragma warning restore MCP9005
            var paths = new List<string>();
            foreach (var root in result.Roots ?? [])
            {
                if (RootDirectoryFromUri(root.Uri) is { } path)
                    paths.Add(path);
            }

            return paths;
        }
        catch (Exception e) when (e is McpException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>The local directory a root URI names, or null when the URI is no file path.</summary>
    /// <param name="uri">The root URI as the host announced it.</param>
    /// <returns>The directory, or null.</returns>
    internal static string? RootDirectoryFromUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
            return null;
        try
        {
            var local = parsed.LocalPath;
            var trimmed = local.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 0)
                return local;
            if (OperatingSystem.IsWindows() && trimmed.Length == 2 && trimmed[1] == ':')
                return trimmed + Path.DirectorySeparatorChar;
            return trimmed;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <summary>Answers one tool call for the repository that contains <paramref name="workingDirectory"/>, reporting heartbeats and a Busy answer to <paramref name="progress"/> when it is given one.</summary>
    /// <remarks>
    ///     A call that names no known tool, an argument its tool does not take or takes in another type, and a
    ///     <c>root</c> outside the server repository and the announced roots are refused with <c>isError</c> before
    ///     anything is sent to the engine. <paramref name="announcedRoots"/> are the host-announced MCP Root
    ///     directories a live server fetched for this call, or null when the call is answered without a server.
    /// </remarks>
    internal static async Task<CallToolResult> CallAsync(CallToolRequestParams? request, string workingDirectory, CancellationToken cancellationToken, IProgress<ProgressNotificationValue>? progress = null, IReadOnlyList<string>? announcedRoots = null)
    {
        Dictionary<string, JsonElement> arguments = request?.Arguments is { } supplied
            ? new Dictionary<string, JsonElement>(supplied)
            : [];
        var toolName = request?.Name ?? "";
        if (!KnownTools.Contains(toolName))
            return Text($"fuse: unknown tool {toolName}; the tools are {ToolListText}", isError: true);
        if (McpSchemaValidator.Validate(toolName, arguments) is { } refusal)
            return Text(refusal, isError: true);
        var (root, rootRefusal) = ResolveRoot(arguments, workingDirectory, announcedRoots);
        if (rootRefusal is not null)
            return Text(rootRefusal, isError: true);
        if (root is null)
            return Text($"fuse: {ErrorMessages.NotARepository}", isError: true);

        using var heartbeatStop = progress is null ? null : new CancellationTokenSource();
        var heartbeat = progress is null || heartbeatStop is null
            ? null
            : RunHeartbeatsAsync(progress, toolName, HeartbeatInterval, heartbeatStop.Token);
        OperationResult result;
        EngineResponse? answered;
        try
        {
            (result, answered) = await DispatchAsync(toolName, arguments, root, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            heartbeatStop?.Cancel();
        }

        if (heartbeat is not null)
        {
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The heartbeats stopped with the call; their task is done.
            }
        }

        // A Busy answer goes out as progress first, with its position and estimate in its message, so a host
        // shows why the call waits before it reads the final error.
        if (progress is not null && BusyProgress(result, answered) is { } busyProgress)
            progress.Report(busyProgress);
        return Text(result.Text, isError: result.Outcome == Outcome.Unanswered);
    }

    /// <summary>Reports to <paramref name="progress"/> every <paramref name="interval"/> that <paramref name="toolName"/> is still running, counting the beats from 1, until <paramref name="cancellationToken"/> stops it.</summary>
    /// <param name="progress">Where the heartbeats go.</param>
    /// <param name="toolName">The tool the call named.</param>
    /// <param name="interval">How long between heartbeats.</param>
    /// <param name="cancellationToken">Stops the heartbeats when the call ends.</param>
    internal static async Task RunHeartbeatsAsync(IProgress<ProgressNotificationValue> progress, string toolName, TimeSpan interval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(toolName);
        var count = 0;
        try
        {
            while (true)
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                count++;
                progress.Report(new ProgressNotificationValue { Progress = count, Message = $"{toolName} is running" });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Answers one validated tool call in <paramref name="root"/> with the operation the tool names.</summary>
    /// <param name="toolName">The tool the call named.</param>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <param name="root">The repository the call reads and writes in.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The operation's result and, for a check, the engine answer it came from.</returns>
    private static async Task<(OperationResult Result, EngineResponse? Answered)> DispatchAsync(
        string toolName,
        Dictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        switch (toolName)
        {
            case "fuse_check":
                {
                    IReadOnlyList<string>? files = null;
                    if (arguments.TryGetValue("files", out var list) && list.ValueKind == JsonValueKind.Array)
                    {
                        var named = list.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString() : null);
                        (files, var refusal) = CheckOperation.ResolveFiles(named, f => root.PathOf(f).Absolute);
                        if (refusal is not null)
                            return (Refused(refusal.Text), null);
                    }

                    var maxErrors = 0;
                    if (arguments.TryGetValue("max_errors", out var cap))
                    {
                        if (cap.ValueKind != JsonValueKind.Number || !cap.TryGetInt32(out maxErrors) || maxErrors < 1 || maxErrors > CheckArguments.MaxErrorsLimit)
                            return (Refused($"fuse: max_errors takes a count of 1 to {CheckArguments.MaxErrorsLimit}"), null);
                    }

                    // The session the call names, or FUSE_SESSION in the server environment, names the caller's session
                    // as a hook names one in its payload: with files it credits them to the session, and without files
                    // it answers for that session alone.
                    var sessionValue = McpSchemaValidator.SessionValue(arguments) ?? SessionOperation.EnvironmentSession;
                    var (result, answered) = await CheckOperation.RunAsync(
                        root,
                        new CheckInvocation(
                            Files: files,
                            Session: SessionId.TryParse(sessionValue, out var checkSession) ? checkSession : null,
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
                    return (result, answered);
                }

            case "fuse_test":
                {
                    var all = IsTrue(arguments, "all");
                    var failed = IsTrue(arguments, "failed");
                    if (all && failed)
                        return (Refused("fuse: failed reruns the tests that failed last time and cannot be combined with all; set only one of them"), null);
                    var session = McpSchemaValidator.SessionValue(arguments) ?? SessionOperation.EnvironmentSession;
                    var testResult = await TestOperation.RunAsync(new TestInvocation(root, root.Path, [], all, session, null, failed, false, false, ErrorLimit.FromCount(TestOperation.DefaultMaxFailures)), cancellationToken).ConfigureAwait(false);
                    return (testResult, null);
                }

            case "fuse_build":
                {
                    var target = StringValue(arguments, "target");
                    var buildResult = await BuildOperation.RunAsync(root, root.Path, target is null ? [] : [target], cancellationToken).ConfigureAwait(false);
                    return (buildResult, null);
                }

            case "fuse_inspect":
                {
                    var inspectResult = await McpInspectHandler.CallAsync(new Dictionary<string, JsonElement>(arguments), root, cancellationToken).ConfigureAwait(false);
                    return (inspectResult, null);
                }

            case "fuse_refactor_preview":
                {
                    var previewResult = await McpRefactorHandler.CallAsync(new Dictionary<string, JsonElement>(arguments), root, apply: false, cancellationToken).ConfigureAwait(false);
                    return (previewResult, null);
                }

            case "fuse_refactor_apply":
                {
                    var applyResult = await McpRefactorHandler.CallAsync(new Dictionary<string, JsonElement>(arguments), root, apply: true, cancellationToken).ConfigureAwait(false);
                    return (applyResult, null);
                }

            case "fuse_status":
                {
                    var statusResult = await StatusOperation.RunAsync(root, IsTrue(arguments, "json"), cancellationToken).ConfigureAwait(false);
                    return (statusResult, null);
                }

            case "fuse_judge":
                {
                    var (tokens, refusal) = JudgeTokens(arguments, root);
                    if (refusal is not null)
                        return (Refused(refusal), null);
                    var judgeResult = await JudgeOperation.RunAsync(root, root.Path, tokens!, cancellationToken).ConfigureAwait(false);
                    return (judgeResult, null);
                }

            case "fuse_plan":
                {
                    var planResult = await McpSwarmHandler.CallPlanAsync(new Dictionary<string, JsonElement>(arguments), root, cancellationToken).ConfigureAwait(false);
                    return (planResult, null);
                }

            case "fuse_session":
                {
                    var (tokens, refusal) = SessionTokens(arguments);
                    if (refusal is not null)
                        return (Refused(refusal), null);
                    var sessionResult = await SessionOperation.RunAsync(root, tokens!, cancellationToken).ConfigureAwait(false);
                    return (sessionResult, null);
                }

            case "fuse_gate":
                {
                    var gateResult = await GateOperation.RunAsync(root, root.Path, GateTokens(arguments), null, cancellationToken).ConfigureAwait(false);
                    return (gateResult, null);
                }

            case "fuse_swarm":
                {
                    var swarmResult = await McpSwarmHandler.CallSwarmAsync(new Dictionary<string, JsonElement>(arguments), root, cancellationToken).ConfigureAwait(false);
                    return (swarmResult, null);
                }

            default:
                return (Refused($"fuse: unknown tool {toolName}; the tools are {ToolListText}"), null);
        }
    }

    /// <summary>
    ///     The repository a call answers in: the <c>root</c> it names when it names one, verified in or under the
    ///     server repository or under an announced root, else the repository that contains
    ///     <paramref name="workingDirectory"/>. A root the call names that is no directory in either is refused by
    ///     name, and one in neither that is no repository is answered as no repository.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <param name="workingDirectory">Where the server runs, for the repository it contains.</param>
    /// <param name="announcedRoots">The host-announced MCP Root directories, or null when none were fetched.</param>
    /// <returns>The root to answer in, or the refusal to print.</returns>
    private static (RepoRoot? Root, string? Refusal) ResolveRoot(
        Dictionary<string, JsonElement> arguments,
        string workingDirectory,
        IReadOnlyList<string>? announcedRoots)
    {
        var serverRoot = RepoRoot.Find(workingDirectory);
        if (!arguments.TryGetValue("root", out var rootArg) || rootArg.ValueKind == JsonValueKind.Null)
            return (serverRoot, null);
        var requested = rootArg.ValueKind == JsonValueKind.String ? rootArg.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(requested) || requested.Contains('\0'))
            return (null, "fuse: root takes a repository path");
        string resolved;
        try
        {
            var basePath = serverRoot?.Path ?? workingDirectory;
            resolved = Path.GetFullPath(Path.IsPathRooted(requested) ? requested : Path.Combine(basePath, requested));
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return (null, "fuse: root takes a repository path");
        }

        var found = RepoRoot.Find(resolved);
        var canonical = TrimSeparators(RepoRoot.Canonicalize(resolved));
        var comparison = serverRoot?.PathComparison ?? found?.PathComparison
            ?? (PathRules.FileSystemComparer.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var allowed = serverRoot is not null && SameOrUnder(canonical, serverRoot.Path, comparison);
        if (!allowed && announcedRoots is not null)
        {
            foreach (var announced in announcedRoots)
            {
                try
                {
                    if (SameOrUnder(canonical, TrimSeparators(RepoRoot.Canonicalize(Path.GetFullPath(announced))), comparison))
                    {
                        allowed = true;
                        break;
                    }
                }
                catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
                {
                }
            }
        }

        if (!allowed)
        {
            return (null, $"fuse: root \"{requested}\" is outside the server repository and the host-announced roots; name the server repository, a directory under it, or a directory under a host root");
        }

        return found is null
            ? (null, $"fuse: {ErrorMessages.NotARepository}")
            : (found, null);
    }

    /// <summary>Whether <paramref name="directory"/> is <paramref name="parent"/> or a directory under it, compared the way <paramref name="comparison"/> compares.</summary>
    /// <param name="directory">The canonical directory to test.</param>
    /// <param name="parent">The canonical directory it must be in or under.</param>
    /// <param name="comparison">How the file system compares the two spellings.</param>
    /// <returns>True when the directory is in or under the parent.</returns>
    private static bool SameOrUnder(string directory, string parent, StringComparison comparison)
    {
        if (parent.Length == 0)
            return true;
        return directory.Equals(parent, comparison)
            || directory.StartsWith(parent + Path.DirectorySeparatorChar, comparison)
            || (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
                && directory.StartsWith(parent + Path.AltDirectorySeparatorChar, comparison));
    }

    /// <summary><paramref name="path"/> without trailing directory separators, so a prefix test names the last segment.</summary>
    /// <param name="path">The path to trim.</param>
    /// <returns>The trimmed path.</returns>
    private static string TrimSeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>
    ///     Maps a judge call to <c>fuse judge</c> tokens: the mode, the targets read from the repository root, and
    ///     the bisect, test, and json flags. A call without a known mode or without targets is refused by name here;
    ///     a flag combination the command refuses stays the command's refusal.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the targets are read from.</param>
    /// <returns>The command tokens, or the refusal to print.</returns>
    private static (List<string>? Tokens, string? Refusal) JudgeTokens(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root)
    {
        var mode = StringValue(arguments, "mode")?.Trim();
        if (mode is null)
            return (null, "fuse: mode takes \"combine\" or \"race\"; give one to choose what fuse_judge scores");
        if (mode is not ("combine" or "race"))
            return (null, $"fuse: mode takes \"combine\" or \"race\", not \"{mode}\"");
        var targets = StringList(arguments, "targets");
        if (targets.Count == 0)
            return (null, "fuse: targets takes an array of patch files or worktree directories; name at least one to score");
        var tokens = new List<string> { mode == "combine" ? "--combine" : "--race" };
        tokens.AddRange(targets.Select(target => FromRoot(target, root)));
        if (IsTrue(arguments, "bisect"))
            tokens.Add("--bisect");
        if (IsTrue(arguments, "test"))
            tokens.Add("--test");
        if (IsTrue(arguments, "json"))
            tokens.Add("--json");
        return (tokens, null);
    }

    /// <summary>
    ///     Maps a session call to <c>fuse session</c> tokens for the mode it names, refusing here the arguments a
    ///     mode cannot read without its name, its paths, or its freeze choice; the command refuses the rest.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <returns>The command tokens, or the refusal to print.</returns>
    private static (List<string>? Tokens, string? Refusal) SessionTokens(
        IReadOnlyDictionary<string, JsonElement> arguments)
    {
        const string Modes = "\"begin\", \"list\", \"end\", \"refresh\", \"guard\" or \"guard_list\"";
        var mode = StringValue(arguments, "mode")?.Trim();
        if (mode is null)
            return (null, $"fuse: mode takes {Modes}; give one to choose what fuse_session does");
        var name = RequiredValue(arguments, "name");
        switch (mode)
        {
            case "begin":
                {
                    var fromFile = StringValue(arguments, "from_file");
                    if (!string.IsNullOrWhiteSpace(fromFile))
                    {
                        if (name is not null || StringList(arguments, "paths").Count > 0)
                            return (null, "fuse: from_file names the session file to register from and cannot be combined with name or paths; give one");
                        return (["begin", "--from", fromFile], null);
                    }

                    if (name is null)
                        return (null, "fuse: name takes a session name; give the session to register");
                    var paths = StringList(arguments, "paths");
                    if (paths.Count == 0)
                        return (null, "fuse: paths takes an array of path patterns; give the patterns the session writes");
                    var begin = new List<string> { "begin", name };
                    if (IntValue(arguments, "pid") is { } pid)
                    {
                        begin.Add("--pid");
                        begin.Add(pid.ToString(CultureInfo.InvariantCulture));
                    }

                    begin.Add("--paths");
                    begin.AddRange(paths);
                    return (begin, null);
                }

            case "list":
                return (IsTrue(arguments, "json") ? ["list", "--json"] : ["list"], null);
            case "end":
            case "refresh":
                if (name is null)
                    return (null, $"fuse: name takes a session name; give the session to {(mode == "end" ? "end" : "refresh")}");
                return ([mode, name], null);
            case "guard":
                {
                    if (name is null)
                        return (null, "fuse: name takes a session name; give the session whose guard to change");
                    var freeze = StringList(arguments, "freeze");
                    var unfreeze = IsTrue(arguments, "unfreeze");
                    if (unfreeze && freeze.Count > 0)
                        return (null, "fuse: freeze and unfreeze cannot be combined; freeze patterns or unfreeze the guard");
                    if (unfreeze)
                        return (["guard", name, "--unfreeze"], null);
                    if (freeze.Count == 0)
                        return (null, "fuse: guard takes freeze, an array of path patterns to freeze, or unfreeze true; give one");
                    var guard = new List<string> { "guard", name, "--freeze" };
                    guard.AddRange(freeze);
                    return (guard, null);
                }

            case "guard_list":
                return (["guard", "list"], null);
            default:
                return (null, $"fuse: mode takes {Modes}, not \"{mode}\"");
        }
    }

    /// <summary>Maps a gate call to <c>fuse gate</c> tokens: the session, the brief, autofix, and test flags, the failure cap, and json.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <returns>The command tokens.</returns>
    private static List<string> GateTokens(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var tokens = new List<string>();
        if (McpSchemaValidator.SessionValue(arguments) is { } session)
        {
            tokens.Add("--session");
            tokens.Add(session);
        }

        if (IsTrue(arguments, "brief"))
            tokens.Add("--brief");
        if (IsTrue(arguments, "autofix"))
            tokens.Add("--autofix");
        if (IsTrue(arguments, "test"))
            tokens.Add("--test");
        if (IntValue(arguments, "max_failures") is { } maxFailures)
        {
            tokens.Add("--max-failures");
            tokens.Add(maxFailures.ToString(CultureInfo.InvariantCulture));
        }

        if (IsTrue(arguments, "json"))
            tokens.Add("--json");
        return tokens;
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

    /// <summary>The result for arguments Fuse cannot read: the message, marked as an error by its Unanswered outcome.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>An unanswered result carrying <paramref name="message"/>.</returns>
    private static OperationResult Refused(string message) => new(Outcome.Unanswered, message);

    /// <summary>Whether the argument <paramref name="name"/> is the JSON boolean true; any other value, or none, is false.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>True only for the JSON boolean true.</returns>
    private static bool IsTrue(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The string value of the argument <paramref name="name"/>, or null when it is absent or not a string.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The string, or null.</returns>
    private static string? StringValue(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The string value of the argument <paramref name="name"/>, trimmed, or null when it is absent, not a string, or blank.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The string, or null.</returns>
    private static string? RequiredValue(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        var value = StringValue(arguments, name)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>The string elements of the array argument <paramref name="name"/>, or an empty list when it is absent or no array.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The strings the call named.</returns>
    private static List<string> StringList(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return [.. value.EnumerateArray()
            .Select(element => element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "")];
    }

    /// <summary>The integer value of the argument <paramref name="name"/>, or null when it is absent or no integer.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The count, or null.</returns>
    private static int? IntValue(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count)
            ? count
            : null;

    /// <summary>
    ///     <paramref name="path"/> as an absolute path under <paramref name="root"/>, which is what the tool means by a
    ///     relative path, since the MCP host may start the server in a folder below the root. A path that is empty or
    ///     cannot be made absolute is returned unchanged, so the operation refuses it with its own message.
    /// </summary>
    /// <param name="path">The path as the tool call named it.</param>
    /// <param name="root">The repository the path is relative to.</param>
    /// <returns>The absolute path, or <paramref name="path"/> unchanged when it names none.</returns>
    private static string FromRoot(string path, RepoRoot root)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            return path;
        try
        {
            return root.PathOf(path).Absolute;
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return path;
        }
    }

    private static CallToolResult Text(string text, bool isError) =>
        new() { Content = [new TextContentBlock { Text = text }], IsError = isError };

    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>The twelve tool names as one list, the last two joined with "and".</summary>
    /// <returns>The list the unknown-tool refusal prints.</returns>
    private static string BuildToolList()
    {
        var names = Tools.Select(tool => tool.Name).ToArray();
        return names.Length == 0
            ? ""
            : $"{string.Join(", ", names[..^1])} and {names[^1]}";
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
