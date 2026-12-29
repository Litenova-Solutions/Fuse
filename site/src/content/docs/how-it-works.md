---
title: How It Works
pageTitle: "How Fuse Works: Architecture, Checking, Test Selection, and LSP"
description: "How Fuse splits its NativeAOT client and Fuse.Engine daemon, diffs errors against HEAD, selects affected tests without MSBuild, and shares one workspace."
section: Proof and Internals
intro: Fuse splits a NativeAOT client from one warm background engine per repository. This page explains the client surfaces, the 3-lane scheduler, HEAD-diffed checks, shadow-copy tests, persisted caches, and memory control.
audienceFor: developers and contributors who want to understand Fuse's internal model before relying on it or extending it.
audienceAfter: you know how the client and engine cooperate, why checks avoid full builds, how shadow-copy test runs work, and how Fuse bounds memory across agents and editors.
dateModified: "2026-12-28"
keyPoints:
  - The short-lived fuse binary is a NativeAOT client with no Roslyn or MSBuild assemblies; it calls one ReadyToRun fuse-engine.dll daemon per repository over a named pipe.
  - "Four client surfaces share that daemon: CLI commands, harness hooks, the 12-tool MCP server (fuse mcp), and the LSP 3.17 server (fuse lsp)."
  - A 3-lane priority scheduler (Interactive, Agent, Background) runs concurrent readers on pinned immutable workspace generations while one writer syncs disk changes.
  - Persisted .zst caches (syntax index, WorkspaceTypeIndex, WorkspaceSymbolCatalog, project graph, and HEAD summaries) survive restarts and share across git worktrees.
---

## Process Model

Each command starts the NativeAOT `fuse` client, which ships without Roslyn, MSBuild, or ILSpy assemblies. It resolves the repository's git common directory, ensures one `fuse-engine.dll` daemon is listening on its per-user named pipe, and sends a source-generated JSON request stamped with `EngineVersion.Build`.

If an engine from another build answers, it drains and restarts automatically. You can run `dotnet tool update -g Fuse` while Fuse is active.

Four client surfaces share that running daemon:

| Surface | Entry Point | Role |
| --- | --- | --- |
| CLI | `fuse check`, `test`, `build`, `find`, `refactor`, `plan`, `swarm` | Short-lived commands with human or `--json` output. |
| Hooks | `fuse hook <harness> <event>` | Translates `post-edit`, `pre-shell`, and `stop` payloads into engine requests; exits `0` on internal failure. |
| MCP | `fuse mcp` | Stdio Model Context Protocol server exposing 6 read-only and 6 mutating tools. |
| LSP 3.17 | `fuse lsp` | Content-Length framed JSON-RPC stdio bridge for Zed and other editors. |

## Generations and 3-Lane Scheduler

The engine publishes immutable **workspace generations**, each tagged with a 12-hex tree hash. One writer applies file-watcher events and git diffs into a new generation while concurrent readers pin a generation and run in parallel.

The reader pool defaults to `Environment.ProcessorCount - 1` (minimum 1). Requests wait in three priority lanes:

| Lane | Priority | Work | Scheduling Rules |
| --- | --- | --- | --- |
| `Interactive` | Highest | LSP queries and inline `post-edit` / `stop` hooks | Reserves one reader slot when the pool has more than 1 reader; capped at 4 consecutive grants while `Agent` work waits. |
| `Agent` | Middle | CLI commands, MCP calls, refactors, swarm verification | Rotates fairly across waiting sessions. Heavy requests (`judge`, `refactor`, `partition`) hold at most half the pool. |
| `Background` | Lowest | HEAD baseline warming, summary emission, speculative test warming | Yields whenever foreground work arrives. |

> [!NOTE]
> Status, ping, and session registration bypass the scheduler queue and read or write under narrow locks.

