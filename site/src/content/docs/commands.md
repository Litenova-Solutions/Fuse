---
title: Commands
pageTitle: Fuse CLI, MCP, and LSP Command Reference
description: Complete reference for every Fuse 9.0 command, option, JSON output, MCP tool, LSP server flag, and exit code, synchronized directly with fuse --help.
section: Reference
intro: Every Fuse command, option, exit code, MCP tool, and LSP entry point in one reference. Pass --help to any subcommand to print its usage directly from the installed binary.
audienceFor: developers, script authors, and agent orchestrators looking up exact command syntax, flags, or exit codes.
audienceAfter: you know every subcommand, option, JSON mode, and exit code Fuse 9.0 accepts.
dateModified: "2026-12-28"
---

## Exit Codes

| Exit Code | Meaning |
| --- | --- |
| `0` | Clean check, passing tests, clean build, valid preview/apply, or `--help` / `--version`. |
| `1` | Introduced compiler/analyzer errors, failing tests, failed build, or a refactor/fix plan with conflicts or introduced errors. |
| `2` | Usage error or engine refusal (`NotARepository`, `NoProjects`, `RestoreNeeded`, `LoadFailed`, `Timeout`, `InvalidPath`, `Busy`, `Internal`, or disk mismatch on `--apply`). See [Messages and Fixes](/docs/messages). |

Hooks (`fuse hook`) always exit `0` on internal errors, timeouts, or busy responses so they never break an agent session.

## Setup and Surfaces

### `fuse init` and `fuse uninit`

```bash
fuse init [--instructions]
fuse uninit
```

- `fuse init` detects agent harnesses in the repository root (Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, Muse Code, and `.vscode/` MCP), writes Fuse entries for each, and adds `.fuse/` to `.gitignore`. Defaults to Claude Code when no harness is present.
- `--instructions` also writes or updates a compact Fuse guide between `<!-- fuse:begin -->` and `<!-- fuse:end -->` in `AGENTS.md` (plus `CLAUDE.md` and `GEMINI.md` when present).
- `fuse uninit` removes what `fuse init` wrote, stops the repository's engine, and deletes its local state.

### `fuse lsp`

```bash
fuse lsp [--stdio]
```

Runs the NativeAOT Content-Length framed LSP 3.17 stdio language server backed by the repository's shared warm `Fuse.Engine` daemon. Serves semantic tokens (`/full`, `/full/delta`, `/range`), inlay hints, individually clickable CodeLens (`editor.action.showReferences`), hover cards, definition (with ILSpy metadata-as-source decompilation), declaration (base types/members), typeDefinition, implementation (transitive derived types/overrides), cross-stack references, document/workspace symbols, call hierarchy, `[introduced]` HEAD-delta diagnostics over `IOpenDocumentOverlay`, and in-memory rename and quick-fix `WorkspaceEdit` plans. See [Editor and LSP (Zed)](/docs/editor).

### `fuse mcp`

```bash
fuse mcp
```

Starts the stdio Model Context Protocol server exposing 12 tools strictly partitioned by side effect:

- **Read-only (6):** `fuse_check`, `fuse_inspect` (`find`, `outline`, `refs`, `path`, `graph`, `impact`, `brief`, `partition`), `fuse_refactor_preview`, `fuse_status`, `fuse_judge`, `fuse_plan`.
- **Mutating (6):** `fuse_test`, `fuse_build`, `fuse_refactor_apply`, `fuse_session`, `fuse_gate`, `fuse_swarm`.

### `fuse hook`

```bash
fuse hook <harness> <event>
```

Internal entry point invoked by registered harness hooks (`claude`, `cursor`, `gemini`, `codex`, `copilot`, `opencode`, `muse` with `post-edit`, `pre-shell`, or `stop`). Reads harness JSON on stdin.

### `fuse --version`

```bash
fuse --version
```

Prints the installed Fuse version.

## Checks, Tests, Builds, and Gates

### `fuse check`

```bash
fuse check [files...] [--max-errors <n>|--all-errors] [--json] [--brief]
```

Reports errors present in the working tree that are absent at `HEAD` across C#, TypeScript, JavaScript, Svelte 5, SvelteKit, and ESLint, including callers broken in dependent projects. Naming directories or globs (`*`, `?`) scopes the check to changed sources under them and what they reach (up to 2,000 sources).

