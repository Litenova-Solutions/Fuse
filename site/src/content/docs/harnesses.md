---
title: Connect Your Agent
pageTitle: Connect Claude Code, Cursor, Codex, OpenCode, Muse Code, and MCP Hosts to Fuse
description: "How fuse init wires Claude Code, Cursor, Codex, Gemini CLI, Copilot CLI, OpenCode, Muse Code, and MCP hosts, plus hook behavior and sessions."
section: Start
intro: Run fuse init to detect the agent harnesses in your repository and register Fuse hooks or MCP settings for each one. This page lists the files fuse init writes, the shell rewrite safety rule, and how to connect MCP hosts.
audienceFor: developers setting up Fuse for AI coding harnesses or MCP hosts.
audienceAfter: you know which files fuse init writes, which commands pre-shell rewrites, how to register MCP hosts, and when to pass --instructions.
dateModified: "2026-12-28"
keyPoints:
  - fuse init detects harnesses from repository files and defaults to Claude Code when none exist.
  - "Three hooks run automatically: post-edit, pre-shell, and stop."
  - Cursor, Codex, GitHub Copilot CLI, and Muse Code rewrite only a single plain command because they auto-approve rewritten input.
  - "VS Code agent mode and other MCP hosts run fuse mcp (12 tools: 6 read-only, 6 mutating)."
---

## How Hooks Work

Each harness invokes `fuse hook <harness> <event>` on three lifecycle events:

| Event | Trigger | Action |
| --- | --- | --- |
| `post-edit` | After an edit or write tool runs | Checks edited C#, TypeScript, and Svelte files against `HEAD` and reports only introduced errors. |
| `pre-shell` | Before a shell command runs | Rewrites `dotnet build`, `dotnet test`, `svelte-check`, `tsc --noEmit`, and `vitest run` to `fuse` equivalents. |
| `stop` | When an agent finishes a turn | Checks uncommitted changes in the session scope and sends the agent back at most once if introduced errors remain. |

Internal failures, timeouts, and busy answers exit `0` with no output and log to `hook.log` in Fuse's local state directory. Only introduced errors and missing restores (`RestoreNeeded`) reach the agent.

## What `fuse init` Detects and Writes

| Harness | Detected By | File Written | Events or Mode |
| --- | --- | --- | --- |
| Claude Code | `.claude/`, `CLAUDE.md`, or fallback | `.claude/settings.json` | `post-edit` (`asyncRewake`), `pre-shell`, `stop`, `SubagentStop` |
| Cursor | `.cursor/` | `.cursor/hooks.json` | `post-edit`, `pre-shell`, `stop` |
| Gemini CLI | `.gemini/` or `GEMINI.md` | `.gemini/settings.json` | `post-edit`, `pre-shell`, `stop` |
| Codex | `.codex/` | `.codex/hooks.json` | `post-edit`, `pre-shell`, `stop` |
| GitHub Copilot CLI | `.github/copilot-instructions.md` or `.github/hooks/` | `.github/hooks/fuse.json` | `post-edit`, `pre-shell`, `stop` |
| OpenCode | `.opencode/`, `opencode.json`, or `opencode.jsonc` | `.opencode/plugins/fuse.js` | `post-edit`, `pre-shell`, `stop` |
| Muse Code | `.muse/` | `.muse/plugins/fuse/.muse-plugin/plugin.json` | `post-edit`, `pre-shell`, `stop`, and `fuse mcp` |
| VS Code agent mode | `.vscode/` | `.vscode/mcp.json` | MCP server (`fuse mcp`, no hooks) |

`fuse init` also adds `.fuse/` to your root `.gitignore`. Re-running `fuse init` updates only Fuse entries and keeps your other settings. Run `fuse uninit` to remove everything `fuse init` wrote and delete local engine state.

Pass `--instructions` to write a command summary between `<!-- fuse:begin -->` and `<!-- fuse:end -->` in `AGENTS.md`, plus `CLAUDE.md` (when it does not import `@AGENTS.md`) and `GEMINI.md` when present:

```bash
fuse init --instructions
```

