using System.Text.Json;
using Fuse.Operations.Session;
namespace Fuse.Mcp;

/// <summary>
///     Strict argument validation for every MCP tool call: a key the tool does not take, or a value of the wrong JSON
///     type, is refused with the message that names it, before anything is sent to the engine. A null value reads as
///     an absent argument, as every handler reads it. Which arguments are required, and which counts are in range,
///     stays with each handler, whose refusals name the values it cannot read.
/// </summary>
internal static class McpSchemaValidator
{
    /// <summary>The JSON type an argument takes.</summary>
    private enum ArgKind
    {
        /// <summary>A JSON string.</summary>
        String,

        /// <summary>A JSON integer that fits in 32 bits.</summary>
        Integer,

        /// <summary>A JSON integer of any 64-bit size.</summary>
        Long,

        /// <summary>The JSON boolean true or false.</summary>
        Boolean,

        /// <summary>An array whose every element is a string.</summary>
        StringArray,

        /// <summary>Any array; the elements are checked by the handler that reads them.</summary>
        Array,
    }

    /// <summary>One argument a tool takes: its JSON type and the refusal a value of another type is answered with.</summary>
    /// <param name="Name">The argument name as the tool schema names it.</param>
    /// <param name="Kind">The JSON type the argument takes.</param>
    /// <param name="Refusal">The line a value of another type is refused with.</param>
    private sealed record ArgSpec(string Name, ArgKind Kind, string Refusal);

    /// <summary>The repository root argument every tool takes, constrained by the server before dispatch.</summary>
    private static readonly ArgSpec RootArg = new("root", ArgKind.String, "fuse: root takes a repository path");

    /// <summary>The session argument the session-aware tools take, instead of the server environment's session.</summary>
    private static readonly ArgSpec SessionArg = new("session", ArgKind.String, "fuse: session takes a session name");

    /// <summary>Every tool's arguments, in the order their refusals name them.</summary>
    private static readonly Dictionary<string, ArgSpec[]> Specs = BuildSpecs();

    /// <summary>
    ///     The refusal for <paramref name="arguments"/> under <paramref name="toolName"/>'s schema, or null when the
    ///     call names only the arguments the tool takes and each one holds a value of the type it takes. An unknown
    ///     argument is named first, in alphabetical order; the remaining arguments are checked in schema order.
    /// </summary>
    /// <param name="toolName">The tool the call named.</param>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <returns>The refusal line, or null when the call holds.</returns>
    internal static string? Validate(string toolName, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Specs.TryGetValue(toolName, out var spec))
            return $"fuse: unknown tool {toolName}";
        var known = new HashSet<string>(spec.Select(arg => arg.Name), StringComparer.Ordinal);
        foreach (var key in arguments.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (!known.Contains(key))
                return $"fuse: unknown argument \"{key}\" for {toolName}; the arguments are {string.Join(", ", spec.Select(arg => arg.Name))}";
        }

