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

Released 2026-12-28. Compared with 8.1.0, Fuse 9.0.0 moves its runtime baseline to the .NET 11 SDK. It splits the NativeAOT client from a modular ReadyToRun `fuse-engine.dll` daemon. It also adds an LSP 3.17 language server (`fuse lsp`) and a Zed extension (`extensions/zed-fuse`) so editors and coding agents share one engine per repository.

> [!IMPORTANT]
> **Required upgrade action:** Install the .NET 11 SDK before updating Fuse. Repositories you inspect can keep targeting older frameworks.

### Upgrading to 9.0.0

1. Install the **.NET 11 SDK**.
2. Update the global tool:

```bash
dotnet tool update -g Fuse
```

3. Send any Fuse request. An 8.1.0 engine restarts as 9.0.0, and stored project graphs upgrade to format v5.
4. Optional for Zed users: install `extensions/zed-fuse` and disable stock C# servers (`["fuse", "!roslyn", "!omnisharp", "!csharp-ls"]`) so Zed shares the repository engine ([Editor and LSP (Zed)](/docs/editor)).

### Added

- `fuse lsp [--stdio]`: NativeAOT LSP 3.17 stdio server backed by the shared `Fuse.Engine` daemon. It runs on the `Interactive` lane and isolates unsaved buffers per client through `IOpenDocumentOverlay` ([Editor and LSP (Zed)](/docs/editor)).
- `Fuse.Ide` C# and cross-stack IDE capabilities:
  - Semantic tokens (`/full`, `/full/delta`, `/range`), inlay hints, hover cards, and clickable CodeLens (`editor.action.showReferences`).
  - Navigation: `implementation`, `declaration`, `definition` with ILSpy metadata-as-source decompilation, `typeDefinition`, cross-stack `references`, `documentSymbol`, and call hierarchy.
  - `workspace/symbol` with CamelHumps matching across C# symbols and indexed non-C# assets before projects finish loading.
  - `[introduced]` HEAD-delta diagnostics on unsaved buffers, plus in-memory `WorkspaceEdit` rename and code actions that do not write disk.
  - Phased percentage `$/progress` reporting and persisted `.zst` caches (`ide-type-index` and `ide-symbol-catalog`).
- `extensions/zed-fuse/`: Rust/Wasm (`wasm32-wasip2`) Zed extension registering `fuse lsp` for C#, TypeScript, TSX, and Svelte.
- `smoke/Fuse.Smoke.Aot/`: NativeAOT smoke project proving no trim or AOT warnings across the client and foundation assemblies.
- `Fuse.Evals ide` suite measuring cold ready, warm-cache restarts, interactive LSP latencies, shared PID reuse, memory, and `--compare-lsp` baselines ([Evals](/docs/evals)).

### Changed

- **Breaking runtime requirement:** Fuse 9.0.0 targets `net11.0` and requires the .NET 11 SDK. `GraphStore` moves to format v5.
- Compile-time client and engine split: `src/Fuse` has no Roslyn, MSBuild, or ILSpy references and no `IL2104` or `IL3053` suppressions. `src/Fuse.Engine` publishes ReadyToRun `fuse-engine.dll` beside the native client on `linux-x64`, `win-x64`, and `osx-arm64`.
- Modular 31-project solution in `Fuse.slnx` with 10 capability pairs and a 3-lane `Scheduler` (`Interactive`, `Agent`, `Background`) ([Architecture](/docs/architecture)).
- Eval ladder updated to four .NET 11 open-source repositories: NodaTime (15 projects), Polly (15 projects), Jellyfin HEAD (41 projects), and OrchardCore HEAD (263 projects) ([Benchmarks](/docs/benchmarks)).

### Fixed

- `EngineClient` returns `ErrorCode.Busy` instead of `ErrorCode.Timeout` when hitting a deadline while backing off on `Busy`.
- RID-less `dotnet pack` on the .NET 11 SDK skips inner RID package generation during pointer packing to avoid `NETSDK1047`.
- `BehaviorMutator` skips loop conditions and loop or cursor advance statements so generated selection mutations do not spin.

