# <img src="site/assets/fuse-icon.svg" alt="Fuse logo" width="32" height="32"> Fuse

[![NuGet](https://img.shields.io/nuget/v/Fuse)](https://www.nuget.org/packages/Fuse)
[![NuGet downloads](https://img.shields.io/nuget/dt/Fuse)](https://www.nuget.org/packages/Fuse)
[![CI](https://github.com/Litenova-Solutions/Fuse/actions/workflows/ci.yml/badge.svg)](https://github.com/Litenova-Solutions/Fuse/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![License](https://img.shields.io/github/license/Litenova-Solutions/Fuse)](https://github.com/Litenova-Solutions/Fuse/blob/main/LICENSE)

Fuse gives AI coding agents a faster .NET build and test loop.

AI agents check their work by running `dotnet build` and `dotnet test`, often dozens of times in one task. Each run is slow, and it prints far more than the agent needs. When several subagents build, the builds use a lot of memory and fail on files that another build locked.

Fuse fixes that. It keeps your solution loaded in the background. After each edit, it tells the agent:

- which compiler errors the edit introduced, 3.4x to 16.9x faster than `dotnet build` at the median on 4 open-source repositories
- which affected tests fail, up to 2.4x faster than `dotnet test`

Run `fuse init` once. After that, the harness, the program your agent runs in (Claude Code, Cursor, Codex and others), runs Fuse by itself.

[Website](https://fuse.codes) | [Documentation](https://fuse.codes/docs/) | [Getting started](https://fuse.codes/docs/getting-started) | [Benchmarks](https://fuse.codes/docs/benchmarks) | [Changelog](https://github.com/Litenova-Solutions/Fuse/blob/main/CHANGELOG.md)

![Fuse's time as a share of the dotnet command it replaces](site/assets/benefits.svg)

## What you get

- **Only introduced errors.** Fuse leaves out every error that was already in HEAD, the commit you have checked out, so the agent does not chase problems it did not cause.
- **Breaks in other projects.** When you rename a method, Fuse lists every broken caller in every project, with the change that broke it.
- **Only affected tests.** Tests the change cannot reach do not run. When only `.cs` files changed, the tests run without a rebuild.
- **Short output.** A check prints at most 20 errors, and a test run prints at most 10 failures, plus one summary line. When the edit is clean, Fuse prints nothing at all.
- **Made for subagents.** All agents and git worktrees in a repository share one engine, with a separate working-tree view for each. Builds through Fuse take turns, so parallel builds do not fail on locked files.
- **Made for judges and workers.** A judge uses `fuse partition` to split files into conflict-free waves and `fuse brief` to hand each worker a token-budgeted context pack, `fuse session guard` to freeze declaration changes under contract paths, and `fuse watch --all --json` to follow every session. Workers register their paths as sessions, repair routine compiler errors with `fuse fix --apply` or `fuse gate --autofix`, and finish with `fuse gate --session <name>`; the orchestrator runs its final check with `FUSE_SESSION=judge`. The judge evaluates patches or worktrees in memory with `fuse judge --combine` (with AST 3-way merge, `--bisect`, and `--test`) or `--race`.
- **Frontend checks.** TypeScript, JavaScript, Svelte 5 and SvelteKit files are checked against HEAD like C#, with warm ESLint and Vitest workers, frontend outlines and references, and cross-stack contracts linking ASP.NET Core endpoints, committed OpenAPI documents and generated TypeScript clients. A frontend check needs Node.js 20 or later and your installed packages; a repository with no frontend code starts no Node.js process. See [Frontend and contracts](https://fuse.codes/docs/frontend).
- **Plans and swarms.** `fuse plan` compiles a task into conflict-free slices in dependency waves, claims each slice into a managed worktree slot with its brief, and records the plan in a persistent ledger. `fuse swarm verify` judges a finished wave in memory, and `fuse swarm land` lands the verified subset in preview first, writing your main tree only with `--apply`. See [Planning and landing swarms](https://fuse.codes/docs/planning).
- **Safe.** If Fuse cannot answer, the hook stays silent and the agent carries on. Fuse never edits your code except when you explicitly run `fuse refactor --apply`, `fuse fix --apply`, or `fuse gate --autofix`. It runs locally and has no telemetry.
- **No configuration.** `fuse init` is the only setup.

## What it costs

- **Memory.** Fuse keeps the loaded projects in memory until it has been idle for 30 minutes. That costs 338 MB to 698 MB once idle in the [benchmarks](https://fuse.codes/docs/benchmarks), up to 1,074 MB while it checks, and more on a machine with more memory. The repository's git worktrees share one engine.
- **Memory pressure.** Fuse sheds transient caches as memory runs short. `fuse slim` asks a running engine to release memory without starting one.
- **A slow first check across projects.** The first edit that affects other projects has to load them. On Jellyfin (40 projects), that took up to 84.8 s. The median signature edit took 133 ms.
- **Many agents, one engine.** Checks and test plans from several sessions run at the same time on pinned generations, each answered about its own edits. A worker without hooks sets `FUSE_SESSION` to its name; the orchestrator sets `FUSE_SESSION=judge` for its final check after the workers finish. A judge can `fuse watch --all --json` every session and route errors by `causedBy`.
- **Not a full build.** Fuse checks C# and frontend sources and picks tests by reading the code, so a few cases still need `fuse build` or `fuse test --all --solution <solution>`. [Limits](https://fuse.codes/docs/limits) lists them.

## Supported harnesses

| Harness | Integration |
| --- | --- |
| Claude Code | Hooks |
| Cursor | Hooks |
| Gemini CLI | Hooks |
| Codex | Hooks |
| GitHub Copilot CLI | Hooks |
| OpenCode | Plugin |
| Muse Code | Plugin bundle, which you install and approve once |
| VS Code agent mode | MCP server, since VS Code runs no hooks |

`fuse init` detects each harness by its folder or file in the repository root. When it finds none, it sets up Claude Code. [Connect your agent](https://fuse.codes/docs/harnesses) lists what it writes for each one.

## Getting started

### Requirements

- Install the .NET 10 SDK.
- Use a git repository with at least one commit.
- For TypeScript or Svelte code, install Node.js 20 or later and the frontend package dependencies. A .NET-only repository needs neither.
- Restore your projects. Fuse never runs `dotnet restore` on its own.

### Install

```bash
dotnet tool install -g Fuse
```

This command installs `fuse` in `~/.dotnet/tools` (`%USERPROFILE%\.dotnet\tools` on Windows). That folder must be on your `PATH` and on your agent's.

### Set up a repository

In the root of your repository, run:

```bash
fuse init
```

```text
wrote .claude/settings.json
wrote .gitignore
fuse: hooks registered by Fuse 8.0.0; after each edit your agent gets the compiler errors the edit introduced, `dotnet test` runs the affected tests, and `dotnet build` prints only its errors
```

That is the whole setup. The agent now hears from Fuse only when an edit introduced an error.

### Try it from the command line

The commands print exactly what the agent receives, so you can try Fuse in a terminal. For example, after renaming `Calc.Add` in a library, `fuse check` lists the callers the rename broke in other projects:

```text
$ fuse check
removed: public int Add(int a, int b) (2 error(s))
App/Program.cs(3,30): error CS1061: 'Calc' does not contain a definition for 'Add' and no accessible extension method 'Add' accepting a first argument of type 'Calc' could be found (are you missing a using directive or an assembly reference?)
Lib.Tests/CalcTests.cs(6,54): error CS1061: 'Calc' does not contain a definition for 'Add' and no accessible extension method 'Add' accepting a first argument of type 'Calc' could be found (are you missing a using directive or an assembly reference?)
fuse: 2 error(s) introduced in 2 file(s) (App, Lib.Tests) in <seconds> s; Lib declarations changed, 2 dependent project(s) checked; tree 9f2c41aa07b3 over 1 changed file(s)
```

| Command | Action |
| --- | --- |
| `fuse init [--instructions]` | Registers Fuse's hooks with the harnesses this repository uses. `--instructions` also adds a Fuse section to `AGENTS.md` |
| `fuse uninit` | Removes what `fuse init` wrote, keeping every other entry, then stops this repository's engine and deletes its state |
| `fuse check [paths...] [--brief]` | Reports the errors your changes introduced since HEAD, in every project. With directories or patterns, it checks one slice. `--brief` attaches compact repair packets |
| `fuse test [args...] [--clean] [--no-cache] [--max-failures <n>]` | Runs the tests affected by your changes. `--clean` clears cached results and runs fresh processes, `--no-cache` bypasses cached results, and `--max-failures` stops after the named number of failures |
| `fuse test --all --project <path> \| --solution <path> [paths] [-c <configuration>] [-f <framework>] [--no-build]` | Runs every test in the named scope |
| `fuse test --failed` | Reruns the tests that failed in the last run |
| `fuse build [args...] [--changed] [--parallel-artifacts] [--msbuild]` | Verifies eligible C#-only leaf builds in the warm Roslyn compilation or coalesces concurrent MSBuild builds; `--changed` builds only changed projects and their dependents, `--parallel-artifacts` isolates build output under machine-wide admission control, and `--msbuild` forces real `dotnet build` |
| `fuse fix [paths...] [--session <name>] [--diff] [--apply] [--json]` | Plans deterministic compiler-verified auto-fixes in memory (missing/unused usings, interface stubs, distance-1 member typos, async signatures). Preview is the default; `--apply` writes verified edits |
| `fuse gate [--session <name>] [--brief] [--autofix] [--test] [--max-failures <n>] [--json]` | Checks the session's files (plus what they reach) when `--session` names one, optionally applies deterministic auto-fixes with `--autofix`, then runs affected tests when clean and `--test` is set; it never marks the session stopped |
| `fuse judge (--combine \| --race) <patch-or-worktree...> [--bisect] [--test] [--json]` | Evaluates candidate patches or worktrees in memory. `--combine` applies them with AST 3-way merge (`--bisect` isolates the maximal green subset on failure, `--test` shadow-tests a clean combined fork); `--race` scores each independently and ranks the results |
| `fuse brief <paths...> [--budget <bytes>] [--json]` | Prints a deterministic, token-budgeted context pack for a worker slice: owned files, project metadata, active guards, ranked external symbol outlines, and owning test fixtures |
| `fuse partition [paths...] [--workers <n>] [--emit-sessions <file>] [--emit-guards <file>] [--json]` | Partitions C# files into conflict-free parallel waves and slices, lifting shared contracts to Wave 0 and optionally writing `sessions.tsv` and `guards.tsv` |
| `fuse plan compile [<planId>] [scopes...] [--workers <n>] [--scope <path>] [--json]` | Compiles a multi-agent plan of conflict-free slices in dependency waves and records it in the plan ledger |
| `fuse plan validate\|status\|next\|teardown <planId> [--json]` | Validates a plan, reports slice states (with `--rework <sliceId>` detail), claims the next ready slice into a managed worktree slot with its brief, or tears its pool down |
| `fuse plan release <planId> <sliceId> [--reason <text>] [--json]` | Releases a claimed slice back to ready and releases its slot overlay |
| `fuse swarm verify <planId> [--wave <n>] [--test] [--bisect] [--json]` | Judges the claimed slices of a wave together in memory and marks each verified or queued for rework |
| `fuse swarm land <planId> [--wave <n>] [--apply] [--force] [--json]` | Previews by default, or with `--apply` writes a verified wave's landed subset to the main working tree |
| `fuse worktree list\|prune [--plan <planId>] [--force] [--json]` | Lists managed worktree pool slots, or prunes slots a crash left behind |
| `fuse graph [--json]` | Prints project references, coupling clusters and test ownership |
| `fuse impact <paths...> [--json]` | Prints the projects, files and test projects the named paths affect |
| `fuse outline <paths...> [--project <name>] [--types] [--json]` | Prints a compact C# outline of the named files, directories, globs or project: namespaces, types and member signatures with attributes, XML doc summaries and 1-based line numbers, without method bodies. `--types` prints one line per type |
| `fuse refs (--at <path:line:col> \| --symbol <name>) [--implementations] [--max <n>] [--json]` | Finds a symbol's definitions, implementations, overrides, derived types and references across the solution |
| `fuse refactor <rename\|move\|adjust-namespaces\|fix-usings\|batch> [--diff] [--apply] [--allow-errors] [--json]` | Plans a compiler-verified refactoring in memory. Preview is the default; `--apply` writes the verified plan, `--diff` prints a unified diff, and `--allow-errors` applies despite compiler errors but never conflicts |
| `fuse slim [--json]` | Asks a running engine to release transient caches and compact memory without starting one |
| `fuse batch` | Processes newline-delimited JSON engine requests and responses over one persistent pipe |
| `fuse status [--json]` | Shows the engine and the changed files |
| `fuse session begin <name> [--pid <pid>] --paths <pattern>...` | Registers an external writer as a session for its paths, so a judge's stop leaves the writer's errors to the writer; `--pid` ends it when that process exits |
| `fuse session begin --from <file>` | Registers every session in a file of name, tab and pattern lines |
| `fuse session list [--json]` | Lists live sessions with their names, process ids, path patterns and time left |
| `fuse session guard <name> (--freeze <pattern>... \| --unfreeze)` | Freezes declaration changes under contract path patterns, or removes the guard's frozen patterns |
| `fuse watch (--session <name> \| --all) [--json]` | Streams check answers and guard violations for one session or every session |
| `fuse session end <name>` | Ends the registration |
| `fuse stop [--all]` | Stops this repository's engine, or every engine. The next command starts a new one |
| `fuse mcp` | Serves `fuse_check`, `fuse_test`, `fuse_build`, `fuse_inspect` and `fuse_refactor` over stdio to an MCP host |

[Getting started](https://fuse.codes/docs/getting-started) shows each command's output and what the hooks send the agent.

## Documentation

- [Getting started](https://fuse.codes/docs/getting-started): set Fuse up in your repository and see what it reports.
- [Commands](https://fuse.codes/docs/commands): every command, its output and its exit codes.
- [Messages and fixes](https://fuse.codes/docs/messages): what each message means when Fuse cannot answer, and the fix.
- [Connect your agent](https://fuse.codes/docs/harnesses): what `fuse init` sets up for each harness, and how an MCP host runs Fuse.
- [Subagents and parallel agents](https://fuse.codes/docs/parallel-agents): several agents in one repository, and what each is told.
- [How it works](https://fuse.codes/docs/how-it-works): how Fuse checks an edit, selects tests and runs them.
- [Limits](https://fuse.codes/docs/limits): what a check cannot see, and what to do about it.
- [Troubleshooting](https://fuse.codes/docs/troubleshooting): why Fuse is silent, slow or failing, and where its logs are.
- [Benchmarks](https://fuse.codes/docs/benchmarks): benchmarked speed and accuracy on 4 repositories.
- [All documentation](https://fuse.codes/docs/)

## Contributing

Report bugs, request features and send pull requests on [GitHub](https://github.com/Litenova-Solutions/Fuse/issues), and ask questions in [Discussions](https://github.com/Litenova-Solutions/Fuse/discussions). [Contributing](https://github.com/Litenova-Solutions/Fuse/blob/main/CONTRIBUTING.md) describes how to build, test and submit a change. Every commit needs a Developer Certificate of Origin sign-off. AI-assisted contributions follow the [AI policy](https://fuse.codes/docs/ai-policy), and everyone follows the [code of conduct](https://github.com/Litenova-Solutions/Fuse/blob/main/.github/CODE_OF_CONDUCT.md).

To report a vulnerability, follow [Security](https://github.com/Litenova-Solutions/Fuse/blob/main/SECURITY.md) instead of opening a public issue.

## License

Fuse is licensed under the [Apache License 2.0](https://github.com/Litenova-Solutions/Fuse/blob/main/LICENSE).
