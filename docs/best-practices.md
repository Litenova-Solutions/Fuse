---
title: Best Practices
pageTitle: Best Practices for Fast and Exact Checks
description: "Keep Fuse fast and accurate: commit finished waves, isolate sessions, verify via fuse gate and fuse build, anchor test paths, and exclude fixtures."
section: Workflows
intro: Fuse stays fast and exact when uncommitted trees stay small, workers verify through Fuse instead of raw dotnet loops, and tests stay shadow-copy safe.
audienceFor: developers and swarm orchestrators running Fuse day to day across .NET and frontend repositories.
audienceAfter: you can keep check latency low, avoid redundant MSBuild fallbacks, and act on every fuse note advisory.
dateModified: "2026-12-30"
---

## Keep the Uncommitted Tree Small

Commit finished work before launching a wave and between waves. Once uncommitted files reach 500, checks skip kept-answer reuse and recompute from scratch. Run `fuse status` to inspect changed counts and active thresholds.

## Share One Engine Between Zed and Agents

Zed already disables `csharp-ls` and `omnisharp` by default. Disabling `roslyn` (`"language_servers": ["fuse", "!roslyn", "..."]`) in Zed after installing `extensions/zed-fuse` keeps one warm Roslyn workspace per repository instead of running `roslyn` alongside `fuse`. See [How It Works](/docs/how-it-works#generations-and-3-lane-scheduler) for how `IOpenDocumentOverlay` and the `Interactive` lane isolate editor buffers from agent checks.

## Isolate Every Parallel Worker

- Prefer `fuse plan compile` with `fuse swarm run` (or `fuse plan next`) so each slice runs in a managed worktree slot.
- Inside one shared tree, pass `--session <name>` or `FUSE_SESSION=<name>`, register external writers with `fuse session begin --pid <pid>`, and set `FUSE_SESSION=judge` for final checks.
- Freeze shared contracts with `fuse session guard <name> --freeze <glob...>` before wave 1.
- Keep DTO, OpenAPI, and generated TypeScript client updates inside the same slice.

See [Parallel Agents and Swarms](/docs/swarms) for session rules, plan ledgers, and landing commands.

## Verify Through Fuse, Not Raw `dotnet` Loops

Unbounded `dotnet build` and `dotnet test` loops contend on locks and exhaust RAM. Route workers through Fuse instead:

- `fuse gate --session <name> --autofix --test` checks the session's reach, applies verified auto-fixes once, and runs affected tests.
- `fuse build` over named C#-only projects verifies in warm Roslyn without starting MSBuild.
- Pass `fuse build --msbuild` only when custom targets, project edits, or release outputs need MSBuild.

## Anchor Test Paths with `[CallerFilePath]`

Tests that walk parent directories from `AppContext.BaseDirectory` or `Assembly.Location` cannot run from a shadow copy and fall back to MSBuild. Anchor fixture paths to the test source file instead:

```csharp
static string RepoRoot([CallerFilePath] string path = "")
    => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
```

When a run uses shadow copies, `fuse test` prints `from shadow copy (without MSBuild)`. See [How It Works](/docs/how-it-works#test-selection-and-shadow-runs) for the full selection flow.

## Exclude Fixtures with `.fuseignore`

Fuse skips `.template.config` and unrestored tokenized projects (`__NAME__`) automatically. Add gitignore-style patterns to a repository-root `.fuseignore` file to exclude vendored samples or broken fixture trees.

## Query Warm Indexes Before Grepping

Run `fuse find <query> --all`, `fuse outline <path> --types`, `fuse refs --callers --depth <n>`, and `fuse path <from> <to>` before reading whole directories or running repeated `rg` searches. Run mechanical renames or moves once with `fuse refactor` before fanning out a wave.

## Keep Files Small and Analyzers Incremental

- Split large C# files when they reach 1,500 lines to keep binding and worker slices tight.
- Profile slow analyzers with `dotnet build -p:ReportAnalyzer=true -bl`. See [How It Works](/docs/how-it-works#how-checks-diff-against-head) for the 150 ms promotion rule and 60 s budget.
- After editing `.csproj` or `Directory.Packages.props`, run `dotnet restore` (or `fuse build`). Fuse picks up updated `obj/project.assets.json` without a restart.

## Read `fuse: note:` Advisories

CLI commands print at most one `fuse: note:` line naming the highest-priority threshold hit (`fuse status` prints all active notes). Hooks never print notes, and notes never change exit codes.

| Advisory Trigger | Action |
| --- | --- |
| 500+ uncommitted files since `HEAD` | Commit finished work so kept-answer caching resumes. |
| Active sessions while running without `--session` | Pass `--session <name>` or set `FUSE_SESSION=judge`. |
| Session open longer than 2 hours | End finished registrations with `fuse session end <name>`. |
| Shadow run skipped (`AppContext.BaseDirectory` walk) | Anchor fixture paths with `[CallerFilePath]`. |
| Analyzers exceeded 60 s budget | Profile with `-p:ReportAnalyzer=true -bl` and run `fuse build`. |
| Changed non-generated C# file >= 1,500 lines | Split the file to keep binding and slices small. |
| Repository holds frontend projects on `fuse gate --test` | Run frontend tests separately; `fuse gate --test` runs .NET tests only. |
