---
title: Architecture
pageTitle: "Fuse Architecture: Modular Projects, Layers, and Rules"
description: "Fuse's 31-project layout: NativeAOT client isolation, ReadyToRun fuse-engine.dll, capability pairs, dependency rules, vocabulary, and decisions D1 to D43."
section: Contribute
intro: Fuse separates a NativeAOT client (`src/Fuse`, no Roslyn or MSBuild references) from a capability-paired .NET 11 engine daemon (`src/Fuse.Engine`, `fuse-engine.dll`). Two architecture tests hold every project under `src/` to the layer, folder-cap, and path-comparison rules on this page.
audienceFor: "contributors and coding agents modifying Fuse's C# codebase, namespaces, or protocol."
audienceAfter: you know every project and layer boundary, the rules enforced by NamespaceDependencyTests and PathComparisonTests, the vocabulary authority, and key design decisions.
dateModified: "2026-12-28"
keyPoints:
  - "Fuse.slnx contains 31 projects: client and foundation assemblies compile under NativeAOT without trim or AOT warnings; engine capabilities live in paired Fuse.<Capability>.Abstractions + Fuse.<Capability> projects composed by src/Fuse.Engine."
  - Every folder under src/ holds at most 10 .cs files and every .cs file declares one top-level type, enforced by NamespaceDependencyTests.
  - Client namespaces never reference Microsoft.CodeAnalysis, Microsoft.Build, or engine namespaces; features below Fuse.Engine avoid Fuse.Protocol (except Fuse.Ide and Fuse.Ide.Abstractions for LSP contracts).
  - One vocabulary governs code, output, and docs; update this page and NamespaceDependencyTests together whenever you add a namespace or boundary.
---

## Principles

1. **Abstractions come first.** Each capability defines models and interfaces in `Fuse.<Capability>.Abstractions` before implementation classes.
2. **Dependencies point down.** Every namespace depends only on rows below it; cycles fail `NamespaceDependencyTests`.
3. **One top-level type per file, ten files per folder.** Every folder under `src/` holds at most 10 `.cs` files, and each file declares one top-level type plus private helpers.
4. **Compile-time NativeAOT client isolation.** `src/Fuse` has no project or package references to Roslyn, MSBuild, or ILSpy. `smoke/Fuse.Smoke.Aot` verifies clean NativeAOT publishing with no trim or AOT warnings.
5. **Features stay off the wire.** Capabilities return domain types, and `Fuse.Engine` maps them to `Fuse.Protocol` records in one place (`Fuse.Ide` and `Fuse.Ide.Abstractions` carry `Fuse.Protocol` LSP types directly).
6. **Named variants replace control-flow nulls.** When a nullable return represents two distinct domain outcomes, define named variant types instead.
7. **One word per concept.** Use the same term across code, CLI output, MCP schemas, LSP labels, and docs.

## Project Layout (`Fuse.slnx`, 31 Projects)

### Client and Foundation (NativeAOT, No Roslyn or MSBuild)