        foreach (var arg in spec)
        {
            if (!arguments.TryGetValue(arg.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                continue;
            if (!Holds(arg, value))
                return arg.Refusal;
        }

        return null;
    }

    /// <summary>
    ///     The session <paramref name="arguments"/> names, or null when it names none. The caller has validated the
    ///     call, so a present session is a name a session can be recorded under.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <returns>The named session, or null.</returns>
    internal static string? SessionValue(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return arguments.TryGetValue("session", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    /// <summary>Whether <paramref name="value"/> holds the JSON type <paramref name="arg"/> takes.</summary>
    /// <param name="arg">The argument.</param>
    /// <param name="value">The value the call gave it.</param>
    /// <returns>True when the value holds.</returns>
    private static bool Holds(ArgSpec arg, JsonElement value) => arg.Kind switch
    {
        ArgKind.String => value.ValueKind == JsonValueKind.String
            && (arg.Name != "session" || SessionOperation.SessionFromValue(value.GetString()) is not null),
        ArgKind.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
        ArgKind.Long => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        ArgKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        ArgKind.StringArray => value.ValueKind == JsonValueKind.Array
            && value.EnumerateArray().All(element => element.ValueKind == JsonValueKind.String),
        ArgKind.Array => value.ValueKind == JsonValueKind.Array,
        _ => false,
    };

    /// <summary>The string argument <paramref name="name"/> with its refusal line.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="refusal">The line a value of another type is refused with.</param>
    /// <returns>The spec.</returns>
    private static ArgSpec Str(string name, string refusal) => new(name, ArgKind.String, refusal);

    /// <summary>The integer argument <paramref name="name"/>, refused as the count it is not.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>The spec.</returns>
    private static ArgSpec Count(string name) => new(name, ArgKind.Integer, $"fuse: {name} takes an integer count");

    /// <summary>The boolean argument <paramref name="name"/>.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>The spec.</returns>
    private static ArgSpec Flag(string name) => new(name, ArgKind.Boolean, $"fuse: {name} takes true or false");

    /// <summary>The string-array argument <paramref name="name"/> with its refusal line.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="refusal">The line a value of another type is refused with.</param>
    /// <returns>The spec.</returns>
    private static ArgSpec StrList(string name, string refusal) => new(name, ArgKind.StringArray, refusal);

    /// <summary>Every tool's argument specs.</summary>
    /// <returns>The specs keyed by tool name.</returns>
    private static Dictionary<string, ArgSpec[]> BuildSpecs()
    {
        var mode = Str("mode", "fuse: mode takes a string");
        var paths = StrList("paths", "fuse: paths takes an array of files, directories, or glob patterns");
        var json = Flag("json");
        var refactorArgs = new[]
        {
            Str("operation", "fuse: operation takes a string"),
            Flag("diff"),
            Str("at", "fuse: at takes a symbol location as path:line:col"),
            Str("symbol", "fuse: symbol takes a qualified type or member name"),
            Str("file", "fuse: file takes a file path"),
            Str("to", "fuse: to takes a new name or destination path"),
            paths,
            Flag("keep_file_name"),
            Flag("overloads"),
            Flag("in_comments"),
            Flag("no_namespace"),
            new ArgSpec("operations", ArgKind.Array, "fuse: operations takes an array of rename, move, adjust_namespaces and fix_usings steps"),
            SessionArg,
            RootArg,
        };
        return new Dictionary<string, ArgSpec[]>(StringComparer.Ordinal)
        {
            ["fuse_check"] =
            [
                new ArgSpec("files", ArgKind.Array, "fuse: files takes an array of file paths"),
                new("max_errors", ArgKind.Integer, "fuse: max_errors takes a count of 1 to 100000"),
                RootArg,
                SessionArg,
            ],
            ["fuse_inspect"] =
            [
                mode,
                paths,
                Str("query", "fuse: query takes a symbol substring or wildcard"),
                Str("derived", "fuse: derived takes a base type or interface name"),
                Str("project", "fuse: project takes a project name or .csproj path"),
                Flag("types_only"),
                Flag("all"),
                StrList("assets", "fuse: assets takes an array of asset kinds such as ts, svelte, frontend, yaml, markdown, or sql"),
                Count("max_results"),
                Str("at", "fuse: at takes a symbol location as path:line:col"),
                Str("symbol", "fuse: symbol takes a qualified type or member name"),
                Flag("implementations"),
                Flag("callers"),
                Count("depth"),
                Str("kind", "fuse: kind takes a reference kind such as call, read, write, type, base, attribute, using, or cref"),
                Count("max_refs"),
                Str("from", "fuse: from takes a starting symbol name"),
                Str("to", "fuse: to takes a destination symbol name"),
                Count("max_depth"),
                Count("max_paths"),
                StrList("kinds", "fuse: kinds takes an array of edge kinds such as call, implementation, override, type, read, write, or attribute"),
                Count("budget"),
                Count("workers"),
                RootArg,
            ],
            ["fuse_refactor_preview"] = refactorArgs,
            ["fuse_refactor_apply"] = refactorArgs,
            ["fuse_status"] = [json, RootArg],
            ["fuse_judge"] =
            [
                mode,
                StrList("targets", "fuse: targets takes an array of patch files or worktree directories"),
                Flag("bisect"),
                Flag("test"),
                json,
                RootArg,
            ],
            ["fuse_plan"] =
            [
                mode,
                Str("plan_id", "fuse: plan_id takes a plan id"),
                StrList("scopes", "fuse: scopes takes an array of path scopes"),
                Count("workers"),
                Str("rework_slice_id", "fuse: rework_slice_id takes a slice id"),
                RootArg,
            ],
            ["fuse_test"] = [Flag("all"), Flag("failed"), RootArg, SessionArg],
            ["fuse_build"] =
            [
                Str("target", "fuse: target takes a project or solution path"),
                RootArg,
            ],
            ["fuse_session"] =
            [
                mode,
                Str("name", "fuse: name takes a session name"),
                StrList("paths", "fuse: paths takes an array of path patterns"),
                Count("pid"),
                Str("from_file", "fuse: from_file takes a session file path"),
                json,
                StrList("freeze", "fuse: freeze takes an array of path patterns"),
                Flag("unfreeze"),
                RootArg,
            ],
            ["fuse_gate"] =
            [
                SessionArg,
                Flag("brief"),
                Flag("autofix"),
                Flag("test"),
                Count("max_failures"),
                json,
                RootArg,
            ],
            ["fuse_swarm"] =
            [
                mode,
                Str("plan_id", "fuse: plan_id takes a plan id"),
                Str("slice_id", "fuse: slice_id takes a slice id"),
                Str("reason", "fuse: reason takes a reason line"),
                Count("wave"),
                Count("budget"),
                Flag("apply"),
                json,
                RootArg,
            ],
        };
    }
}
