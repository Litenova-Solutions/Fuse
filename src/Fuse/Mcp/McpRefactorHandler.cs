using System.Diagnostics;
using System.Text.Json;
using Fuse.Client;
using Fuse.Operations;
using Fuse.Operations.Refactor;
using Fuse.Operations.Session;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Navigation;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
namespace Fuse.Mcp;

/// <summary>
///     <c>fuse_refactor_preview</c> and <c>fuse_refactor_apply</c>: the MCP tools that plan a semantic refactoring
///     or a deterministic auto-fix in the engine. The preview tool only previews, so a host can auto-approve it; the
///     apply tool writes a clean plan to the working tree. Neither reads an <c>apply</c> argument: which tool the
///     call names decides. It reads the tool's JSON arguments as the command line reads its tokens, so the text and
///     the refusals are the command's. A plan is applied only when it is clean; <c>allow_errors</c> is never read over MCP.
/// </summary>
internal static class McpRefactorHandler
{
    /// <summary>How long planning waits for the engine before the call reports it did not answer.</summary>
    private static readonly TimeSpan PlanTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Answers one <c>fuse_refactor_preview</c> or <c>fuse_refactor_apply</c> call for the repository at <paramref name="root"/>.</summary>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <param name="root">The repository the engine plans in and the apply writes to.</param>
    /// <param name="apply">True when the call named the apply tool and a clean plan is written to the working tree.</param>
    /// <param name="cancellationToken">Cancels the wait for the plan.</param>
    /// <returns>The preview, the applied summary, or the refusal that names the arguments it cannot read.</returns>
    internal static async Task<OperationResult> CallAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        bool apply,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(root);
        var toolName = apply ? "fuse_refactor_apply" : "fuse_refactor_preview";
        var operation = StringArgument(arguments, "operation")?.Trim();
        var diff = IsTrue(arguments, "diff");
        RefactorOpSpec spec;
        switch (operation)
        {
            case "rename":
            case "move":
            case "adjust_namespaces":
            case "fix_usings":
                var parsed = Command(operation, arguments, root);
                switch (parsed)
                {
                    case ParseResult<RefactorArguments>.Parsed command:
                        spec = command.Value.ToSpec([]);
                        break;
                    case ParseResult<RefactorArguments>.Refused refused:
                        return Refused(refused.Message);
                    default:
                        throw new UnreachableException($"a refactor parse result is parsed or refused, not {parsed.GetType().Name}");
                }

                break;
            case "batch":
                var batch = Batch(arguments, root);
                switch (batch)
                {
                    case ParseResult<RefactorOpSpec>.Parsed operations:
                        spec = operations.Value;
                        break;
                    case ParseResult<RefactorOpSpec>.Refused refused:
                        return Refused(refused.Message);
                    default:
                        throw new UnreachableException($"a batch parse result is parsed or refused, not {batch.GetType().Name}");
                }

                break;
            case "autofix":
                return await AutoFixAsync(arguments, root, diff, apply, cancellationToken).ConfigureAwait(false);
            case null:
                return Refused($"fuse: operation takes \"rename\", \"move\", \"adjust_namespaces\", \"fix_usings\", \"batch\" or \"autofix\"; give one to choose what {toolName} plans");
            default:
                return Refused($"fuse: operation takes \"rename\", \"move\", \"adjust_namespaces\", \"fix_usings\", \"batch\" or \"autofix\", not \"{operation}\"");
        }

        // The session the call names, or the session in the environment, names the caller for conflict checks,
        // and the apply credits its paths to that session, exactly as fuse refactor does.
        var session = McpSchemaValidator.SessionValue(arguments) ?? SessionOperation.EnvironmentSession;
        var request = new EngineRequest.PlanRefactor(new RefactorPlanRequest(spec, session, diff));
        var response = await EngineClient.SendAsync(root, request, PlanTimeout, cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.RefactorPlanned planned)
            return OperationResult.Unanswered(response, "refactor plan");