- `--max-errors <n>`: print at most `n` errors (default `20`).
- `--all-errors`: print every error.
- `--json`: emit one JSON object per error (including `causedBy` when one session wrote the breaking declaration), ending with a JSON summary object.
- `--brief`: attach compact repair packets (5-line source windows, candidate members/overloads, missing usings, and interface stubs).

### `fuse test`

```bash
fuse test [dotnet test arguments] [--all|--failed] [--clean] [--no-cache] [--max-failures <n>]
```

Runs only the `.NET` and Vitest tests affected by your changes against `HEAD`, using shadow copies (without MSBuild) for eligible `.cs`-only edits and printing only failures.

- `--all`: run every test in the named scope (or the whole repository with no scope).
- `--failed`: rerun only tests that failed in the last recorded run (cannot combine with other arguments).
- `--clean`: clear cached slice results and run fresh processes.
- `--no-cache`: neither read nor write cached slice results.
- `--max-failures <n>`: stop after `n` failures (default `10`, range `1` to `100000`).
- Any other arguments forward unchanged to `dotnet test`.

### `fuse build`

```bash
fuse build [dotnet build arguments] [--max-errors <n>|--all-errors] [--json] [--warnings] [--changed] [--parallel-artifacts] [--msbuild]
```

Verifies eligible C#-only named-project builds inside the warm Roslyn engine (`via Roslyn without MSBuild`) or runs `dotnet build` with `-nologo -tl:off -v:q`, build locking, coalescing, and concise error output.

- `--max-errors <n>` / `--all-errors`: bound or show all errors (default `20`).
- `--json`: emit NDJSON errors followed by a summary line.
- `--warnings`: list warnings after errors (default: count only).
- `--changed`: build only projects owning changed files and their transitive dependents in one traversal build.
- `--parallel-artifacts`: isolate build output under Fuse's state directory under machine-wide admission slots so parallel builds never collide.
- `--msbuild`: force real MSBuild instead of warm Roslyn verification.

### `fuse fix`

```bash
fuse fix [paths...] [--session <name>] [--diff] [--apply] [--json]
```

Plans deterministic compiler- and ESLint-verified auto-fixes in memory (missing/unused usings, `CS0535` interface stubs, unambiguous distance-1 member typos, and `async` signatures). Preview is the default; `--apply` writes verified edits from the client after proving strict error reduction and zero conflicts.

### `fuse gate`

```bash
fuse gate [--session <name>] [--brief] [--autofix] [--test] [--max-failures <n>] [--json]
```

Runs one deterministic worker verification pass: checks introduced errors in the session's scope, optionally applies verified auto-fixes with `--autofix`, and when clean and `--test` is set, runs affected tests with fail-fast `--max-failures`.

## Code Intelligence and Refactoring

### `fuse find`

```bash
fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]
```

Searches Fuse's syntax and workspace-asset indexes without compiling. `--types` lists top-level C# types; `--derived <baseType>` finds derived types; `--all` searches C# alongside TypeScript/Svelte, YAML/OpenAPI specs, Markdown docs, and SQL migrations; `--assets <kind>` filters to `ts`, `svelte`, `frontend`, `yaml`, `specs`, `markdown`, `docs`, or `sql` (with shorthand flags `--frontend`, `--specs`, `--docs`, `--sql`).

### `fuse outline`

```bash
fuse outline <paths...> [--project <name>] [--types] [--json]
```

Prints namespaces, attributes, XML doc summaries, signatures, and 1-based line numbers for C#, TypeScript, and Svelte files without bodies (up to 200 files in skeleton mode, 1,000 files with `--types`).

### `fuse refs`

```bash
fuse refs (--at <path:line:col> | --symbol <qualified-name>) [--implementations] [--callers [--depth <n>] | --kind <kind>] [--max <n>] [--json]
```

Resolves definitions, implementations, overrides, derived types, and semantic references across projects. `--callers --depth <n>` (1 to 8) expands transitive callers backward across call, implementation, and override edges; `--kind` filters to `call`, `read`, `write`, `type`, `base`, `attribute`, `using`, or `cref`; `--max` ranges from 1 to 10,000 (default `100`).

