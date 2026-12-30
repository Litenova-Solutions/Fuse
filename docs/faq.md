---
title: Frequently Asked Questions
pageTitle: "Fuse FAQ: Agents, Zed LSP, .NET 11, and Comparisons"
description: "Common questions about Fuse: shared agent and editor daemon, memory use, .NET 11 requirement, privacy, and comparisons with dotnet build and csharp-ls."
section: Proof and Internals
intro: Answers to common questions about how Fuse serves AI coding agents and editors from one warm engine, what it costs, and how it compares to other tools.
audienceFor: developers deciding whether Fuse fits their .NET or full-stack workflow and how it relates to tools they already use.
audienceAfter: "you know how Fuse works alongside your agent harnesses and editor, what it requires, and where it differs from alternatives."
dateModified: "2026-12-30"
---

## About Fuse

### What is Fuse?

Fuse is one warm .NET 11 and frontend workspace engine shared by AI coding agents and editors. It keeps your C# solution, TypeScript and Svelte 5 packages, symbol graph, and cross-stack API contracts warm in one background daemon (`fuse-engine.dll`) per repository. Agents receive introduced errors, affected shadow-copy tests, code intelligence, and swarm orchestration; editors connect to the same daemon through `fuse lsp`.

### Is Fuse for AI agents or for people in an editor?

Both. You can run agent hooks and CLI commands alongside `fuse lsp` in Zed (`extensions/zed-fuse`) on top of the same `Fuse.Engine` daemon. That avoids paying memory twice for a standalone C# language server while agents work in the same repository.

### What does Fuse cost?

Fuse costs memory while the engine stays warm. Idle engines exit automatically after 30 minutes to 2 hours depending on cold workspace load time, or after 5 minutes when another engine needs memory. Fuse scales its memory ceiling automatically from physical RAM (768 MB to 32 GB), and `fuse slim` compacts caches on demand.

For measured idle RAM, check latency, and restart timings across benchmark repositories, see [Benchmarks](/docs/benchmarks).

### Why does Fuse require the .NET 11 SDK?

Fuse targets `net11.0` to use .NET 11 runtime and Roslyn improvements, ReadyToRun `fuse-engine.dll` packaging, multithreaded MSBuild coalescing (`-mt`), and `--collect-test-map` coverage-assisted test selection. Your own repositories can target any framework (`net8.0`, `net9.0`, `net10.0`, `netstandard2.0`, or older).

### Does Fuse need configuration?

No. Run `fuse init` once to register agent hooks, or point your editor at `fuse lsp` (`extensions/zed-fuse` for Zed). An optional repository-root `.fuseignore` file only excludes paths such as vendored fixture projects.

### Does Fuse send code or telemetry anywhere?

No. Fuse runs locally, sends no telemetry, and makes no network calls of its own. It writes to your working tree only when you explicitly run `fuse refactor --apply`, `fuse fix --apply`, `fuse gate --autofix`, or `fuse swarm land --apply`.

### Does Fuse check TypeScript and Svelte without a .NET backend?

Yes. Frontend-only repositories need no `.csproj` files, and .NET-only repositories start no Node.js sidecar processes. See [Frontend and Contracts](/docs/frontend).

## Fuse and Other Tools

| Tool Category | Examples | Where Fuse Differs |
| --- | --- | --- |
| Standalone C# LSP servers | `csharp-ls`, Microsoft Roslyn LSP, OmniSharp | Shares one warm daemon across `fuse lsp` and agent checks or tests, persists `.zst` disk caches for fast restarts, tags `[introduced]` HEAD-delta diagnostics, adds CodeLens and cross-stack caller links, and runs affected tests and builds. |
| Build commands | `dotnet build`, MSBuild `-clp:ErrorsOnly` | Keeps the solution warm in memory, reports only errors absent from `HEAD` across dependent projects, and holds build locks and memory admission slots so parallel builds do not collide. |
| Roslyn MCP servers | SharpLensMcp, RoselineMCP, Serena | Runs automatically from hooks after each edit without waiting for the agent to call a tool, diffs against `HEAD`, exposes 12 MCP tools, and serves your editor through `fuse lsp`. |
| Test impact analysis | `dotnet-affected`, `dotnet-tia`, NCrunch | Intercepts agent `dotnet test` calls automatically, runs eligible C# edits from shadow copies without MSBuild, supports VSTest and Microsoft.Testing.Platform (xUnit v3 and TUnit), and prints only failures. |

For exact side-by-side timing and memory comparisons against `dotnet build` and `csharp-ls`, see [Benchmarks](/docs/benchmarks).

### Can Fuse replace `csharp-ls` or Roslyn LSP in Zed?

Yes, for navigation, semantic tokens, inlay hints, CodeLens, upward and downward inheritance, ILSpy metadata-as-source, cross-stack frontend links, HEAD-delta diagnostics, rename, and deterministic code actions. Autocomplete (`textDocument/completion`) and document formatting are not implemented. By default Zed runs `fuse` alongside `roslyn` (preserving `roslyn` autocomplete and formatting), or you can disable `roslyn` with `"!roslyn"` to run Fuse alone on one shared engine. See [Editor and LSP](/docs/editor) and [Limits](/docs/limits#ide-and-lsp-fuse-lsp).

### How is Fuse different from `dotnet build`?

`dotnet build` runs MSBuild and prints every error and warning in the solution. `fuse check` answers from the warm Roslyn workspace and prints only errors introduced since `HEAD`. Run `fuse build` whenever you need MSBuild targets, build artifacts, or warnings; it adds build locking, error-only output, and coalescing.

### Do indexes survive restarts?

Yes. Fuse persists compressed `.zst` syntax indexes, `WorkspaceTypeIndex`, `WorkspaceSymbolCatalog`, stored project graphs, HEAD error baselines, and compiled project summaries in the repository's shared state directory. Subsequent restarts load those caches instead of rebuilding them from scratch.
