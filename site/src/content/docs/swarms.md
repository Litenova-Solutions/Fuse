---
title: Parallel Agents and Swarms
pageTitle: Parallel Agents, Sessions, Plans and Swarms
description: Run subagents, parallel sessions, compiled wave plans, managed worktree pools, continuous DAG swarms, in-memory AST 3-way verification, and preview-first landing on one shared Fuse engine.
section: Workflows
intro: Every agent session and git worktree of a repository shares one Fuse engine. This page covers session attribution across subagents, worktree sharing, ad-hoc judging and watching, and full plan-to-land orchestration with fuse plan and fuse swarm.
audienceFor: developers running subagents, parallel coding agents in one working tree or multiple worktrees, or orchestrating autonomous worker swarms.
audienceAfter: you know how sessions isolate errors per harness, how to compile conflict-free wave plans, how to drive a continuous work-stealing DAG swarm with fuse swarm run, and how to verify and land waves safely.
dateModified: "2026-12-28"
keyPoints:
  - Up to 512 live sessions and 256 workers share one engine PID across git worktrees under machine-wide memory and build admission control.
  - Each session receives only the errors its own edits caused (plus unattributed shell edits), with zero leaked errors from concurrent workers.
  - fuse plan compile cuts a scope into conflict-free dependency waves, lifting shared contracts to wave 0 and tracking every event in an append-only ledger.
  - "fuse swarm run executes ready slices continuously across managed worktree slots, fuse swarm verify 3-way merges C# and TypeScript slices in memory with shadow tests, and fuse swarm land previews on refs/fuse-plans/<planId> before --apply writes your main tree."
---

## Sessions and Per-Agent Error Attribution

Every agent running in one working tree talks to the same `Fuse.Engine` daemon as a named **session**:

- Harness hooks pass the harness's session ID automatically.
- CLI workers without hooks set `FUSE_SESSION=<name>`.
- External writers (generators or custom runners that never invoke Fuse) register path ownership with `fuse session begin <name> --paths <glob...> [--pid <pid>]` and release it with `fuse session end <name>`.
- Orchestrators run final integration checks with `FUSE_SESSION=judge`.

While multiple sessions write to one tree:

- `post-edit` reports only errors caused by the editing session's files (alone or interacting with another session), counting errors belonging to other sessions in the summary.
- `stop` checks only the stopping session's files, shared files, and unattributed files plus what their declarations reach.
- A repeated stop on identical errors after no new writes prints them as information and allows the stop; a new blocked stop leads with a delta line (`12 new since your last stop, 3 in files you edited`).

### Subagents per Harness

| Harness | Subagent Session Model | Subagent Stop Checked | Edits Roll Up to Parent |
| --- | --- | --- | --- |
| Claude Code | Distinct session (`session_id` + `agent_id`) | Yes (`SubagentStop`) | After subagent stops |
| Codex | Distinct session (`session_id` + `agent_id`) | No | Never |
| Cursor | Distinct conversation ID | No | Never |
| OpenCode | Distinct child session ID | No | Never |
| Muse Code | Distinct session ID | No (helper subagents fire frequently) | Never |
| Gemini CLI | Shared with parent session | Through parent stop | Always |
| GitHub Copilot CLI | Shared with parent session | Through parent stop | Always |

In harnesses where subagent stop is not checked, instruct each subagent to run `fuse gate --session <name>` (or `fuse check`) before finishing, and have the orchestrator run `FUSE_SESSION=judge fuse check` once all subagents complete.

## Shared Engine Across Git Worktrees

All git worktrees of a repository share one engine daemon keyed by the git common directory. Each worktree maintains its own overlay, generations, sessions, build lock, logs, and shadow test copies, while HEAD baselines, project summaries, metadata references, and analyzer assemblies load once across every worktree.

- Agents in separate worktrees never see each other's errors and never block each other's builds.
- A fresh worktree without its own `dotnet restore` can borrow restored compilation blueprints from another worktree on the same commit.
- In Fuse 9.0.0 benchmarks, **64 git worktrees** on Polly and Jellyfin and **16 git worktrees** on 263-project OrchardCore all ran inside **1 shared engine PID**.
- `fuse stop` in a secondary worktree releases only that worktree overlay; in the primary worktree it stops the shared daemon (`fuse slim` compacts transient memory without stopping any worktree).

## Partitioning, Briefing, and Frozen Guards

For lightweight wave setup without a ledger:

```bash
fuse partition src --workers 16 --emit-sessions sessions.tsv --emit-guards guards.tsv
fuse session begin --from sessions.tsv
fuse session guard api --freeze "src/Contracts/**"
fuse brief src/Workers/Third --budget 16384
```

