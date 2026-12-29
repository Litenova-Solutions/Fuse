---
title: Limits
pageTitle: "Limits: What a Fuse Check, Test Run, or LSP Session Does Not See"
description: "Every boundary of Fuse across C# checks, frontend checks, test selection, builds, swarms, refactoring, and fuse lsp, with the command that covers each gap."
section: Proof and Internals
intro: Fuse skips work that you rarely need edit by edit. This page lists every boundary across checks, tests, builds, swarms, refactoring, and fuse lsp, along with the command to run instead.
audienceFor: developers deciding when a clean Fuse check or test run is enough and when a full MSBuild or full test pass is required.
audienceAfter: "you know every boundary in Fuse and the exact command that covers each gap."
dateModified: "2026-12-28"
keyPoints:
  - fuse check compares working-tree sources against HEAD from MSBuild evaluation; run fuse build for custom targets, IL weaving, build-file edits, or warnings.
  - fuse test selects tests statically plus .NET 11 --collect-test-map data; run fuse test --all for reflection-only or config-driven tests.
  - fuse lsp provides navigation, semantic tokens, inlay hints, CodeLens, hover, ILSpy decompilation, HEAD-delta diagnostics, rename, and quick fixes, without autocomplete or formatting.
  - Refactoring and swarm landing preview by default and refuse disk-parity, frozen-guard, or conflict errors.
---

## Scope and Requirements

| Boundary | What Fuse Does | What to Run Instead |
| --- | --- | --- |
| Supported languages | Evaluates C# (`.csproj`, `.cs`, `.razor`, `.cshtml`) plus TypeScript, Svelte 5, SvelteKit, and `allowJs`/`checkJs` JavaScript inside discovered frontend roots. | Run `dotnet build` for Visual Basic and F# projects. |
| Skipped projects | Excludes projects under `.template.config`, unrestored placeholder projects (`__NAME__`), and paths matched by a repository-root `.fuseignore`. | Remove the entry from `.fuseignore` or restore the project if Fuse should evaluate it. |
| SDK and git | Requires the .NET 11 SDK, `git` on `PATH`, at least one commit (`HEAD`), and restored projects. Fuse never runs `dotnet restore` in your main tree. | Run `dotnet restore` or install the .NET 11 SDK before calling Fuse. |
| Case sensitivity on macOS | Compares paths case-insensitively on Windows and case-sensitively on Linux and macOS. | Pass exact on-disk casing when you name files on macOS. |

## What a Check Does Not See

| Boundary | What Fuse Does | What to Run Instead |
| --- | --- | --- |
| Custom MSBuild targets and IL weaving | Reads evaluated project inputs without running custom MSBuild targets, out-of-band generators, or IL weavers. | Run `fuse build` before shipping changes that depend on them. |
| Build configuration diffs | Uses current `.csproj`, `.props`, `.targets`, `.editorconfig`, and `global.json` files for both the working tree and `HEAD`. | Run `fuse build` after editing build configuration files. |
| Warnings | Reports only compiler errors, warnings elevated to errors, and error-severity analyzer diagnostics. | Run `fuse build --warnings` to inspect non-error warnings. |
| Analyzers | Caps analyzer execution at 60 s per check. Skips compilation-wide analyzers (>= 150 ms start) in `post-edit` hooks, and runs compilation-end analyzers only when whole projects bind. | Run `fuse check` or stop hooks for compilation-wide analyzers, and `fuse build` for compilation-end analyzers. |
| Generated files in `bin` and `obj` | Reads build-generated files written by the last build and does not regenerate them. | Run `fuse build` after changing inputs to generated files. |
| Scoped checks and output caps | Refuses scopes expanding past 2,000 sources. Caps answers at 200 errors (printing 20) and 10 cause headers. Repair packets (`--brief`) add candidates for 8 error IDs (`CS1061`, `CS0117`, `CS1503`, `CS7036`, `CS1501`, `CS1729`, `CS0246`, `CS0535`). | Pass `--max-errors` or `--all-errors` for more errors, or split the scope into smaller paths. |
| Protection-level wording | Compiles dependents against source instead of reference assemblies, so making a member `private` can report `CS0122` where MSBuild reports `CS1061` at the same line and column. | Run `fuse build` if you need exact MSBuild diagnostic IDs. |
| Non-C# files outside frontend roots | Lists changed non-C# files outside frontend roots in the summary without checking them. | Run each file type's own linter, compiler, or validator. |
| Path and asset index bounds | Bounds `fuse path` to 1 to 16 hops and 1 to 25 paths, and `fuse refs --callers --depth` to 1 to 8 hops. Skips non-C# files larger than 512 KB in `fuse find --all` and marks non-C# `fuse impact` hits as advisory `text-ref` entries. | Inspect oversized non-C# assets or deeper call graphs directly with `rg` or a targeted check. |

> [!NOTE]
> Fuse treats `CS0122` and `CS1061` differences as wording differences only. The diagnostic location and blocking condition match MSBuild.

## Test Selection and Shadow Runs

