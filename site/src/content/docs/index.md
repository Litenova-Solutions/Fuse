---
title: Fuse Documentation
pageTitle: Fuse Documentation
description: One warm .NET 11 and frontend workspace engine shared by AI coding agents and editors (fuse lsp for Zed). Install Fuse, wire agent hooks, connect Zed, and verify parallel swarms.
section: Start
intro: Fuse keeps your .NET 11 solution, TypeScript and Svelte packages, symbol graph, and cross-stack API contracts compiled in one background engine per repository. Your AI coding agents and your editor (via fuse lsp) share that single running engine instead of fighting over locks or loading duplicate Roslyn workspaces.
audienceFor: anyone new to Fuse, whether you are wiring AI coding agents, replacing stock Roslyn or csharp-ls in Zed, evaluating Fuse on a large monorepo, or contributing to the engine.
audienceAfter: you understand what Fuse does, what it costs, the terms the documentation uses, and which page answers your next question. To install it, continue to Getting Started.
dateModified: "2026-12-28"
---

## Problem

Modern repositories now run two heavy compiler workloads on the same machine: AI coding agents running dozens of full builds, type-checks, linters, and test suites in a single task, and your editor running its own standalone C# language server.

- **Every agent build starts cold and floods context.** A full build lists pre-existing warnings and errors beside new ones, and `dotnet test` runs unaffected tests and prints passing suites.
- **Standalone C# language servers duplicate the whole solution in RAM.** Running `csharp-ls` or Roslyn LSP beside agent builds loads a second copy of every project, offers no HEAD-delta filtering, and takes tens of seconds to restart on large solutions.
- **Parallel subagents collide and break API contracts.** Concurrent builds lock `bin` and `obj`, exhaust host memory, and let ASP.NET Core DTO changes drift from OpenAPI specs and generated TypeScript clients.

## Capabilities

Fuse runs a single persistent daemon (`fuse-engine.dll`, ReadyToRun on `.NET 11`) per repository, reached by the NativeAOT `fuse` client over a named pipe.

- **Head-diffed full-stack checks (`fuse check`).** Compares the working tree against `HEAD` and reports only introduced errors across C#, TypeScript, JavaScript, Svelte 5, SvelteKit, and flat-config ESLint, naming the declaration change that broke callers in dependent projects.
- **Affected shadow-copy tests (`fuse test`).** Selects only the tests reachable from your changes and runs C#-only edits from shadow copies without MSBuild, plus affected frontend specs in a warm Vitest worker.
- **Review-first LSP 3.17 language server (`fuse lsp`).** Connects Zed (via `extensions/zed-fuse`) or any LSP 3.17 editor to the exact same engine PID with semantic tokens, inlay hints, individually clickable CodeLens, downward and upward inheritance navigation, ILSpy metadata-as-source decompilation, cross-stack frontend caller links, and `[introduced]` diagnostics.
- **Code intelligence and verified refactoring.** `fuse find --all`, `fuse outline`, `fuse refs --callers --depth`, `fuse path`, `fuse impact`, `fuse refactor`, and `fuse fix` answer from warm syntax, semantic-edge, and non-C# asset indexes.
- **Parallel agents and swarms.** Up to 512 live sessions and 256 workers share one engine across git worktrees, with compiled wave plans (`fuse plan`), work-stealing DAG execution (`fuse swarm run`), AST 3-way verification (`fuse swarm verify`), and preview-first landing (`fuse swarm land`).
- **Safe and local.** Zero telemetry, zero network calls, zero configuration files required. Hooks stay silent on internal errors so they never break an agent session, and Fuse writes your working tree only when you explicitly pass `--apply` or `--autofix`.

## Costs

- **Memory.** The engine holds loaded projects in memory until 30 idle minutes pass (or 5 minutes when another engine needs memory). In the Fuse 9.0.0 benchmarks on a 125 GiB Linux workstation, idle working set was 641 MB on NodaTime, 736 MB on Polly, 1,036 MB on Jellyfin (41 projects), and 681 MB idle in LSP mode (3,735 MB after 150-project signature checks) on 263-project OrchardCore. On smaller hosts the engine scales its ceiling down proportionally to physical RAM (from 768 MB up to 32 GB).
- **Cold cross-project loads.** The first declaration edit that reaches unloaded dependent projects pays to load them. Warm persisted disk caches (`.zst` type index, symbol catalog, syntax index, and project summaries) cut cold restarts sharply on subsequent runs (3.67 s on 263-project OrchardCore).
- **Not a full build.** Source and contract checks skip custom MSBuild targets, IL weaving, and browser test suites. See [Limits](/docs/limits) for when to run `fuse build` or `fuse test --all`.

## Words

The documentation uses one word per concept:

Working tree
: Your files as they sit on disk, including uncommitted edits.

HEAD
: The git commit currently checked out. Fuse compares the working tree against `HEAD`.

Introduced
: An error present in the working tree that is absent at `HEAD`. Fuse reports only introduced errors.

Declaration
: Any surface other code can reference: a type, method signature, property, field, or `using` directive. Editing inside a method body is not a declaration change.

Dependent project
: A project that references another project directly or transitively.

Harness
: The application hosting an AI coding agent, such as Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, or Muse Code.

Hook
: A command a harness executes on an event: `post-edit`, `pre-shell`, or `stop`.

Engine
: The background `.NET 11` daemon (`fuse-engine.dll`), one per repository (shared across git worktrees), that serves every CLI command, hook, MCP call, and `fuse lsp` editor session.

Overlay
: An in-memory per-client unsaved document map (`IOpenDocumentOverlay`) so editor typing never leaks into disk-backed agent sessions.

Contract
: The link connecting an ASP.NET Core endpoint and its DTO types, its committed OpenAPI document, and its generated TypeScript client.

Plan, slice, worktree slot
: A compiled multi-agent plan splits a scope into conflict-free slices ordered in dependency waves; each claimed slice runs inside a managed git worktree slot under Fuse's local state directory.

## Find Your Page

- **Install and run your first check:** [Getting Started](/docs/getting-started)
- **Use Fuse as your C# / full-stack language server in Zed:** [Editor and LSP (Zed)](/docs/editor)
- **See what `fuse init` configures for each AI harness:** [Connect Your Agent](/docs/harnesses)
- **Search symbols, trace multi-hop call paths, and verify refactorings:** [Code Intelligence and Refactoring](/docs/code-intelligence)
- **Check TypeScript, Svelte 5, ESLint, Vitest, and OpenAPI contracts:** [Frontend and Contracts](/docs/frontend)
- **Orchestrate parallel subagents, plans, and worktree swarms:** [Parallel Agents and Swarms](/docs/swarms)
- **Read measured numbers on .NET 11 across 4 OSS repos:** [Benchmarks](/docs/benchmarks)
- **Look up every command, flag, and exit code:** [Commands](/docs/commands)

## Requirements

- **.NET 11 SDK** installed on `PATH` (your target projects can still target older TFMs such as `net8.0`, `net9.0`, `net10.0`, or `netstandard2.0`).
- **Git repository** with at least one commit (`HEAD`).
- **Restored `.NET` projects.** Fuse never runs `dotnet restore` in your main working tree; if a project lacks `obj/project.assets.json`, Fuse prints the exact restore command.
- **Node.js 20 or later** and installed `node_modules` only when checking TypeScript or Svelte packages.
- **Windows, Linux, or macOS.** CI builds, tests, and packages NativeAOT clients across `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `linux-musl-x64`, `linux-musl-arm64`, and portable `any`.
