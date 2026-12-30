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

1. Open Zed, open **Extensions**, and install **C#** (and **Svelte** if needed).
2. Click **Install Dev Extension** and choose `extensions/zed-fuse/` (extension ID `fuse-lsp`).
3. Choose whether to run Fuse alongside Zed's built-in `roslyn` server or as the sole C# language server. Zed's built-in C# defaults (`["roslyn", "!csharp-ls", "!omnisharp", "..."]`) already disable `csharp-ls` and `omnisharp` and enable `fuse` automatically after install with no `language_servers` edit.

   - **Side-by-side with `roslyn` (default):** keeps `roslyn` autocomplete and formatting alongside Fuse's CodeLens, ILSpy, navigation, diagnostics, and TypeScript/Svelte links (at the cost of two C# servers in RAM). Add `"code_lens": "on"` in `settings.json` to show clickable CodeLens:

   ```json
   {
     "code_lens": "on"
   }
   ```

   - **Fuse as the sole C# server (one shared engine, lower RAM):** disable `roslyn` in `settings.json`:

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

   Add `"!omnisharp"` and `"!csharp-ls"` to that list if you previously enabled them.

4. Optional binary override: add `"lsp.fuse.binary"` only if you want a custom binary path; otherwise `fuse` on `PATH` (`~/.dotnet/tools/fuse` on Linux/macOS or `%USERPROFILE%\.dotnet\tools\fuse.exe` on Windows) is used or the extension downloads the matching GitHub release automatically:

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
