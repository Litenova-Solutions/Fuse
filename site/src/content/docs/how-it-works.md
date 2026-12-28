---
title: How It Works
pageTitle: "How Fuse Works: Architecture, Checking, Test Selection, and LSP"
description: How Fuse separates its NativeAOT client from its ReadyToRun Fuse.Engine daemon, checks only introduced errors against HEAD, selects affected tests without MSBuild, and serves both agents and editors over one shared workspace.
section: Proof and Internals
intro: Fuse splits a fast NativeAOT client from one warm background engine per repository. This page explains the four client surfaces, the 3-lane scheduler, how checks diff against HEAD, how tests run without MSBuild, and how persisted caches keep restarts fast.
audienceFor: developers and contributors who want to understand Fuse's internal model before relying on it or extending it.
audienceAfter: you understand how the client and engine cooperate, why checks avoid full builds, how shadow-copy test runs work, and how Fuse bounds memory across agents and editors.
dateModified: "2026-12-28"
keyPoints:
  - The short-lived fuse executable is a pure NativeAOT client with zero Roslyn or MSBuild dependencies; it connects over a named pipe to one ReadyToRun fuse-engine.dll daemon per repository (keyed by git common directory).
  - "Four client surfaces share that single daemon: CLI commands, harness hooks, the 12-tool MCP server (fuse mcp), and the LSP 3.17 language server (fuse lsp)."
  - A 3-lane priority scheduler (Interactive > Agent > Background) runs concurrent readers on pinned immutable workspace generations while one writer syncs disk changes.
  - Persisted .zst disk caches (syntax index, IDE type index, symbol catalog, project graph, and compiled HEAD summaries) survive engine restarts and are shared across git worktrees.
---

## Process Model and Four Client Surfaces

Every Fuse invocation starts the NativeAOT `fuse` binary (roughly 20 MB native binary with zero Roslyn, MSBuild, or ILSpy assemblies). It locates the repository's git common directory, ensures one `fuse-engine.dll` daemon is listening on its per-user named pipe, and forwards a source-generated JSON request carrying `EngineVersion.Build`. If an older engine build answers, it drains and restarts automatically so `dotnet tool update -g Fuse` works while Fuse is running.

Four surfaces share that one running engine:

1. **CLI (`fuse check`, `fuse test`, `fuse build`, `fuse find`, `fuse refactor`, `fuse plan`, `fuse swarm`, ...):** short-lived commands printing concise human or `--json` output.
2. **Hooks (`fuse hook <harness> <event>`):** thin adapters translating harness JSON payloads (`post-edit`, `pre-shell`, `stop`) into engine requests while guaranteeing exit code `0` on internal errors.
3. **MCP (`fuse mcp`):** stdio Model Context Protocol server exposing 6 read-only and 6 mutating tools for hosts without hooks.
4. **LSP 3.17 (`fuse lsp`):** Content-Length framed JSON-RPC stdio bridge serving Zed and other editors directly from the shared workspace.

### One Writer, Many Readers, Three Priority Lanes

The engine publishes immutable **workspace generations** (each tagged with a 12-hex tree hash). One writer synchronizes file-watcher events and git diffs into a new generation; concurrent readers pin a generation and run in parallel without blocking each other.

Requests enter a 3-lane scheduler:

- **Interactive:** LSP editor queries (`hover`, `codeLens`, `definition`, `implementation`, `declaration`, `semanticTokens`, `inlayHint`) and interactive post-edit/stop hooks. One reader slot stays reserved for interactive work so agent waves never starve your editor.
- **Agent:** CLI commands, MCP calls, refactoring plans, and swarm verification.
- **Background:** HEAD baseline warming, summary emission, and speculative shadow-test warming, yielding immediately whenever foreground work arrives.

## Projects, Compilations, and Persisted Caches

On first contact, Fuse evaluates the repository's `.csproj` files via MSBuild evaluation (without running build targets), builds a project DAG, and writes a stored project graph keyed by file timestamps and `project.assets.json` hashes.

