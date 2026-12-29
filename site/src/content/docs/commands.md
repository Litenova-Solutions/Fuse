---
title: Commands
pageTitle: Fuse CLI, MCP, and LSP Command Reference
description: Reference for every Fuse command, flag, JSON output, MCP tool, LSP entry point, and exit code, matching fuse --help.
section: Reference
intro: Every Fuse command, flag, exit code, MCP tool, and LSP entry point in one reference. Pass --help to any subcommand to print its usage from the installed binary.
audienceFor: developers, script authors, and agent orchestrators looking up exact command syntax, flags, or exit codes.
audienceAfter: you know every subcommand, option, JSON mode, and exit code Fuse accepts.
dateModified: "2026-12-28"
---

## Exit Codes

| Exit Code | Meaning |
| --- | --- |
| `0` | Clean check, passing tests, clean build, valid preview or apply, `--help`, or `--version`. |
| `1` | Introduced compiler or analyzer errors, failing tests, failed build, or a refactor/fix plan with conflicts or introduced errors. |
| `2` | Usage error or engine refusal (`NotARepository`, `NoProjects`, `RestoreNeeded`, `LoadFailed`, `Timeout`, `InvalidPath`, `Busy`, `Internal`, `SymbolNotFound`, `AmbiguousSymbol`, or disk mismatch on `--apply`). See [Messages and Fixes](/docs/messages). |

> [!NOTE]
> `fuse hook` always exits `0` on internal errors, timeouts, or busy responses so it never interrupts an agent session.

## Setup and Surfaces

### `fuse init` and `fuse uninit`

```bash
fuse init [--instructions]
fuse uninit
```

`fuse init` detects agent harnesses in the repository root and writes Fuse configuration for each. It supports Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, Muse Code, and `.vscode/` MCP, adds `.fuse/` to `.gitignore`, and defaults to Claude Code when no harness exists.

| Flag | Behavior |
| --- | --- |
| `--instructions` | Writes or updates a Fuse section between `<!-- fuse:begin -->` and `<!-- fuse:end -->` in `AGENTS.md` (and `CLAUDE.md` or `GEMINI.md` when present). |

`fuse uninit` removes what `fuse init` wrote, stops the repository's engine, and deletes its local state.

### `fuse lsp`

```bash
fuse lsp [--stdio]
```

Runs the NativeAOT LSP 3.17 stdio server backed by the shared `Fuse.Engine` daemon. It serves semantic tokens, inlay hints, CodeLens, hover, definition (with ILSpy decompilation), declaration, typeDefinition, implementation, cross-stack references, document and workspace symbols, call hierarchy, `[introduced]` diagnostics over `IOpenDocumentOverlay`, and in-memory rename and quick-fix `WorkspaceEdit` plans. See [Editor and LSP (Zed)](/docs/editor).

### `fuse mcp`

```bash
fuse mcp
```

Starts the stdio Model Context Protocol server with 12 tools split by side effect.

| Access | Count | Tools |
| --- | --- | --- |
| Read-only | 6 | `fuse_check`, `fuse_inspect` (`find`, `outline`, `refs`, `path`, `graph`, `impact`, `brief`, `partition`), `fuse_refactor_preview`, `fuse_status`, `fuse_judge`, `fuse_plan` |
| Read-write | 6 | `fuse_test`, `fuse_build`, `fuse_refactor_apply`, `fuse_session`, `fuse_gate`, `fuse_swarm` |

### `fuse hook`

```bash
fuse hook <harness> <event>
```

Internal command invoked by registered harness hooks. It accepts `claude`, `cursor`, `gemini`, `codex`, `copilot`, `opencode`, or `muse` with `post-edit`, `pre-shell`, or `stop`, and reads harness JSON on stdin.

### `fuse --version`

```bash
fuse --version
```

Prints the installed Fuse version.

## Verification and Builds

### `fuse check`

