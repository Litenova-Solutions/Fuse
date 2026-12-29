---
title: Parallel Agents and Swarms
pageTitle: Parallel Agents, Sessions, Plans and Swarms
description: Run subagents, parallel sessions, wave plans, worktree pools, DAG swarms, AST 3-way verification, and previewed landing on one shared Fuse engine.
section: Workflows
intro: Every agent session and git worktree of a repository shares one Fuse engine. This page covers session attribution, worktree sharing, ad-hoc judging, and plan-to-land orchestration with fuse plan and fuse swarm.
audienceFor: developers running subagents, parallel agents in one tree or multiple worktrees, or automated worker swarms.
audienceAfter: you know how sessions isolate errors per harness, how to compile wave plans, how to run a DAG swarm, and how to verify and land slices safely.
dateModified: "2026-12-28"
keyPoints:
  - Up to 512 live sessions and 256 workers share one engine PID across git worktrees under machine-wide build and memory admission control.
  - Each session receives only the errors its own edits caused plus unattributed edits, never another worker's half-written files.
  - fuse plan compile cuts a scope into conflict-free dependency waves with shared contracts in wave 0 and an append-only ledger.
  - fuse swarm run executes ready slices across managed worktree slots, verifies via in-memory AST 3-way merge and shadow tests, and previews on refs/fuse-plans/<planId> before --apply writes main.
---

## Sessions and Error Attribution

Every agent in one working tree uses a named **session** on the same `Fuse.Engine` daemon (up to 512 live registrations, 256 path patterns each):

| Actor | Registration |
| --- | --- |
| Harness hooks | Pass the harness session ID automatically. |
| CLI workers | Set `FUSE_SESSION=<name>`. |
| External writers | Run `fuse session begin <name> --paths <glob...> [--pid <pid>]` and `fuse session end <name>`. |
| Integration judge | Run checks with `FUSE_SESSION=judge`. |

During concurrent edits:

- `post-edit` reports only errors caused by the editing session's files and summarizes other sessions' errors as a count.
- `stop` checks only the stopping session's files, shared files, unattributed files, and their declaration reach.
- A repeated stop on unchanged errors prints them as information and allows stopping. A new blocked stop leads with a delta count.

### Subagents per Harness

| Harness | Session Model | Subagent Stop Checked | Rolls Up to Parent |
| --- | --- | --- | --- |
| Claude Code | Distinct (`session_id` + `agent_id`) | Yes (`SubagentStop`) | After subagent stops |
| Codex | Distinct (`session_id` + `agent_id`) | No | Never |
| Cursor | Distinct conversation ID | No | Never |
| OpenCode | Distinct child session ID | No | Never |
| Muse Code | Distinct session ID | No | Never |
| Gemini CLI | Shared with parent | Through parent stop | Always |
| GitHub Copilot CLI | Shared with parent | Through parent stop | Always |

When subagent stop is unchecked, tell each subagent to run `fuse gate --session <name>` before finishing. Run `FUSE_SESSION=judge fuse check` once all subagents complete.

## Shared Engine Across Worktrees

All git worktrees of a repository share one engine keyed by the git common directory. Each worktree keeps its own overlay, generations, sessions, build lock, logs, and shadow test copies. HEAD baselines, project summaries, metadata references, and analyzers load once.

- Workers in separate worktrees never see each other's errors or block each other's builds.
- Fresh worktrees without `dotnet restore` borrow compilation blueprints from another worktree on the same commit.
- `fuse stop` in a secondary worktree releases only its overlay; in the primary worktree it stops the daemon. Run `fuse slim` to compact memory without stopping any worktree.
- See [Benchmarks](/docs/benchmarks) for multi-worktree scaling.

## Partitioning, Briefing, and Guards

Set up waves without a plan ledger:

```bash
fuse partition src --workers 16 --emit-sessions sessions.tsv --emit-guards guards.tsv
fuse session begin --from sessions.tsv
fuse session guard api --freeze "src/Contracts/**"
fuse brief src/Workers/Third --budget 16384
```

