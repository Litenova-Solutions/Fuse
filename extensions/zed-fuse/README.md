# Fuse Extension for Zed

Native Zed editor extension registering the `fuse` LSP 3.17 language server (`fuse lsp`) for C# (`CSharp`), TypeScript (`TypeScript`, `TSX`), and Svelte (`Svelte`).

The Rust layer is intentionally thin (~60 lines in `src/lib.rs`): Zed's extension host only loads WebAssembly components (`wasm32-wasip2`) compiled against `zed_extension_api`. All compiler analysis, Roslyn semantic tokens, inlay hints, Code Lens, ILSpy metadata-as-source decompilation, `[introduced]` HEAD-delta diagnostics, and cross-stack contract navigation live in C# inside `Fuse.Ide` and `Fuse.Engine`, bridged through the NativeAOT `fuse lsp` command.

## Requirements

- Fuse 9.0.0 or later (`fuse` on `PATH` or configured via `lsp.fuse.binary.path` in Zed `settings.json`)
- Rust toolchain with the `wasm32-wasip2` target (`rustup target add wasm32-wasip2`) when installing as a local dev extension

## Build Locally

```bash
cargo build --release --target wasm32-wasip2
cp target/wasm32-wasip2/release/zed_fuse.wasm extension.wasm
```

## Install in Zed

1. Open Zed -> **Extensions** -> **Install Dev Extension** and choose `extensions/zed-fuse/`.
2. Add the following to your Zed `settings.json` to make Fuse the sole C# language server (replacing Microsoft's standalone Roslyn/OmniSharp servers):

```json
{
  "languages": {
    "CSharp": {
      "language_servers": ["fuse", "!roslyn", "!omnisharp", "!csharp-ls"]
    }
  },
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

Omit the `lsp.fuse.binary` block if Fuse 9.0.0+ is already on your `PATH` (for example `~/.dotnet/tools/fuse`).