```bash
fuse check [files...] [--max-errors <n>|--all-errors] [--json] [--brief]
```

Reports errors in the working tree that are absent at `HEAD` across C#, TypeScript, JavaScript, Svelte 5, SvelteKit, and ESLint, including broken callers in dependent projects. Directories or globs (`*`, `?`) scope the check to changed sources under them and what they reach (up to 2,000 sources).

| Flag | Behavior |
| --- | --- |
| `--max-errors <n>` | Print at most `n` errors (default `20`). |
| `--all-errors` | Print every error. |
| `--json` | Emit one JSON object per error (with `causedBy` when a session wrote the breaking declaration), then a summary object. |
| `--brief` | Attach repair packets (5-line source windows, candidate members or overloads, missing usings, and interface stubs). |

### `fuse test`

```bash
fuse test [dotnet test arguments] [--all|--failed] [--clean] [--no-cache] [--max-failures <n>]
```

Runs only the .NET and Vitest tests affected by your changes since `HEAD`. Eligible C#-only edits use shadow copies without MSBuild, and Fuse prints only failures.

| Flag | Behavior |
| --- | --- |
| `--all` | Run every test in the named scope, or the whole repository with no scope. |
| `--failed` | Rerun only tests that failed in the last recorded run (cannot combine with other arguments). |
| `--clean` | Clear cached slice results and run fresh processes. |
| `--no-cache` | Neither read nor write cached slice results. |
| `--max-failures <n>` | Stop after `n` failures (default: run every selected test). |

Any other arguments pass unchanged to `dotnet test`.

### `fuse build`

```bash
fuse build [dotnet build arguments] [--max-errors <n>|--all-errors] [--json] [--warnings] [--changed] [--parallel-artifacts] [--msbuild]
```

Verifies eligible C#-only named-project builds inside Roslyn without MSBuild, or runs `dotnet build` with `-nologo -tl:off -v:q`, build locking, coalescing, and concise error output.

| Flag | Behavior |
| --- | --- |
| `--max-errors <n>` / `--all-errors` | Bound or show all errors (default `20`). |
| `--json` | Emit one JSON object per error, then a summary line. |
| `--warnings` | List warnings after errors (default: count only). |
| `--changed` | Build only projects owning changed files and their transitive dependents. |
| `--parallel-artifacts` | Isolate build output under Fuse's state directory with admission slots so overlapping builds do not collide. |
| `--msbuild` | Force `dotnet build` instead of Roslyn verification. |

### `fuse fix`

```bash
fuse fix [paths...] [--session <name>] [--diff] [--apply] [--json]
```

Plans compiler- and ESLint-verified auto-fixes in memory: missing or unused usings, `CS0535` interface stubs, unambiguous distance-1 member typos, and `async` signatures. Preview is the default.

| Flag | Behavior |
| --- | --- |
| `--session <name>` | Restrict fixes to the named session's files and ownership checks. |
| `--diff` | Print a unified diff. |
| `--apply` | Write verified edits to disk after proving error reduction and no conflicts. |
| `--json` | Print the `RefactorPlanReport` JSON object. |

### `fuse gate`

```bash
fuse gate [--session <name>] [--brief] [--autofix] [--test] [--max-failures <n>] [--json]
```

Runs one verification pass for a worker: checks introduced errors in the session's scope, optionally applies auto-fixes with `--autofix`, and runs affected tests with fail-fast `--max-failures` when clean and `--test` is set.

## Code Intelligence

### `fuse find`

```bash
fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]
```

Searches Fuse's syntax and asset indexes without compiling.

