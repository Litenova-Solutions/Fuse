---
title: Changelog
pageTitle: Fuse Changelog and Upgrade Steps
description: What changed in Fuse 9.0.0 and earlier releases, upgrade steps for each version, required actions, and the supported versions table.
section: Reference
intro: Changes in each Fuse release, newest first, with required upgrade steps and the supported versions table. Only Fuse 9 is supported.
audienceFor: anyone upgrading Fuse or checking what changed between versions.
audienceAfter: you know which actions your upgrade requires. Run fuse --version to check the version installed on your machine.
dateModified: "2026-12-28"
---

## Supported Versions

Fixes and security updates ship in patch releases of the latest 9.x minor version. See the [security policy](https://github.com/Litenova-Solutions/Fuse/blob/main/SECURITY.md).

| Version | Status |
| --- | --- |
| `9.0.x` | Supported. Current release (requires the .NET 11 SDK). |
| `8.1.x` | No longer fixed. Upgrade to 9.0.0 via [Upgrading to 9.0.0](#upgrading-to-9-0-0). |
| `8.0.x` | No longer fixed. Follow the upgrade steps for 8.1.0 and 9.0.0. |
| `7.x` / `6.x` / `5.x` | No longer fixed. Follow the upgrade steps for 8.0.0 and 9.0.0. |
| `< 5.0.0` | Deprecated. |

## 9.0.0

Released 2026-12-28. Compared with 8.1.0, Fuse 9.0.0 moves its runtime baseline to the .NET 11 SDK, splits the NativeAOT client from a modular ReadyToRun `fuse-engine.dll` daemon, and introduces a review-first LSP 3.17 language server (`fuse lsp`) with a native Zed extension (`extensions/zed-fuse`) so editors and AI coding agents share one warm Roslyn, frontend, and contract engine per repository.

### Upgrading to 9.0.0

1. Install the **.NET 11 SDK** (projects inside your repository can keep targeting older frameworks).
2. Update the global tool:

```bash
dotnet tool update -g Fuse
```

3. An 8.1.0 engine restarts automatically as 9.0.0 on the next request; stored project graphs upgrade to format v5 automatically.
4. Optional for Zed users: install `extensions/zed-fuse` and disable stock C# servers (`["fuse", "!roslyn", "!omnisharp", "!csharp-ls"]`) so Zed shares the repository engine ([Editor and LSP (Zed)](/docs/editor)).

### Added

- `fuse lsp [--stdio]`: NativeAOT LSP 3.17 stdio language server backed by the shared `Fuse.Engine` daemon, prioritized on the `Interactive` scheduler lane with per-client `IOpenDocumentOverlay` isolation for unsaved buffers ([Editor and LSP (Zed)](/docs/editor)).
- Review-first `Fuse.Ide` engine: semantic tokens (`/full`, `/full/delta`, `/range`), inlay hints, individually clickable CodeLens (`editor.action.showReferences`), rich hover cards, downward inheritance (`textDocument/implementation`), upward inheritance (`textDocument/declaration`), `textDocument/definition` with ILSpy metadata-as-source decompilation, `typeDefinition`, cross-stack `references`, `documentSymbol`, zero-load CamelHumps `workspace/symbol`, call hierarchy, `[introduced]` HEAD-delta diagnostics, in-memory `WorkspaceEdit` rename and code actions, phased percentage `$/progress`, and persisted `.zst` `ide-type-index` and `ide-symbol-catalog` caches.
- `extensions/zed-fuse/`: Rust/Wasm (`wasm32-wasip2`) Zed extension registering `fuse lsp` for C#, TypeScript, TSX, and Svelte.
- `smoke/Fuse.Smoke.Aot/`: NativeAOT smoke project proving zero trim or AOT warnings across client and foundation assemblies.
- `Fuse.Evals ide` suite measuring cold ready, warm-cache restarts, interactive LSP latencies, shared PID reuse, memory, and head-to-head `--compare-lsp` baselines ([Evals](/docs/evals)).

### Changed

- **Breaking runtime requirement:** Fuse 9.0.0 targets `net11.0` and requires the .NET 11 SDK; `GraphStore` bumps to format v5.
- Compile-time NativeAOT client and engine separation: `src/Fuse` has zero Roslyn, MSBuild, or ILSpy dependencies and zero `IL2104`/`IL3053` suppressions; `src/Fuse.Engine` publishes ReadyToRun `fuse-engine.dll` beside the native client on matching host RIDs (`linux-x64`, `win-x64`, `osx-arm64`).
- Modular 31-project solution layout in `Fuse.slnx` with 10 capability pairs and 3-lane priority `Scheduler` (`Interactive`, `Agent`, `Background`) ([Architecture](/docs/architecture)).
- Benchmark ladder updated to four .NET 11 open-source repositories: NodaTime (15 projects), Polly (15 projects), Jellyfin HEAD (41 projects), and OrchardCore HEAD (263 projects) ([Benchmarks](/docs/benchmarks)).

### Fixed

- `EngineClient` preserves and returns `ErrorCode.Busy` instead of `ErrorCode.Timeout` when hitting a deadline while backing off on `Busy`.
- RID-less `dotnet pack` on the .NET 11 SDK skips inner RID package generation during pointer packing to avoid `NETSDK1047`.
- `BehaviorMutator` skips loop conditions and loop/cursor increments so generated selection eval mutations do not spin infinitely.

### Documentation

- Rebuilt `fuse.codes` as a Pure Astro static site (`site/` -> `site/dist`) with static Pagefind `Ctrl+K` search, light and dark themes, auto-generated `/sitemap.xml` and `/llms.txt`, and build-time JSON binding from `evals/results/*.json`.
- Added [Editor and LSP (Zed)](/docs/editor), consolidated [Parallel Agents and Swarms](https://fuse.codes/docs/swarms) (with 301 redirects from `/docs/parallel-agents` and `/docs/planning`), and updated [Benchmarks](/docs/benchmarks), [Architecture](/docs/architecture) (D40-D43), and `README.md`.

## 8.1.0

Released 2026-12-24. Compared with 8.0.0, added syntax-indexed symbol and non-C# asset search (`fuse find --all`, `--docs`, `--specs`, `--sql`, `--frontend`), multi-hop semantic paths (`fuse path`), transitive callers (`fuse refs --callers --depth`), symbol blast radius (`fuse impact --symbol`), continuous DAG swarm execution (`fuse swarm run --runner`), `--granularity file|project|folder` for `fuse plan compile`, `--no-tests` for swarm verify/land, persistent single-engine lock hardening, and raised workstation memory ceiling up to 32 GB.

## 8.0.0

Released 2026-12-15. Compared with 7.3.0, added TypeScript, Svelte 5, SvelteKit, flat-config ESLint, and warm Vitest support via Node.js 20+ sidecars, cross-stack ASP.NET Core / OpenAPI / generated TypeScript client contract indexing, compiled multi-agent plans and managed worktree pools (`fuse plan`, `fuse worktree`, `fuse swarm verify`, `fuse swarm land`), single-source scale limits (256 workers, 512 sessions), and the 12-tool effect-partitioned MCP server (replacing removed `fuse_refactor` with `fuse_refactor_preview` and `fuse_refactor_apply`). Required running `fuse init` again and updating MCP prompts.

<details>
<summary>Earlier Releases (7.3.0 down to 5.0.0)</summary>

- **7.3.0 (2026-12-10):** Machine-wide build/test admission slots, OS child memory containment (Linux systemd scopes / Windows Job Objects), virtual Roslyn verification (`via Roslyn without MSBuild`), coalesced MSBuild builds, copy-on-write artifact seeding, `fuse fix`, `fuse brief`, `fuse partition`, AST 3-way merge, `--bisect`, and speculative shadow-test warming.
- **7.2.0:** `fuse outline`, `fuse refs`, `fuse refactor` (`rename`, `move`, `adjust-namespaces`, `fix-usings`, `batch`) with SHA-256 verification and rollback.
- **7.1.0:** NativeAOT clients across Windows, Linux, and macOS; shared multi-worktree engine daemon; `fuse judge`, `fuse gate`, `fuse graph`, `fuse impact`, `fuse watch`, `fuse batch`, `fuse slim`.
- **7.0.0:** Per-session error attribution, immutable workspace generations, project summaries outside the change cone, and `.fuseignore`.
- **6.0.0:** Shadow-copy `.NET` test execution without MSBuild and Microsoft.Testing.Platform (xUnit v3) support.
- **5.0.0 to 5.7.0:** Initial multi-harness hooks (`claude`, `cursor`, `gemini`, `codex`, `copilot`, `opencode`, `muse`), MCP server, and HEAD-diffed checking.

For complete release notes from every earlier version, see [CHANGELOG.md](https://github.com/Litenova-Solutions/Fuse/blob/main/CHANGELOG.md) on GitHub.

</details>
