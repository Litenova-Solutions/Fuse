---
title: Limits
pageTitle: "Limits: What a Fuse Check, Test Run, or LSP Session Does Not See"
description: "Every deliberate boundary of Fuse 9.0: custom MSBuild targets, warnings, reflection-based tests, IDE/LSP scope, swarm bounds, and memory thresholds, with what to run instead."
section: Proof and Internals
intro: Fuse is faster than full builds and standalone servers because it skips work that is rarely needed edit by edit. This page lists every case Fuse cannot see so you know exactly when to run fuse build or fuse test --all.
audienceFor: developers deciding when a clean Fuse check or test run is sufficient and when a full MSBuild or full test pass is required.
audienceAfter: "you know every boundary across C# checks, frontend checks, test selection, builds, swarms, refactoring, and fuse lsp, plus the exact command that covers each gap."
dateModified: "2026-12-28"
keyPoints:
  - fuse check compares working-tree sources against HEAD from MSBuild evaluation; run fuse build for custom MSBuild targets, IL weaving, build-file edits, or full warnings.
  - fuse test selects tests statically (augmented by .NET 11 --collect-test-map); run fuse test --all over a named scope when tests rely solely on reflection or external configuration.
  - "fuse lsp is review-first in 9.0.0: it ships navigation, semantic tokens, inlay hints, CodeLens, hover, ILSpy decompilation, HEAD-delta diagnostics, rename, and quick fixes, without autocomplete or formatting."
  - Refactoring and swarm landing preview by default and refuse session-ownership, frozen-guard, or stale-contract conflicts strictly.
---

## Scope and Requirements

- **Supported languages:** C# (`.csproj`, `.cs`, `.razor`, `.cshtml`) plus TypeScript, Svelte 5, SvelteKit, and `allowJs`/`checkJs` JavaScript inside discovered frontend roots. Visual Basic and F# projects are not evaluated; build them with `dotnet build`.
- **Skipped projects:** Projects under `.template.config`, unrestored tokenized placeholder projects (`__NAME__`), and paths matched by a repository-root `.fuseignore` are excluded automatically.
- **SDK and git:** Requires the **.NET 11 SDK**, `git` on `PATH`, at least one commit (`HEAD`), and restored projects (Fuse never runs `dotnet restore` in your main tree).
- **Case sensitivity on macOS:** Fuse compares paths case-insensitively on Windows and case-sensitively on Linux and macOS. Pass exact on-disk casing when naming files on macOS.

## What a Check Does Not See

- **Custom MSBuild targets and IL weaving:** Evaluation reads project inputs without executing custom MSBuild targets, out-of-band code generators, or post-compile IL weavers. Run `fuse build` before shipping changes that depend on them.
- **Build configuration diffs:** Both working-tree and `HEAD` views use current `.csproj`, `.props`, `.targets`, `.editorconfig`, and `global.json` files on disk. Run `fuse build` after editing build configuration.
- **Warnings:** `fuse check` reports only errors (compiler errors, warnings elevated to errors, and error-severity analyzer diagnostics). Pass `fuse build --warnings` to inspect non-error warnings.
- **Compilation-wide and timed-out analyzers:** Analyzers get at most 60 seconds per check, and compilation-wide analyzers (>= 150 ms compilation start) are omitted from `post-edit` hooks (running on `fuse check` and `stop`). Compilation-end analyzers run only when whole projects compile (past 500 files in reach) or via `fuse build`.
- **Generated files in `bin`/`obj`:** Fuse reads build-generated files as written by the last build and does not regenerate them; run `fuse build` after changing their inputs.
- **Scoped check and output caps:** A scoped `fuse check` over directories/globs refuses scopes expanding past 2,000 sources. Answers cap at 200 errors by default (printing 20; pass `--max-errors` or `--all-errors`) and 10 cause headers. Repair packets (`--brief`) add candidate fixes for 8 core compiler error IDs (`CS1061`, `CS0117`, `CS1503`, `CS7036`, `CS1501`, `CS1729`, `CS0246`, `CS0535`).
- **Protection-level wording differences:** Because Fuse compiles dependents against source rather than reference assemblies, making a member `private` may report `CS0122` (inaccessible) where MSBuild reports `CS1061` (not found) at the same line and column.
- **Non-C# files outside frontend roots:** Listed in the summary (`N non-C# file(s) changed, which Fuse does not check`) so you run their own tooling.
- **Multi-hop paths and asset indexing bounds:** `fuse path` bounds search to 1 to 16 hops and 1 to 25 paths; `fuse refs --callers --depth` bounds to 1 to 8 hops; `fuse find --all` skips non-C# files larger than 512 KB and reports non-C# `fuse impact` hits as advisory `text-ref` entries.

