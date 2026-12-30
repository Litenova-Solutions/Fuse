# <img src="docs/assets/fuse-icon.svg" alt="Fuse logo" width="32" height="32"> Fuse

[![NuGet](https://img.shields.io/nuget/v/Fuse)](https://www.nuget.org/packages/Fuse)
[![NuGet downloads](https://img.shields.io/nuget/dt/Fuse)](https://www.nuget.org/packages/Fuse)
[![CI](https://github.com/Litenova-Solutions/Fuse/actions/workflows/ci.yml/badge.svg)](https://github.com/Litenova-Solutions/Fuse/actions/workflows/ci.yml)
[![.NET 11](https://img.shields.io/badge/.NET-11-0F1B33)](https://dotnet.microsoft.com/download/dotnet/11.0)
[![License](https://img.shields.io/github/license/Litenova-Solutions/Fuse)](https://github.com/Litenova-Solutions/Fuse/blob/main/LICENSE)

One warm `.NET 11` and frontend workspace engine shared by your AI coding agents and your editor.

AI coding agents burn minutes repeating cold `dotnet build`, `tsc`, `eslint`, and `dotnet test` runs while standalone C# language servers (`csharp-ls`, OmniSharp, Roslyn LSP) load a second multi-gigabyte copy of the same solution in RAM. Fuse keeps your C# solution, TypeScript and Svelte 5 packages, symbol graph, and cross-stack API contracts warm in **one shared daemon (`fuse-engine.dll`) per repository**:

- **HEAD-diffed full-stack checks (`fuse check`):** reports only errors introduced since `HEAD` across C#, TypeScript, JavaScript, Svelte 5, SvelteKit, and flat-config ESLint (2.7x to 7.5x faster than `dotnet build` at the median on NodaTime, Polly, and Jellyfin on `.NET 11`, with 0 false greens and 0 false reds across 100 correctness cases).
- **Native LSP 3.17 language server (`fuse lsp`):** native Zed extension (`extensions/zed-fuse`) sharing the exact same engine PID with clickable CodeLens, downward and upward inheritance, ILSpy metadata-as-source decompilation, cross-stack frontend caller links, and `[introduced]` diagnostics. On 263-project OrchardCore, warm-cache LSP restarts take **3.67 s vs 51.8 s** for `csharp-ls 0.30.0` (**14.1x faster**), finding all **413** implementations of `StartupBase` in **6.9 ms** at **681 MB** idle RAM (vs 2,179 MB).
- **Affected shadow-copy tests (`fuse test`):** runs only tests reachable from your edits without MSBuild when only `.cs` files changed (up to 6.5x faster on Polly and 3.5x faster on Jellyfin HEAD, 0 missed failing tests), plus affected specs in warm Vitest.
- **Code intelligence and parallel swarms:** `fuse find --all`, `fuse outline`, `fuse refs --callers`, `fuse path`, verified `fuse refactor`, and end-to-end worktree swarms (`fuse plan`, `fuse swarm run`, `fuse swarm verify`, `fuse swarm land`) scaling to 64 git worktrees in 1 engine PID and 50 simultaneous callers with 0 timeouts or `Busy` refusals.

[Website](https://fuse.codes) | [Documentation](https://fuse.codes/docs) | [Getting Started](https://fuse.codes/docs/getting-started) | [Editor and LSP (Zed)](https://fuse.codes/docs/editor) | [Benchmarks](https://fuse.codes/docs/benchmarks) | [Changelog](https://github.com/Litenova-Solutions/Fuse/blob/main/CHANGELOG.md)

![Fuse 9.0.0 compared with dotnet build, dotnet test, and csharp-ls across NodaTime, Polly, Jellyfin and OrchardCore](docs/assets/benefits.svg)

## Quick Start

**Requirements:** .NET 11 SDK (your repository projects can keep targeting older TFMs), a git repository with at least one commit, restored `.NET` projects, and Node.js 20+ with installed `node_modules` when checking frontend code.

### 1. Install Fuse

```bash
dotnet tool install -g Fuse
```

### 2. Connect Your AI Agents

Run once in your repository root:

```bash
fuse init
```

`fuse init` wires `post-edit`, `pre-shell`, and `stop` hooks for Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, and Muse Code, or `.vscode/mcp.json` for VS Code agent mode. Pass `--instructions` to add a Fuse block to `AGENTS.md`.

### 3. Connect Zed Editor (Optional)

Install Zed's official **C#** extension (and **Svelte** for `.svelte` files) for syntax detection, and install `extensions/zed-fuse/` as a dev extension in Zed. Zed starts `fuse` automatically alongside `roslyn` (keeping `roslyn` autocomplete). To enable CodeLens and make Fuse the sole C# server sharing the exact same `Fuse.Engine` daemon as your agents, disable `roslyn` in Zed `settings.json`:

```json
{
  "code_lens": "on",
  "languages": {
    "CSharp": {
      "language_servers": ["fuse", "!roslyn", "..."]
    }
  }
}
```

See [Editor and LSP (Zed)](https://fuse.codes/docs/editor) for full setup and supported LSP 3.17 capabilities.

## Core Commands

| Area | Commands | Purpose |
| --- | --- | --- |
| Setup & Surfaces | `fuse init [--instructions]`, `fuse uninit`, `fuse lsp`, `fuse mcp` | Register harness hooks, run the LSP 3.17 server for Zed/editors, or serve 12 effect-split MCP tools |
| Checks, Tests & Builds | `fuse check`, `fuse test`, `fuse build`, `fuse fix`, `fuse gate` | Introduced-only full-stack errors, affected shadow-copy & Vitest tests, virtual/coalesced builds, deterministic auto-fixes |
| Code Intelligence | `fuse find`, `fuse outline`, `fuse refs`, `fuse path`, `fuse graph`, `fuse impact`, `fuse refactor` | Syntax and non-C# asset search, body-free outlines, transitive callers, multi-hop paths, blast radius, compiler-verified renames/moves |
| Swarms & Engine | `fuse plan`, `fuse swarm run\|verify\|land`, `fuse judge`, `fuse worktree`, `fuse session`, `fuse watch`, `fuse status`, `fuse slim`, `fuse stop` | Conflict-free dependency waves, continuous DAG execution (`--runner`), AST 3-way verification, preview-first landing, memory management |

See [Commands](https://fuse.codes/docs/commands) for every option, JSON schema, and exit code.

## Supported Harnesses and Editors

| Tool | Integration |
| --- | --- |
| Zed Editor | Native extension (`extensions/zed-fuse`) running `fuse lsp` |
| Any LSP 3.17 editor | `fuse lsp [--stdio]` sharing the repository daemon |
| Claude Code, Cursor, Gemini CLI, Codex, Copilot CLI | Hooks registered by `fuse init` |
| OpenCode, Muse Code | Plugin registered by `fuse init` |
| VS Code agent mode and MCP hosts | 12-tool stdio MCP server (`fuse mcp`: 6 read-only, 6 mutating) |

## What It Costs

- **Memory:** Engine idle RSS was 641 MB (NodaTime), 736 MB (Polly), 1,036 MB (Jellyfin, 41 projects), and 681 MB in LSP mode on 263-project OrchardCore (3,735 MB after 150-project signature checks), auto-scaling its ceiling to 25% of physical RAM (768 MB to 32 GB) and exiting after 30 idle minutes. `fuse slim` compacts transient caches on demand.
- **Cold dependent loads:** First breaking edits touching wide upstream abstractions load affected dependent projects into memory; warm persisted `.zst` indexes keep subsequent restarts fast.
- **Not a full build:** Custom MSBuild targets, IL weaving, and browser test suites still require `fuse build` or `fuse test --all`. See [Limits](https://fuse.codes/docs/limits).

## Documentation

- [Overview](https://fuse.codes/docs/) | [Getting Started](https://fuse.codes/docs/getting-started) | [Editor and LSP (Zed)](https://fuse.codes/docs/editor) | [Connect Your Agent](https://fuse.codes/docs/harnesses)
- [Code Intelligence and Refactoring](https://fuse.codes/docs/code-intelligence) | [Frontend and Contracts](https://fuse.codes/docs/frontend) | [Parallel Agents and Swarms](https://fuse.codes/docs/swarms) | [Best Practices](https://fuse.codes/docs/best-practices)
- [Benchmarks](https://fuse.codes/docs/benchmarks) | [How It Works](https://fuse.codes/docs/how-it-works) | [Limits](https://fuse.codes/docs/limits) | [FAQ](https://fuse.codes/docs/faq)
- [Commands](https://fuse.codes/docs/commands) | [Messages and Fixes](https://fuse.codes/docs/messages) | [Troubleshooting](https://fuse.codes/docs/troubleshooting) | [Architecture](https://fuse.codes/docs/architecture) | [Evals](https://fuse.codes/docs/evals)

## Contributing and License

See [Contributing](https://github.com/Litenova-Solutions/Fuse/blob/main/CONTRIBUTING.md), [AI Policy](https://fuse.codes/docs/ai-policy), [Security](https://github.com/Litenova-Solutions/Fuse/blob/main/SECURITY.md), and [Code of Conduct](https://github.com/Litenova-Solutions/Fuse/blob/main/.github/CODE_OF_CONDUCT.md). Every commit requires a DCO sign-off (`git commit -s`). Licensed under the [Apache License 2.0](https://github.com/Litenova-Solutions/Fuse/blob/main/LICENSE).
