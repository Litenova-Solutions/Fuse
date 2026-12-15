using System.Text.Json;
using System.Text.Json.Nodes;
using Fuse.Harnesses.Setup;
using Fuse.Paths;
using Fuse.Protocol.Transport;
namespace Fuse.Harnesses.Adapters;

/// <summary>
///     Muse Code. It runs hooks only from plugin bundles, so its registration is the bundle <c>.muse/plugins/fuse</c>, whose
///     manifest <c>.muse-plugin/plugin.json</c> belongs to Fuse and is written whole. Muse loads the bundle once you install
///     it in the project and approve its hooks (<see cref="NextStep"/>). Its payloads and answers follow Claude Code's
///     shape; its edit tools name the file in <c>path</c>, relative to the working directory, and its shell tool, whatever
///     its name on the platform, carries <c>command</c>.
/// </summary>
/// <remarks>
///     A plugin hook runs for every tool of its event, with no matcher, so the post-edit hook runs after every tool and
///     <c>fuse hook</c> answers only when the tool wrote a source, C# or frontend. A subagent runs in a session of its own whose id does
///     not name its parent, so its edits are its own session's. Its <c>SubagentStop</c> event also fires for Muse's
///     internal helpers, so Fuse registers only the main session's <c>Stop</c>.
/// </remarks>
internal sealed class MuseCode : Harness
{
    /// <summary>The bundle's folder, relative to the repository root.</summary>
    internal const string BundleFolder = ".muse/plugins/fuse";

    public override string Name => "muse";

    /// <summary>
    ///     Muse rejects <c>updatedInput</c> without an allow decision, which runs the command without asking the user, so
    ///     only a command that is one plain invocation is rewritten.
    /// </summary>
    public override bool ApprovesRewrittenCommand => true;

    public override bool IsUsedIn(RepoRoot root) => HasAny(root, ".muse");

    /// <summary>Muse's tools that write files; its post-edit hook also runs after every tool that only reads one.</summary>
    public override bool WritesFiles(string? toolName) => toolName is "edit_file" or "write_file" or "apply_patch";

    /// <summary>
    ///     True when <paramref name="toolName"/> is a known read-only or search tool, allowing the pre-root fast path
    ///     to exit 0 immediately without touching git or the engine. The list holds three groups: Muse's own read and
    ///     search tools, the same tools under the spellings sibling harnesses use, and Fuse's six read-only MCP calls
    ///     that write no source file (<c>fuse_check</c>, <c>fuse_inspect</c>, <c>fuse_refactor_preview</c>,
    ///     <c>fuse_status</c>, <c>fuse_judge</c>, and <c>fuse_plan</c>), in direct, MCP-prefixed and plugin-prefixed
    ///     forms. Read-write MCP tools (<c>fuse_refactor_apply</c>, <c>fuse_gate</c>, <c>fuse_swarm</c>, etc.) never
    ///     fast-path.
    /// </summary>
    internal static bool IsReadOnlyTool(string? toolName) => toolName is
        // Muse's read and search tools.
        "read_file" or "view_file" or "view_file_outline" or "view_code_item" or
        "grep_search" or "search" or "find_by_name" or "list_dir" or
        "web_fetch" or "web_search" or
        // The same tools under sibling harnesses' spellings, for the fast path every harness's post-edit hook takes.
        "Read" or "Grep" or "grep" or "Search" or "Glob" or "glob" or
        "LS" or "ls" or "WebFetch" or "WebSearch" or
        // Fuse read-only MCP calls that write no source file, direct, MCP-prefixed and plugin-prefixed.
        "fuse_inspect" or "mcp__fuse__fuse_inspect" or "mcp__plugin_fuse_fuse__fuse_inspect" or
        "fuse_check" or "mcp__fuse__fuse_check" or "mcp__plugin_fuse_fuse__fuse_check" or
        "fuse_refactor_preview" or "mcp__fuse__fuse_refactor_preview" or "mcp__plugin_fuse_fuse__fuse_refactor_preview" or
        "fuse_status" or "mcp__fuse__fuse_status" or "mcp__plugin_fuse_fuse__fuse_status" or
        "fuse_judge" or "mcp__fuse__fuse_judge" or "mcp__plugin_fuse_fuse__fuse_judge" or
        "fuse_plan" or "mcp__fuse__fuse_plan" or "mcp__plugin_fuse_fuse__fuse_plan";