| Boundary | What Fuse Does | What to Run Instead |
| --- | --- | --- |
| Static reachability | Selects tests through static call graphs plus `.NET 11` `--collect-test-map` data. It may miss tests invoked only through reflection, string type names, or external configuration. | Run `fuse test --all --solution <solution>` for full verification. |
| Shadow fallback | Falls back to MSBuild when a test project walks parent directories from `AppContext.BaseDirectory` or `Assembly.Location`, or has changed non-`.cs` resources since the last build. | Anchor fixture paths with `[CallerFilePath]`; see [Best Practices](/docs/best-practices#anchor-test-paths-with-callerfilepath). |
| Shared external resources | Runs isolated test suites in parallel. Tests that bind a fixed port or shared database name can collide across workers. | Isolate ports and database names per test, or run those tests sequentially. |
| Microsoft.Testing.Platform filters | Caps xUnit v3 and TUnit filter lists at 200 test names before widening to whole test classes. | Narrow your edit or pass an explicit test filter if needed. |
| Test failures at HEAD | Does not subtract pre-existing test failures at `HEAD`. | Compare failing test names against a clean `HEAD` run. |
| Failure cap and slice cache | Runs all selected tests by default (`--max-failures` accepts 1 to 100,000; output prints the first 10 failure details). Scales the in-memory slice cache from 512 to 4,096 entries and keeps up to 2,048 passing entries on disk. | Pass `--max-failures <n>` to fail fast, or `--no-cache` / `--clean` to bypass cached verdicts. |

## IDE and LSP (`fuse lsp`)

| Boundary | What Fuse Does | What to Run Instead |
| --- | --- | --- |
| Autocomplete and formatting | Ships navigation, semantic tokens, inlay hints, CodeLens, hover, ILSpy metadata-as-source, call hierarchy, `[introduced]` diagnostics, rename, and deterministic code actions. Does not implement `textDocument/completion` or document formatting. | Use `dotnet format` for formatting, or keep another completion provider if you need autocomplete popups. |
| Dependent loading on large solutions | Uses the persisted `WorkspaceTypeIndex` and `WorkspaceSymbolCatalog` plus synchronous dependent loading for repositories up to 48 projects. On larger cold solutions, downward inheritance queries answer immediately after the first warm index build. | Wait for the initial warm index build once per repository; see [Editor and LSP](/docs/editor). |
| In-memory edits | Returns LSP `WorkspaceEdit` payloads from `textDocument/rename` and `textDocument/codeAction`. The engine never edits files on disk. | Let your editor review and apply the returned `WorkspaceEdit`. |

## Builds, Swarms, and Refactoring

| Boundary | What Fuse Does | What to Run Instead |
| --- | --- | --- |
| Build lock and memory admission | Coordinates locks and machine-wide admission slots only for `fuse build` and `fuse test`. Refuses isolated builds if free memory stays below half the host reserve for 120 s. | Route builds through `fuse build` and `fuse test`, and stop idle processes when memory is low. |
| Virtual Roslyn builds | Skips MSBuild only for named `.csproj` targets with C#-only changes and no custom switches (`-p:`, `-t:`, `-c`, `-f`, `--no-incremental`). | Pass `fuse build --msbuild` to force MSBuild. |
| Swarm, guard, and watch caps | Allows up to 256 workers or judge candidates (2 MB per candidate, 128 MB total diff), 512 slices per plan, 512 live session registrations (256 patterns each), and 256 frozen guards (256 patterns each). `fuse watch` buffers 512 events per subscriber across up to 256 subscribers (64 MB total). | Split large plans or diffs into smaller batches before running `fuse judge` or `fuse swarm land`. |
| AST 3-way merge | Merges disjoint added usings, new type members, and appended statements. Reports a conflict when two edits change the same member. | Resolve the reported member conflict and re-verify the merged slice. |
| Refactoring safety | Previews `fuse refactor` and `fuse fix` by default. `--apply` verifies SHA-256 disk parity before writing and rolls back on failure. Advisory non-C# mentions cap at 50 files up to 512 KB. | Re-run the preview after external edits, and inspect non-C# files separately when more than 50 match. |

> [!WARNING]
> Only commands run through `fuse build` and `fuse test` respect Fuse build locks and memory admission slots. Direct `dotnet build` calls can still contend with a running Fuse build.

## Engine Memory and Large-Tree Thresholds

Fuse scales its memory ceiling dynamically from physical RAM (one quarter, clamped from 768 MB to 32 GB, scaling down across multiple running engines). Set `DOTNET_GCHeapHardLimit` if you need a custom ceiling. When usage stays above the ceiling after shedding caches and compacting, Fuse returns `Busy` instead of growing without bound.

| Threshold (`fuse status`) | Minimum Value | Behavior When Crossed |
| --- | --- | --- |
| Changed C# files in one sync | 300 | Reloads affected projects. Scales upward with memory ceiling and repository size. |
| Changed files for kept-answer reuse | 500 | Skips kept-answer reuse and recomputes. Scales upward with memory ceiling and repository size. |
| Files in reach for binding | 500 | Binds whole projects instead of partial candidates. Scales upward with memory ceiling and repository size. |
| Churned paths in one sync | 2,000 | Re-evaluates the project graph. Scales upward with memory ceiling and repository size. |

Rebuilt in-repo analyzers take effect on the next project reload or after you run `fuse stop`.
