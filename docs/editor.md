---
title: Editor and LSP (Zed)
pageTitle: Fuse LSP Language Server for Zed and Editors
description: "Connect Zed and LSP 3.17 editors to fuse lsp. Share one engine with AI agents for navigation, CodeLens, ILSpy source, and HEAD-delta diagnostics."
section: Start
intro: Connect Zed (via extensions/zed-fuse) or any LSP 3.17 editor to the same Fuse.Engine daemon your AI coding agents use. You avoid loading a second Roslyn workspace and get navigation, CodeLens, hover, ILSpy decompilation, and HEAD-delta diagnostics.
audienceFor: developers using Zed or another LSP 3.17 editor on .NET or .NET + TypeScript/Svelte repositories.
audienceAfter: you can install extensions/zed-fuse, choose between side-by-side mode with roslyn or Fuse as the sole C# server, review supported LSP methods, and verify the shared engine PID.
dateModified: "2026-12-30"
keyPoints:
  - fuse lsp is a NativeAOT LSP 3.17 stdio bridge backed by the repository's shared Fuse.Engine daemon.
  - The Interactive scheduler lane puts editor reads ahead of Agent commands and Background warming, and IOpenDocumentOverlay isolates unsaved buffers.
  - Persisted .zst indexes (token-index, ide-type-index/types.v2.zst, and ide-symbol-catalog/symbols.v1.zst) keep warm restarts fast.
  - CodeLens, inheritance navigation, ILSpy metadata-as-source, frontend caller links, and [introduced] diagnostics work with no config file required.
---

## One Shared Engine

Standalone C# servers (`csharp-ls`, OmniSharp, or Roslyn LSP) load a second copy of your solution alongside agent builds. They do not track `HEAD` or link ASP.NET Core endpoints to TypeScript callers.

`fuse lsp` bridges Content-Length framed LSP 3.17 over stdio to the repository's running `Fuse.Engine` daemon. It uses the same named pipe as `fuse check`, `fuse test`, and `fuse mcp`.

- **One PID.** Editor sessions, CLI commands, and hooks share one daemon and workspace.
- **Priority scheduling.** The 3-lane scheduler places `Interactive` editor reads ahead of `Agent` commands and `Background` warming; see [How It Works](/docs/how-it-works).
- **Isolated unsaved buffers.** Each LSP client stores unsaved edits (`didOpen`, `didChange`, `didClose`) in its own `IOpenDocumentOverlay`. Typing in Zed never affects disk-backed agent checks.

