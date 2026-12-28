---
title: Architecture
pageTitle: "Fuse Architecture: Modular Projects, Layers, and Rules"
description: How Fuse 9.0 is structured into 31 projects with compile-time NativeAOT client isolation, ReadyToRun fuse-engine.dll, capability pairs, dependency rules, vocabulary, and architecture decisions D1 through D43.
section: Contribute
intro: Fuse 9.0 separates a zero-Roslyn NativeAOT client (src/Fuse) from a modular, capability-paired .NET 11 engine daemon (src/Fuse.Engine, fuse-engine.dll). Two architecture tests hold every project under src/ to the layer, folder-cap, and path-comparison rules on this page.
audienceFor: "contributors and coding agents modifying Fuse's C# codebase, namespaces, or protocol."
audienceAfter: you know every project and layer boundary, the rules enforced by NamespaceDependencyTests and PathComparisonTests, the vocabulary authority, and the key design decisions.
dateModified: "2026-12-28"
keyPoints:
  - "Fuse.slnx holds 31 projects: client and foundation assemblies compile cleanly under NativeAOT with zero IL2104/IL3053 suppressions; engine capabilities live in paired Fuse.<Capability>.Abstractions + Fuse.<Capability> assemblies composed by src/Fuse.Engine (fuse-engine.dll)."
  - Every folder under src/ holds at most 10 .cs files and every file declares one top-level type, enforced by NamespaceDependencyTests.
  - Features never know the wire (Fuse.Protocol), and client namespaces never touch Microsoft.CodeAnalysis, Microsoft.Build, or ICSharpCode.Decompiler.
  - Vocabulary is authoritative across code, output, and docs; update this page and NamespaceDependencyTests together whenever adding a namespace or boundary.
---

## Principles

1. **Abstractions come first in reading order.** Each capability declares models and seams in `Fuse.<Capability>.Abstractions` before implementation classes.
2. **Dependencies point down.** Every namespace may depend only on layers below it; cycles fail `NamespaceDependencyTests`.
3. **One responsibility per type, ten files per folder.** Every folder under `src/` holds at most 10 `.cs` files and every `.cs` file declares one top-level type (plus private helpers).
4. **Compile-time NativeAOT client isolation.** `src/Fuse` (the packed `fuse` tool) has zero project or package references to Roslyn, MSBuild, or ILSpy. `smoke/Fuse.Smoke.Aot` proves zero trim or AOT warnings across the entire client and foundation graph.
5. **Features never know the wire.** Diagnostics, testing, navigation, refactoring, swarm, and IDE capabilities return domain types; `Fuse.Engine` maps them to `Fuse.Protocol` records in one place.
6. **Variants replace control-flow nulls.** Branching on `null` signals two distinct domain concepts and gets a named variant hierarchy.
7. **One word per concept.** Vocabulary stays identical across code, CLI output, MCP schemas, LSP labels, and documentation.

## Project Layout (`Fuse.slnx`, 31 Projects)

### Client and Foundation (NativeAOT-Compatible, Zero Roslyn/MSBuild)

| Project | Owns |
| --- | --- |
| `src/Fuse` | Packed `Fuse` dotnet tool (`fuse`, NativeAOT client): `Program.cs`, `Cli/`, `Hooks/`, `Mcp/`, `Lsp/` (LSP 3.17 stdio bridge), `Harnesses/`, `Operations/` |
| `src/Fuse.Primitives` | `Identity/`, `Paths/` (`RepoRoot`, `RepoPath`, `PathRules`, `FuseIgnore`, `LocalState`), `Failures/` (`FuseException`, `ErrorCode`, `ErrorMessages`), `Telemetry/` (`PhaseTimes`, `EngineLog`, `MachineMemoryBudget`), `Diagnostics/` (`CompilerError`, `DiagnosticRelatedLocation`, `RepairPacket`) |
| `src/Fuse.Protocol` | Source-generated JSON pipe contracts (`ProtocolJson`), `Lsp/`, `Check/`, `Graph/`, `Swarm/`, `EngineVersion` |
| `src/Fuse.Repository.Abstractions` + `src/Fuse.Repository` | Git tracking, `RepoProbe`, `IProcessRunner`, `BuildOutputParser`, `TrxReader`, `TestingPlatformOutput`, OS build containment |
| `src/Fuse.Transport.Abstractions` + `src/Fuse.Transport` | Named-pipe framing (`PipeReader`), `EngineClient`, connection pool, `EngineLauncher` (launches ReadyToRun `fuse-engine.dll`), retry/backoff policy |