- **Change-cone loading:** Only projects owning changed files and dependents reached by a declaration change load full Roslyn source compilations. Unchanged upstream projects bind against compact **project summaries** (full PE images of their HEAD compilation, including private members and generated code) stored under the shared git common directory.
- **Persisted `.zst` indexes:** Syntax tokens (`syntax-index`), inheritance graphs (`ide-type-index`), workspace symbol catalogs (`ide-symbol-catalog`), and HEAD error baselines persist compressed on disk. Restarting the engine on 263-project OrchardCore restores LSP readiness in 3.67 s instead of evaluating every project cold.
- **Unsaved editor overlays (`IOpenDocumentOverlay`):** Each `fuse lsp` client maintains its own in-memory overlay of open unsaved buffers layered on top of the pinned generation, so typing in Zed updates editor diagnostics and hover instantly without leaking into disk-backed agent checks.

## How Checks Diff Against HEAD

A `fuse check` compares the current working tree against `HEAD` in four steps:

1. **Classify edits:** Parse each changed `.cs` file and compare its declaration surface (types, signatures, bases, attributes, usings) against `HEAD`.
2. **Compute reach:**
   - **Body-only edits** check only the edited file (and in `post-edit` hooks, only the edited method spans).
   - **Declaration edits** query the syntax token and symbol-edge indexes to find every file in the owning project and transitive dependent projects that can be affected, grouping resulting errors under the exact declaration change that caused them.
3. **Run compiler and analyzers:** Compiler diagnostics run immediately; analyzers run within a 60-second per-check budget. Any analyzer whose compilation start takes 150 ms or more on a single file is promoted to **compilation-wide** (run once per project on `fuse check` and `stop`, skipped on `post-edit` hooks so editing stays fast).
4. **Subtract HEAD:** Diagnostics present at `HEAD` (matched by file, ID, and message multiplicity from the persisted HEAD baseline store) are subtracted. Only net-new **introduced** errors return.

For TypeScript, Svelte 5, SvelteKit, and flat-config ESLint, warm Node.js sidecars run the exact same working-tree vs `HEAD` subtraction on every changed frontend file and feed into the same `CompilerError` output.

### Session Attribution

When multiple sessions edit one working tree, Fuse tracks which sessions touched each file. If another session also has dirty files, Fuse verifies attribution via declaration traces or a cached session view so each session receives only the errors its own edits caused (alone or combined) and never chases another worker's half-written file.

## Test Selection and Shadow Runs Without MSBuild

1. **Static reachability + `.NET 11` coverage map:** Fuse diffs changed C# declarations and method bodies against `HEAD` (skipping no-code edits proven equivalent by `BodyEquivalence`), walks callers and polymorphic overrides/implementations across the symbol-edge graph into test projects, and unions any runtime coverage recorded via `.NET 11` `--collect-test-map`.
2. **Container probing:** Test projects referencing `Testcontainers` are skipped with a clear note if neither `docker info` nor `podman info` answers (cached for 5 minutes).
3. **Shadow-copy execution (without MSBuild):** When only `.cs` files changed and the test project does not walk parent directories from `AppContext.BaseDirectory` or `Assembly.Location`, Fuse copies the project's existing build output into a private shadow directory under local state, emits only the changed assemblies in memory directly into that copy, and executes the filtered tests (supporting both VSTest and Microsoft.Testing.Platform / xUnit v3 / TUnit) with zero MSBuild overhead.
4. **Slice test cache & fail-fast:** Content-addressed passing verdicts per test project slice are cached (bypass with `--no-cache` or `--clean`), and runs stop after 10 failures by default (`--max-failures`).

## Builds, Locking, and Machine-Wide Memory Control

- **Per-repository and per-project locks:** Whole-solution `fuse build` serializes on the repository lock; `fuse build --changed` locks only affected project closures so disjoint builds run in parallel.
- **Virtual Roslyn verification and coalescing:** Named-project `fuse build` over C#-only changes verifies in warm Roslyn (`Compilation.Emit(Stream.Null)` + analyzers) with zero MSBuild processes. Requests requiring MSBuild coalesce within a 400 ms window into one `-graph` traversal build (`-mt` on `.NET 11`).
- **Admission control and memory budgets:** One `MachineMemoryBudget` sizes engine ceilings (one quarter of physical RAM, 768 MB to 32 GB, scaling down when multiple engines run concurrently), frontend sidecar pools, MSBuild node counts, and `build-slots` / `test-slots` admission gates from live OS memory and Linux PSI pressure. Under pressure the engine sheds caches in fixed priority order (background work, kept answers, session views, frontend workers, HEAD compilations, idle cone projects) and compacts memory 30 seconds after idle or immediately on `fuse slim`.
