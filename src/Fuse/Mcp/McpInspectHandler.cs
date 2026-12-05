using System.Diagnostics;
using System.Text.Json;
using Fuse.Operations;
using Fuse.Operations.Navigation;
using Fuse.Paths;
namespace Fuse.Mcp;

/// <summary>
///     <c>fuse_inspect</c>: the MCP tool that answers <c>fuse outline</c> or <c>fuse refs</c> from one call, chosen by
///     its <c>mode</c>. It reads the tool's JSON arguments as the command line reads its tokens, so the text and the
///     refusals are the command's.
/// </summary>
internal static class McpInspectHandler
{
    /// <summary>The <c>mode</c> that outlines files, directories, and glob patterns.</summary>
    private const string OutlineMode = "outline";

    /// <summary>The <c>mode</c> that finds a symbol's definitions, implementations, and references.</summary>
    private const string RefsMode = "refs";

    /// <summary>Answers one <c>fuse_inspect</c> call for the repository at <paramref name="root"/>.</summary>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <param name="root">The repository the call reads.</param>
    /// <param name="cancellationToken">Cancels the outline or the lookup.</param>
    /// <returns>The command's own text and outcome, or the refusal that names the arguments it cannot read.</returns>
    internal static async Task<OperationResult> CallAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(root);
        var mode = StringArgument(arguments, "mode")?.Trim();
        return mode switch
        {
            OutlineMode => await OutlineAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            RefsMode => await RefsAsync(arguments, root, cancellationToken).ConfigureAwait(false),
            null => Refused("fuse: mode takes \"outline\" or \"refs\"; give one to choose what fuse_inspect reads"),
            _ => Refused($"fuse: mode takes \"outline\" or \"refs\", not \"{mode}\""),
        };
    }

    /// <summary>
    ///     Maps an outline call to <c>fuse outline</c>: the paths, the project filter, and types-only become the
    ///     command's arguments, and each path is read from the repository root, as the command reads a relative one.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository the paths are read from.</param>
    /// <param name="cancellationToken">Cancels the outline.</param>
    /// <returns>The outline text, or the refusal the command would print.</returns>
    private static async Task<OperationResult> OutlineAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        if (arguments.TryGetValue("project", out var project) && project.ValueKind != JsonValueKind.Null)
        {
            if (project.ValueKind != JsonValueKind.String)
                return Refused("fuse: project takes a project name or .csproj path");
            tokens.Add("--project");
            tokens.Add(project.GetString() ?? "");
        }

        if (IsTrue(arguments, "types_only"))
            tokens.Add("--types");
        // Everything after -- is a path, even a token that looks like an option.
        tokens.Add("--");
        if (arguments.TryGetValue("paths", out var paths) && paths.ValueKind != JsonValueKind.Null)
        {
            if (paths.ValueKind != JsonValueKind.Array)
                return Refused("fuse: paths takes an array of files, directories, or glob patterns");
            foreach (var path in paths.EnumerateArray())
                tokens.Add(path.ValueKind == JsonValueKind.String ? FromRoot(path.GetString() ?? "", root) : "");
        }

        return OutlineArguments.Parse([.. tokens]) switch
        {
            ParseResult<OutlineArguments>.Parsed outline => await OutlineOperation.RunAsync(root, outline.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<OutlineArguments>.Refused refused => Refused(refused.Message),
            _ => throw new UnreachableException("an outline parse result is parsed or refused"),
        };
    }

    /// <summary>
    ///     Maps a refs call to <c>fuse refs</c>: the location or symbol, the implementation flag, and the reference cap
    ///     become the command's arguments.
    /// </summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The references text, or the refusal the command would print.</returns>
    private static async Task<OperationResult> RefsAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        if (arguments.TryGetValue("at", out var at) && at.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--at");
            tokens.Add(RawText(at));
        }

        if (arguments.TryGetValue("symbol", out var symbol) && symbol.ValueKind != JsonValueKind.Null)
        {
            if (symbol.ValueKind != JsonValueKind.String)
                return Refused("fuse: symbol takes a qualified type or member name");
            tokens.Add("--symbol");
            tokens.Add(symbol.GetString() ?? "");
        }

        if (IsTrue(arguments, "implementations"))
            tokens.Add("--implementations");
        if (arguments.TryGetValue("max_refs", out var maxRefs) && maxRefs.ValueKind != JsonValueKind.Null)
        {
            tokens.Add("--max");
            tokens.Add(RawText(maxRefs));
        }

        return RefsArguments.Parse([.. tokens]) switch
        {
            ParseResult<RefsArguments>.Parsed refs => await RefsOperation.RunAsync(root, refs.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<RefsArguments>.Refused refused => Refused(refused.Message),
            _ => throw new UnreachableException("a refs parse result is parsed or refused"),
        };
    }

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