        // AllowErrors stays false: a plan that is not clean is refused, never applied.
        if (apply)
            return RefactorOperation.Applied(root, planned.Plan, allowErrors: false, json: false, includeDiff: diff);
        return RefactorOperation.Preview(planned.Plan, diff);
    }

    /// <summary>
    ///     Answers an <c>autofix</c> call as <c>fuse fix</c> answers: the engine plans deterministic auto-fixes for
    ///     the named paths, or for the session's files when none are named, and the call previews the plan or
    ///     applies it when <c>apply</c> is true. The <c>session</c> argument names the session, or the session in
    ///     the environment names the caller when the call names none.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the engine plans in and the apply writes to.</param>
    /// <param name="diff">True to carry the unified diff after the summary.</param>
    /// <param name="apply">True to write a clean plan to the working tree instead of previewing it.</param>
    /// <param name="cancellationToken">Cancels the wait for the plan.</param>
    /// <returns>The preview, the applied summary, or the refusal that names the arguments it cannot read.</returns>
    private static async Task<OperationResult> AutoFixAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        bool diff,
        bool apply,
        CancellationToken cancellationToken)
    {
        var session = McpSchemaValidator.SessionValue(arguments) ?? SessionOperation.EnvironmentSession;

        switch (PathsArgument(arguments, root))
        {
            case ParseResult<List<string>>.Refused refused:
                return Refused(refused.Message);
            case ParseResult<List<string>>.Parsed paths:
                var request = new EngineRequest.PlanAutoFix(new AutoFixRequest(session, [.. paths.Value], diff));
                var response = await EngineClient.SendAsync(root, request, PlanTimeout, cancellationToken).ConfigureAwait(false);
                if (response is not EngineResponse.RefactorPlanned planned)
                    return OperationResult.Unanswered(response, "auto-fix plan");
                if (apply)
                    return RefactorOperation.Applied(root, planned.Plan, allowErrors: false, json: false, includeDiff: diff);
                return RefactorOperation.Preview(planned.Plan, diff);
            default:
                throw new UnreachableException("a paths parse result is parsed or refused");
        }
    }

    /// <summary>
    ///     Reads a <c>rename</c>, <c>move</c>, <c>adjust_namespaces</c> or <c>fix_usings</c> call as the command line
    ///     reads it, so its refusals are the command's. Every file path is read from the repository root, as the
    ///     outline tool reads a relative path, since the MCP host may start the server in a folder below the root.
    /// </summary>
    /// <param name="operation">The operation the call named.</param>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the paths are read from.</param>
    /// <returns>The parsed arguments, or the refusal the command would print.</returns>
    private static ParseResult<RefactorArguments> Command(
        string operation,
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root)
    {
        var tokens = new List<string> { CliName(operation) };
        switch (operation)
        {
            case "rename":
                if (arguments.TryGetValue("at", out var at) && at.ValueKind != JsonValueKind.Null)
                {
                    tokens.Add("--at");
                    tokens.Add(RawText(at));
                }

                if (arguments.TryGetValue("symbol", out var symbol) && symbol.ValueKind != JsonValueKind.Null)
                {
                    tokens.Add("--symbol");
                    tokens.Add(RawText(symbol));
                }

                if (arguments.TryGetValue("file", out var file) && file.ValueKind != JsonValueKind.Null)
                {
                    tokens.Add("--file");
                    tokens.Add(RawText(file));
                }

                if (arguments.TryGetValue("to", out var to) && to.ValueKind != JsonValueKind.Null)
                {
                    tokens.Add("--to");
                    tokens.Add(RawText(to));
                }

                if (IsTrue(arguments, "keep_file_name"))
                    tokens.Add("--keep-file-name");
                if (IsTrue(arguments, "overloads"))
                    tokens.Add("--overloads");
                if (IsTrue(arguments, "in_comments"))
                    tokens.Add("--in-comments");
                break;
            case "move":
                if (arguments.TryGetValue("to", out var destination) && destination.ValueKind != JsonValueKind.Null)
                {
                    tokens.Add("--to");
                    tokens.Add(RawText(destination));
                }

                if (IsTrue(arguments, "no_namespace"))
                    tokens.Add("--no-namespace");
                switch (PathsArgument(arguments, root))
                {
                    case ParseResult<List<string>>.Parsed movePaths:
                        // Everything after -- is a path, even a token that looks like an option.
                        tokens.Add("--");
                        tokens.AddRange(movePaths.Value);
                        break;
                    case ParseResult<List<string>>.Refused refused:
                        return new ParseResult<RefactorArguments>.Refused(refused.Message);
                    default:
                        throw new UnreachableException("a paths parse result is parsed or refused");
                }

                break;
            default:
                switch (PathsArgument(arguments, root))
                {
                    case ParseResult<List<string>>.Parsed named:
                        // Everything after -- is a path, even a token that looks like an option.
                        tokens.Add("--");
                        tokens.AddRange(named.Value);
                        break;
                    case ParseResult<List<string>>.Refused refused:
                        return new ParseResult<RefactorArguments>.Refused(refused.Message);
                    default:
                        throw new UnreachableException("a paths parse result is parsed or refused");
                }

                break;
        }

        return RefactorArguments.Parse([.. tokens]) switch
        {
            ParseResult<RefactorArguments>.Parsed parsed => new ParseResult<RefactorArguments>.Parsed(ResolveCommand(parsed.Value, root)),
            ParseResult<RefactorArguments>.Refused refused => new ParseResult<RefactorArguments>.Refused(refused.Message),
            var other => throw new UnreachableException($"a refactor parse result is parsed or refused, not {other.GetType().Name}"),
        };
    }

    /// <summary>
    ///     Reads a <c>batch</c> call: <c>operations</c> is an array of rename, move, adjust_namespaces and fix_usings
    ///     steps in the wire's own JSON shape, read with the same manifest parser the command reads a file with.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the step paths are read from.</param>
    /// <returns>The batch operation, or the refusal the manifest parser prints.</returns>
    private static ParseResult<RefactorOpSpec> Batch(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root)
    {
        if (!arguments.TryGetValue("operations", out var operations) || operations.ValueKind == JsonValueKind.Null)
            return new ParseResult<RefactorOpSpec>.Refused("fuse: batch takes operations, an array of rename, move, adjust_namespaces and fix_usings steps");
        if (operations.ValueKind != JsonValueKind.Array)
            return new ParseResult<RefactorOpSpec>.Refused("fuse: operations takes an array of rename, move, adjust_namespaces and fix_usings steps");
        using var envelope = JsonDocument.Parse($"{{\"operations\": [{string.Join(",", operations.EnumerateArray().Select(element => element.GetRawText()))}]}}");
        return RefactorManifestParser.Parse(envelope.RootElement.GetRawText()) switch
        {
            ParseResult<RefactorOpSpec[]>.Parsed steps => new ParseResult<RefactorOpSpec>.Parsed(new RefactorOpSpec.Batch([.. steps.Value.Select(step => ResolveSpec(step, root))])),
            ParseResult<RefactorOpSpec[]>.Refused refused => new ParseResult<RefactorOpSpec>.Refused(refused.Message),
            var other => throw new UnreachableException($"a manifest parse result is parsed or refused, not {other.GetType().Name}"),
        };
    }

    /// <summary>
    ///     The command-line name of the MCP <paramref name="operation"/>: the command spells the two path operations
    ///     with dashes.
    /// </summary>
    /// <param name="operation">The operation the call named.</param>
    /// <returns>The command-line operation name.</returns>
    private static string CliName(string operation) => operation switch
    {
        "adjust_namespaces" => "adjust-namespaces",
        "fix_usings" => "fix-usings",
        _ => operation,
    };

    /// <summary>
    ///     The <c>paths</c> argument as absolute paths under <paramref name="root"/>, or the refusal that names the
    ///     element Fuse cannot read.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the paths are relative to.</param>
    /// <returns>The absolute paths, or the refusal to print.</returns>
    private static ParseResult<List<string>> PathsArgument(IReadOnlyDictionary<string, JsonElement> arguments, RepoRoot root)
    {
        if (!arguments.TryGetValue("paths", out var paths) || paths.ValueKind == JsonValueKind.Null)
            return new ParseResult<List<string>>.Parsed([]);
        if (paths.ValueKind != JsonValueKind.Array)
            return new ParseResult<List<string>>.Refused("fuse: paths takes an array of files, directories, or glob patterns");
        var resolved = new List<string>();
        foreach (var path in paths.EnumerateArray())
        {
            var text = path.ValueKind == JsonValueKind.String ? path.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(text))
                return new ParseResult<List<string>>.Refused("fuse: a path named in the refactor is empty; name each path by its path");
            resolved.Add(FromRoot(text, root));
        }

        return new ParseResult<List<string>>.Parsed(resolved);
    }

    /// <summary>
    ///     The parsed command with every file path read from the repository <paramref name="root"/>. A path that is
    ///     empty or cannot be made absolute is left unchanged, so the engine refuses it with its own message.
    /// </summary>
    /// <param name="command">The parsed command.</param>
    /// <param name="root">The repository the paths are relative to.</param>
    /// <returns>The command with absolute paths.</returns>
    private static RefactorArguments ResolveCommand(RefactorArguments command, RepoRoot root)
    {
        var operation = command.Operation switch
        {
            RefactorArguments.Command.Rename rename => (RefactorArguments.Command)new RefactorArguments.Command.Rename(
                ResolveTarget(rename.Target, root),
                rename.NewName,
                rename.KeepFileName,
                rename.RenameOverloads,
                rename.RenameInComments),
            RefactorArguments.Command.Move move => new RefactorArguments.Command.Move(
                [.. move.Sources.Select(source => FromRoot(source, root))],
                FromRoot(move.Destination, root),
                move.UpdateNamespace),
            RefactorArguments.Command.AdjustNamespaces adjust => new RefactorArguments.Command.AdjustNamespaces(
                [.. adjust.Paths.Select(path => FromRoot(path, root))]),
            RefactorArguments.Command.FixUsings fix => new RefactorArguments.Command.FixUsings(
                [.. fix.Paths.Select(path => FromRoot(path, root))]),
            _ => command.Operation,
        };
        return command with { Operation = operation };
    }

    /// <summary>The symbol target with its file path read from the repository <paramref name="root"/>.</summary>
    /// <param name="target">The parsed target.</param>
    /// <param name="root">The repository the path is relative to.</param>
    /// <returns>The target with an absolute path.</returns>
    private static SymbolTargetSpec ResolveTarget(SymbolTargetSpec target, RepoRoot root) => target switch
    {
        SymbolTargetSpec.AtLocation location => new SymbolTargetSpec.AtLocation(FromRoot(location.Path, root), location.Line, location.Column),
        SymbolTargetSpec.ByFile file => new SymbolTargetSpec.ByFile(FromRoot(file.Path, root)),
        _ => target,
    };

    /// <summary>The batch step with every file path read from the repository <paramref name="root"/>.</summary>
    /// <param name="spec">The parsed step.</param>
    /// <param name="root">The repository the paths are relative to.</param>
    /// <returns>The step with absolute paths.</returns>
    private static RefactorOpSpec ResolveSpec(RefactorOpSpec spec, RepoRoot root) => spec switch
    {
        RefactorOpSpec.Rename rename => new RefactorOpSpec.Rename(
            ResolveTarget(rename.Target, root),
            rename.NewName,
            rename.KeepFileName,
            rename.RenameOverloads,
            rename.RenameInComments),
        RefactorOpSpec.Move move => new RefactorOpSpec.Move(
            [.. move.Sources.Select(source => FromRoot(source, root))],
            FromRoot(move.Destination, root),
            move.UpdateNamespace),
        RefactorOpSpec.AdjustNamespaces adjust => new RefactorOpSpec.AdjustNamespaces(
            [.. adjust.Paths.Select(path => FromRoot(path, root))]),
        RefactorOpSpec.FixUsings fix => new RefactorOpSpec.FixUsings(
            [.. fix.Paths.Select(path => FromRoot(path, root))]),
        _ => spec,
    };

    /// <summary>
    ///     <paramref name="path"/> as an absolute path under <paramref name="root"/>, which is what the tool means by a
    ///     relative path, since the MCP host may start the server in a folder below the root. A path that is empty or
    ///     cannot be made absolute is returned unchanged, so the command refuses it with its own message.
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

    /// <summary>The string value of the argument <paramref name="name"/>, or null when it is absent or not a string.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The string, or null.</returns>
    private static string? StringArgument(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Whether the argument <paramref name="name"/> is the JSON boolean true; any other value, or none, is false.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>True only for the JSON boolean true.</returns>
    private static bool IsTrue(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    ///     The argument's text: a string's value, or the JSON text of a number or other value, which the command then
    ///     refuses when it is not what it takes.
    /// </summary>
    /// <param name="value">The JSON value.</param>
    /// <returns>The text the command reads.</returns>
    private static string RawText(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();

    /// <summary>The result for arguments Fuse cannot read: the message, marked as an error by its Unanswered outcome.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>An unanswered result carrying <paramref name="message"/>.</returns>
    private static OperationResult Refused(string message) => new(Outcome.Unanswered, message);
}