<figure class="diagram-frame">
<svg viewBox="0 0 720 264" width="100%" role="img" aria-labelledby="engine-diag-title engine-diag-desc" xmlns="http://www.w3.org/2000/svg" font-family="Geist, ui-sans-serif, system-ui, sans-serif">
  <title id="engine-diag-title">Shared Fuse Engine and 3-Lane Scheduler</title>
  <desc id="engine-diag-desc">Zed LSP, CLI commands, hooks, and MCP send requests over a named pipe into three priority lanes sharing one Fuse.Engine process and disk caches.</desc>
  <defs>
    <marker id="arr-muted" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
      <path d="M2 2 8 5 2 8" fill="none" stroke="var(--line-strong)" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>
    </marker>
    <marker id="arr-saffron" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
      <path d="M2 2 8 5 2 8" fill="none" stroke="var(--saffron-bar)" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>
    </marker>
  </defs>
  <!-- Left: Clients -->
  <rect x="16" y="24" width="164" height="58" rx="6" fill="var(--surface)" stroke="var(--saffron-bar)" stroke-width="1.5"/>
  <text x="98" y="49" text-anchor="middle" font-size="13" font-weight="600" fill="var(--fg)">Zed (fuse lsp)</text>
  <text x="98" y="67" text-anchor="middle" font-size="11" fill="var(--muted)">IOpenDocumentOverlay</text>
  <rect x="16" y="102" width="164" height="58" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="98" y="127" text-anchor="middle" font-size="13" font-weight="600" fill="var(--fg)">CLI, Hooks, MCP</text>
  <text x="98" y="145" text-anchor="middle" font-size="11" fill="var(--muted)">Disk state vs HEAD</text>
  <rect x="16" y="180" width="164" height="58" rx="6" fill="var(--surface)" stroke="var(--line)" stroke-width="1.2"/>
  <text x="98" y="205" text-anchor="middle" font-size="13" font-weight="600" fill="var(--fg)">Warmers</text>
  <text x="98" y="223" text-anchor="middle" font-size="11" fill="var(--muted)">Baselines &amp; summaries</text>
  <!-- Arrows Clients -> Lanes -->
  <line x1="180" y1="53" x2="232" y2="53" stroke="var(--saffron-bar)" stroke-width="1.5" marker-end="url(#arr-saffron)"/>
  <line x1="180" y1="131" x2="232" y2="131" stroke="var(--line-strong)" stroke-width="1.4" marker-end="url(#arr-muted)"/>
  <line x1="180" y1="209" x2="232" y2="209" stroke="var(--line-strong)" stroke-width="1.4" marker-end="url(#arr-muted)"/>
  <!-- Center: Fuse.Engine container -->
  <rect x="236" y="10" width="468" height="244" rx="8" fill="var(--bg)" stroke="var(--line-strong)" stroke-width="1.2" stroke-dasharray="4 3"/>
  <text x="252" y="27" font-size="10.5" font-weight="600" fill="var(--muted)" letter-spacing="0.06em">FUSE-ENGINE.DLL (ONE PID PER REPO)</text>
  <!-- 3 Lanes -->
  <rect x="252" y="38" width="194" height="44" rx="5" fill="var(--saffron-tint)" stroke="var(--saffron-bar)" stroke-width="1.2"/>
  <text x="264" y="57" font-size="12" font-weight="600" fill="var(--saffron-ink)">1. Interactive</text>
  <text x="264" y="72" font-size="10.5" fill="var(--body)">Reserved slot, burst cap 4</text>
  <rect x="252" y="109" width="194" height="44" rx="5" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="264" y="128" font-size="12" font-weight="600" fill="var(--fg)">2. Agent</text>
  <text x="264" y="143" font-size="10.5" fill="var(--muted)">Fair rotation across sessions</text>
  <rect x="252" y="187" width="194" height="44" rx="5" fill="var(--surface)" stroke="var(--line)" stroke-width="1.2"/>
  <text x="264" y="206" font-size="12" font-weight="600" fill="var(--fg)">3. Background</text>
  <text x="264" y="221" font-size="10.5" fill="var(--muted)">Yields to foreground work</text>
  <!-- Arrows Lanes -> Workspace -->
  <line x1="446" y1="60" x2="478" y2="96" stroke="var(--saffron-bar)" stroke-width="1.4" marker-end="url(#arr-saffron)"/>
  <line x1="446" y1="131" x2="478" y2="122" stroke="var(--line-strong)" stroke-width="1.3" marker-end="url(#arr-muted)"/>
  <line x1="446" y1="209" x2="478" y2="152" stroke="var(--line-strong)" stroke-width="1.3" marker-end="url(#arr-muted)"/>
  <!-- Right: Workspace Generations + Disk Caches -->
  <rect x="484" y="46" width="202" height="106" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="585" y="70" text-anchor="middle" font-size="12.5" font-weight="600" fill="var(--fg)">Workspace Generations</text>
  <text x="585" y="88" text-anchor="middle" font-size="11" fill="var(--muted)">Immutable snapshots</text>
  <line x1="504" y1="100" x2="666" y2="100" stroke="var(--line)" stroke-width="1"/>
  <text x="585" y="118" text-anchor="middle" font-size="11" fill="var(--body)">Roslyn + Node.js sidecars</text>
  <text x="585" y="135" text-anchor="middle" font-size="11" fill="var(--body)">1 writer, N readers</text>
  <line x1="585" y1="152" x2="585" y2="176" stroke="var(--line-strong)" stroke-width="1.3" marker-end="url(#arr-muted)"/>
  <rect x="484" y="180" width="202" height="58" rx="6" fill="var(--surface)" stroke="var(--line)" stroke-width="1.2"/>
  <text x="585" y="203" text-anchor="middle" font-size="12" font-weight="600" fill="var(--fg)">Persisted .zst Caches</text>
  <text x="585" y="221" text-anchor="middle" font-size="10.5" fill="var(--muted)">token, type, symbol, HEAD</text>