- `fuse partition` condenses the Roslyn and contract dependency graph, places shared contracts in wave 0, and emits disjoint worker slices.
- `fuse session guard <name> --freeze <pattern...>` raises watch alerts on `fuse watch --all --json` and blocks `fuse refactor` / `fuse fix` plans with a `SurfaceGuard` conflict whenever a frozen declaration changes.
- `fuse brief` emits a token-budgeted (2 KB to 128 KB, default 16 KB) compiler-distilled pack listing owned files, allowed dependencies, ranked referenced external signatures, active guards, and test fixtures.

## Compiled Plans and Managed Worktree Pools (`fuse plan`)

When orchestrating multi-wave work end to end inside Fuse, compile a persistent plan instead of managing folders by hand:

```bash
fuse plan compile relay --workers 16 --granularity project src/Relay
fuse plan validate relay
fuse plan status relay
```

- `--granularity file|project|folder` controls slice grouping (`project` and `folder` compile without waiting for full Roslyn preload).
- `--workers` accepts 1 to 256 (default 4); up to 512 slices per plan. Generated files are excluded unless `--include-generated` is passed.
- `fuse plan next <planId>` claims the next ready slice whose dependencies have landed, prepares a managed git worktree slot under Fuse's local state directory (never inside your main tree), and prints the slice ID, worktree path, session name, owned files, and slice brief.
- Reusing a pool slot resets it to the integration commit while preserving `bin/`, `obj/`, and `node_modules/`. Only a first claim or changed restore/lockfile inputs triggers setup.
- `fuse plan release <planId> <sliceId>` returns a slice to `ready` and releases its overlay; `fuse plan teardown <planId>` removes the pool and integration ref cleanly; `fuse worktree list` and `fuse worktree prune [--force]` reconcile crashed slots against `git worktree list`.

Every plan state transition (`compiled`, `claimed`, `released`, `verified`, `rework`, `landed`, `torn_down`) appends to a flushed ledger under Fuse's state directory so plans survive engine restarts.

## Continuous DAG Execution (`fuse swarm run`)

Instead of coordinating manual wave barriers, `fuse swarm run` drives ready slices continuously in a work-stealing DAG loop:

```bash
fuse swarm run relay --runner agentastic,muse,opencode --workers 8 --brief brief.md --rework 2 --land --apply
```

- **Runner presets and fallback:** Pass built-in presets (`agentastic`, `muse`, `opencode`) or `cmd:<executable>`, comma-separated to fall back automatically on provider quota or authentication failures.
- **Immediate verification and rework:** As soon as a worker exits (after an optional `--post-hook <cmd>`), Fuse verifies the slice in memory. Blamed slices re-queue automatically with their exact diagnostics and conflict partners up to `--rework <n>` (0 to 5, default 2).
- **Watchdogs:** `--stall-seconds` (default 300) and `--timeout-seconds` (default 1200) bound hung workers.
- **Continuous landing:** Pass `--land` to commit each verified slice to the plan's integration ref (`refs/fuse-plans/<planId>`) as soon as it passes, unlocking downstream slices immediately; add `--apply` to materialize landed slices into the main tree.

## Verification, Judging, and Landing (`fuse swarm verify` / `land` / `fuse judge`)

When driving workers yourself, verify and land waves explicitly:

```bash
fuse swarm verify relay
fuse swarm land relay          # preview on refs/fuse-plans/relay
fuse swarm land relay --apply  # atomic write to main working tree
```

- `fuse swarm verify` loads claimed diffs against the integration worktree, runs AST 3-way merges for C# and TypeScript/JavaScript, checks contract freshness (refusing stale DTO/OpenAPI/client triples), and executes affected shadow tests (pass `--no-tests` to gate on compile and analyzers only).
- `fuse swarm land` previews on `refs/fuse-plans/<planId>` by default (`greedy-green` largest verified subset) and writes the main working tree only with `--apply` after verifying `HEAD` and clean-tree preconditions with full rollback on error.
- For ad-hoc patches or worktrees outside a plan, `fuse judge (--combine | --race) <patch-or-worktree...> [--bisect] [--test] [--json]` scores candidates or bisects a broken combined fork in memory (8 candidates bisected in 313 ms P50 in Fuse 9.0.0 benchmarks).

## Watching, Batching, and Machine-Wide Containment

- `fuse watch (--session <name> | --all) [--json]` streams live check verdicts and frozen surface-guard violations.
- `fuse batch` processes concurrent NDJSON `EngineRequest` lines over one persistent pipe connection in input order (20 requests in 25 to 55 ms across all 4 benchmark repos).
- `fuse build --parallel-artifacts` and parallel test runs share machine-wide admission slots (`build-slots`, `test-slots`), dynamic MSBuild node budgets, OS memory containment (Linux `systemd-run --user --scope` or Windows Job Objects), virtual Roslyn verification for C#-only named-project builds, and coalesced MSBuild traversal builds. Tell every worker to run `fuse gate`, `fuse build`, and `fuse test` instead of raw `dotnet` loops.
