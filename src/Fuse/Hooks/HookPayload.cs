using System.Text.Json;
using System.Text.RegularExpressions;
namespace Fuse.Hooks;

/// <summary>The fields Fuse needs from a harness's hook input, read leniently because each harness names them differently.</summary>
internal sealed partial class HookPayload
{
    private readonly JsonElement _root;

    private HookPayload(JsonElement root) => _root = root;

    /// <summary>Reads a harness's hook input. Empty input reads as an empty object.</summary>
    /// <exception cref="JsonException">
    ///     The input is not JSON, or is JSON whose root is not an object. Every field is read from an object, so any other
    ///     root is refused here, where <c>fuse hook</c> logs it and exits 0.
    /// </exception>
    public static HookPayload Parse(string json)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException($"a hook payload is a JSON object, not {document.RootElement.ValueKind.ToString().ToLowerInvariant()}");
        return new HookPayload(document.RootElement.Clone());
    }

    /// <summary>The working directory the harness reports, or the process's own.</summary>
    /// <remarks>An empty or blank value counts as absent, so a harness that sends <c>"cwd": ""</c> falls back too.</remarks>
    public string Cwd => NonBlank(StringProperty("cwd")) ?? NonBlank(StringProperty("workspace_roots", 0)) ?? Environment.CurrentDirectory;

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    ///     The session the hook runs in, as the harness identifies it, or null when the payload carries none. A subagent
    ///     the harness identifies on its own is a session of its own: its id is the parent's session id and the subagent's
    ///     id joined by a slash.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The harnesses name the field differently: <c>conversation_id</c> (Cursor, which gives a subagent a
    ///         conversation of its own), <c>session_id</c> (Claude Code, Codex, Gemini CLI, GitHub Copilot CLI's PascalCase
    ///         events, and the payload the OpenCode plugin sends, which is OpenCode's <c>sessionID</c>) and
    ///         <c>sessionId</c> (GitHub Copilot CLI's camelCase events). Claude Code and Codex add <c>agent_id</c> inside a
    ///         subagent and keep the parent's <c>session_id</c>. An OpenCode subagent runs in a child session with its own id.
    ///     </para>
    ///     <para>
    ///         Gemini CLI and GitHub Copilot CLI send no field that tells a subagent from its parent, so their subagents
    ///         share the parent's session. A blank value, or one that is not a string, counts as absent.
    ///     </para>
    /// </remarks>
    public string? Session
    {
        get
        {
            var session = NonBlank(StringProperty("conversation_id")) ?? NonBlank(StringProperty("session_id")) ?? NonBlank(StringProperty("sessionId"));
            if (session is null)
                return null;
            return NonBlank(StringProperty("agent_id")) is { } agent ? $"{session}/{agent}" : session;
        }
    }

    /// <summary>True when Cursor runs a hook it loaded from Claude Code's settings.</summary>
    public bool FromCursor => _root.TryGetProperty("cursor_version", out _);

    /// <summary>True when the harness is already continuing because of an earlier Stop hook block.</summary>
    /// <remarks>Muse Code sends <c>stop_hook_active</c> as the string <c>"true"</c> or <c>"false"</c>.</remarks>
    public bool StopHookActive =>
        (_root.TryGetProperty("stop_hook_active", out var active)
         && (active.ValueKind == JsonValueKind.True || (active.ValueKind == JsonValueKind.String && active.GetString() == "true")))
        || (_root.TryGetProperty("loop_count", out var loops) && loops.ValueKind == JsonValueKind.Number && (!loops.TryGetDouble(out var count) || count > 0));

    /// <summary>The tool input object (<c>tool_input</c>, or Copilot's <c>toolArgs</c>, which may be a JSON string).</summary>
    public JsonElement? ToolInput
    {
        get
        {
            foreach (var name in new[] { "tool_input", "toolArgs", "toolInput" })
            {
                if (!_root.TryGetProperty(name, out var value))
                    continue;
                if (value.ValueKind == JsonValueKind.Object)
                    return value;
                if (value.ValueKind == JsonValueKind.String)
                {
                    // A null or blank string, or text that parses to no object, carries no tool input; the next
                    // spelling the harness may have used is tried instead of failing the whole payload.
                    if (string.IsNullOrWhiteSpace(value.GetString()))
                        continue;
                    try
                    {
                        using var parsed = JsonDocument.Parse(value.GetString()!);
                        if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                            return parsed.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return null;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>The name of the tool the event is about (<c>tool_name</c>, or <c>toolName</c>), or null.</summary>
    public string? ToolName => NonBlank(StringProperty("tool_name")) ?? NonBlank(StringProperty("toolName"));

    /// <summary>The shell command of a Bash-like tool call.</summary>
    public string? Command =>
        ToolInput is { } input && input.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { } command
            ? command
            : StringProperty("command");

    /// <summary>
    ///     Absolute paths of the files an edit tool wrote, including files named in a Codex or OpenCode <c>apply_patch</c>
    ///     patch. A path named twice in the same spelling is listed once; the hook finds the repository before it can
    ///     tell two spellings of one file apart.
    /// </summary>
    public IReadOnlyList<string> EditedFiles()
    {
        var paths = new List<string>();
        if (ToolInput is { } input)
        {
            foreach (var name in new[] { "file_path", "filePath", "path", "notebook_path" })
            {
                // A null JSON string names no file; it is skipped, never thrown on, so one malformed field does not
                // lose the files the other fields name.
                if (input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
                {
                    paths.Add(text);
                }
            }

            // A patch arrives in a field each harness names differently (command, patchText, input), so every string field
            // is read; only patch headers match. A field holding JSON null is not a string and is skipped.
            foreach (var property in input.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text)
                    paths.AddRange(PatchFiles(text));
            }
        }

        if (StringProperty("file_path") is { } topLevel && !string.IsNullOrWhiteSpace(topLevel))
            paths.Add(topLevel);
        var cwd = Cwd;
        return paths.Select(p => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(cwd, p))).Distinct().ToList();
    }

    /// <summary>Files an apply_patch patch adds, updates, deletes or moves to.</summary>
    internal static IEnumerable<string> PatchFiles(string patch) =>
        PatchHeader().Matches(patch).Select(m => m.Groups["path"].Value.Trim());

    private string? StringProperty(string name, int index = -1)
    {
        if (!_root.TryGetProperty(name, out var value))
            return null;
        if (index >= 0)
            return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > index && value[index].ValueKind == JsonValueKind.String ? value[index].GetString() : null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    [GeneratedRegex(@"^\*\*\* (?:Add File|Update File|Delete File|Move to): (?<path>.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PatchHeader();
}