### `fuse path`

```bash
fuse path <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>] [--kinds <list>] [--json]
```

Finds shortest cycle-free multi-hop call and dependency paths across projects and interfaces (`--max-depth` 1 to 16, default `6`; `--max-paths` 1 to 25, default `5`; `--kinds` comma list of `call`, `implementation`, `override`, `type`, `read`, `write`, `attribute`).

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

Plans compiler-verified C# refactorings in memory (preview by default). `--diff` prints a unified diff; `--apply` writes atomically on the client after SHA-256 verification and rolls back on failure; `--allow-errors` applies plans with compiler errors only when zero conflicts exist (never bypassing `SessionOwnership`, `SurfaceGuard`, or other hard conflicts).

## Plans, Swarms, Judging, and Sessions

### `fuse plan`

```bash
fuse plan compile [<planId>] [scopes...] [--workers <n>] [--scope <path>] [--granularity file|project|folder] [--include-generated] [--json]
fuse plan validate <planId> [--json]
fuse plan status <planId> [--rework <sliceId>] [--json]
fuse plan next <planId> [--budget <bytes>] [--json]
fuse plan release <planId> <sliceId> [--reason <text>] [--json]
fuse plan teardown <planId> [--reason <text>] [--json]
```

Compiles scoped files into conflict-free dependency waves (1 to 256 workers, up to 512 slices), tracks states in an append-only ledger, claims ready slices into managed worktree slots with token-budgeted briefs, and tears down pools cleanly.

### `fuse swarm`

```bash
fuse swarm verify <planId> [--wave <n>] [--slice <id>...] [--no-tests] [--json]
fuse swarm land <planId> [--apply] [--no-tests] [--json]
fuse swarm run <planId> --runner <spec> [--workers <n>] [--brief <file>] [--rework <n>] [--post-hook <cmd>] [--stall-seconds <n>] [--timeout-seconds <n>] [--land] [--apply] [--no-tests] [--json]
```

Verifies claimed slices via in-memory AST 3-way merge and shadow tests, previews (`refs/fuse-plans/<planId>`) or atomically lands (`--apply`) verified slices, or executes the entire compiled DAG continuously via `--runner` presets (`agentastic`, `muse`, `opencode`, or `cmd:<executable>`).

### `fuse worktree`

```bash
fuse worktree list [--plan <planId>] [--json]
fuse worktree prune [--plan <planId>] [--force] [--json]
```

Lists managed pool slots reconciled with `git worktree list`, or prunes orphaned slots (releasing engine overlays first; `--force` also removes registered slots).

### `fuse judge`

```bash
fuse judge (--combine | --race) <patch-or-worktree...> [--bisect] [--test] [--json]
```

Evaluates candidate diff files or git worktrees in memory (up to 256 candidates, 128 MB total diff) via AST 3-way merge (`--combine`), independent ranking (`--race`), delta bisection (`--bisect`), and in-memory shadow testing (`--test`).

### `fuse partition` and `fuse brief`

```bash
fuse partition [paths...] [--workers <n>] [--emit-sessions <file>] [--emit-guards <file>] [--json]
fuse brief <paths...> [--budget <bytes>] [--json]
```

Partitions files into conflict-free waves (1 to 64 workers) without a ledger, or prints a token-budgeted (2,048 to 131,072 bytes, default `16384`) worker context pack.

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

Registers external writers for per-session attribution (4-hour expiry or `--pid` exit), freezes contract path declarations against unapproved edits, and streams live check verdicts and guard violations.

## Engine Control

### `fuse status`, `fuse slim`, `fuse batch`, `fuse stop`

```bash
fuse status [--json]
fuse slim [--json]
fuse batch
fuse stop [--all]
```

- `fuse status` prints engine PID, working set vs scaled budget, changed files, active sessions, and large-tree thresholds without starting an engine.
- `fuse slim` asks a running engine to shed transient caches and run a compacting Gen2 GC without starting one.
- `fuse batch` reads NDJSON `EngineRequest` lines on stdin and streams concurrent `EngineResponse` lines in input order over one persistent pipe.
- `fuse stop` stops this repository's engine (or releases only the current secondary worktree overlay); `--all` stops every running engine.
