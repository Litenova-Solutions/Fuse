---
title: Troubleshooting
pageTitle: "Troubleshooting Fuse: Hooks, Zed LSP, Slow Checks, and Logs"
description: "Diagnose silent hooks, Zed fuse lsp issues, slow cold starts, analyzer delays, build waits, and swarm refusals via fuse status, engine.log, and hook.log."
section: Reference
intro: Symptom-by-symptom fixes for agent hooks, Zed LSP sessions, slow checks, locked files, frontend advisories, and swarm landing refusals, plus where Fuse stores its logs.
audienceFor: developers debugging a silent hook, a Zed LSP issue, a slow check, or a refused build or swarm land.
audienceAfter: you know how to inspect fuse status, engine.log, and hook.log, resolve common environment issues, and restart the engine safely.
dateModified: "2026-12-30"
keyPoints:
  - A silent hook usually means the edit is clean; run fuse check directly to confirm.
  - Read engine.log for loads, phases, analyzers, and memory; read hook.log for hook payload errors and dropped deliveries.
  - Run fuse status while a C# file is open in Zed to confirm the editor and CLI share one engine PID.
  - fuse stop is safe; the next command or LSP session starts a fresh daemon and reloads .zst caches.
---

## A Hook Prints Nothing

A hook stays silent when an edit introduces no errors, when an inline hook sees the engine cold-loading, or when a hook hits a timeout or internal error. Hooks exit `0` so they never break your agent session.

1. Run `fuse check` in the repository root. If it prints errors that the hook missed, check that `fuse` (`~/.dotnet/tools` or `%USERPROFILE%\.dotnet\tools`) is on the `PATH` of the harness process.
2. Check `hook.log` in Fuse's state directory for JSON parse errors or dropped stale deliveries.
3. Check the tail of `engine.log` for `CheckFiles` (`post-edit`) or `CheckChanges` (`stop`) lines.
4. For **Muse Code**, run `muse plugins install .muse/plugins/fuse --scope project` and `muse plugins approve fuse`. Run `muse plugins update fuse` after re-running `fuse init`.
5. For **Cursor**, create `.cursor/` and run `fuse init` so `.cursor/hooks.json` runs instead of ignored `.claude/settings.json` hooks.

## Zed or `fuse lsp` Issues

| Symptom | Fix |
| --- | --- |
| `.cs` files open as Plain Text or `fuse` does not start | Install Zed's official **C#** extension (and **Svelte** for `.svelte` files) for syntax detection, and verify `fuse` is not disabled with `"!fuse"` in `settings.json`. |
| Duplicate C# servers or high RAM | Set `"language_servers": ["fuse", "!roslyn", "..."]` under `"languages": { "CSharp": ... }` in Zed `settings.json` (also add `"!omnisharp"` and `"!csharp-ls"` if you previously enabled them). |
| Zed cannot find `fuse` | `fuse-lsp` checks `lsp.fuse.binary.path`, then `fuse` on `PATH`, then downloads the matching GitHub release automatically; check network access or set `"lsp": { "fuse": { "binary": { "path": "/full/path/to/fuse", "arguments": ["lsp"] } } }`. |
| CodeLens is missing | Set `"code_lens": "on"` in Zed `settings.json` and wait for progress to reach `100%`. |
| Engine seems disconnected | Open a C# file in Zed and run `fuse status`. It should print `engine running` with a live PID that subsequent `fuse check` calls reuse. |
| LSP stuck after SDK or branch switch | Run `fuse stop` in the repository, then run `editor: restart language server` in Zed. |

## Slow First Answer or Timeouts

The first declaration edit reaching unloaded dependent projects loads those projects on demand (`loaded <project> in <ms> ms` in `engine.log`). Later restarts reuse `.zst` indexes and compiled summaries.

- If `fuse check` times out (`600 s`), re-run it. Loading progress stays warm in the engine.
- If a repository has `500` or more uncommitted files, commit finished work so kept-answer reuse resumes.

See [Benchmarks](/docs/benchmarks) for cold and warm timings across reference repositories.

## Slow Analyzers

Analyzers whose compilation start takes `150 ms` or more on one file are promoted to **compilation-wide**. `post-edit` skips them, and `fuse check` and `stop` run them once per project.

If analyzers exceed the `60 s` per-check budget, the summary names how many did not finish. Profile slow analyzers in MSBuild:

```bash
dotnet build -p:ReportAnalyzer=true -bl
```

## Build Waits and Locked Files

| Output or Error | Cause | Fix |
| --- | --- | --- |
| `fuse: waiting for another build or test in this repository` | Another `fuse build` or `fuse test` holds the lock. | Wait, or use `fuse build --changed` so disjoint project closures run together. |
| `fuse: waiting for build slot or free memory` | Machine-wide `build-slots` / `test-slots` or host memory reserve is saturated. | Free memory or lower worker count. Isolated builds exit `2` if memory stays below half the reserve for `120 s`. |
| `MSB3021` / `MSB3026` / `MSB3027` | A running process holds an output file (`locked: ... is held by ...`). | Stop the printed PID or run `dotnet build-server shutdown`, then build with `fuse build`. |

## Frontend or Swarm Refusals

- **TypeScript or Svelte stays advisory:** Confirm Node.js 20+ is on `PATH` and `typescript`, `svelte`, and `svelte2tsx` are installed in the frontend root. For SvelteKit route edits, run `svelte-kit sync` when advised.
- **Orphaned worktree slots:** Run `fuse worktree list` and `fuse worktree prune [--force]`, or run `fuse plan teardown <planId>`.
- **`fuse swarm land` refuses:** Check the printed reason: unverified slice (`fuse swarm verify`), `HEAD` moved since compile, dirty main tree, or stale contract triple (update DTO, OpenAPI spec, and generated TS client together).

## Where Logs Live

Fuse never writes logs inside your repository. State lives in your local application data directory:

| OS | State Directory |
| --- | --- |
| Linux | `${XDG_DATA_HOME:-~/.local/share}/fuse/repos/<repo-hash>/` |
| macOS | `~/Library/Application Support/fuse/repos/<repo-hash>/` |
| Windows | `%LOCALAPPDATA%\fuse\repos\<repo-hash>\` |

Key files inside that directory:

- `root`: path of the repository that owns this state directory.
- `engine.log`: startup, version restarts, project loads, request phases (`sync`, `load`, `bindTargets`, `bindAnalyzers`), `Busy` refusals, and memory shedding.
- `hook.log`: hook exceptions, invalid payloads, and background `post-edit` deliveries or drops.

Shared per-repository caches (persisted `.zst` indexes, project summaries, and `HEAD` baselines) live under `shared/<common-git-hash>/`.

## Stopping or Restarting the Engine

```bash
fuse slim          # shed transient caches and compact memory without stopping
fuse stop          # stop this repository's engine (or release secondary worktree overlay)
fuse stop --all    # stop every running Fuse engine on the machine
```

The next Fuse command or Zed LSP session starts a fresh engine automatically.
