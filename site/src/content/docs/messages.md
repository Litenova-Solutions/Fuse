---
title: Messages and Fixes
pageTitle: Fuse Messages, Error Codes, and Fixes
description: Every message Fuse prints when it refuses or cannot answer, its error code, cause, and exact fix.
section: Reference
intro: "When Fuse cannot answer, it prints a fuse: message and exits with code 2 (or returns an MCP error result). Hooks report only RestoreNeeded and stay silent on every other refusal."
audienceFor: "anyone who sees a fuse: refusal or advisory message from the CLI, MCP, or a hook and wants the exact fix."
audienceAfter: you know what caused the message and the exact command that resolves it. If a hook prints nothing at all, read Troubleshooting instead.
dateModified: "2026-12-28"
---

## `NotARepository`

```text
fuse: not inside a git repository; Fuse compares your changes with HEAD, so it needs one
```

**Cause:** Working directory (or MCP server launch directory) is outside a git repository.
**Fix:** Run inside a git repository, or run `git init` and make an initial commit.

## `NoProjects`

```text
fuse: no C# projects (.csproj) in this repository, so Fuse has nothing to check
fuse: no C# project could be evaluated: <path>: <MSBuild message>
```

**Cause:** Git tracks no `.csproj` (and no frontend root exists), or MSBuild failed to evaluate every project file.
**Fix:** Add/commit a project, or fix the broken `.csproj` file that `dotnet build` also rejects.

## `Loading`

```text
fuse: Fuse is still loading this repository; the next check will include these changes
```

**Cause:** An inline `post-edit` hook (Cursor, Codex, Gemini CLI, Copilot CLI, OpenCode, Muse Code) asked not to block while the engine cold-loads projects.
**Fix:** None required; `stop` and the next check cover the edit.

## `RestoreNeeded`

```text
fuse: restore needed: run `dotnet restore Lib/Lib.csproj` (Lib/Lib.csproj not restored)
```

**Cause:** A required project or reference lacks `obj/project.assets.json`, or declares a `PackageReference` missing from `project.assets.json`.
**Fix:** Run the exact `dotnet restore` command printed. Fuse reloads automatically on the next check without `fuse stop`.

## `LoadFailed`

```text
fuse: could not load <project>: <message>
fuse: Fuse could not evaluate the repository's projects: <message>
fuse: git failed <action> in <root> (<git's message>)
```

**Cause:** Project evaluation, Roslyn project loading, or git failed.
**Fix:** Run `dotnet build <project>` to inspect the underlying MSBuild error, or `git status` / `git fsck` for git errors.

## `Timeout`

```text
fuse: the Fuse engine did not answer within <seconds> s
fuse: the request is cancelled
```

**Cause:** Client wait expired (`600 s` CLI/MCP, `280 s` Claude `post-edit` and all `stop` hooks, `50 s` inline `post-edit` hooks) while cold-loading a very large project graph.
**Fix:** Re-run the command; the engine keeps loading progress between calls. Check `engine.log` to see which project is loading.

## `InvalidPath`

**Cause:** An empty/invalid path, a named file outside any C# or frontend project, a scoped directory/glob matching zero changed files or expanding past 2,000 sources, or an invalid session name/pattern/limit (`1-64` chars, up to `256` patterns per session, up to `512` live sessions).
**Fix:** Pass valid on-disk paths inside the repository or narrow the scope.

## `NoRegisteredSession`

```text
fuse: no registered session named <name>
```

**Cause:** `fuse session end <name>` did not match any active registration.
**Fix:** Check active names with `fuse session list`.

## `Busy`

```text
fuse: the engine is busy: <N> request(s) ahead, about <S> s; try again
```

**Cause:** Queue wait would exceed the client's deadline, or the engine hit its scaled memory ceiling even after shedding caches and compacting.
**Fix:** Wait briefly and retry, run `fuse slim`, or reduce concurrent workers (`fuse status --json` prints memory and ceiling).

## `Internal`

```text
fuse: internal error: <message> (details in <state directory>/engine.log)
fuse: could not connect to the Fuse engine: <message>
fuse: could not start the Fuse engine: <message>
```

**Cause:** Unexpected engine crash, pipe drop, or failed startup (check that `.NET 11` runtime is installed so `fuse-engine.dll` can start).
**Fix:** Read `engine.log`, run `fuse stop` and retry, and report persistent errors with `fuse --version` and the log excerpt.

## Command Refusals and Conflicts

- **Outline (`fuse outline`):** Refuses when no paths or `--project` are passed, when a pattern matches zero supported files, or when paths exceed `200` files in skeleton mode (`1,000` with `--types`).
- **Find / Refs / Path:** Validate `--max`, `--depth` (`1-8`), `--max-depth` (`1-16`), `--max-paths` (`1-25`), and recognized `--assets` / `--kinds`. Ambiguous symbols list every candidate `path:line:col` so you can re-invoke with `--at`.
- **Refactor and Auto-Fix (`fuse refactor`, `fuse fix`):** Exit `1` on hard conflicts (`SessionOwnership`, `SurfaceGuard`, `AmbiguousUsing`, `MissingProjectReference`, `DestinationExists`, `NameCollision`, `OutOfRepository`), which `--allow-errors` never bypasses. Exit `2` with zero writes if any planned file changed on disk (SHA-256 mismatch) between preview and `--apply`.
- **Build Admission (`fuse build --parallel-artifacts`):** Prints `fuse: waiting for build slot or free memory` once when waiting; exits `2` if host free memory stays below half the reserve for 120 seconds.
- **No container runtime (`fuse test`):** Skips `Testcontainers` test projects with a summary line naming the skipped projects when neither `docker info` nor `podman info` responds.
