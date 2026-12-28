---
title: Best Practices
pageTitle: Best Practices for Fast and Exact Checks
description: "Keep Fuse fast and exact across agents and Zed: commit finished waves, isolate sessions, verify through fuse gate and fuse build, anchor test paths with CallerFilePath, exclude fixtures via .fuseignore, and read fuse notes."
section: Workflows
intro: Fuse stays sub-second and exact when uncommitted trees stay bounded, workers verify through Fuse rather than raw dotnet loops, and tests stay shadow-copy safe.
audienceFor: developers and swarm orchestrators running Fuse day to day across .NET and frontend repositories.
audienceAfter: you can keep check latency low, avoid redundant MSBuild fallbacks, and interpret every fuse note advisory.
dateModified: "2026-12-28"
---

## Keep the Uncommitted Tree Small

Commit finished work before launching a large wave of agents, and commit between waves. Keep uncommitted files below 500: past 500 changed files, checks skip kept-answer reuse so every check recomputes from scratch. Run `fuse status` to inspect changed counts and large-tree thresholds before committing.

## Share One Engine Between Zed and Your Agents

Disable stock C# language servers (`!roslyn`, `!omnisharp`, `!csharp-ls`) in Zed once `extensions/zed-fuse` is installed so your machine holds one warm Roslyn solution instead of two. Unsaved editor buffers stay isolated in `IOpenDocumentOverlay`, while `Interactive` priority keeps hover, CodeLens, and navigation snappy during agent bursts.

## Isolate Every Parallel Worker

- Use `fuse plan compile` + `fuse swarm run` (or `fuse plan next`) so every slice runs in its own managed worktree slot with a compiler-distilled brief.
- When running workers inside one shared working tree, pass `--session <name>` or `FUSE_SESSION=<name>`, register external writers with `fuse session begin --pid <pid>`, and set `FUSE_SESSION=judge` for final integration checks.
- Freeze shared DTO/interface paths with `fuse session guard <name> --freeze <glob...>` before wave 1 begins.
- Keep contract updates (ASP.NET Core DTO, committed OpenAPI document, and generated TypeScript client) inside the same slice so verification passes on the first try.

## Verify Through `fuse gate`, `fuse fix`, and `fuse build`

Never let a swarm of workers spawn unbounded `dotnet build` and `dotnet test` loops directly. Through Fuse:

- `fuse gate --session <name> --autofix --test` checks only the session's reach, applies verified deterministic fixes once, and runs affected tests fail-fast.
- `fuse build` over named C#-only projects verifies in warm Roslyn without launching MSBuild, and MSBuild fallbacks coalesce under machine-wide admission slots so the host never OOMs.
- Pass `fuse build --msbuild` only when custom targets, project edits, or release outputs require real MSBuild execution.

## Anchor Test Paths with `[CallerFilePath]`

Tests that walk parent directories from `AppContext.BaseDirectory` or `Assembly.Location` cannot safely run from Fuse's shadow copy and fall back to MSBuild builds. Anchor fixture paths to the test source file instead:

```csharp
static string RepoRoot([CallerFilePath] string path = "")
    => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
```

When a run uses shadow copies, `fuse test` prints `from shadow copy (without MSBuild)`.

## Exclude Vendored or Fixture Projects with `.fuseignore`

Projects under `.template.config` and unrestored tokenized placeholder projects (`__NAME__`) are skipped automatically. For vendored samples or broken fixture trees outside your solution, add gitignore-style path patterns to a repository-root `.fuseignore` file.

## Query Warm Indexes Before Grepping

Use `fuse find <query> --all`, `fuse outline <path> --types`, `fuse refs --callers --depth <n>`, and `fuse path <from> <to>` before reading entire directories or running repeated `rg` passes. Run mechanical cross-solution renames or moves once with `fuse refactor` before fanning out a wave so workers do not collide on mechanical edits.

## Keep Files Small and Analyzers Incremental

- Splitting large C# files (1,500+ lines triggers an advisory note) keeps per-file binding and declaration change cones tight.
- Any analyzer whose compilation start takes 150 ms or more on one file is promoted to compilation-wide (skipped by `post-edit`, run once per project by `fuse check` and `stop`). Profile slow analyzers with `dotnet build -p:ReportAnalyzer=true -bl`.
- After editing `.csproj` or `Directory.Packages.props`, run `dotnet restore` (or `fuse build`); Fuse detects updated `obj/project.assets.json` automatically without restarting the engine.

## Read Each `fuse: note:` Advisory

CLI commands print at most one `fuse: note:` line naming a threshold that slowed the call (`fuse status` prints all active notes; hooks never print notes and notes never alter exit codes):

| Advisory Trigger | What to Do |
| --- | --- |
| 500+ uncommitted files since `HEAD` | Commit finished work so kept-answer caching resumes. |
| Active sessions while running without `--session` | Pass `--session <name>` or set `FUSE_SESSION=judge`. |
| Session open longer than 2 hours | Close finished registrations with `fuse session end <name>`. |
| Shadow run skipped due to `AppContext.BaseDirectory` walk | Anchor fixture paths with `[CallerFilePath]`. |
| Analyzers did not finish within 60 s budget | Inspect slow analyzers via `-p:ReportAnalyzer=true -bl` and run `fuse build`. |
| Changed non-generated C# file >= 1,500 lines | Split the file to keep binding and worker slices small. |
