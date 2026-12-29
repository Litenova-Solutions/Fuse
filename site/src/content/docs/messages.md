---
title: Messages and Fixes
pageTitle: Fuse Messages, Error Codes, and Fixes
description: Every message Fuse prints when it refuses or cannot answer, its error code, cause, and fix.
section: Reference
intro: "When Fuse cannot answer, it prints a fuse: message and exits with code 2 (or returns an MCP error result). Hooks report only RestoreNeeded and stay silent on every other refusal."
audienceFor: "anyone who sees a fuse: refusal or advisory message from the CLI, MCP, or a hook and wants the fix."
audienceAfter: you know what caused the message and the command that resolves it. If a hook prints nothing, read Troubleshooting instead.
dateModified: "2026-12-28"
---

## Engine Error Codes

Every refusal carries one `ErrorCode` name on the wire. Most print a `fuse:` line to standard error and exit `2`.

| Code | Message Pattern | Cause | Fix |
| --- | --- | --- | --- |
| `NotARepository` | `fuse: not inside a git repository; Fuse compares your changes with HEAD, so it needs one` | Working directory (or MCP launch directory) is outside a git repository. | Run inside a git repository, or run `git init` and make an initial commit. |
| `NoProjects` | `fuse: no C# projects (.csproj) in this repository, so Fuse has nothing to check` | Git tracks no `.csproj` and no frontend root exists, or MSBuild failed to evaluate every project file. | Add and commit a project, or fix the broken `.csproj` that `dotnet build` also rejects. |
| `Loading` | `fuse: Fuse is still loading this repository; the next check will include these changes` | An inline `post-edit` hook ran without blocking while the engine cold-loads projects. | Wait for the next check or `stop` hook. No action needed. |
| `RestoreNeeded` | `fuse: restore needed: run dotnet restore <proj>` | A project or reference lacks `obj/project.assets.json`, or misses a declared `PackageReference`. | Run the exact `dotnet restore` command printed. Fuse reloads automatically on the next check. |
| `LoadFailed` | `fuse: could not load <project>: <message>` | MSBuild evaluation, Roslyn project loading, or a `git` command failed. | Run `dotnet build <project>` for MSBuild errors, or `git status` for git errors. |
| `Timeout` | `fuse: the Fuse engine did not answer within <seconds> s` | Client deadline expired while loading a large project graph. | Re-run the command; loading progress stays in the engine. Check `engine.log`. |
| `InvalidPath` | Various path, scope, or session validation messages | Empty or invalid path, file outside any project, scope matching zero changed files or over `2,000` sources, or invalid session name/pattern/limit. | Pass valid repository paths or narrow the scope. |
| `NoRegisteredSession` | `fuse: no registered session named <name>` | `fuse session end <name>` matched no active session. | Check live names with `fuse session list`. |
| `Busy` | `fuse: the engine is busy: <N> request(s) ahead, about <S> s; try again` | Queue wait exceeds the client deadline, or memory hit its ceiling after cache shedding. | Retry shortly, run `fuse slim`, or reduce concurrent workers. |
| `SymbolNotFound` | Symbol lookup refusal | A navigation or refactoring target matched no symbol in loaded projects. | Check spelling or re-run `fuse find` to locate the exact symbol name. |
| `AmbiguousSymbol` | Candidate list with `path:line:col` | A navigation or refactoring target matched two or more symbols. | Re-run with `--at <path:line:col>` using one listed candidate. |
| `Internal` | `fuse: internal error: <message>` or connection/startup failure | Engine crash, dropped pipe, or failed startup (including missing `.NET 11` runtime for `fuse-engine.dll`). | Read `engine.log`, run `fuse stop`, and retry. Report persistent issues with `fuse --version`. |

> [!TIP]
> Session names accept `1` to `64` letters, digits, `-`, `_`, or `.`. Each session holds up to `256` patterns, and at most `512` sessions can be live at once.

## Timeout Limits

| Surface | Wait Limit |
| --- | --- |
| CLI and MCP | `600 s` |
| Claude `post-edit` and all `stop` hooks | `280 s` |
| Inline `post-edit` hooks (Cursor, Codex, Gemini CLI, Copilot CLI, OpenCode, Muse Code) | `50 s` |

## Command Refusals and Conflicts

| Command | Condition | Exit | Fix |
| --- | --- | --- | --- |
| `fuse outline` | No paths or `--project`, zero matching files, or more than `200` files (`1,000` with `--types`). | `2` | Narrow the path or project scope, or add `--types`. |
| `fuse find`, `fuse refs`, `fuse path` | Invalid `--max`, `--depth` (`1` to `8`), `--max-depth` (`1` to `16`), `--max-paths` (`1` to `25`), `--assets`, or `--kinds`. | `2` | Pass a value in the allowed range. See [Commands](/docs/commands). |
| `fuse refactor`, `fuse fix` | Hard conflicts: `SessionOwnership`, `SurfaceGuard`, `AmbiguousUsing`, `MissingProjectReference`, `DestinationExists`, `NameCollision`, or `OutOfRepository`. | `1` | Resolve the conflict. `--allow-errors` never bypasses hard conflicts. |
| `fuse refactor --apply`, `fuse fix --apply` | A planned file changed on disk (SHA-256 mismatch) after preview. | `2` | No files are written. Re-run preview and apply again. |
| `fuse build --parallel-artifacts` | Prints `fuse: waiting for build slot or free memory`; host memory stays below half the reserve for `120 s`. | `2` | Free memory or lower concurrent workers before retrying. |
| `fuse test` | Neither `docker info` nor `podman info` responds for `Testcontainers` projects. | `0` | Fuse skips those test projects and prints their names in the summary. Start Docker or Podman to run them. |

> [!NOTE]
> `fuse status --json` prints current engine working set and memory ceiling when diagnosing `Busy` refusals.
