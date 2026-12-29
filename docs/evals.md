---
title: Evals
pageTitle: "How Fuse Is Measured: Eval Suites and Result Files"
description: "How Fuse.Evals measures correctness, test selection, LSP latency vs csharp-ls, concurrency, swarms, and refactoring on .NET 11, and how to run suites."
section: Contribute
intro: Every speed, accuracy, memory, and LSP claim in Fuse's documentation comes from evals/Fuse.Evals running the real fuse binary against dotnet build, dotnet test, and csharp-ls.
audienceFor: contributors verifying performance or accuracy changes and anyone reproducing published Fuse benchmarks.
audienceAfter: you know what each eval suite measures, which four .NET 11 repositories form the ladder, and how to run suites and re-render benefits.svg.
dateModified: "2026-12-28"
keyPoints:
  - Every suite calls the real fuse executable and checks results against dotnet build, dotnet test, or csharp-ls 0.30.0.
  - "The ladder covers four .NET 11 repositories: NodaTime (15 projects), Polly (15 projects), Jellyfin HEAD (41 projects), and OrchardCore HEAD (263 projects), plus generated fixtures."
  - The ide suite drives stdio LSP 3.17 framing for cold ready, warm-cache restart, hover, CodeLens, navigation, semantic tokens, unsaved diagnostics, shared PID checks, and optional --compare-lsp baselines.
  - Workstation runs record hardware, SDK, and build provenance in evals/results/*.json, which Astro and Fuse.Evals chart read directly.
---

## Run an Eval

Build Fuse and `Fuse.Evals` in Release mode, or pass `--fuse` to test a published client:

```bash
dotnet build Fuse.slnx -c Release
dotnet run --project evals/Fuse.Evals -c Release -- correctness fixture --mutations 2
```

Each run writes one timestamped JSON file to `evals/results/`. Delete short smoke-run JSON files before committing so `chart` and the site read only release runs.

> [!WARNING]
> **Suites discard uncommitted changes.** Every suite expects a clean git tree in the target repository and resets edits with `git checkout -- .` and `git clean -fdq`. Never run a suite against a working tree with unsaved work.

## Commands

```text
Fuse.Evals <suite> <repo> [--mutations N] [--seed S] [--solution path] [--fuse path]
           [--cache file] [--truth-dir dir] [--cache-out file] [--part all|checks|main|agents]
           [--callers N,N] [--heavy] [--worktrees N,N] [--compare-lsp path] [--gate]
Fuse.Evals truth <correctness|selection> <repo> --out file [--shard K --shards N]
Fuse.Evals key <correctness|selection> <repo> [--mutations N] [--seed S]
Fuse.Evals chart
Fuse.Evals clone <repo>
Fuse.Evals clean
```

| Command or Flag | Behavior |
| --- | --- |
| `clone <repo>` | Checks out a pinned repository under Fuse's state directory (`~/.local/share/fuse/evals/repos/` on Linux, `%LOCALAPPDATA%/fuse/evals/repos/` on Windows) so Fuse's `Directory.Packages.props` never leaks into target builds. |
| `chart` | Renders `docs/assets/benefits.svg` from the latest JSON files in `evals/results/`. |
| `--gate` | Exits non-zero if any release threshold fails. |

## Pinned .NET 11 Repositories

Defined in `evals/Fuse.Evals/PinnedRepo.cs`:

| Name | Projects | Commit | Solution | Why It Is in the Ladder |
| --- | --- | --- | --- | --- |
| `NodaTime` | 15 | `381e111` | `src/NodaTime.slnx` | Multi-target core library with 50,408 tests |
| `Polly` | 15 | `63b0c8b` | `Polly.slnx` | Layered resilience library running xUnit v3 on Microsoft.Testing.Platform |
| `Jellyfin` | 41 | `8d9b2e8` | `Jellyfin.slnx` | ASP.NET Core server with OpenAPI, analyzers, and 4,596 xUnit v3 tests |
| `OrchardCore` | 263 | `9fe43a2` | `OrchardCore.slnx` | Modular CMS and TypeScript monorepo testing LSP, memory, and 50-caller concurrency |

Generated fixtures (`fixture`, `analyzer-fixture`, `scale-fixture`, `frontend-fixture`, `cross-stack-fixture`) live under `evals/.work/` and cover feature gates.

## Suites

| Suite | What It Measures |
| --- | --- |
| `ide` | Stdio LSP 3.17 session: cold ready, warm-cache restart, `hover`, `codeLens`, `implementation`, `declaration`, `definition`, `workspace/symbol`, `semanticTokens/full` and `/delta`, incremental `didChange` `[introduced]` diagnostics, shared PID alongside `fuse check`, RSS, and optional `--compare-lsp` comparison (such as `csharp-ls`). |
| `correctness` | Generated breaking edits (removed, renamed, or re-parameterized members, `make-private`, duplicate signatures, return types, removed usings, deleted files) matched by file, line, and column against `dotnet build`. |
| `selection` | Generated behavior mutations inside method bodies (skipping loop conditions and loop or cursor advance statements) matched against full `dotnet test` to verify 0 missed failing tests and measure speedups. |
| `latency` | Cold clean, cold body edit, warm unchanged, warm body edit, warm signature edit across dependents, multi-agent dirty stops, 3x5 parallel `fuse build` locks, overlapping `fuse test` runs, and active, peak, and idle memory. |
| `attribution` | Two concurrent writers whose breaking changes reach each other, verifying cross-session errors drop to `0` once sessions or registrations are active. |
| `concurrency` | Simultaneous caller waves (`1,10,25,50` by default) measuring queue P50/P95, engine P50/P95, timeouts, `Busy` responses, and peak and idle RSS. |
| `swarm` | Shared engine PID across 4/16/64 git worktrees, checks without restore, `fuse slim`, `fuse check --brief`, `fuse gate`, `fuse judge` (`--combine`/`--race`), 20-request `fuse batch`, `fuse graph`, `fuse impact`, and shadow tests. |
| `refactor` | `fuse outline` compression, `fuse find` (C# and `--all`), `fuse refs --implementations`, `fuse path`, and `fuse refactor rename` / `move` verified by `dotnet build`. |
| `frontend` | TypeScript and Svelte 5 clean, body-edit, signature-break, and template-break checks against `tsc` and `svelte-check`. |
| `cross-stack` | ASP.NET Core DTO, committed OpenAPI document, and generated TypeScript client contract graph and impact probes. |
| `bisect` | Eight-candidate combined fork with one planted failing patch isolated via `fuse judge --combine --bisect`. |
| `analyzers` | 300-file project with a slow whole-project analyzer verifying compilation-wide promotion and `post-edit` skipping. |
| `scale` | Cold check of 1,500 changed files in a 6,002-file, 31-project repository. |
| `stale` | Verifies a post-edit error fixed before `stop` is never reported stale. |

## Quoting Numbers in Documentation

All numbers on the landing page and [Benchmarks](/docs/benchmarks) load automatically from `evals/results/*.json` when the `Litenova-Solutions/Sites` pipeline builds `fuse.codes`. Prose guides link to [Benchmarks](/docs/benchmarks) instead of copying figures.

Display values use half-up rounding:

| Metric Type | Display Precision |
| --- | --- |
| Counts | Exact integers |
| Seconds | Two decimals below 10 s; one decimal from 10 s |
| Milliseconds | Whole numbers (one decimal below 10 ms for interactive LSP medians) |
| Megabytes | Whole numbers |
| Percentages | At most one decimal |