## Shell Rewrite Safety Rule

> [!IMPORTANT]
> Cursor, Codex, GitHub Copilot CLI, and Muse Code apply a rewritten command only with an `allow` decision. Fuse never auto-approves a command it did not rewrite whole. In those four harnesses, `pre-shell` rewrites only a single plain invocation with no `&&`, pipes, redirects, quotes, `$`, or subshells. Compound commands pass through unchanged.

In Claude Code, Gemini CLI, and OpenCode, `pre-shell` updates commands without bypassing permission prompts, so compound shell segments are rewritten too.

`pre-shell` rewrites these invocations when arguments are plain paths or patterns:

- `dotnet build` and `dotnet test` (including `dotnet.exe`) become `fuse build --from-rewrite` and `fuse test --from-rewrite`.
- `svelte-check` and `tsc --noEmit` become `fuse check`.
- `vitest run` becomes `fuse test --from-rewrite`.
- Package-manager prefixes (`npx`, `bunx`, `npm exec`, `pnpm exec`, `pnpm dlx`, `pnpm`, `yarn`) are recognized for frontend tools.
- `fuse test` rewrites include `--session <id>` when the session ID contains only `[A-Za-z0-9_\-.:/]` (up to 256 characters).

## Harness Details

| Harness | Key Behavior |
| --- | --- |
| Claude Code | Runs `post-edit` in the background (`asyncRewake: true`, 300 s timeout) and wakes with exit `2` on stderr if errors appear. Registers `SubagentStop`. Copies matching `Bash(dotnet...)` allow rules to `fuse build`, `fuse test`, `outline`, `refs`, `check`, `gate`, `brief`, `partition`, `plan`, and `status` (never `fuse refactor --apply`). |
| Cursor | Runs `post-edit` inline (`Write\|StrReplace` matcher, 60 s timeout with a 50 s client wait). Skips if the engine is still cold-loading; `stop` checks skipped files. Suppresses Claude Code hooks when Cursor evaluates `.claude/settings.json`. |
| Gemini CLI | Uses millisecond timeouts (`60000` for `AfterTool`, `10000` for `BeforeTool`, `300000` for `AfterAgent`). Shares one session ID across parent and subagents. |
| Codex | Parses edited paths from `apply_patch` payloads in `post-edit`. Applies the single-command rewrite rule. |
| GitHub Copilot CLI | Writes `.github/hooks/fuse.json` with identical bash and PowerShell commands. Applies the single-command rewrite rule. |
| OpenCode | Installs `.opencode/plugins/fuse.js`, which forwards tool and idle/stop events to `fuse hook opencode`. |
| Muse Code | Bundles hooks and the `fuse mcp` server inside `.muse/plugins/fuse`. Requires one-time install and approval (see below). |

### Muse Code Plugin Setup

Run these commands once after `fuse init`:

```bash
muse plugins install .muse/plugins/fuse --scope project
muse plugins approve fuse
```

After updating Fuse and re-running `fuse init`, run `muse plugins update fuse`. After `fuse uninit`, run `muse plugins remove fuse`.

## MCP Server (`fuse mcp`)

For VS Code agent mode and other hosts without hooks, `fuse mcp` exposes 12 stdio tools split by side effect so hosts can auto-approve read-only calls:

| Access | Count | Tools |
| --- | --- | --- |
| Read-only | 6 | `fuse_check`, `fuse_inspect`, `fuse_refactor_preview`, `fuse_status`, `fuse_judge`, `fuse_plan` |
| Mutating | 6 | `fuse_test`, `fuse_build`, `fuse_refactor_apply`, `fuse_session`, `fuse_gate`, `fuse_swarm` |

Every tool accepts optional `root` and `session` arguments and rejects unknown parameters. See [Commands](/docs/commands#fuse-mcp) for schemas.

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

## Sessions

Each hook payload carries a session ID so parallel agents stay isolated in one working tree. Tools without hooks can pass `FUSE_SESSION=<name>` or call `fuse session begin`. See [Parallel Agents and Swarms](/docs/swarms) for attribution and wave orchestration.
