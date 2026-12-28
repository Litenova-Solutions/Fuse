---
title: Editor and LSP (Zed)
pageTitle: Fuse LSP Language Server for Zed and Editors
description: "Replace standalone C# language servers with fuse lsp in Zed and any LSP 3.17 editor. Share one warm Roslyn engine with your AI agents, with clickable CodeLens, inheritance navigation, ILSpy decompilation, and HEAD-delta diagnostics."
section: Start
intro: Fuse 9.0 includes a review-first LSP 3.17 language server (fuse lsp) and a native Zed extension (extensions/zed-fuse). Your editor and your AI coding agents connect to the same running Fuse.Engine daemon, cutting startup time and eliminating duplicate Roslyn memory.
audienceFor: developers using Zed (or any LSP 3.17 editor) on .NET or full-stack .NET + TypeScript/Svelte repositories who want fast review navigation, CodeLens, and one shared engine with their agents.
audienceAfter: you can install extensions/zed-fuse in Zed, disable stock Roslyn/OmniSharp/csharp-ls servers, understand every LSP capability Fuse serves, and verify that Zed and your CLI/hooks share one engine PID.
dateModified: "2026-12-28"
keyPoints:
  - fuse lsp is a NativeAOT Content-Length framed JSON-RPC 2.0 / LSP 3.17 stdio bridge backed by the repository's shared Fuse.Engine daemon.
  - The 3-lane scheduler prioritizes Interactive editor requests ahead of Agent commands and Background warming, while IOpenDocumentOverlay isolates unsaved editor buffers from disk-backed agent sessions.
  - Persisted disk caches (.zst type index, symbol catalog, syntax index, and project summaries) cut warm-cache restarts to 3.67 s on 263-project OrchardCore (14.1x faster than csharp-ls at 51.8 s).
  - Individually clickable CodeLens, downward and upward inheritance navigation, ILSpy metadata-as-source decompilation, cross-stack frontend caller links, and [introduced] HEAD-delta diagnostics all work out of the box.
---

## Why One Shared Engine Matters

Running a standalone C# language server (`csharp-ls`, OmniSharp, or Microsoft's Roslyn LSP) alongside AI coding agents forces your machine to maintain two copies of the solution in memory. Worse, stock language servers have no concept of `HEAD`, no cross-stack ASP.NET Core to TypeScript contract links, and no awareness of agent sessions.

`fuse lsp` bridges stdio LSP 3.17 requests directly to the repository's warm `Fuse.Engine` daemon over the same named pipe used by `fuse check`, `fuse test`, and `fuse mcp`:

- **One engine PID, one workspace.** Verified in the Fuse 9.0.0 `ide` benchmarks across NodaTime, Polly, Jellyfin, and 263-project OrchardCore: `fuse check` answers in 42 to 48 ms from the exact same daemon PID while an LSP editor session stays open.
- **Interactive priority lane.** The engine scheduler serves editor requests (`Interactive`) ahead of agent commands (`Agent`) and background warming (`Background`) on immutable workspace generations.
- **Strict unsaved-buffer isolation.** Every LSP client keeps its own `IOpenDocumentOverlay` in memory for unsaved edits (`didOpen` / `didChange` / `didClose`). Unsaved typing in Zed never leaks into `fuse check`, `fuse test`, or agent hooks, which continue reading disk state against `HEAD`.

## Install in Zed

The native Zed extension lives in `extensions/zed-fuse/` in the Fuse repository. It is a thin Rust/Wasm (`wasm32-wasip2`) wrapper (~60 lines) that registers `fuse lsp` for C#, TypeScript, TSX, and Svelte; all Roslyn, ILSpy, and contract intelligence lives in C# inside `Fuse.Ide` and `Fuse.Engine`.

### 1. Build or Install the Extension

Ensure Fuse 9.0.0+ is installed (`dotnet tool install -g Fuse`) and on your `PATH`. If building the Zed dev extension locally from the Fuse checkout:

```bash
rustup target add wasm32-wasip2
cd extensions/zed-fuse
cargo build --release --target wasm32-wasip2
cp target/wasm32-wasip2/release/zed_fuse.wasm extension.wasm
```

In Zed, open **Extensions**, click **Install Dev Extension**, and select `extensions/zed-fuse/`.

### 2. Configure Zed `settings.json`

Set Fuse as the sole C# language server so Zed does not spawn a second Roslyn or `csharp-ls` process, and enable CodeLens:

```json
{
  "code_lens": "on",
  "languages": {
    "CSharp": {
      "language_servers": ["fuse", "!roslyn", "!omnisharp", "!csharp-ls"]
    }
  }
}
```

If `fuse` is installed outside your default `PATH` (for example in a custom folder), point Zed at it explicitly:

```json
{
  "lsp": {
    "fuse": {
      "binary": {
        "path": "/path/to/fuse",
        "arguments": ["lsp"]
      }
    }
  }
}
```

### 3. Any Other LSP 3.17 Editor

Configure your editor's C# language server client to launch `fuse lsp` (or `fuse lsp --stdio`) with the repository root as the workspace URI. No extra flags or project configuration files are required.