| Flag | Behavior |
| --- | --- |
| `--types` | List only top-level C# types. |
| `--derived <baseType>` | List types derived from `<baseType>`. |
| `--project <name>` | Search only the named project. |
| `--all` | Search C#, TypeScript/Svelte, YAML/OpenAPI specs, Markdown docs, and SQL migrations. |
| `--assets <kind>` | Filter to `ts`, `svelte`, `frontend`, `yaml`, `specs`, `markdown`, `docs`, or `sql`. |
| `--docs`, `--specs`, `--sql`, `--frontend` | Shorthands for `--assets markdown`, `yaml`, `sql`, and `frontend`. |
| `--max <n>` | Show at most `n` matches. |

### `fuse outline`

```bash
fuse outline <paths...> [--project <name>] [--types] [--json]
```

Prints namespaces, attributes, XML doc summaries, signatures, and 1-based line numbers for C#, TypeScript, and Svelte files without method bodies. Limits are 200 files in skeleton mode and 1,000 files with `--types`.

### `fuse refs`

```bash
fuse refs (--at <path:line:col> | --symbol <qualified-name>) [--implementations] [--callers [--depth <n>] | --kind <kind>] [--max <n>] [--json]
```

Finds definitions, implementations, overrides, derived types, and semantic references across projects.

| Flag | Behavior |
| --- | --- |
| `--at <path:line:col>` / `--symbol <name>` | Target a symbol by 1-based location or qualified name. |
| `--implementations` | Expand interface implementations, overrides, and derived classes. |
| `--callers [--depth <n>]` | Expand transitive callers backward across call, implementation, and override edges (`depth` `1` to `8`, default `1`). |
| `--kind <kind>` | Filter to `call`, `read`, `write`, `type`, `base`, `attribute`, `using`, or `cref`. |
| `--max <n>` | Return at most `n` references (`1` to `10000`, default `100`). |

### `fuse path`

```bash
fuse path <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>] [--kinds <list>] [--json]
```

Finds shortest cycle-free multi-hop call and dependency paths across projects and interfaces.

| Flag | Behavior |
| --- | --- |
| `--max-depth <n>` | Maximum edges per path (`1` to `16`, default `6`). |
| `--max-paths <n>` | Maximum paths to return (`1` to `25`, default `5`). |
| `--kinds <list>` | Comma-separated edge kinds: `call`, `implementation`, `override`, `type`, `read`, `write`, `attribute`. |

### `fuse graph` and `fuse impact`

```bash
fuse graph [--json]
fuse impact (<paths...> | --symbol <name>) [--json]
```

`fuse graph` prints the project DAG, frontend roots, cross-stack contracts, coupling clusters, and test ownership map. `fuse impact` prints owning projects, transitive dependents, candidate files, affected symbols, non-C# `text-ref` mentions, and affected test projects.

### `fuse refactor`

```bash
fuse refactor rename (--at <path:line:col> | --symbol <name> | --file <path>) --to <new-name> [--keep-file-name] [--overloads] [--in-comments] [--diff] [--apply] [--allow-errors] [--json]
fuse refactor move <source-path...> --to <dest-path> [--no-namespace] [--diff] [--apply] [--allow-errors] [--json]
fuse refactor adjust-namespaces <path...> [--diff] [--apply] [--allow-errors] [--json]
fuse refactor fix-usings <path...> [--diff] [--apply] [--allow-errors] [--json]
fuse refactor batch [--file <manifest.json>] [--diff] [--apply] [--allow-errors] [--json]
```

Plans compiler-verified C# refactorings in memory (preview by default).

| Flag | Behavior |
| --- | --- |
| `--diff` | Print a unified diff, including rename headers. |
| `--apply` | Write edits atomically on the client after SHA-256 verification, rolling back on failure. |
| `--allow-errors` | Allow `--apply` when compiler errors remain and no conflicts exist. Never bypasses hard conflicts such as `SessionOwnership` or `SurfaceGuard`. |
| `--json` | Print the `RefactorPlanReport` JSON object. |

## Plans and Swarms

### `fuse plan`

