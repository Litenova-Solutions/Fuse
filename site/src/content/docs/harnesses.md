---
title: Connect Your Agent
pageTitle: Connect Claude Code, Cursor, Codex, OpenCode, Muse Code and MCP Hosts to Fuse
description: How fuse init detects and wires Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, Muse Code, and MCP hosts, what each hook answers, and how sessions work.
section: Start
intro: One command, fuse init, detects the agent harnesses in your repository and registers Fuse's hooks or MCP configuration for each one. This page documents what fuse init writes, how each harness handles rewrites and subagents, and how to connect MCP hosts directly.
audienceFor: developers setting up Fuse for one or more AI coding harnesses or MCP hosts.
audienceAfter: you know which files fuse init writes, why four harnesses rewrite only single plain dotnet commands, how to register MCP hosts, and when to pass --instructions.
dateModified: "2026-12-28"
keyPoints:
  - fuse init detects harnesses from folders and config files in the repository root and defaults to Claude Code when none exist.
  - "Three hooks drive agents automatically: post-edit (introduced errors), pre-shell (rewrites dotnet build and dotnet test), and stop (final introduced-error gate)."
  - Cursor, Codex, GitHub Copilot CLI, and Muse Code only accept rewritten shell commands paired with an allow decision, so Fuse rewrites only a single plain dotnet build or dotnet test command there.
  - "VS Code agent mode and other MCP hosts run fuse mcp (12 tools: 6 read-only, 6 mutating)."
---

## How Hooks Connect an Agent

Every harness runs `fuse hook <harness> <event>` on three lifecycle events:

| Event | Trigger | Action |
| --- | --- | --- |
| `post-edit` | After an agent writes or edits a file | Checks the edited C#, TypeScript, or Svelte files against `HEAD` and reports only introduced errors. Prints nothing when clean. |
| `pre-shell` | Before an agent runs a shell command | Rewrites `dotnet build` and `dotnet test` to `fuse build` and `fuse test`, printing a short routing notice on stderr. |
| `stop` | When an agent finishes a turn | Checks every uncommitted change in the session's scope and sends the agent back at most once if introduced errors remain. |

Hooks never break an agent session: every internal failure, timeout, or busy answer exits `0` silently and logs to `hook.log` in Fuse's local state directory. Only introduced errors and missing restores (`RestoreNeeded`) reach the agent.

## What `fuse init` Detects and Writes

| Harness | Detected By | File Written | Events / Mode |
| --- | --- | --- | --- |
| Claude Code | `.claude/`, `CLAUDE.md`, or fallback when no other harness or `.vscode/` exists | `.claude/settings.json` | `post-edit` (`asyncRewake`), `pre-shell`, `stop`, `SubagentStop` |
| Cursor | `.cursor/` | `.cursor/hooks.json` | `post-edit`, `pre-shell`, `stop` |
| Gemini CLI | `.gemini/` or `GEMINI.md` | `.gemini/settings.json` | `post-edit`, `pre-shell`, `stop` |
| Codex | `.codex/` | `.codex/hooks.json` | `post-edit`, `pre-shell`, `stop` |
| GitHub Copilot CLI | `.github/copilot-instructions.md` or `.github/hooks/` | `.github/hooks/fuse.json` | `post-edit`, `pre-shell`, `stop` |
| OpenCode | `.opencode/`, `opencode.json`, or `opencode.jsonc` | `.opencode/plugins/fuse.js` | `post-edit`, `pre-shell`, `stop` |
| Muse Code | `.muse/` | `.muse/plugins/fuse/.muse-plugin/plugin.json` | `post-edit`, `pre-shell`, `stop` (install and approve once) |
| VS Code agent mode | `.vscode/` | `.vscode/mcp.json` | MCP server (`fuse mcp`, no hooks) |

`fuse init` also adds `.fuse/` to the repository root `.gitignore`. Re-running `fuse init` replaces only Fuse's own entries and leaves your other settings untouched. Run `fuse uninit` to remove everything `fuse init` wrote and delete the repository's local engine state.

Pass `--instructions` to write a concise Fuse command section between `<!-- fuse:begin -->` and `<!-- fuse:end -->` in `AGENTS.md` (and `CLAUDE.md` / `GEMINI.md` when present):