## Test Selection and Shadow Runs

- **Static reachability:** Tests that invoke code purely through reflection, string type names, or external config may not be selected unless the change reaches an application host or was recorded by `.NET 11` `--collect-test-map`. Run `fuse test --all --solution <solution>` for full verification.
- **Shadow fallback conditions:** Test projects that walk parent directories from `AppContext.BaseDirectory` or `Assembly.Location`, or projects with changed non-`.cs` resources/content since the last build, fall back to MSBuild. Anchor fixture paths with `[CallerFilePath]` ([Best Practices](/docs/best-practices#anchor-test-paths)).
- **Shared external resources:** Parallel `fuse test` runs overlap safely for isolated tests (`WebApplicationFactory`, per-test containers), but tests binding a hardcoded port or fixed database name can collide across workers.
- **Microsoft.Testing.Platform filters:** xUnit v3 and TUnit filter lists cap at 200 test names before widening to whole test classes.
- **Test failures at HEAD:** `fuse test` does not subtract pre-existing test failures at `HEAD`.
- **Fail-fast and slice cache:** Default fail-fast stops at 10 failures (`--max-failures` takes 1 to 100,000). The slice test cache stores up to 512 in-memory and 2,048 on-disk passing verdicts; pass `--no-cache` or `--clean` to bypass.

## IDE and LSP (`fuse lsp`)

- **Review-first focus in 9.0.0:** `fuse lsp` delivers semantic tokens, inlay hints, clickable CodeLens, hover, definition (with ILSpy metadata-as-source), declaration, typeDefinition, implementation, cross-stack references, document/workspace symbols, call hierarchy, `[introduced]` HEAD-delta diagnostics, rename, and deterministic code actions. Full autocomplete lists (`textDocument/completion`) and document formatting are outside 9.0.0 scope.
- **Dependent loading on large solutions:** Downward inheritance queries (`textDocument/implementation` and CodeLens derived counts) rely on the persisted `IdeTypeIndex` plus synchronous dependent loading up to 48 projects; on very large cold solutions (such as 263-project OrchardCore), the persisted index answers immediately once built on the first warm run.
- **In-memory edits only:** `textDocument/rename` and `textDocument/codeAction` return LSP `WorkspaceEdit` payloads for the editor to apply and never mutate files on disk directly.

## Builds, Swarms, and Refactoring

- **Build lock and admission:** Only builds through `fuse build` and `fuse test` take the lock and machine-wide admission slots. If free memory stays below half the host reserve for 120 seconds, isolated builds refuse cleanly instead of OOMing the host.
- **Virtual Roslyn builds:** `fuse build` skips MSBuild only for named `.csproj` targets with C#-only changes and no custom switches (`-p:`, `-t:`, `-c`, `-f`, `--no-incremental`); pass `--msbuild` to force MSBuild.
- **Swarm and plan bounds:** Up to 256 workers/judge candidates (128 MB total diff, 2 MB per candidate), 512 slices per plan, 512 live session registrations (256 patterns each), and 256 frozen guards. `fuse watch` buffers the newest 512 events per subscription (up to 256 subscriptions).
- **AST 3-way merge:** Keeps disjoint added usings, new type members, and appended statements; overlapping edits to the same member report an exact conflict.
- **Refactoring safety:** `fuse refactor` and `fuse fix` preview by default. `--apply` checks SHA-256 disk parity before writing and rolls back completely on failure. Non-C# mentions are advisory only (up to 50 files <= 512 KB).

## Engine Memory and Large-Tree Thresholds

- **Memory budget:** Scales dynamically with physical RAM (one quarter, 768 MB to 32 GB, scaling down across multiple running engines; override via `DOTNET_GCHeapHardLimit`). Past the ceiling after shedding caches and compacting, the engine returns `Busy` instead of growing unboundedly.
- **Large-tree thresholds (`fuse status`):** Past 300 changed C# files in one sync, projects reload; past 500 changed files, kept-answer reuse is skipped; past 500 files in reach, whole projects bind; past 2,000 churned paths, the graph re-evaluates.
- **Rebuilt in-repo analyzers:** Take effect on project reload or after `fuse stop`.