```bash
fuse plan compile [<planId>] [scopes...] [--workers <n>] [--scope <path>] [--granularity file|project|folder] [--include-generated] [--json]
fuse plan validate <planId> [--json]
fuse plan status <planId> [--rework <sliceId>] [--json]
fuse plan next <planId> [--budget <bytes>] [--json]
fuse plan release <planId> <sliceId> [--reason <text>] [--json]
fuse plan teardown <planId> [--reason <text>] [--json]
```

Compiles scoped files into conflict-free dependency waves (`1` to `256` workers, up to `512` slices), tracks slice states in an append-only ledger, claims ready slices into managed worktree slots with token-budgeted briefs, and tears down pools. See [Plans and Swarms](/docs/swarms).

### `fuse swarm`

```bash
fuse swarm verify <planId> [--wave <n>] [--slice <id>...] [--no-tests] [--json]
fuse swarm land <planId> [--apply] [--no-tests] [--json]
fuse swarm run <planId> --runner <spec> [--workers <n>] [--brief <file>] [--rework <n>] [--post-hook <cmd>] [--stall-seconds <n>] [--timeout-seconds <n>] [--land] [--apply] [--no-tests] [--json]
```

`verify` judges claimed slices in memory via AST 3-way merge and shadow tests. `land` previews (`refs/fuse-plans/<planId>`) or writes (`--apply`) verified slices into the main tree. `run` executes ready slices continuously via `--runner` presets (`agentastic`, `muse`, `opencode`, or `cmd:<executable>`).

### `fuse worktree`

```bash
fuse worktree list [--plan <planId>] [--json]
fuse worktree prune [--plan <planId>] [--force] [--json]
```

Lists managed pool slots reconciled with `git worktree list`, or prunes orphaned slots after releasing their engine overlays. Pass `--force` to also remove registered slots.

### `fuse judge`

```bash
fuse judge (--combine | --race) <patch-or-worktree...> [--bisect] [--test] [--json]
```

Evaluates up to `256` candidate diff files or git worktrees (`128 MB` total diff) in memory. Use `--combine` for AST 3-way merge, `--race` for independent ranking, `--bisect` to isolate failing candidates, and `--test` for shadow testing.

### `fuse partition` and `fuse brief`

```bash
fuse partition [paths...] [--workers <n>] [--emit-sessions <file>] [--emit-guards <file>] [--json]
fuse brief <paths...> [--budget <bytes>] [--json]
```

`fuse partition` groups files into conflict-free waves (`1` to `64` workers, default `8`) without a ledger. `fuse brief` prints a context pack sized between `2048` and `131072` bytes (default `16384`).

### `fuse session` and `fuse watch`

```bash
fuse session begin <name> [--pid <pid>] --paths <pattern> [<pattern>...]
fuse session begin --from <file>
fuse session end <name>
fuse session list [--json]
fuse session guard <name> --freeze <pattern> [<pattern>...]
fuse session guard <name> --unfreeze
fuse watch (--session <name> | --all) [--json]
```

Registers external writers for per-session attribution (4-hour expiry or `--pid` exit), freezes contract declaration patterns against unapproved edits, and streams live check verdicts and guard violations. Writers can also set `FUSE_SESSION=<name>`.

## Engine Control

### `fuse status`, `fuse slim`, `fuse batch`, `fuse stop`

```bash
fuse status [--json]
fuse slim [--json]
fuse batch
fuse stop [--all]
```

| Command | Behavior |
| --- | --- |
| `fuse status [--json]` | Prints engine PID, memory against budget, changed files, active sessions, and large-tree thresholds without starting an engine. |
| `fuse slim [--json]` | Sheds transient caches and runs a compacting Gen2 GC in a running engine without starting one. |
| `fuse batch` | Reads NDJSON `EngineRequest` lines on stdin and streams `EngineResponse` lines in input order over one persistent pipe. |
| `fuse stop [--all]` | Stops this repository's engine (or releases only the current secondary worktree overlay). `--all` stops every running engine. |