## Supported LSP 3.17 Capabilities

| Capability | LSP Method | What Fuse Returns |
| --- | --- | --- |
| Semantic highlighting | `textDocument/semanticTokens/full`, `/full/delta`, `/range` | Roslyn classifier tokens (20 token types, 5 modifiers) with incremental delta responses |
| Inlay hints | `textDocument/inlayHint` | Inferred `var` types, `foreach` element types, implicit lambda parameter types, and non-obvious parameter names |
| Clickable CodeLens | `textDocument/codeLens` | Separate clickable lenses (`editor.action.showReferences`) above types, interfaces, enums, methods, and endpoints: `N derived types` / `N implementations` / `N overrides`, `base: ...` / `overrides ...` / `implements ...`, `N references`, `M tests`, and `K frontend callers` |
| Rich hover cards | `textDocument/hover` | Full C# signature, parsed XML docs, `Inherits:` / `Overrides / Implements:`, derived type counts and sample names, reference and test counts, and cross-stack frontend consumer links |
| Go to definition | `textDocument/definition` | Exact source definition, or read-only decompiled C# via ILSpy metadata-as-source for NuGet packages and .NET BCL types (including type-forwarded BCL types) |
| Downward inheritance | `textDocument/implementation` | All transitive derived classes (including closed/open generic base types such as `Entity<TId>`), derived interfaces, concrete implementations, and member overrides |
| Upward inheritance | `textDocument/declaration` | Direct base class, implemented interfaces, overridden base member, or implemented interface member (with ILSpy fallback, falling back to definition on root symbols) |
| Type definition | `textDocument/typeDefinition` | Jumps to the declared type of a variable, property, parameter, or return expression |
| Cross-stack references | `textDocument/references` | Semantic C# references across projects plus linked frontend TypeScript/Svelte consumers via `IContractGraph` |
| Symbols | `textDocument/documentSymbol`, `workspace/symbol` | Hierarchical outline of the open file, plus zero-load CamelHumps search across C# declarations and indexed non-C# assets |
| Call hierarchy | `textDocument/prepareCallHierarchy`, `incomingCalls`, `outgoingCalls` | Caller and callee navigation across project and interface boundaries |
| HEAD-delta diagnostics | `textDocument/publishDiagnostics` | Roslyn compiler and project analyzer diagnostics on unsaved buffers, tagging diagnostics introduced since `HEAD` with `[introduced]` |
| Safe edits | `textDocument/prepareRename`, `rename`, `codeAction` | Computes compiler-verified `WorkspaceEdit` payloads strictly in memory; the editor applies edits so Fuse never writes disk during LSP requests |
| Progress reporting | `$/progress` | Smooth phased percentage progress (`0%` to `100%`) as the workspace evaluates and loads |

## Metadata-as-Source Decompilation (ILSpy)

When you run **Go to Definition** on a type from a NuGet package or the `.NET 11` Base Class Library, `Fuse.Navigation` decompiles the metadata symbol on demand with `ICSharpCode.Decompiler` (ILSpy) and writes a deterministic read-only `.cs` file into Fuse's local state directory (`metadata-as-source/`). Subsequent jumps open the cached source file directly without decompiling again.

## Warm Restarts and Persistent Disk Caches

Fuse persists compact `.zst` indexes under the repository's shared state directory (keyed by git common directory):

- **Syntax token index** (`syntax-index`) for instant identifier and base-type lookup.
- **IDE type index** (`ide-type-index`) for instant downward and upward inheritance queries across large solutions.
- **Symbol catalog** (`ide-symbol-catalog`) for sub-20 ms CamelHumps `workspace/symbol` queries before every project finishes compiling.
- **Project summaries** (HEAD PE images) shared across git worktrees and engine restarts.

On 263-project OrchardCore, warm-cache LSP restarts take **3.67 s** compared to **51.8 s** for `csharp-ls 0.30.0` (14.1x faster), finding all **413** implementations of `StartupBase` in **6.9 ms** at **681 MB** idle RAM (vs 2,179 MB for `csharp-ls`). See [Benchmarks](/docs/benchmarks#ide-lsp) for the full 4-repository comparison.

## Verify Your Shared Engine

Open a C# file in Zed, wait for the status progress to reach 100%, and run `fuse status` in a terminal inside the same repository:

```bash
fuse status
```

You will see the exact PID and working-set memory of the shared `Fuse.Engine` daemon serving both Zed and your terminal commands.

## Current IDE Scope and Limits

Fuse LSP is designed first for fast review, navigation, diagnostics, and refactoring rather than heavyweight wizard UIs:

- **Completion.** `fuse lsp` focuses on review-first navigation, semantic tokens, inlay hints, CodeLens, hover, diagnostics, rename, and deterministic quick fixes. Full IntelliSense completion lists are intentionally out of scope for 9.0.0; see [Limits](/docs/limits#ide-and-lsp).
- **Formatting.** Keep your editor's formatter or `dotnet format` / `.editorconfig` rules active for formatting on save.
- **Diagnostics scope.** Unsaved buffer edits update diagnostics immediately in the open file and affected dependents without mutating disk.