See [Benchmarks](/docs/benchmarks#ide-lsp) for warm restart, query latency, and RAM comparisons against `csharp-ls`.

## Install in Zed

The Zed extension at `extensions/zed-fuse/` (`fuse-lsp`) is a Rust/Wasm (`wasm32-wasip2`) wrapper. It registers `fuse lsp` for C#, TypeScript, TSX, and Svelte; all Roslyn, ILSpy, and contract logic runs inside `Fuse.Ide` and `Fuse.Engine`.

### 1. Install Prerequisites

1. Install the **.NET 11 SDK**. When `fuse` is already on your `PATH` (for example via `dotnet tool install -g Fuse`), Zed uses that binary so your editor and CLI/agent commands share one engine; otherwise the extension downloads the matching Fuse release automatically from GitHub on first start.
2. In Zed **Extensions**, install Zed's official **C#** extension (and **Svelte** if you edit `.svelte` files). Zed includes TypeScript and TSX support built in, but relies on those extensions for `.cs` and `.svelte` syntax grammars and language detection so `fuse lsp` can attach.

### 2. Install the Dev Extension

With `rustup` installed, Zed compiles Rust dev extensions automatically: in Zed, open **Extensions**, click **Install Dev Extension**, and select `extensions/zed-fuse/`.

If Zed cannot find the `wasm32-wasip2` target or you want to prebuild manually from a Fuse checkout:

```bash
rustup target add wasm32-wasip2
cd extensions/zed-fuse
cargo build --release --target wasm32-wasip2
cp target/wasm32-wasip2/release/zed_fuse.wasm extension.wasm
```

### 3. Configure `settings.json`

Zed's default C# configuration (`["roslyn", "!csharp-ls", "!omnisharp", "..."]`) already disables `csharp-ls` and `omnisharp` and starts `fuse` automatically after install.

- **Side-by-side mode (default):** leaving `language_servers` unchanged runs `roslyn` and `fuse` together, keeping `roslyn` autocomplete and formatting alongside Fuse's CodeLens, ILSpy, navigation, HEAD-delta diagnostics, and frontend caller links, at the cost of a second C# server in RAM. Add `"code_lens": "on"` to show clickable CodeLens:

```json
{
  "code_lens": "on"
}
```

- **Single-engine mode (minimum RAM):** disable `roslyn` so Zed shares only the repository's `Fuse.Engine` daemon:

```json
{
  "code_lens": "on",
  "languages": {
    "CSharp": {
      "language_servers": ["fuse", "!roslyn", "..."]
    }
  }
}
```

If you previously enabled `omnisharp` or `csharp-ls`, include `"!omnisharp"` and `"!csharp-ls"` as well.

Omit `lsp.fuse.binary` unless you want to pin a custom binary path; otherwise `fuse-lsp` uses `fuse` on your `PATH` (`~/.dotnet/tools` on Linux/macOS or `%USERPROFILE%\.dotnet\tools` on Windows) or downloads the matching GitHub release automatically:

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

### 4. Other LSP 3.17 Editors

Point your editor's C# LSP client to `fuse lsp` (or `fuse lsp --stdio`) with the repository root as the workspace URI. No config file is required.

## Supported LSP 3.17 Methods

| Feature | LSP Method | Output |
| --- | --- | --- |
| Semantic tokens | `textDocument/semanticTokens/full`, `/full/delta`, `/range` | Roslyn classifier tokens (20 types, 5 modifiers) with delta updates |
| Inlay hints | `textDocument/inlayHint` | Inferred `var`, `foreach`, and lambda parameter types, plus parameter names |
| CodeLens | `textDocument/codeLens` | Separate clickable lenses (`editor.action.showReferences`) for derived types/implementations/overrides, base/override targets, references, tests, and frontend callers |
| Hover | `textDocument/hover` | Signature, XML docs, inheritance summary, derived counts, reference and test counts, and frontend consumer links |
| Definition | `textDocument/definition` | Source location, or cached read-only ILSpy C# for NuGet and BCL symbols (including type-forwarded types) |
| Downward inheritance | `textDocument/implementation` | Transitive derived classes (including generic bases such as `Entity<TId>`), derived interfaces, implementations, and overrides |
| Upward inheritance | `textDocument/declaration` | Direct base class, interfaces, overridden member, or interface member (with ILSpy fallback) |
| Type definition | `textDocument/typeDefinition` | Declared type of a variable, property, parameter, or return expression |
| References | `textDocument/references` | C# references across projects plus linked TypeScript/Svelte consumers via `IContractGraph` |
| Symbols | `textDocument/documentSymbol`, `workspace/symbol` | File outline and CamelHumps search over C# declarations and indexed non-C# assets |
| Call hierarchy | `textDocument/prepareCallHierarchy`, `incomingCalls`, `outgoingCalls` | Callers and callees across project and interface boundaries |
| Diagnostics | `textDocument/publishDiagnostics` | Roslyn compiler and analyzer diagnostics on unsaved buffers, marking new issues since `HEAD` with `[introduced]` |
| Refactoring | `textDocument/prepareRename`, `rename`, `codeAction` | In-memory `WorkspaceEdit` payloads; the editor applies edits so LSP requests never write disk |
| Progress | `$/progress` | Phased `0%` to `100%` progress while the workspace loads |

## Metadata-as-Source (ILSpy)

Running **Go to Definition** on a NuGet or `.NET 11` BCL symbol invokes `ICSharpCode.Decompiler` (ILSpy) in `Fuse.Navigation`. It caches read-only output at `metadata-as-source/<hash>/<TypeName>.cs` in Fuse's local state directory so later jumps open the cached file directly.

## Warm Restarts and Disk Caches

Fuse stores `.zst` indexes in the repository's shared state directory (keyed by git common directory):

- **Syntax token index (`token-index`)** for identifier and base-type lookups without loading semantic models.
- **Workspace type index (`WorkspaceTypeIndex`, `ide-type-index/types.v2.zst`)** for downward and upward inheritance queries.
- **Workspace symbol catalog (`WorkspaceSymbolCatalog`, `ide-symbol-catalog/symbols.v1.zst`)** for CamelHumps `workspace/symbol` searches while projects load.
- **Project summaries** (`HEAD` PE images) shared across git worktrees and engine restarts.

See [Benchmarks](/docs/benchmarks#ide-lsp) for OrchardCore and multi-repository restart and query timings.

## Verify the Shared Engine

Open a C# file in Zed, wait for progress to hit `100%`, and run:

```bash
fuse status
```

The output prints the PID and working-set memory of the `Fuse.Engine` daemon serving both Zed and your terminal.

## Scope and Limits

> [!NOTE]
> `fuse lsp` omits `textDocument/completion` (autocomplete) and document formatting in 9.0.0. See [Limits](/docs/limits#ide-and-lsp-fuse-lsp) for the full boundary.

- **Completion.** `fuse lsp` focuses on navigation, semantic tokens, inlay hints, CodeLens, hover, diagnostics, rename, and quick fixes. Full IntelliSense completion lists are not included.
- **Formatting.** Keep your editor's formatter, `dotnet format`, or `.editorconfig` active for formatting on save.
- **Diagnostics.** Unsaved edits update diagnostics for the open file and affected dependents in memory without touching disk.