- `fuse partition` splits the dependency graph into disjoint slices with shared contracts in wave 0 (1 to 64 workers, default 8).
- `fuse session guard <name> --freeze <pattern...>` (up to 256 guards) alerts on `fuse watch --all --json` and blocks `fuse refactor` and `fuse fix` on frozen declaration changes (`SurfaceGuard`).
- `fuse brief` emits a token-budgeted pack (2 KB to 128 KB, default 16 KB) of owned files, dependencies, external signatures, guards, and test fixtures.

## Compiled Plans (`fuse plan`)

Compile a persistent plan for multi-wave work managed by Fuse:

```bash
fuse plan compile relay --workers 16 --granularity project src/Relay
fuse plan validate relay
fuse plan status relay
```

| Command or Flag | Behavior |
| --- | --- |
| `--granularity file\|project\|folder` | Groups slices by file (default), project, or folder. `project` and `folder` compile without full Roslyn preload. |
| `--workers <n>` | Max parallel slices per wave (1 to 256, default 4; up to 512 slices per plan). Pass `--include-generated` to include generated files. |
| `fuse plan next <planId>` | Claims the next ready slice into a managed worktree slot under Fuse's state directory and prints slice ID, path, session name, owned files, and brief. |
| `fuse plan release <planId> <sliceId>` | Returns a slice to `ready` and releases its overlay. |
| `fuse plan teardown <planId>` | Removes the pool and integration ref. |
| `fuse worktree list\|prune [--force]` | Reconciles crashed slots against `git worktree list`. |

Reused pool slots reset to the integration commit while keeping `bin/`, `obj/`, and `node_modules/`. State transitions append to a flushed ledger under Fuse's state directory and survive restarts.

## Continuous DAG Execution (`fuse swarm run`)

Drive ready slices continuously in a work-stealing loop:

```bash
fuse swarm run relay --runner agentastic,muse,opencode --workers 8 --brief brief.md --rework 2 --land --apply
```

- **Runners:** Pass presets (`agentastic`, `muse`, `opencode`) or `cmd:<executable>`, comma-separated for quota or auth fallback.
- **Verify and rework:** After worker exit (and optional `--post-hook <cmd>`), Fuse verifies in memory and re-queues blamed slices with diagnostics up to `--rework <n>` (0 to 5, default 2).
- **Watchdogs:** `--stall-seconds` (default 300) and `--timeout-seconds` (default 1200) bound hung workers.
- **Landing:** `--land` commits verified slices to `refs/fuse-plans/<planId>` immediately; `--apply` also writes them to the main tree.

