---
title: Fuse Documentation
pageTitle: Fuse Documentation
description: "One shared .NET 11 and frontend engine for AI coding agents and editors via fuse lsp. Install Fuse, wire hooks, connect Zed, and run parallel swarms."
section: Start
intro: Fuse keeps your .NET 11 solution, TypeScript and Svelte packages, symbol graph, and cross-stack API contracts warm in one background engine per repository. Your AI coding agents and your editor (through fuse lsp) share that running engine instead of competing for locks or loading duplicate Roslyn workspaces.
audienceFor: developers setting up AI coding agents, connecting Zed via fuse lsp, evaluating Fuse on a large repository, or contributing to the engine.
audienceAfter: you know what Fuse does, what it costs, the terms these docs use, and which page to read next. To install Fuse, continue to Getting Started.
dateModified: "2026-12-28"
---

## Problem

AI coding agents and standalone C# language servers run overlapping Roslyn and frontend workloads on the same repository:

- **Cold agent builds flood context.** A full build mixes pre-existing errors with new ones, and `dotnet test` runs unaffected suites.
- **Standalone language servers duplicate RAM.** Running `csharp-ls`, OmniSharp, or Roslyn LSP beside agent builds loads a second copy of your solution without `HEAD`-delta filtering.
- **Parallel subagents collide.** Concurrent builds lock `bin` and `obj`, spike memory, and let ASP.NET Core DTO changes drift from OpenAPI specs and generated TypeScript clients.

## What Fuse Provides

Fuse is not a compiler. It hosts Roslyn, TypeScript, and Svelte in one persistent `.NET 11` daemon (`fuse-engine.dll`) per repository, reached by the NativeAOT `fuse` client over a named pipe.

- **Head-diffed checks (`fuse check`).** Compares the working tree against `HEAD` and prints only introduced errors across C#, TypeScript, JavaScript, Svelte 5, SvelteKit, and flat-config ESLint.
- **Affected tests (`fuse test`).** Runs only the tests reachable from your changes. C#-only edits run from shadow copies without MSBuild, and frontend specs run in a warm Vitest worker.
- **LSP 3.17 server (`fuse lsp`).** Connects Zed (`extensions/zed-fuse`) or another LSP 3.17 editor to the same engine PID for navigation, CodeLens, hover, semantic tokens, inlay hints, ILSpy decompilation, and `[introduced]` diagnostics. See [Editor and LSP (Zed)](/docs/editor).
- **Code intelligence and refactoring.** `fuse find`, `fuse outline`, `fuse refs`, `fuse path`, `fuse impact`, `fuse refactor`, and `fuse fix` answer from warm syntax, symbol-edge, and asset indexes. See [Code Intelligence](/docs/code-intelligence).
- **Parallel swarms.** Up to 256 workers share one engine across git worktrees, with compiled wave plans (`fuse plan`), execution (`fuse swarm run`), AST 3-way verification (`fuse swarm verify`), and preview landing (`fuse swarm land`). See [Parallel Agents and Swarms](/docs/swarms).
- **Local defaults.** Fuse sends no telemetry, makes no network calls, and requires no config file. Hooks stay silent on internal errors so they never break an agent session. Fuse edits your working tree only when you pass `--apply` or `--autofix`.

## Costs and Trade-offs

- **Memory.** The engine holds loaded projects until 30 idle minutes pass, or 5 minutes when another engine needs memory. Its ceiling scales to 25 percent of physical RAM, clamped between 768 MB and 32 GB (1 GB fallback). See [Benchmarks](/docs/benchmarks) for measured working sets.
- **Cold cross-project loads.** The first declaration edit reaching unloaded dependent projects pays to load them. Persisted `.zst` caches speed up later restarts; see [How It Works](/docs/how-it-works).
- **Not a full build.** Source and contract checks skip custom MSBuild targets, IL weaving, and browser tests. See [Limits](/docs/limits) for when to run `fuse build` or `fuse test --all`.

## Terms

| Term | Meaning |
| --- | --- |
| **Working tree** | Your files on disk, including uncommitted edits. |
| **HEAD** | The checked-out git commit. Fuse compares the working tree against `HEAD`. |
| **Introduced** | An error present in the working tree that is absent at `HEAD`. Fuse reports only introduced errors. |
| **Declaration** | Any surface other code can reference: a type, method signature, property, field, or `using` directive. Editing a method body is not a declaration change. |
| **Dependent project** | A project that references another project directly or transitively. |
| **Harness** | The host running an AI coding agent, such as Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, or Muse Code. |
| **Hook** | A command a harness runs on `post-edit`, `pre-shell`, or `stop`. |
| **Engine** | The background `.NET 11` daemon (`fuse-engine.dll`), one per repository across git worktrees. |
| **Overlay** | A per-client in-memory map (`IOpenDocumentOverlay`) of unsaved editor buffers that never leaks into disk-backed agent checks. |
| **Contract** | The link between an ASP.NET Core endpoint and its DTO types, its OpenAPI document, and its generated TypeScript client. |
| **Plan, slice, worktree slot** | A compiled plan splits work into conflict-free slices in dependency waves; each slice runs in a managed git worktree slot under Fuse's local state directory. |

## Documentation Map

- [Getting Started](/docs/getting-started): install Fuse, run `fuse init`, and check your first edit.
- [Editor and LSP (Zed)](/docs/editor): connect Zed or another LSP 3.17 editor to `fuse lsp`.
- [Connect Your Agent](/docs/harnesses): see the files `fuse init` writes for each harness and MCP host.
- [Code Intelligence](/docs/code-intelligence): search symbols, trace call paths, and preview refactors.
- [Frontend and Contracts](/docs/frontend): check TypeScript, Svelte 5, ESLint, Vitest, and OpenAPI contracts.
- [Parallel Agents and Swarms](/docs/swarms): plan, isolate, verify, and land parallel worker slices.
- [How It Works](/docs/how-it-works): read about the daemon, 3-lane scheduler, `HEAD` diff, and `.zst` caches.
- [Benchmarks](/docs/benchmarks): view measured latency, restart time, and memory figures.
- [Commands](/docs/commands): look up every command, flag, and exit code.

## Requirements

- **.NET 11 SDK** on `PATH`. Your target projects can still target `net8.0`, `net9.0`, `net10.0`, or `netstandard2.0`.
- **Git repository** with at least one commit (`HEAD`).
- **Restored `.NET` projects.** Fuse never runs `dotnet restore` in your main working tree. If `obj/project.assets.json` is missing, Fuse prints the restore command.
- **Node.js 20 or later** and installed `node_modules` only for TypeScript or Svelte checks.
- **Supported platforms:** `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `linux-musl-x64`, `linux-musl-arm64`, and portable `any`.