### Documentation

- Rebuilt `fuse.codes` as an Astro static site (`site/` to `site/dist`) with Pagefind `Ctrl+K` search, light and dark themes, `/sitemap.xml`, `/llms.txt`, and build-time JSON binding from `evals/results/*.json`.
- Added [Editor and LSP (Zed)](/docs/editor) and consolidated [Parallel Agents and Swarms](/docs/swarms) with 301 redirects from `/docs/parallel-agents` and `/docs/planning`.
- Updated [Benchmarks](/docs/benchmarks), [Architecture](/docs/architecture) (Decisions D40 to D43), and `README.md`.

## 8.1.0

Released 2026-12-24. Compared with 8.0.0, Fuse 8.1.0 adds syntax-indexed symbol and non-C# asset search (`fuse find --all`, `--docs`, `--specs`, `--sql`, `--frontend`), multi-hop semantic paths (`fuse path`), transitive callers (`fuse refs --callers --depth`), and symbol blast radius (`fuse impact --symbol`).

It also adds continuous DAG swarm execution (`fuse swarm run --runner`), `--granularity file|project|folder` for `fuse plan compile`, `--no-tests` for swarm verify and land, persistent single-engine lock hardening, and a 32 GB single-engine memory ceiling. Update with `dotnet tool update -g Fuse`. Run `fuse init --instructions` again to refresh your agent instructions block.

## 8.0.0

Released 2026-12-15. Compared with 7.3.0, Fuse 8.0.0 adds TypeScript, Svelte 5, SvelteKit, flat-config ESLint, and Vitest support via Node.js 20+ sidecars, plus cross-stack ASP.NET Core, OpenAPI, and generated TypeScript client contract indexing.

It also adds compiled multi-agent plans and managed worktree pools (`fuse plan`, `fuse worktree`, `fuse swarm verify`, `fuse swarm land`), single-source scale limits (256 workers, 512 sessions), and the 12-tool effect-partitioned MCP server.

> [!IMPORTANT]
> **Required upgrade actions from 7.3.0:** Run `fuse init` again in each repository. Install Node.js 20 or later for frontend checks. Replace the removed `fuse_refactor` MCP tool with `fuse_refactor_preview` and `fuse_refactor_apply` in prompts and hosts.

<details>
<summary>Earlier Releases (7.3.0 down to 5.0.0)</summary>

- **7.3.0 (2026-12-10):** Machine-wide build and test admission slots, OS child memory containment (Linux systemd scopes and Windows Job Objects), virtual Roslyn verification (`via Roslyn without MSBuild`), coalesced MSBuild builds, copy-on-write artifact seeding, `fuse fix`, `fuse brief`, `fuse partition`, AST 3-way merge, `--bisect`, and speculative shadow-test warming.
- **7.2.0 (2026-12-05):** `fuse outline`, `fuse refs`, `fuse refactor` (`rename`, `move`, `adjust-namespaces`, `fix-usings`, `batch`) with SHA-256 verification and rollback.
- **7.1.0 (2026-11-28):** NativeAOT clients across Windows, Linux, and macOS; shared multi-worktree engine daemon; `fuse judge`, `fuse gate`, `fuse graph`, `fuse impact`, `fuse watch`, `fuse batch`, `fuse slim`.
- **7.0.0 (2026-11-26):** Per-session error attribution, immutable workspace generations, project summaries outside the change cone, and `.fuseignore`.
- **6.0.0:** Shadow-copy .NET test execution without MSBuild and Microsoft.Testing.Platform (xUnit v3) support.
- **5.0.0 to 5.7.0:** Initial multi-harness hooks (`claude`, `cursor`, `gemini`, `codex`, `copilot`, `opencode`, `muse`), MCP server, and HEAD-diffed checking.

For full release notes from every earlier version, see [CHANGELOG.md](https://github.com/Litenova-Solutions/Fuse/blob/main/CHANGELOG.md) on GitHub.

</details>
