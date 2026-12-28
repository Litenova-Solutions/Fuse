# Fuse Extension for Zed

Registers the `fuse` language server (`fuse lsp`) in Zed for `CSharp`, `TypeScript`, `TSX`, and `Svelte`, sharing the repository's single warm Fuse engine across both Zed and your AI coding agents.

## Requirements

- Install Fuse 9.0.0+: `dotnet tool install -g Fuse` (ensure `~/.dotnet/tools` is on `PATH`).
- Rust toolchain with `wasm32-wasip1` target (`rustup target add wasm32-wasip1`) when installing as a local dev extension in Zed.

## Installing in Zed

1. Open Zed Command Palette (`Ctrl+Shift+P` or `Ctrl+Shift+A`).
2. Run `zed: install dev extension` and select `extensions/zed-fuse`.
3. Configure `~/.config/zed/settings.json`:

```json
{
  "semantic_tokens": "combined",
  "code_lens": "on",
  "inlay_hints": { "enabled": true },
  "languages": {
    "CSharp": {
      "language_servers": ["fuse", "!roslyn", "!csharp-ls", "!omnisharp"]
    },
    "TypeScript": {
      "language_servers": ["vtsls", "fuse", "..."]
    },
    "Svelte": {
      "language_servers": ["svelte-language-server", "fuse", "..."]
    }
  }
}
```