### Engine Capabilities (`Fuse.Engine` Shared-Framework Daemon)

| Capability Pair | Owns |
| --- | --- |
| `Fuse.Workspace.Abstractions` + `Fuse.Workspace` | MSBuild evaluation (`RepoGraphEvaluator`, `GraphStore` v5), compilation blueprints, immutable workspace generations, HEAD project summaries, and per-client `IOpenDocumentOverlay` |
| `Fuse.Indexing.Abstractions` + `Fuse.Indexing` | `SyntaxTokenIndex`, `SymbolEdgeIndex`, `SymbolPathFinder`, `WorkspaceAssetIndex` (YAML/OpenAPI, Markdown, SQL, TS/Svelte), persisted `.zst` index codecs |
| `Fuse.Frontend.Abstractions` + `Fuse.Frontend` | `IFrontendBackend` seam, `FrontendWorkerPool`, embedded `.mjs` sidecar workers (TypeScript, Svelte 5, ESLint, Vitest, TS AST scanner) |
| `Fuse.Contracts.Abstractions` + `Fuse.Contracts` | ASP.NET Core endpoint/DTO extractor, `OpenApiArtifactDiff`, `GeneratedClientIndexer`, `IContractGraph` |
| `Fuse.Diagnostics.Abstractions` + `Fuse.Diagnostics` | Staged `Checker`, `SurfaceDiff`, `CodeDiff`, HEAD-delta `IntroducedErrors`, session attribution, repair enrichment |
| `Fuse.Navigation.Abstractions` + `Fuse.Navigation` | `SymbolInspector`, `SymbolNavigator` (definition, typeDefinition, call hierarchy), `IlSpySymbolDecompiler`, `SyntaxOutliner` |
| `Fuse.Testing.Abstractions` + `Fuse.Testing` | Test impact selection, `BodyEquivalence`, `.NET 11` coverage map integration, `ShadowEmitter`, slice test cache |
| `Fuse.Swarm.Abstractions` + `Fuse.Swarm` | `CandidateJudge`, `ForkChecker`, `AstThreeWayMerger`, `DeltaBisector`, `WavePartitioner`, `PlanCompiler`, `PlanLedgerStore`, `ContextBriefBuilder` |
| `Fuse.Refactoring.Abstractions` + `Fuse.Refactoring` | Verified in-memory `CodeRefactorer`, `AutoFixPlanner`, immutable `WorkspaceEditPlan` |
| `Fuse.Ide.Abstractions` + `Fuse.Ide` | `FuseIdeIntelligenceService`, `IdeTypeIndex`, `IdeSymbolCatalog`, `SymbolInheritanceResolver`, `FuseCodeLensProvider`, semantic tokens, inlay hints, hover, `[introduced]` diagnostics, LSP rename/code actions |
| `src/Fuse.Engine` | Daemon host (`fuse-engine.dll`, `UseAppHost=false`, ReadyToRun on native host RIDs): pipe server, 3-lane priority `Scheduler` (`Interactive` > `Agent` > `Background`), per-capability routes (`LspRoute`, `CheckRoute`, `NavigationRoute`, `PlanRoute`, ...), virtual/coalesced build coordinator, memory shedder |

Supporting projects: `smoke/Fuse.Smoke.Aot`, `tests/Fuse.Tests`, and `evals/Fuse.Evals` (plus `extensions/zed-fuse/` Rust/Wasm crate).

## Layer Dependency Rules

