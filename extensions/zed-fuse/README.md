# Fuse Extension for Zed

Fast native C# language server extension (`fuse lsp`) for Zed covering C# (`CSharp`), TypeScript (`TypeScript`, `TSX`), and Svelte (`Svelte`) with navigation, CodeLens, ILSpy metadata-as-source decompilation, diagnostics, and cross-stack contract links.

The Rust layer compiled to `wasm32-wasip2` locates or downloads `fuse` and starts `fuse lsp`; all Roslyn, ILSpy, and contract logic runs in C# inside `Fuse.Ide` and `Fuse.Engine`.

## Binary Resolution

1. `lsp.fuse.binary.path` in Zed `settings.json`
2. `fuse` on `PATH` (for example `~/.dotnet/tools/fuse` or `%USERPROFILE%\.dotnet\tools\fuse.exe`, sharing one engine with the Fuse CLI)
3. Automatic download of the matching release asset from GitHub (`Litenova-Solutions/Fuse`) into Zed's extension work directory

## Requirements

- **.NET 11 SDK** installed on the machine (needed by `fuse-engine.dll` to load MSBuild workspaces; installing `Fuse` globally with `dotnet tool install -g Fuse` is optional because Zed downloads the release binary automatically if missing from `PATH`)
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