<figure class="diagram-frame">
<svg viewBox="0 0 720 176" width="100%" role="img" aria-labelledby="swarm-diag-title swarm-diag-desc" xmlns="http://www.w3.org/2000/svg" font-family="Geist, ui-sans-serif, system-ui, sans-serif">
  <title id="swarm-diag-title">Plan, Worktree Execution, Verification, and Landing Flow</title>
  <desc id="swarm-diag-desc">fuse plan compile splits work into waves, fuse swarm run executes slices in managed git worktrees, fuse swarm verify merges and tests in memory, and fuse swarm land previews before writing main.</desc>
  <defs>
    <marker id="sw-arr" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
      <path d="M2 2 8 5 2 8" fill="none" stroke="var(--line-strong)" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>
    </marker>
    <marker id="sw-saf" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
      <path d="M2 2 8 5 2 8" fill="none" stroke="var(--saffron-bar)" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>
    </marker>
  </defs>
  <rect x="14" y="28" width="144" height="72" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="86" y="54" text-anchor="middle" font-size="12" font-weight="600" fill="var(--fg)">1. Plan Compile</text>
  <text x="86" y="72" text-anchor="middle" font-size="10.5" fill="var(--muted)">Wave 0: contracts</text>
  <text x="86" y="87" text-anchor="middle" font-size="10.5" fill="var(--muted)">Waves 1..N: slices</text>
  <line x1="158" y1="64" x2="188" y2="64" stroke="var(--line-strong)" stroke-width="1.4" marker-end="url(#sw-arr)"/>
  <rect x="192" y="28" width="152" height="72" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="268" y="54" text-anchor="middle" font-size="12" font-weight="600" fill="var(--fg)">2. Worktree Pool</text>
  <text x="268" y="72" text-anchor="middle" font-size="10.5" fill="var(--muted)">Isolated git slots</text>
  <text x="268" y="87" text-anchor="middle" font-size="10.5" fill="var(--muted)">One shared engine</text>
  <line x1="344" y1="64" x2="374" y2="64" stroke="var(--line-strong)" stroke-width="1.4" marker-end="url(#sw-arr)"/>
  <rect x="378" y="28" width="154" height="72" rx="6" fill="var(--saffron-tint)" stroke="var(--saffron-bar)" stroke-width="1.4"/>
  <text x="455" y="54" text-anchor="middle" font-size="12" font-weight="600" fill="var(--saffron-ink)">3. Verify in Memory</text>
  <text x="455" y="72" text-anchor="middle" font-size="10.5" fill="var(--body)">3-way AST merge</text>
  <text x="455" y="87" text-anchor="middle" font-size="10.5" fill="var(--body)">Checks + shadow tests</text>
  <line x1="532" y1="64" x2="562" y2="64" stroke="var(--saffron-bar)" stroke-width="1.5" marker-end="url(#sw-saf)"/>
  <rect x="566" y="28" width="140" height="72" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="636" y="54" text-anchor="middle" font-size="12" font-weight="600" fill="var(--fg)">4. Preview &amp; Land</text>
  <text x="636" y="72" text-anchor="middle" font-size="10.5" fill="var(--muted)">refs/fuse-plans/id</text>
  <text x="636" y="87" text-anchor="middle" font-size="10.5" fill="var(--muted)">--apply writes main</text>
  <!-- Rework loop -->
  <path d="M455 100 V138 H268 V104" fill="none" stroke="var(--saffron-bar)" stroke-width="1.3" stroke-dasharray="4 3" marker-end="url(#sw-saf)"/>
  <rect x="298" y="125" width="132" height="24" rx="4" fill="var(--bg)" stroke="var(--line)" stroke-width="1"/>
  <text x="364" y="141" text-anchor="middle" font-size="10.5" fill="var(--saffron-ink)">Rework blamed slice</text>
</svg>
<figcaption>Verified slices merge in memory first; blamed failures loop back to their own worktree slot before previewing or landing on your branch.</figcaption>
</figure>

## Verification, Judging, and Landing

```bash
fuse swarm verify relay
fuse swarm land relay          # preview on refs/fuse-plans/relay
fuse swarm land relay --apply  # atomic write to main working tree
```

- `fuse swarm verify` runs in-memory AST 3-way merges (C# and TypeScript/JavaScript), checks DTO/OpenAPI/client freshness, and runs affected shadow tests (`--no-tests` skips tests).
- `fuse swarm land` previews on `refs/fuse-plans/<planId>`. With `--apply`, it checks `HEAD` and clean-tree preconditions and writes atomically with rollback on error.
- For ad-hoc patches outside a plan, run `fuse judge (--combine | --race) <patch-or-worktree...> [--bisect] [--test] [--json]`. See [Benchmarks](/docs/benchmarks) for bisect timings.

## Watching and Batching

- `fuse watch (--session <name> | --all) [--json]` streams check verdicts and guard alerts.
- `fuse batch` handles NDJSON `EngineRequest` lines over one persistent pipe in input order. See [Benchmarks](/docs/benchmarks) for batch throughput.
- Shared `build-slots`, `test-slots`, and OS memory limits bound parallel workers. See [How It Works](/docs/how-it-works#builds-locking-and-memory-control) for ceilings and coalescing.