Every namespace maps to the longest declared layer root that encloses it (`tests/Fuse.Tests/Architecture/NamespaceDependencyTests.cs` enforces the table and rejects any undeclared namespace or cycle):

1. **Client isolation:** No client or foundation namespace (`Fuse.Cli`, `Fuse.Hooks`, `Fuse.Mcp`, `Fuse.Lsp`, `Fuse.Harnesses`, `Fuse.Operations`, `Fuse.Client`, `Fuse.Transport`, `Fuse.Protocol`, `Fuse.Repository`, `Fuse.Primitives`) may reference `Microsoft.CodeAnalysis`, `Microsoft.Build`, `ICSharpCode.Decompiler`, or any engine capability namespace.
2. **Feature isolation:** Capabilities below `Fuse.Engine` never reference `Fuse.Engine` or `Fuse.Protocol` (except `Fuse.Ide`, which maps LSP wire contracts from `Fuse.Protocol.Lsp`).
3. **Path equality:** All filesystem path comparisons flow through `RepoPath` (`tests/Fuse.Tests/Architecture/PathComparisonTests.cs` forbids OS-conditional string comparers outside `Fuse.Paths`).

## Key Architecture Decisions (Summary)

Decisions D1 through D39 established the core engine, HEAD-delta checking, zero-configuration design, NativeAOT client packaging, session attribution, project summaries, machine-wide memory budgeting (`MachineMemoryBudget`), virtual Roslyn builds, embedded frontend sidecars, cross-stack contracts, compiled plans, 12-tool MCP split, multi-hop symbol paths, workspace asset indexing, and controlled workstation benchmarks. Fuse 9.0 adds Decisions D40 through D43:

| ID | Decision | Rationale |
| --- | --- | --- |
| **D40** | Compile-time NativeAOT client and capability-paired engine split, removing all `IL2104`/`IL3053` AOT suppressions. `src/Fuse` builds the zero-Roslyn `fuse` client; `src/Fuse.Engine` publishes `fuse-engine.dll` (ReadyToRun on native RIDs) beside it. | Enforces client/engine isolation at compile time, guarantees fast hook startup, and keeps every capability independently testable. |
| **D41** | Review-first LSP 3.17 language server (`Fuse.Ide`, `Fuse.Lsp`, `extensions/zed-fuse`) sharing the repository's `Fuse.Engine` daemon on `SchedulerLane.Interactive`, using per-client `IOpenDocumentOverlay` unsaved buffers, persisted `IdeTypeIndex` + `IdeSymbolCatalog`, ILSpy metadata-as-source, `[introduced]` diagnostics, and in-memory `WorkspaceEdit` payloads. | Eliminates duplicate Roslyn workspaces when editing in Zed alongside AI coding agents while preserving strict read-only engine guarantees. |
| **D42** | Decomposed instantiated collaborators across all capabilities, enforcing the 10-file folder cap and 1-type-per-file invariant across every project in `src/` via `NamespaceDependencyTests`. | Keeps every subsystem modular, skimmable, and aligned with SOLID boundaries as Fuse serves both agents and editors. |
| **D43** | Pure Astro static site (`site/` -> `site/dist`) deployed on Cloudflare Workers Static Assets, binding all landing-page and benchmark numbers directly from `evals/results/*.json` at build time, with Pagefind static search and `.NET 11` SDK baseline across Fuse and `Fuse.Evals`. | Eliminates manual HTML sidebar/number drift across documentation pages while keeping zero runtime JS frameworks and instant edge delivery. |

## Vocabulary Authority

Keep one canonical word across code, output, and docs:

- `working tree`, `HEAD`, `introduced`, `declaration`, `dependent project`, `harness`, `hook`, `session`, `engine`, `overlay`, `generation`, `blueprint`, `summary`, `plan`, `slice`, `ledger`, `worktree pool`, `worktree slot`, `admission slot`, `contract`, `sidecar`, `shadow copy`.
- Never mix synonyms (for example, do not call `HEAD` "base commit" or call `introduced` "new" in CLI output).
