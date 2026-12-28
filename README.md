# <img src="site/assets/fuse-icon.svg" alt="Fuse logo" width="32" height="32"> Fuse

[![NuGet](https://img.shields.io/nuget/v/Fuse)](https://www.nuget.org/packages/Fuse)
[![NuGet downloads](https://img.shields.io/nuget/dt/Fuse)](https://www.nuget.org/packages/Fuse)
[![CI](https://github.com/Litenova-Solutions/Fuse/actions/workflows/ci.yml/badge.svg)](https://github.com/Litenova-Solutions/Fuse/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![License](https://img.shields.io/github/license/Litenova-Solutions/Fuse)](https://github.com/Litenova-Solutions/Fuse/blob/main/LICENSE)

Fuse is a warm workspace, verification, code-intelligence, review-first IDE language server, and swarm engine for .NET, TypeScript and Svelte repositories.

AI agents verify their work by running full builds, type-checks, linters and test suites dozens of times in one task. Each run cold-starts from disk and floods context with pre-existing warnings and passing tests. When parallel subagents work at once, concurrent builds fight over locked files, exhaust host memory and drift across backend-to-frontend API contracts.

Fuse keeps your .NET solution, frontend packages, symbol graph and workspace assets warm in one background engine per repository. After each edit, it tells the agent:

- which errors the edit introduced since `HEAD` across C#, TypeScript, JavaScript, Svelte 5, SvelteKit and flat-config ESLint, 7.1x to 16.2x faster than `dotnet build` at the median on 4 open-source .NET repositories
- which cross-stack API contracts broke or went stale between ASP.NET Core endpoints, committed OpenAPI documents and generated TypeScript clients
- which affected tests fail, running .NET shadow-copy tests without MSBuild when only `.cs` files changed (1.1x to 17.5x faster than `dotnet test` across all 4 repositories) and rerunning affected frontend specs in warm Vitest
- where symbols, OpenAPI specs, Markdown docs, SQL migrations and multi-hop call paths live without grepping or reading whole files

Run `fuse init` once. After that, the harness your agent runs in (Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, Muse Code, or an MCP host) runs Fuse automatically.

[Website](https://fuse.codes) | [Documentation](https://fuse.codes/docs/) | [Getting started](https://fuse.codes/docs/getting-started) | [Code intelligence](https://fuse.codes/docs/code-intelligence) | [Frontend and contracts](https://fuse.codes/docs/frontend) | [Plans and swarms](https://fuse.codes/docs/planning) | [Benchmarks](https://fuse.codes/docs/benchmarks) | [Changelog](https://github.com/Litenova-Solutions/Fuse/blob/main/CHANGELOG.md)

![Fuse compared with dotnet build and dotnet test across 4 open-source .NET repositories](site/assets/benefits.svg)

## What You Get

### Fast Full-Stack Checks and Tests

- **Only introduced errors.** Fuse subtracts every error and warning already present at `HEAD`, the commit you have checked out, across C#, TypeScript, JavaScript, Svelte 5, SvelteKit and ESLint so the agent never chases problems it did not cause.
- **Cross-project and cross-stack breaks.** Renaming a C# member lists every broken caller across dependent `.csproj` projects with the declaration change that caused it; changing an ASP.NET Core endpoint DTO flags un-regenerated OpenAPI documents and generated TypeScript clients.
- **Only affected tests.** Tests the changed code cannot reach do not run. Eligible `.cs`-only edits run shadow-copy tests without MSBuild, and frontend edits rerun affected specs in a warm Vitest worker.
- **Compact output.** A check prints at most 20 errors and a test run prints at most 10 failures, plus one summary line. When an edit is clean, hooks print nothing at all.

### Code Intelligence and Verified Edits

- **Fast symbol and workspace asset search.** `fuse find` searches declared C# symbols from the syntax index without compiling, and `fuse find --all` (or `--assets`, `--docs`, `--specs`, `--sql`, `--frontend`) searches OpenAPI/YAML specs, Markdown headings, SQL migrations and TypeScript/Svelte exports together.
- **Outlines, transitive callers and multi-hop paths.** `fuse outline` reads C#, TypeScript and Svelte declarations without method bodies (17.1x to 54.0x smaller with `--types`), `fuse refs --callers --depth` expands transitive callers, and `fuse path` traces shortest multi-hop dependency paths across projects and interfaces.
- **Review-first IDE language server (`fuse lsp`).** Connect Zed (via `extensions/zed-fuse`) or any LSP 3.17 editor directly to Fuse's shared warm engine instead of running a separate Roslyn language server. Supports semantic tokens, inlay hints, Code Lens (implementations, references, frontend callers), hover cards, definition (with ILSpy metadata-as-source decompilation for NuGet and .NET BCL types), declaration, typeDefinition, implementation, cross-stack references, document/workspace symbols, call hierarchy, diagnostics tagged with `[introduced]` since `HEAD`, and non-mutating rename and quick-fix workspace edits.
- **Verified refactorings and auto-fixes.** `fuse refactor` and `fuse fix` preview renames, moves, namespace alignments, Roslyn fixes and ESLint fixes in memory, writing files only after verification succeeds and `--apply` is passed.

### Parallel Agents and Swarms

- **One engine across sessions and worktrees.** Up to 256 workers and 512 live sessions across git worktrees share one engine under machine-wide memory and build admission control (up to a 32 GB ceiling on large workstations), with per-session error attribution (`causedBy`) and frozen contract guards (`fuse session guard`).
- **End-to-end plans, DAG execution, verification and landing.** `fuse plan` compiles a task into conflict-free waves and claims managed worktree slots with token-budgeted briefs; `fuse swarm run` executes the compiled DAG across autonomous worker subprocesses with live RAM-gated dispatch and automatic rework loops; `fuse swarm verify` 3-way merges C# and TypeScript slices and runs shadow tests in memory; `fuse swarm land` previews on an integration ref before `--apply` writes your working tree.
- **Safe and zero-configuration.** `fuse init` is the only setup. Internal hook failures stay silent so they never interrupt a session, everything runs locally with no telemetry, and Fuse never modifies your working tree except when you explicitly pass `--apply` or `--autofix`.

## What It Costs

- **Memory.** The engine keeps loaded projects in memory until 30 idle minutes pass. In the 8.1.0 [benchmarks](https://fuse.codes/docs/benchmarks) on a 125 GiB Linux workstation, it held 575 MB to 874 MB once idle and peaked at 1,219 MB during checks and test rounds, scaling its ceiling with physical RAM (up to 32 GB, scaling down when multiple engines share a host). `fuse slim` sheds transient caches on demand.
- **A slow first check across projects.** The first declaration change that reaches unloaded dependent projects pays to load them. On Jellyfin (40 projects), the slowest check took 28.4 s, while warm signature edits took 76 ms at the median.
- **Node.js for frontend packages.** TypeScript, Svelte, ESLint and Vitest checks use your installed `node_modules` packages on Node.js 20 or later. A repository with no frontend package starts no Node.js process, and a frontend-only repository needs no `.csproj`.
- **Not a full build.** Source and contract checks do not execute custom MSBuild targets, bundle assets or drive Playwright browsers, so release gates and browser suites still use `fuse build` or `fuse test --all`. [Limits](https://fuse.codes/docs/limits) lists every case.

## Supported Harnesses

| Harness | Integration |
| --- | --- |
| Claude Code | Hooks |
| Cursor | Hooks |
| Gemini CLI | Hooks |
| Codex | Hooks |
| GitHub Copilot CLI | Hooks |
| OpenCode | Plugin |
| Muse Code | Plugin bundle, installed and approved once |
| VS Code agent mode and MCP hosts | 12-tool MCP server (6 read-only, 6 mutating) |
| Zed and LSP 3.17 editors | `fuse lsp` language server (`extensions/zed-fuse` for Zed) |

`fuse init` detects each harness from its folder or configuration file in the repository root. When it finds none, it sets up Claude Code. [Connect your agent](https://fuse.codes/docs/harnesses) lists what it writes for each harness.

## Getting Started

### Requirements

- Install the .NET 10 SDK (required to install and run the `fuse` tool).
- Use a git repository with at least one commit (`HEAD`).
- For `.NET` projects, run `dotnet restore`. Fuse never restores NuGet packages on your main working tree on its own.
- For TypeScript or Svelte packages, install Node.js 20 or later and your frontend package dependencies. Neither stack requires the other in the repository.

### Install

```bash
dotnet tool install -g Fuse
```

This installs `fuse` in `~/.dotnet/tools` (`%USERPROFILE%\.dotnet\tools` on Windows). Keep that directory on your `PATH` and on your agent's `PATH`.

### Set Up a Repository

In the root of your repository, run:

```bash
fuse init
```

```text
wrote .claude/settings.json
wrote .gitignore
fuse: hooks registered by Fuse 8.1.0; after each edit your agent gets the compiler errors the edit introduced, `dotnet test` runs the affected tests, and `dotnet build` prints only its errors
```

In a frontend-only repository, `fuse init` registers the same hooks to route frontend edits and Vitest runs through `fuse check` and `fuse test`.

### Try It From the Command Line

Every CLI command prints what the agent receives. For example, after renaming `Calc.Add` in a shared library, `fuse check` lists the callers broken in dependent projects:

```text
$ fuse check
removed: public int Add(int a, int b) (2 error(s))
App/Program.cs(3,30): error CS1061: 'Calc' does not contain a definition for 'Add' and no accessible extension method 'Add' accepting a first argument of type 'Calc' could be found (are you missing a using directive or an assembly reference?)
Lib.Tests/CalcTests.cs(6,54): error CS1061: 'Calc' does not contain a definition for 'Add' and no accessible extension method 'Add' accepting a first argument of type 'Calc' could be found (are you missing a using directive or an assembly reference?)
fuse: 2 error(s) introduced in 2 file(s) (App, Lib.Tests) in <seconds> s; Lib declarations changed, 2 dependent project(s) checked; tree 9f2c41aa07b3 over 1 changed file(s)
```

### Setup, Checks, Tests and Builds

| Command | Action |
| --- | --- |
| `fuse init [--instructions]` / `fuse uninit` | Registers or removes harness hooks and MCP entries; `--instructions` writes a Fuse usage block to `AGENTS.md` |
| `fuse check [paths...] [--brief]` | Reports errors introduced since `HEAD` across C#, TypeScript, Svelte and ESLint; `--brief` attaches compact repair packets |
| `fuse test [args...] [--all \| --failed]` | Runs affected .NET and Vitest tests, reruns `--failed` tests, or runs `--all` within a named `--project` or `--solution` |
| `fuse build [args...] [--changed] [--parallel-artifacts] [--msbuild]` | Verifies eligible C# builds in warm Roslyn or coalesces MSBuild runs under machine-wide admission control |
| `fuse fix [paths...] [--diff] [--apply]` | Previews compiler- and ESLint-verified auto-fixes in memory; `--apply` writes verified edits |
| `fuse gate [--session <name>] [--autofix] [--test]` | Checks a worker session's scope, optionally applies verified auto-fixes, and runs affected tests when clean |

### Code Intelligence, Graph and Refactoring

| Command | Action |
| --- | --- |
| `fuse find <query> [--all \| --assets \| --docs \| --specs \| --sql \| --frontend]` | Searches C# symbol declarations from the syntax index and non-C# workspace assets without compiling |
| `fuse outline <paths...> [--project <name>] [--types]` | Prints compact C#, TypeScript and Svelte declarations with line numbers and without method bodies |
| `fuse refs (--at <path:line:col> \| --symbol <name>) [--callers [--depth <N>]]` | Finds definitions, implementations, overrides, references and transitive callers across projects |
| `fuse path <from> <to> [--max-depth <N>] [--max-paths <N>]` | Traces shortest multi-hop semantic call, inheritance and interface paths across projects |
| `fuse graph [--json]` / `fuse impact (<paths...> \| --symbol <name>)` | Prints project and frontend dependency graphs, cross-stack contract links, test owners, and affected projects, files, non-C# text mentions and test projects |
| `fuse refactor <rename\|move\|adjust-namespaces\|fix-usings\|batch> [--apply]` | Plans compiler-verified C# refactorings in memory; `--apply` writes atomically when clean |

### Plans, Swarms and Judging

| Command | Action |
| --- | --- |
| `fuse plan compile\|validate\|status\|next\|release\|teardown` | Compiles conflict-free slices in dependency waves, tracks state in an append-only ledger, and claims managed worktree slots |
| `fuse swarm run <planId> --worker-cmd <cmd> [--max-workers <N>]` | Drives a compiled DAG across managed worktree slots with live RAM-gated dispatch and automatic rework rounds |
| `fuse swarm verify <planId> [--wave <n>] [--json]` | Three-way merges claimed C# and TypeScript slices in memory, runs affected shadow tests and contract checks, and marks rework causes |
| `fuse swarm land <planId> [--apply] [--json]` | Previews verified waves on `refs/fuse-plans/<planId>`, writing your main working tree only with `--apply` |
| `fuse worktree list\|prune [--plan <planId>]` | Lists managed worktree pool slots or prunes slots left behind by a crashed worker |
| `fuse judge (--combine \| --race) <patch-or-worktree...>` | Evaluates candidate diffs or worktrees in memory with AST 3-way merge, `--bisect`, `--test` or independent ranking |
| `fuse partition [paths...]` / `fuse brief <paths...>` | Partitions C#, frontend and contract files into waves without a ledger, or prints a token-budgeted worker context pack |

### Sessions, Engine and MCP

| Command | Action |
| --- | --- |
| `fuse session begin\|refresh\|list\|guard\|end` | Registers or refreshes worker path ownership, lists live sessions, or freezes contract path declarations against unapproved edits |
| `fuse watch (--session <name> \| --all) [--json]` | Streams stored session check answers and frozen-guard violations |
| `fuse status` / `fuse slim` / `fuse stop [--all]` | Reports engine memory, files and sessions; sheds transient caches; or stops running engines |
| `fuse batch` | Processes concurrent NDJSON engine requests over one persistent pipe in input order |
| `fuse mcp` | Serves 6 read-only tools (`fuse_check`, `fuse_inspect`, `fuse_refactor_preview`, `fuse_status`, `fuse_judge`, `fuse_plan`) and 6 mutating tools (`fuse_test`, `fuse_build`, `fuse_refactor_apply`, `fuse_session`, `fuse_gate`, `fuse_swarm`) over stdio |
| `fuse lsp [--stdio]` | Runs the LSP 3.17 stdio language server backed by the repository's shared warm `Fuse.Engine` daemon |

[Commands](https://fuse.codes/docs/commands) documents every option, JSON payload and exit code.

## Documentation

- [Getting started](https://fuse.codes/docs/getting-started): set Fuse up in your repository and see what it reports.
- [Connect your agent](https://fuse.codes/docs/harnesses): what `fuse init` configures for each harness and MCP host.
- [Frontend and contracts](https://fuse.codes/docs/frontend): TypeScript, Svelte 5, SvelteKit, warm ESLint and Vitest, and cross-stack ASP.NET Core to TypeScript contracts.
- [Code intelligence and refactoring](https://fuse.codes/docs/code-intelligence): `fuse find --all`, `fuse outline`, `fuse refs --callers`, `fuse path`, `fuse impact --symbol` and verified refactorings.
- [Subagents and parallel agents](https://fuse.codes/docs/parallel-agents): session attribution, guards and gates across parallel agents.
- [Planning and landing swarms](https://fuse.codes/docs/planning): compiled wave plans, managed worktree slots, in-memory verification and preview-first landing.
- [Best practices](https://fuse.codes/docs/best-practices): commit hygiene, session scoping, shadow-safe tests and `.fuseignore`.
- [Commands](https://fuse.codes/docs/commands): every command, flag, JSON output and exit code.
- [How it works](https://fuse.codes/docs/how-it-works): how Fuse checks edits, selects tests and manages memory.
- [Limits](https://fuse.codes/docs/limits): what a source check cannot see, and when to run a full build or test pass.
- [Messages and fixes](https://fuse.codes/docs/messages): every refusal or advisory message and how to resolve it.
- [Troubleshooting](https://fuse.codes/docs/troubleshooting): silent hooks, slow checks and engine log locations.
- [Benchmarks](https://fuse.codes/docs/benchmarks): measured speed, accuracy and memory across 4 open-source .NET repositories.
- [All documentation](https://fuse.codes/docs/)

## Contributing

Report bugs, request features and send pull requests on [GitHub](https://github.com/Litenova-Solutions/Fuse/issues), and ask questions in [Discussions](https://github.com/Litenova-Solutions/Fuse/discussions). [Contributing](https://github.com/Litenova-Solutions/Fuse/blob/main/CONTRIBUTING.md) describes how to build, test and submit a change. Every commit needs a Developer Certificate of Origin sign-off. AI-assisted contributions follow the [AI policy](https://fuse.codes/docs/ai-policy), and everyone follows the [code of conduct](https://github.com/Litenova-Solutions/Fuse/blob/main/.github/CODE_OF_CONDUCT.md).

To report a vulnerability, follow [Security](https://github.com/Litenova-Solutions/Fuse/blob/main/SECURITY.md) instead of opening a public issue.

## License

Fuse is licensed under the [Apache License 2.0](https://github.com/Litenova-Solutions/Fuse/blob/main/LICENSE).