| Project | Owns |
| --- | --- |
| `src/Fuse` | Packed `Fuse` dotnet tool (`fuse`, NativeAOT client): `Program.cs`, `Cli/`, `Hooks/`, `Mcp/`, `Lsp/` (LSP 3.17 stdio bridge), `Harnesses/`, `Operations/` |
| `src/Fuse.Primitives` | `Identity/`, `Paths/` (`RepoRoot`, `RepoPath`, `PathRules`, `FuseIgnore`, `LocalState`), `Failures/` (`FuseException`, `ErrorCode`, `ErrorMessages`), `Telemetry/` (`PhaseTimes`, `EngineLog`, `MachineMemoryBudget`), `Diagnostics/` (`CompilerError`, `DiagnosticRelatedLocation`, `RepairPacket`) |
| `src/Fuse.Protocol` | Source-generated JSON pipe contracts (`ProtocolJson`), `Lsp/`, `Check/`, `Graph/`, `Swarm/`, `EngineVersion` |
| `src/Fuse.Repository.Abstractions` + `src/Fuse.Repository` | Git tracking, `RepoProbe`, `IProcessRunner`, `BuildOutputParser`, `TrxReader`, `TestingPlatformOutput`, OS build containment |
| `src/Fuse.Transport.Abstractions` + `src/Fuse.Transport` | Named-pipe framing, `EngineClient`, connection pool, `EngineLauncher` (starts ReadyToRun `fuse-engine.dll`), retry/backoff policy |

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
| `Fuse.Ide.Abstractions` + `Fuse.Ide` | `FuseIdeIntelligenceService`, `WorkspaceTypeIndex`, `WorkspaceSymbolCatalog`, `SymbolInheritanceResolver`, `FuseCodeLensProvider`, semantic tokens, inlay hints, hover, `[introduced]` diagnostics, LSP rename and code actions |
| `src/Fuse.Engine` | Daemon host (`fuse-engine.dll`, `UseAppHost=false`, ReadyToRun on native host RIDs): pipe server, 3-lane priority `Scheduler` (`Interactive` > `Agent` > `Background`), per-capability routes (`LspRoute`, `CheckRoute`, `NavigationRoute`, `PlanRoute`), build coordinator, memory shedder |

Supporting projects: `smoke/Fuse.Smoke.Aot`, `tests/Fuse.Tests`, and `evals/Fuse.Evals` (plus the `extensions/zed-fuse/` Rust/Wasm crate).

## Layer Dependency Rules

Every namespace belongs to the longest declared layer root that encloses it. `tests/Fuse.Tests/Architecture/NamespaceDependencyTests.cs` enforces these rules and rejects undeclared namespaces or cycles:

1. **Client isolation:** No client-side row (`Fuse.Cli`, `Fuse.Hooks`, `Fuse.Mcp`, `Fuse.Lsp`, `Fuse.Harnesses`, `Fuse.Operations`, `Fuse.Transport.Abstractions`, `Fuse.Repository.Abstractions`, `Fuse.Client`, `Fuse.Protocol`, `Fuse.Check.Model`, `Fuse.Repo`, `Fuse.Dotnet`, `Fuse.Identity`, `Fuse.Paths`, `Fuse.Failures`, `Fuse.Telemetry`) may reach `Microsoft.CodeAnalysis`, `Microsoft.Build`, or any engine-side row.
2. **Engine-only rows:** `Fuse.Graph`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Fuse.Indexing.Abstractions`, `Fuse.Indexing`, `Fuse.Changes`, `Fuse.Frontend.Abstractions`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Languages.Frontend`, `Fuse.Contracts.Abstractions`, `Fuse.Contracts`, `Fuse.Contracts.Model`, `Fuse.Diagnostics.Abstractions`, `Fuse.Planning`, `Fuse.Planning.Model`, `Fuse.Swarm.Abstractions`, `Fuse.Check`, `Fuse.Testing.Abstractions`, `Fuse.Testing`, `Fuse.Judge`, `Fuse.Judge.Model`, `Fuse.Judge.Merge`, `Fuse.Inspection`, `Fuse.Navigation.Abstractions`, `Fuse.Navigation`, `Fuse.Navigation.Model`, `Fuse.Refactoring.Abstractions`, `Fuse.Refactor`, `Fuse.Refactor.Model`, `Fuse.Ide.Abstractions`, `Fuse.Ide`, and `Fuse.Engine` run only in the daemon.
3. **Wire isolation:** Capabilities below `Fuse.Engine` never reference `Fuse.Engine` or `Fuse.Protocol`, except `Fuse.Ide` and `Fuse.Ide.Abstractions` (which map LSP wire contracts). `Fuse.Protocol` may reference `Fuse.Check.Model` so the wire carries `CompilerError` unchanged (Decision D11).
4. **Client process and assembly guards:** Client namespaces may not call `Assembly.Load*` or `Type.GetType` for Roslyn/MSBuild types. Only `Fuse.Dotnet`, `Fuse.Client`, and `src/Fuse.Repository/Repo/Git/GitBlobReader.cs` may call `Process.Start`.
5. **Path equality:** All filesystem path comparisons go through `RepoPath`. `tests/Fuse.Tests/Architecture/PathComparisonTests.cs` forbids OS-conditional string comparers outside `Fuse.Paths`.