    /// <summary>What to run once after <c>fuse init</c>, so Muse loads the bundle.</summary>
    public override string? NextStep =>
        $"Muse Code loads hooks from an installed plugin: run `muse plugins install {BundleFolder} --scope project` and `muse plugins approve fuse` once, and `muse plugins update fuse` after a later fuse init";

    public override WrittenFile RegisterHooks(RepoRoot root)
    {
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["name"] = "fuse",
            ["displayName"] = "Fuse",
            ["version"] = EngineVersion.Product,
            ["description"] = "Compiler errors your edits introduced, affected tests, compact build output, outlines, references and refactor previews for .NET and TypeScript/Svelte, from fuse.codes.",
            ["compat"] = new JsonObject { ["source"] = "native", ["manifestDir"] = ".muse-plugin" },
            ["capabilities"] = new JsonObject
            {
                ["skills"] = new JsonArray(),
                ["commands"] = new JsonArray(),
                ["hooks"] = new JsonArray(
                    Hook("post-edit", "PostToolUse", HookEvent.PostEdit, 60000, "Checking the edit with Fuse"),
                    Hook("pre-shell", "PreToolUse", HookEvent.PreShell, 10000, null),
                    Hook("stop", "Stop", HookEvent.Stop, LongHookMilliseconds, "Checking every change with Fuse")),
                // The same `fuse mcp` server .vscode/mcp.json registers, in the bundle's own entry shape.
                ["mcpServers"] = new JsonArray(
                    new JsonObject { ["id"] = "fuse", ["transport"] = "stdio", ["command"] = new JsonArray("fuse", "mcp") }),
                ["reminders"] = new JsonArray(),
            },
        };
        var path = Path.Combine(root.Path, BundleFolder, ".muse-plugin", "plugin.json");
        return SettingsFile.Write(root, path, manifest);
    }

    /// <summary>The bundle belongs to Fuse, so its folder is deleted whole; Muse keeps its installed copy until it is removed there (<see cref="RemovalStep"/>).</summary>
    public override WrittenFile? RemoveHooks(RepoRoot root) => SettingsFile.DeleteFolder(root, Path.Combine(root.Path, BundleFolder));

    /// <summary>What to run once after <c>fuse uninit</c>, so Muse drops the copy of the bundle it installed.</summary>
    public override string? RemovalStep => "Muse Code keeps the plugin it installed: run `muse plugins remove fuse` once";

    private JsonObject Hook(string id, string museEvent, string hookEvent, int timeoutMs, string? status)
    {
        var hook = new JsonObject
        {
            ["id"] = id,
            ["event"] = museEvent,
            ["command"] = new JsonArray("fuse", "hook", Name, hookEvent),
            ["timeoutMs"] = timeoutMs,
        };
        if (status is not null)
            hook["statusMessage"] = status;
        return hook;
    }

    /// <summary>
    ///     Muse honours <c>updatedInput</c> only together with an allow decision, so this answer approves
    ///     <paramref name="command"/>; <see cref="ApprovesRewrittenCommand"/> keeps it to a command Fuse rewrote whole. The
    ///     tool's other fields, such as its working directory, are carried over.
    /// </summary>
    public override HookAnswer ReplaceShellCommand(JsonElement? toolInput, string command)
    {
        JsonObject input;
        if (toolInput is { } element)
        {
            var parsed = JsonNode.Parse(element.GetRawText()) ?? throw new InvalidOperationException("the tool input is not JSON");
            input = parsed.AsObject();
        }
        else
        {
            input = [];
        }

        input["command"] = command;
        return HookAnswer.Json(new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["permissionDecision"] = "allow",
                ["updatedInput"] = input,
            },
        });
    }

    /// <summary>
    ///     Muse shows the model a post-tool <c>reason</c> given with <c>decision: block</c> and goes on with the turn; it does
    ///     not show <c>additionalContext</c> from this event.
    /// </summary>
    public override HookAnswer ReportAfterEdit(string report) =>
        HookAnswer.Json(new JsonObject { ["decision"] = "block", ["reason"] = report });
}
