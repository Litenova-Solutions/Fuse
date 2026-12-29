# Fuse Extension for Zed

Native Zed editor extension registering the `fuse` LSP 3.17 language server (`fuse lsp`) for C# (`CSharp`), TypeScript (`TypeScript`, `TSX`), and Svelte (`Svelte`).

The Rust layer is intentionally thin (~60 lines in `src/lib.rs`): Zed's extension host only loads WebAssembly components (`wasm32-wasip2`) compiled against `zed_extension_api`. All compiler analysis, Roslyn semantic tokens, inlay hints, Code Lens, ILSpy metadata-as-source decompilation, `[introduced]` HEAD-delta diagnostics, and cross-stack contract navigation live in C# inside `Fuse.Ide` and `Fuse.Engine`, bridged through the NativeAOT `fuse lsp` command.

## Requirements

- Fuse 9.0.0 or later (`fuse` on `PATH`, `~/.dotnet/tools` on Linux/macOS or `%USERPROFILE%\.dotnet\tools` on Windows, or configured via `lsp.fuse.binary.path` in Zed `settings.json`)
- Zed's official **C#** extension (and **Svelte** if you edit `.svelte` files), since Zed only ships TypeScript and TSX built in and needs those extensions for syntax grammars and language detection
- Rust toolchain via `rustup` when installing as a local dev extension (Zed compiles `wasm32-wasip2` automatically if `rustup` is present)

## Build Manually (Fallback)

```bash
rustup target add wasm32-wasip2
cargo build --release --target wasm32-wasip2
cp target/wasm32-wasip2/release/zed_fuse.wasm extension.wasm
```

## Install in Zed

1. Open Zed -> **Extensions** -> install **C#** (and **Svelte** if needed).
2. Click **Install Dev Extension** and choose `extensions/zed-fuse/` (extension ID `fuse-lsp`).
3. Add the following to your Zed `settings.json` to enable CodeLens and make Fuse the sole C# language server (replacing standalone Roslyn, OmniSharp, and `csharp-ls` servers):

```json
{
  "code_lens": "on",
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

Omit the `lsp.fuse.binary` block if Fuse 9.0.0+ is already on your `PATH` (`~/.dotnet/tools/fuse` on Linux/macOS or `%USERPROFILE%\.dotnet\tools\fuse.exe` on Windows).