</svg>
<figcaption>All four client surfaces route through three priority lanes to immutable workspace generations inside one shared engine process.</figcaption>
</figure>

## Project Loading and Persisted Caches

On first contact, Fuse evaluates `.csproj` files via MSBuild evaluation without running build targets. It writes the project DAG keyed by file timestamps and `obj/project.assets.json` hashes.

- **Change-cone loading:** Only projects owning changed files and dependents reached by a declaration change load full Roslyn source compilations. Unchanged upstream projects bind against compiled **project summaries** (full PE images of their HEAD compilation, including private members and generated code).
- **Persisted `.zst` caches:** The token index (`token-index`), `WorkspaceTypeIndex` (`ide-type-index/types.v2.zst`), `WorkspaceSymbolCatalog` (`ide-symbol-catalog/symbols.v1.zst`), and HEAD error baselines persist compressed under the shared git common directory. See [Benchmarks](/docs/benchmarks#ide-lsp) for cold and warm restart timings.
- **Unsaved editor buffers (`IOpenDocumentOverlay`):** Each `fuse lsp` client layers its open unsaved buffers on top of the pinned generation. Typing in an editor updates diagnostics and hover immediately without leaking into disk-backed agent checks.

## How Checks Diff Against HEAD

Fuse is not a compiler; it runs Roslyn and frontend sidecars to report net-new errors introduced since `HEAD`.

1. **Classify edits:** Parse each changed `.cs` file and compare its declaration surface (types, signatures, bases, attributes, usings) against `HEAD`.
2. **Compute reach:** Body-only edits check only the edited file (and in `post-edit` hooks, the edited method spans). Declaration edits query the syntax token and symbol-edge indexes to collect affected files in the owning project and transitive dependents, grouping errors under the changed declaration.
3. **Run diagnostics and analyzers:** Compiler diagnostics run immediately; analyzers share a 60 s per-check budget. An analyzer whose compilation start takes 150 ms or more on one file is promoted to **compilation-wide** (run on `fuse check` and `stop`, skipped on `post-edit`).
4. **Subtract HEAD:** Diagnostics already present at `HEAD` (matched by file, ID, and message multiplicity) are removed. Only **introduced** errors return.

For TypeScript, Svelte 5, SvelteKit, and flat-config ESLint, warm Node.js sidecars run the same working-tree versus `HEAD` subtraction and emit the same `CompilerError` format.

When multiple sessions edit one tree, Fuse tracks which session touched each file and attributes errors to the sessions that caused them. See [Parallel Agents and Swarms](/docs/swarms#sessions-and-per-agent-error-attribution) for session rules.

## Test Selection and Shadow Runs

1. **Select affected tests:** Fuse diffs changed declarations and bodies against `HEAD`, skips no-code edits proven equivalent by `BodyEquivalence`, walks callers and overrides across the symbol-edge graph into test projects, and unions `.NET 11` `--collect-test-map` coverage when present.
2. **Probe containers:** Test projects referencing `Testcontainers` are skipped with a note if neither `docker info` nor `podman info` responds (cached for 5 minutes).
3. **Run from shadow copy:** When only `.cs` files changed and the test project does not walk parent directories from `AppContext.BaseDirectory` or `Assembly.Location`, Fuse copies existing build outputs into a private shadow directory, emits changed assemblies into that copy in memory, and runs VSTest or Microsoft.Testing.Platform without invoking MSBuild.
4. **Cache and cap failures:** Passing verdicts per test project slice are cached by content key (bypass with `--no-cache` or `--clean`). By default every selected test runs and output shows the first 10 failure details; pass `--max-failures <n>` to stop early.

## Builds, Locking, and Memory Control

- **Locking:** Whole-solution `fuse build` takes the repository lock. `fuse build --changed` locks only affected project closures so disjoint builds run in parallel.
- **Roslyn verification and coalescing:** Named-project `fuse build` over C#-only changes verifies in warm Roslyn (`Compilation.Emit(Stream.Null)` plus analyzers) without starting MSBuild. Requests that need MSBuild coalesce within a 400 ms window into one `-graph` build (up to 32 distinct `.csproj` files per batch).
- **Memory ceiling:** `MachineMemoryBudget` sets each engine's ceiling to 25% of physical RAM, clamped between 768 MB and 32 GB (1 GB fallback). Under OS load or Linux PSI pressure, the engine sheds in fixed order: `Background`, `KeptAnswersAndCaches`, `SessionViews`, `FrontendWorkers`, `HeadCompilations`, and `IdleConeProjects`.
- **Idle release and exit:** The engine compacts transient memory after 30 s idle (or immediately on `fuse slim`) and exits after 30 minutes idle, scaling up to 2 hours for expensive cold loads.