```bash
fuse init --instructions
```

## Shell Rewrite Safety Rule

> **Four harnesses rewrite fewer shell commands.** Cursor, Codex, GitHub Copilot CLI, and Muse Code apply a rewritten command only when paired with an automatic allow decision. Fuse never auto-approves a command it did not rewrite whole, so in those four harnesses `pre-shell` rewrites only a single plain `dotnet build` or `dotnet test` invocation with plain arguments (no `&&`, pipes, redirects, quotes, `$`, or subshells). Any compound command passes through unchanged to the harness's normal permission prompt.

In Claude Code, Gemini CLI, and OpenCode, `pre-shell` updates the command without bypassing permission prompts, so compound shell segments starting with `dotnet build` or `dotnet test` are rewritten as well.

## Per-Harness Notes

### Claude Code

- `post-edit` runs asynchronously (`asyncRewake: true`, 300 s timeout), so the agent continues working while cold projects load and wakes with stderr exit `2` only if introduced errors appear.
- `SubagentStop` is registered alongside `Stop`, holding subagents to their own errors before handing edits back to the parent session.
- If `permissions.allow` already permits `Bash(dotnet:*)`, `Bash(dotnet build...)`, or `Bash(dotnet test...)`, `fuse init` adds matching read-only and build/test permissions (`fuse build`, `fuse test`, `fuse outline`, `fuse refs`, `fuse find`, `fuse path`), never adding write permissions for `fuse refactor --apply`.

### Cursor

- Runs `post-edit` inline (50 s client wait, skips if engine is still cold-loading so editing never stalls; `stop` catches anything skipped).
- Cursor also evaluates `.claude/settings.json`; Fuse detects Cursor payloads in Claude hooks and stays quiet so `.cursor/hooks.json` answers once.

### Gemini CLI

- Timeouts are in milliseconds (`60000` for `AfterTool`, `10000` for `BeforeTool`, `300000` for `AfterAgent`).
- Gemini CLI sends the parent's session ID for subagents, so parent and subagents share one session.

### Codex

- `post-edit` parses edited paths from `apply_patch` payloads.
- `pre-shell` rewrites only single plain `dotnet build` or `dotnet test` commands under the safety rule above.

### GitHub Copilot CLI

- Writes `.github/hooks/fuse.json` covering `post-edit`, `pre-shell` (single plain commands), and `stop`.

### OpenCode

- Writes `.opencode/plugins/fuse.js`, which hooks tool execution and session idle/stop events and routes `dotnet build` / `dotnet test` cleanly.

### Muse Code

- Muse Code loads hooks only from an installed and approved project plugin. After `fuse init`, run once:

```bash
muse plugins install .muse/plugins/fuse --scope project
muse plugins approve fuse
```

After updating Fuse and re-running `fuse init`, run `muse plugins update fuse`.

## MCP Server (`fuse mcp`)

For VS Code agent mode and any other MCP host without hooks, `fuse mcp` exposes **12 stdio tools** strictly partitioned by side effect so hosts can auto-approve read-only calls while gating writes:

- **6 read-only tools:** `fuse_check`, `fuse_inspect` (`find`, `outline`, `refs`, `path`, `graph`, `impact`, `brief`, `partition`), `fuse_refactor_preview`, `fuse_status`, `fuse_judge`, `fuse_plan`.
- **6 mutating tools:** `fuse_test`, `fuse_build`, `fuse_refactor_apply`, `fuse_session`, `fuse_gate`, `fuse_swarm`.

Example `.vscode/mcp.json` (written automatically when `.vscode/` exists):

```json
{
  "servers": {
    "fuse": {
      "type": "stdio",
      "command": "fuse",
      "args": ["mcp"]
    }
  }
}
```

Every MCP tool accepts optional `root` and `session` fields and rejects unknown arguments.

## Sessions in One Working Tree

When multiple agents or subagents share one working tree, each hook payload supplies its session identifier. External tools without hooks can pass `FUSE_SESSION=<name>` or register path ownership with `fuse session begin`. See [Parallel Agents and Swarms](/docs/swarms) for per-harness subagent attribution and wave orchestration.