### Namespace Dependency Table

Each row lists the exact Fuse layer roots it may use (`Foundation` = `Fuse.Identity`, `Fuse.Paths`, `Fuse.Failures`, `Fuse.Telemetry`; `Sources` = `Fuse.Repo`, `Fuse.Graph`, `Fuse.Dotnet`).

| Layer Root | May Use |
| --- | --- |
| `Fuse.Identity`, `Fuse.Failures`, `Fuse.Telemetry` | None |
| `Fuse.Paths` | `Fuse.Identity` |
| `Fuse.Repository.Abstractions` | `Foundation` |
| `Fuse.Transport.Abstractions` | `Fuse.Protocol`, `Foundation` |
| `Fuse.Protocol` | `Foundation`, `Fuse.Check.Model` |
| `Fuse.Dotnet` | `Fuse.Repository.Abstractions`, `Foundation` |
| `Fuse.Repo` | `Fuse.Repository.Abstractions`, `Fuse.Dotnet`, `Foundation` |
| `Fuse.Graph` | `Fuse.Repository.Abstractions`, `Fuse.Repo`, `Fuse.Dotnet`, `Foundation` |
| `Fuse.Workspace.Abstractions`, `Fuse.Workspace` | `Fuse.Workspace.Abstractions` (for `Fuse.Workspace`), `Fuse.Graph`, `Sources`, `Foundation` |
| `Fuse.Indexing.Abstractions` | `Fuse.Workspace.Abstractions`, `Foundation` |
| `Fuse.Indexing`, `Fuse.Workspace.Indexing` | `Fuse.Indexing.Abstractions`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Sources`, `Foundation` |
| `Fuse.Changes.Model`, `Fuse.Judge.Merge` | `Foundation` |
| `Fuse.Changes` | `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Sources`, `Foundation` |
| `Fuse.Check.Model`, `Fuse.Testing.Model` | `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Judge.Model` | `Fuse.Changes.Model`, `Fuse.Judge.Merge`, `Foundation` |
| `Fuse.Frontend.Abstractions` | `Fuse.Check.Model`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Languages.Model` | `Fuse.Frontend.Abstractions`, `Fuse.Check.Model`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Languages`, `Fuse.Languages.Frontend` | `Fuse.Frontend.Abstractions`, `Fuse.Languages` (for `.Frontend`), `Fuse.Languages.Model`, `Fuse.Check.Model`, `Fuse.Changes.Model`, `Sources`, `Foundation` |
| `Fuse.Contracts.Abstractions`, `Fuse.Contracts.Model` | `Fuse.Contracts.Abstractions` (for `.Model`), `Fuse.Languages.Model`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Contracts` | `Fuse.Contracts.Abstractions`, `Fuse.Contracts.Model`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Sources`, `Foundation` |
| `Fuse.Diagnostics.Abstractions` | `Fuse.Check.Model`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Check` | `Fuse.Diagnostics.Abstractions`, `Fuse.Check.Model`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Fuse.Indexing.Abstractions`, `Fuse.Indexing`, `Sources`, `Foundation` |
| `Fuse.Testing.Abstractions` | `Fuse.Testing.Model`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Testing` | `Fuse.Testing.Abstractions`, `Fuse.Testing.Model`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Fuse.Indexing.Abstractions`, `Fuse.Indexing`, `Sources`, `Foundation` |
| `Fuse.Planning.Model` | `Fuse.Languages.Model`, `Fuse.Contracts.Model`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Swarm.Abstractions` | `Fuse.Judge.Model`, `Fuse.Planning.Model`, `Fuse.Contracts.Abstractions`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Judge` | `Fuse.Swarm.Abstractions`, `Fuse.Judge.Model`, `Fuse.Judge.Merge`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Contracts.Abstractions`, `Fuse.Contracts`, `Fuse.Contracts.Model`, `Fuse.Diagnostics.Abstractions`, `Fuse.Check`, `Fuse.Check.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Sources`, `Foundation` |
| `Fuse.Inspection` | `Fuse.Swarm.Abstractions`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Contracts.Abstractions`, `Fuse.Contracts`, `Fuse.Contracts.Model`, `Fuse.Diagnostics.Abstractions`, `Fuse.Check`, `Fuse.Check.Model`, `Fuse.Testing.Abstractions`, `Fuse.Testing`, `Fuse.Testing.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Fuse.Indexing.Abstractions`, `Fuse.Indexing`, `Sources`, `Foundation` |
| `Fuse.Navigation.Model` | `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Navigation.Abstractions` | `Fuse.Navigation.Model`, `Fuse.Changes.Model`, `Foundation` |
| `Fuse.Navigation` | `Fuse.Navigation.Abstractions`, `Fuse.Navigation.Model`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Contracts.Abstractions`, `Fuse.Contracts`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Fuse.Indexing.Abstractions`, `Fuse.Indexing`, `Sources`, `Foundation` |
| `Fuse.Refactor.Model`, `Fuse.Refactoring.Abstractions` | `Fuse.Refactor.Model` (for `.Abstractions`), `Fuse.Changes.Model`, `Fuse.Check.Model`, `Fuse.Navigation.Model`, `Foundation` |
| `Fuse.Refactor` | `Fuse.Refactoring.Abstractions`, `Fuse.Refactor.Model`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Navigation.Abstractions`, `Fuse.Navigation`, `Fuse.Navigation.Model`, `Fuse.Diagnostics.Abstractions`, `Fuse.Check`, `Fuse.Check.Model`, `Fuse.Judge`, `Fuse.Judge.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Fuse.Indexing.Abstractions`, `Fuse.Indexing`, `Sources`, `Foundation` |
| `Fuse.Planning` | `Fuse.Swarm.Abstractions`, `Fuse.Planning.Model`, `Fuse.Inspection`, `Fuse.Contracts.Abstractions`, `Fuse.Contracts`, `Fuse.Contracts.Model`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Check.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Sources`, `Foundation` |
| `Fuse.Ide.Abstractions` | `Fuse.Protocol`, `Fuse.Workspace.Abstractions`, `Foundation` |
| `Fuse.Ide` | `Fuse.Ide.Abstractions`, `Fuse.Protocol`, `Fuse.Workspace.Abstractions`, `Fuse.Workspace`, `Fuse.Workspace.Indexing`, `Fuse.Indexing.Abstractions`, `Fuse.Indexing`, `Fuse.Contracts.Abstractions`, `Fuse.Contracts`, `Fuse.Contracts.Model`, `Fuse.Diagnostics.Abstractions`, `Fuse.Check`, `Fuse.Check.Model`, `Fuse.Navigation.Abstractions`, `Fuse.Navigation`, `Fuse.Navigation.Model`, `Fuse.Refactoring.Abstractions`, `Fuse.Refactor`, `Fuse.Refactor.Model`, `Fuse.Frontend.Abstractions`, `Fuse.Languages`, `Fuse.Languages.Model`, `Fuse.Changes`, `Fuse.Changes.Model`, `Sources`, `Foundation` |
| `Fuse.Engine` | All feature, capability, workspace, indexing, frontend, contract, diagnostics, navigation, testing, swarm, planning, refactoring, IDE, transport/repository abstraction, source, foundation, and `Fuse.Protocol` rows |
| `Fuse.Client` | `Fuse.Transport.Abstractions`, `Fuse.Repository.Abstractions`, `Fuse.Protocol`, `Fuse.Repo`, `Fuse.Dotnet`, `Foundation` |
| `Fuse.Operations` | `Fuse.Transport.Abstractions`, `Fuse.Repository.Abstractions`, `Fuse.Client`, `Fuse.Protocol`, `Fuse.Repo`, `Fuse.Dotnet`, `Foundation` |
| `Fuse.Harnesses` | `Fuse.Operations`, `Fuse.Protocol`, `Fuse.Repo`, `Foundation` |
| `Fuse.Hooks` | `Fuse.Harnesses`, `Fuse.Operations`, `Fuse.Protocol`, `Fuse.Repo`, `Foundation` |
| `Fuse.Mcp` | `Fuse.Operations`, `Fuse.Client`, `Fuse.Protocol`, `Fuse.Repo`, `Foundation` |
| `Fuse.Lsp` | `Fuse.Transport.Abstractions`, `Fuse.Client`, `Fuse.Protocol`, `Fuse.Repo`, `Foundation` |
| `Fuse.Cli` | `Fuse.Hooks`, `Fuse.Mcp`, `Fuse.Lsp`, `Fuse.Harnesses`, `Fuse.Operations`, `Fuse.Transport.Abstractions`, `Fuse.Repository.Abstractions`, `Fuse.Client`, `Fuse.Protocol`, `Fuse.Repo`, `Fuse.Dotnet`, `Foundation` |
| `Fuse` | Any (entry-point namespace `Fuse` only) |

## Key Architecture Decisions

Decisions D1 through D39 cover the warm engine, HEAD-delta checking, configuration-free operation, NativeAOT client packaging, session attribution, project summaries, `MachineMemoryBudget`, virtual Roslyn builds, embedded frontend sidecars, cross-stack contracts, compiled plans, the 12-tool MCP split, multi-hop symbol paths, workspace asset indexing, and controlled benchmark runs. Decisions D40 through D43 define the current layout:

| ID | Decision | Rationale |
| --- | --- | --- |
| **D40** | Compile-time NativeAOT client and capability-paired engine split with no `IL2104` or `IL3053` suppressions. `src/Fuse` builds `fuse`; `src/Fuse.Engine` publishes `fuse-engine.dll` (ReadyToRun on native RIDs). | Enforces client/engine separation at compile time, keeps hook startup fast, and lets each capability be tested independently. |
| **D41** | LSP 3.17 language server (`Fuse.Ide`, `Fuse.Lsp`, `extensions/zed-fuse`) sharing the repository's `Fuse.Engine` daemon on `SchedulerLane.Interactive`, with per-client `IOpenDocumentOverlay` buffers, persisted `WorkspaceTypeIndex` and `WorkspaceSymbolCatalog`, ILSpy metadata-as-source, `[introduced]` diagnostics, and in-memory `WorkspaceEdit` payloads. | Avoids running a second Roslyn workspace alongside AI coding agents while keeping the engine read-only. |
| **D42** | Instantiated collaborators across capabilities with a 10-file folder cap and 1 top-level type per file across `src/`, enforced by `NamespaceDependencyTests`. | Keeps each subsystem modular and easy to navigate. |
| **D43** | Documentation sources (`docs/*.md` and `docs/assets/`) live in this repository alongside `evals/results/*.json` and are built into `fuse.codes` on Cloudflare Workers by `Litenova-Solutions/Sites`. | Keeps documentation close to the code while sharing design and deployment infrastructure across LiteNova websites. |

## Vocabulary Authority

Keep one canonical word across code, output, and docs:

- `working tree`, `HEAD`, `introduced`, `declaration`, `dependent project`, `harness`, `hook`, `session`, `engine`, `overlay`, `generation`, `blueprint`, `summary`, `plan`, `slice`, `ledger`, `worktree pool`, `worktree slot`, `admission slot`, `contract`, `sidecar`, `shadow copy`.
- Do not mix synonyms. For example, never call `HEAD` "base commit" or call `introduced` "new" in CLI output.
