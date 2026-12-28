---
title: Frequently Asked Questions
pageTitle: "Fuse 9.0 FAQ: Agents, Zed LSP, .NET 11, and Comparisons"
description: "Common questions about Fuse 9.0: how it serves both AI coding agents and Zed via fuse lsp, what it costs in memory, why it requires .NET 11, and how it compares to dotnet build, csharp-ls, and Roslyn MCP servers."
section: Proof and Internals
intro: Answers to the most common questions about Fuse 9.0, including how one warm engine now serves both AI coding agents and Zed Editor, what it costs, and how it differs from dotnet build, standalone language servers, and MCP tools.
audienceFor: developers deciding whether Fuse fits their .NET or full-stack workflow and how it relates to tools they already use.
audienceAfter: "you know whether Fuse can replace your standalone C# language server, how it works alongside your agent harnesses, and what its exact requirements and trade-offs are."
dateModified: "2026-12-28"
---

## About Fuse

### What is Fuse?

Fuse is one warm `.NET 11` and frontend workspace engine shared by AI coding agents and editors. It keeps your C# solution, TypeScript and Svelte 5 packages, symbol graph, and cross-stack API contracts warm in one background daemon (`fuse-engine.dll`) per repository. Agents get introduced-only errors, affected shadow-copy tests, multi-hop code intelligence, and end-to-end swarm orchestration; editors connect to the exact same daemon via `fuse lsp` (LSP 3.17).

### Is Fuse for AI agents or for people in an editor?

Both. Earlier versions focused exclusively on AI agent hooks and CLI commands, while Fuse 9.0 adds a review-first LSP 3.17 language server (`fuse lsp`) and native Zed extension (`extensions/zed-fuse`) directly on top of the same `Fuse.Engine` daemon. You no longer need to pay double RAM to run a standalone Roslyn or `csharp-ls` server while agents work in the same repository.

### What does Fuse cost?

Primarily memory while the engine stays warm (it exits automatically after 30 idle minutes, or after 5 minutes if another engine needs memory). In the Fuse 9.0.0 benchmarks on a 125 GiB Linux workstation, idle working set was **641 MB** on NodaTime, **736 MB** on Polly, **1,036 MB** on Jellyfin (41 projects), and **681 MB** idle in LSP mode on 263-project OrchardCore (vs 2,179 MB for `csharp-ls`). On smaller laptops, Fuse scales its ceiling automatically from physical RAM (768 MB up to 32 GB), and `fuse slim` compacts transient caches on demand.

### Why does Fuse 9.0 require the .NET 11 SDK?

Fuse 9.0 targets `.NET 11` (`net11.0`) to use `.NET 11` runtime and Roslyn performance improvements, ReadyToRun `fuse-engine.dll` packaging, multithreaded MSBuild coalescing (`-mt`), and `--collect-test-map` coverage-assisted test selection. Your own repositories and projects can continue targeting any older framework (`net8.0`, `net9.0`, `net10.0`, `netstandard2.0`, etc.).

### Does Fuse need configuration?

No. Run `fuse init` once for agent hooks, or point Zed at `extensions/zed-fuse` / `fuse lsp`. A repository-root `.fuseignore` file is optional and only excludes paths such as vendored fixture projects.

### Does Fuse send code or telemetry anywhere?

No. Everything runs locally. Fuse collects zero telemetry, makes zero network calls of its own, and writes your working tree only when you explicitly run `fuse refactor --apply`, `fuse fix --apply`, `fuse gate --autofix`, or `fuse swarm land --apply`.

### Does Fuse check TypeScript and Svelte without a .NET backend?

Yes. Frontend-only repositories need no `.csproj` files, and pure `.NET` repositories start zero Node.js processes. See [Frontend and Contracts](/docs/frontend).

## Fuse and Other Tools

| Tool Category | Examples | Where Fuse Differs |
| --- | --- | --- |
| Standalone C# LSP servers | `csharp-ls`, Microsoft Roslyn LSP, OmniSharp | Fuse shares one warm daemon across both `fuse lsp` and all AI agent checks/tests, persists disk caches for 3.67 s restarts on 263-project OrchardCore (vs 51.8 s for `csharp-ls`), tags `[introduced]` HEAD-delta diagnostics, adds clickable CodeLens and cross-stack frontend caller links, and runs affected tests and builds. |
| Build commands | `dotnet build`, MSBuild `-clp:ErrorsOnly` | Fuse keeps the solution warm in memory, reports only errors absent from `HEAD` across dependent projects (2.7x to 7.5x faster at the median on NodaTime, Polly, and Jellyfin), and holds locks and admission slots so parallel builds never collide. |
| Roslyn MCP servers | SharpLensMcp, RoselineMCP, Serena | Fuse triggers automatically from hooks after every edit without waiting for the agent to remember a tool, diffs against `HEAD`, serves 12 read-only/mutating MCP tools, and also serves your editor via `fuse lsp`. |
| Test impact analysis | `dotnet-affected`, `dotnet-tia`, NCrunch | Fuse intercepts agent `dotnet test` calls automatically, runs eligible C# edits from shadow copies without MSBuild, supports VSTest and Microsoft.Testing.Platform (xUnit v3), and prints only failures. |

### Can Fuse replace `csharp-ls` or Roslyn LSP in Zed today?

Yes, for review-first navigation, semantic highlighting, inlay hints, clickable CodeLens, downward and upward inheritance, ILSpy metadata-as-source decompilation, cross-stack frontend links, HEAD-delta diagnostics, rename, and quick fixes. If you rely heavily on autocomplete popups while writing boilerplate C# from scratch, note that `textDocument/completion` is not yet included in 9.0.0; see [Editor and LSP (Zed)](/docs/editor) and [Limits](/docs/limits#ide-and-lsp).

### How is Fuse different from `dotnet build`?

`dotnet build` spawns MSBuild and prints every error and warning in the solution. `fuse check` answers from the warm Roslyn workspace and prints only errors your edits introduced since `HEAD`. Fuse does not replace full release builds: `fuse build` runs real MSBuild (with build locking, error-only formatting, and coalescing) whenever you need custom targets or build artifacts.

### Do indexes survive restarts?

Yes. Fuse persists compressed `.zst` syntax indexes, IDE type indexes, workspace symbol catalogs, stored project graphs, HEAD error baselines, and compiled project summaries under the repository's shared state directory, cutting warm restarts sharply across both editor sessions and agent runs.
