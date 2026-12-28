---
title: Troubleshooting
pageTitle: "Troubleshooting Fuse: Hooks, Zed LSP, Slow Checks, and Logs"
description: Diagnose silent hooks, Zed fuse lsp issues, slow cold starts, slow analyzers, build admission waits, and swarm landing refusals using fuse status, engine.log, and hook.log.
section: Reference
intro: Symptom-by-symptom fixes for agent hooks, Zed LSP sessions, slow checks, locked files, frontend advisories, and swarm landing refusals, plus where Fuse stores its logs.
audienceFor: developers debugging a silent hook, a Zed LSP issue, a slow check, or a refused build or swarm land.
audienceAfter: you know how to inspect fuse status, engine.log, and hook.log, resolve common environment issues, and restart the engine safely.
dateModified: "2026-12-28"
keyPoints:
  - A silent hook usually means the edit is clean; run fuse check directly to distinguish clean edits from hooks that never ran.
  - Most diagnostics live in engine.log (per-request phases, loads, analyzers, memory) and hook.log (invalid payloads, exceptions, background drops).
  - "Verify Zed and CLI share one engine by running fuse status while a C# file is open in Zed."
  - "fuse stop is always safe: the next command or LSP session starts a fresh daemon and reloads persisted .zst caches automatically."
---

## A Hook Prints Nothing

Silence is expected when an edit introduces zero errors, when an inline hook sees the engine still cold-loading, or when a hook hits a timeout/internal error (hooks exit `0` silently to avoid breaking your agent session).

1. Run `fuse check` in the repository root. If it prints errors that the hook missed, check whether `fuse` (`~/.dotnet/tools` or `%USERPROFILE%\.dotnet\tools`) is on the `PATH` of the process launching the harness.
2. Inspect `hook.log` in Fuse's state directory for JSON parse issues or dropped stale deliveries.
3. Inspect the tail of `engine.log` for `CheckFiles` (post-edit) or `CheckChanges` (stop) phase lines.
4. For **Muse Code**, ensure you ran `muse plugins install .muse/plugins/fuse --scope project` and `muse plugins approve fuse` (and `muse plugins update fuse` after re-running `fuse init`).
5. For **Cursor**, create `.cursor/` and run `fuse init` so `.cursor/hooks.json` answers instead of ignored `.claude/settings.json` hooks.

## Zed or `fuse lsp` Issues

- **Duplicate C# servers or doubled RAM:** Verify Zed `settings.json` sets `"language_servers": ["fuse", "!roslyn", "!omnisharp", "!csharp-ls"]` under `"languages": { "CSharp": ... }`.
- **Zed cannot locate `fuse`:** Either add `~/.dotnet/tools` to your login environment `PATH` or set `"lsp": { "fuse": { "binary": { "path": "/full/path/to/fuse", "arguments": ["lsp"] } } }`.
- **CodeLens does not appear:** Ensure `"code_lens": "on"` is enabled in Zed `settings.json` and wait for the status-bar progress indicator to reach `100%`.
- **Verify shared engine PID:** With a C# file open in Zed, run `fuse status`. It should report `engine running` with a live PID; subsequent `fuse check` calls reuse that exact daemon in tens of milliseconds.
- **LSP stuck after SDK/branch switch:** Run `fuse stop` in the repository and restart the language server in Zed (`editor: restart language server`). Persisted `.zst` indexes keep the restart fast.

## Slow First Answer or Timeouts

The first declaration edit reaching unloaded dependent projects loads those projects on demand (`loaded <project> in <ms> ms` in `engine.log`). Warm restarts reuse persisted `.zst` indexes and compiled summaries.

- If `fuse check` times out (`600 s`), re-run it; loading progress stays warm in the engine.
- If a repository has 500+ uncommitted files, commit finished work so kept-answer reuse resumes.

## Slow Analyzers

Analyzers whose compilation start takes 150 ms or more on one file are promoted to **compilation-wide** (omitted by `post-edit`, run once per project by `fuse check` and `stop`). If analyzers exceed the 60-second per-check budget, the summary names how many did not finish. Profile slow analyzers in MSBuild with:

```bash
dotnet build -p:ReportAnalyzer=true -bl
```

## Builds Waiting for Locks or Memory Slots

- `fuse: waiting for another build or test in this repository`: another `fuse build` or `fuse test` holds the lock. Prefer `fuse build --changed` so disjoint project closures run in parallel.
- `fuse: waiting for build slot or free memory`: machine-wide admission slots (`build-slots` / `test-slots`) or host memory reserve are saturated. Free memory or lower worker concurrency; if free memory stays below half the reserve for 120 seconds, isolated builds refuse cleanly instead of OOMing.
- **Locked file (`MSB3021`/`MSB3026`/`MSB3027`):** Fuse prints the holding process name and PID (`locked: ... is held by ...`); stop that process or run `dotnet build-server shutdown`, and route builds through `fuse build`.

## Frontend or Swarm Refusals

- **TypeScript/Svelte file stays advisory:** Confirm Node.js 20+ is on `PATH` and `typescript` / `svelte` / `svelte2tsx` are installed in the frontend root. For SvelteKit route edits, run `svelte-kit sync` when advised.
- **Orphaned worktree slots:** Run `fuse worktree list` and `fuse worktree prune [--force]` (or `fuse plan teardown <planId>`).
- **`fuse swarm land` refuses:** Read the exact reason: unverified slice (`fuse swarm verify`), `HEAD` moved since compile, dirty main tree, or stale contract triple (update DTO, OpenAPI spec, and generated TS client together).

## Where Logs Live

Fuse never writes logs inside your repository. State lives under your local application data directory:

- **Linux:** `${XDG_DATA_HOME:-~/.local/share}/fuse/repos/<repo-hash>/`
- **macOS:** `~/Library/Application Support/fuse/repos/<repo-hash>/`
- **Windows:** `%LOCALAPPDATA%\fuse\repos\<repo-hash>\`

Key files inside that folder:

- `root`: the repository path that owns this state directory.
- `engine.log`: startup, version restarts, project loads, per-request phases (`sync`, `load`, `bindTargets`, `bindAnalyzers`), `Busy` refusals, and memory shedding.
- `hook.log`: hook exceptions, invalid payloads, and background `post-edit` deliveries/drops.

Shared per-repository caches (persisted `.zst` indexes, project summaries, HEAD baselines) live alongside under `shared/<common-git-hash>/`.

## Stopping or Restarting the Engine

```bash
fuse slim          # shed transient caches and compact memory without stopping
fuse stop          # stop this repository's engine (or release secondary worktree overlay)
fuse stop --all    # stop every running Fuse engine on the machine
```

The next Fuse command or Zed LSP session starts a fresh engine automatically.
