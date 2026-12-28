---
title: Evals
pageTitle: "How Fuse Is Measured: Eval Suites and Result Files"
description: How evals/Fuse.Evals measures correctness, test selection, IDE/LSP latency vs csharp-ls, concurrency, swarms, refactoring, and full-stack fixtures on .NET 11, and how to run each suite.
section: Contribute
intro: Every speed, accuracy, memory, and LSP claim in Fuse's documentation comes directly from evals/Fuse.Evals running the real fuse binary against real dotnet build, dotnet test, and csharp-ls runs.
audienceFor: contributors verifying performance or accuracy changes and anyone reproducing published Fuse 9.0.0 benchmarks.
audienceAfter: you know what every eval suite measures, which four .NET 11 open-source repositories form the published ladder, and how to run suites and re-render benefits.svg.
dateModified: "2026-12-28"
keyPoints:
  - Every suite calls the real fuse executable and verifies answers against dotnet build, dotnet test, or csharp-ls 0.30.0.
  - "Fuse 9.0.0 measures a 4-tier .NET 11 open-source ladder: NodaTime (15 projects), Polly (15 projects, xUnit v3 / MTP), Jellyfin HEAD (41 projects, OpenAPI + xUnit v3), and OrchardCore HEAD (263 projects, TypeScript monorepo), plus 6 generated fixtures."
  - The new ide suite drives real stdio LSP 3.17 framing (cold ready, warm-cache restart, hover, CodeLens, implementation, declaration, definition, workspace/symbol, semanticTokens, unsaved [introduced] diagnostics, shared PID proof, and optional --compare-lsp baseline).
  - Controlled workstation runs record full hardware, SDK, and build provenance in evals/results/*.json, which Astro and Fuse.Evals chart read directly.
---

## Run an Eval

Build Fuse and `Fuse.Evals` in Release mode (or point `--fuse` at a published NativeAOT + ReadyToRun client):

```bash
dotnet build Fuse.slnx -c Release
dotnet run --project evals/Fuse.Evals -c Release -- correctness fixture --mutations 2
```

Every run writes one timestamped JSON file into `evals/results/`. Delete short smoke-run JSON files before committing so `chart` and the Astro site read only full release runs.

> **Suites discard uncommitted changes.** Every suite requires a clean git tree in the target repository and resets mutations with `git checkout -- .` and `git clean -fdq`. Never run suites against a working tree with unsaved work.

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

- `clone <repo>` checks out a pinned repository at its exact commit under Fuse's local state directory (`~/.local/share/fuse/evals/repos/` on Linux, `%LOCALAPPDATA%/fuse/evals/repos/` on Windows) so Fuse's own `Directory.Packages.props` never leaks into target builds.
- `chart` renders `site/public/assets/benefits.svg` from the latest JSON files in `evals/results/`.
- `--gate` exits non-zero if any calibrated release threshold fails.

## Pinned .NET 11 Open-Source Repositories

Defined in `evals/Fuse.Evals/PinnedRepo.cs`:

| Name | Projects | Commit | Solution | Why It Is in the Ladder |
| --- | --- | --- | --- | --- |
| `NodaTime` | 15 | `381e111` | `src/NodaTime.slnx` | High-density library with 50,408 tests and multi-target builds |
| `Polly` | 15 | `63b0c8b` | `Polly.slnx` | Layered resilience libraries running xUnit v3 on Microsoft.Testing.Platform |
| `Jellyfin` | 41 | `8d9b2e8` | `Jellyfin.slnx` | Multi-project ASP.NET Core server with OpenAPI, analyzers, and 4,596 xUnit v3 tests |
| `OrchardCore` | 263 | `9fe43a2` | `OrchardCore.slnx` | Enterprise-scale modular CMS and TypeScript monorepo stress-testing LSP, memory, and 50-caller concurrency |

Generated fixtures (`fixture`, `analyzer-fixture`, `scale-fixture`, `frontend-fixture`, `cross-stack-fixture`) live under `evals/.work/` and cover deterministic feature gates.

## Suites

| Suite | What It Measures |
| --- | --- |
| `ide` | Real stdio LSP 3.17 session: cold ready, warm-cache restart ready, `hover`, `codeLens`, `implementation`, `declaration`, `definition`, `workspace/symbol`, `semanticTokens/full` and `/delta`, incremental `didChange` `[introduced]` diagnostics, shared PID proof alongside `fuse check`, active/peak/idle RSS, and optional head-to-head `--compare-lsp` comparison (for example `csharp-ls`). |
| `correctness` | Generated breaking edits (removed/renamed/re-parameterized members, `make-private`, duplicate signatures, return types, removed usings, deleted files) matched by file/line/column against real `dotnet build`. |
| `selection` | Generated behavior mutations inside method bodies (skipping loop conditions and loop/cursor advance statements) matched against full `dotnet test` to verify 0 missed failing tests and measure speedups. |
| `latency` | Cold clean, cold body edit, warm unchanged, warm body edit, warm signature edit across dependents, multi-agent dirty stops, 3x5 parallel `fuse build` lock collision tests, overlapping `fuse test` runs, and active/peak/idle memory. |
| `attribution` | Two concurrent writers whose breaking changes reach each other, confirming errors from another session drop to `0` once sessions or registrations are active. |
| `concurrency` | Simultaneous caller waves (`1,10,25,50` by default) from distinct sessions measuring queue P50/P95, engine P50/P95, timeouts, `Busy` answers, and peak/idle RSS. |
| `swarm` | Shared engine PID across 4/16/64 git worktrees, zero-restore checks, `fuse slim`, `fuse check --brief`, `fuse gate`, `fuse judge` (`--combine`/`--race`), 20-request `fuse batch`, `fuse graph`/`impact`, and shadow tests. |
| `refactor` | `fuse outline` (skeleton and `--types` compression), `fuse find` (C# and `--all`), `fuse refs --implementations`, `fuse path`, and verified `fuse refactor rename` / `move` confirmed by `dotnet build`. |
| `frontend` | TypeScript and Svelte 5 clean, body-edit, signature-break, and template-break checks against `tsc` / `svelte-check`. |
| `cross-stack` | ASP.NET Core DTO, committed OpenAPI artifact, and generated TypeScript client contract graph and impact probes. |
| `bisect` | 8-candidate combined fork with 1 planted failing patch isolated via `fuse judge --combine --bisect`. |
| `analyzers` | 300-file project with a 2-second whole-project analyzer verifying compilation-wide promotion and fast `post-edit` skipping. |
| `scale` | Cold check of 1,500 changed files in a 6,002-file, 31-project repository. |
| `stale` | Verifies a post-edit error fixed before `stop` is never delivered stale. |

## Quoting Numbers in Documentation

All numbers displayed on the landing page and [Benchmarks](/docs/benchmarks) are loaded automatically from `evals/results/*.json` by `site/src/data/benchmarks.ts` at Astro build time using half-up rounding:

- Counts: exact integers.
- Seconds: two decimals below 10 s (`0.47 s`, `3.67 s`), one decimal from 10 s (`13.6 s`, `51.8 s`).
- Milliseconds and megabytes: whole numbers (1 decimal below 10 ms for sub-10 ms interactive LSP medians).
- Percentages: at most one decimal.
