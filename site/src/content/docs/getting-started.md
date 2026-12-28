---
title: Getting Started
pageTitle: Get Started with Fuse 9.0
description: Install Fuse 9.0 with dotnet tool install, register agent hooks with fuse init, connect Zed with fuse lsp, and run your first HEAD-diffed check and affected test pass.
section: Start
intro: Set up Fuse in your repository in two commands, run your first introduced-error check and affected test pass, and optionally connect Zed to the same warm engine.
audienceFor: a developer with a .NET, TypeScript, or Svelte repository who wants faster agent verification and editor intelligence.
audienceAfter: your AI agents use Fuse automatically through hooks, and you can inspect every check, test, or LSP session directly. Read Editor and LSP (Zed) or Connect Your Agent next.
dateModified: "2026-12-28"
---

## Requirements

- Install the **.NET 11 SDK** (required to run Fuse 9.0.0; your solution projects can target older frameworks).
- Work inside a **git repository** with at least one commit so `HEAD` exists.
- Run `dotnet restore` for `.NET` projects, and install `node_modules` on **Node.js 20+** if the repository contains frontend packages.

## 1. Install Fuse

```bash
dotnet tool install -g Fuse
```

NuGet automatically selects the NativeAOT client and ReadyToRun `fuse-engine.dll` package for your platform (`win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `linux-musl-*`, or portable `any`). Keep `~/.dotnet/tools` (`%USERPROFILE%\.dotnet\tools` on Windows) on your `PATH` and on your harness's `PATH`.

Verify the installation:

```bash
fuse --version
```

## 2. Set Up Your Repository

In the root of your repository, run:

```bash
fuse init
```

```text
wrote .claude/settings.json
wrote .gitignore
fuse: hooks registered by Fuse 9.0.0; after each edit your agent gets the compiler errors the edit introduced, `dotnet test` runs the affected tests, and `dotnet build` prints only its errors
```

`fuse init` inspects the repository root for agent harnesses (Claude Code, Cursor, Codex, Gemini CLI, GitHub Copilot CLI, OpenCode, Muse Code, and `.vscode/` for MCP) and writes Fuse entries for each one it finds. If it finds none, it writes Claude Code settings. Pass `--instructions` to add a compact Fuse command block to `AGENTS.md` (and `CLAUDE.md` / `GEMINI.md` when present).

The first command starts the repository's background engine (`fuse-engine.dll`). It stays warm until 30 idle minutes pass, so every later hook, CLI command, MCP call, and `fuse lsp` editor session reuses it.

## 3. Check an Edit

Rename a public method that another project calls, then run:

```bash
fuse check
```

```text
removed: public int Add(int a, int b) (2 error(s))
App/Program.cs(3,30): error CS1061: 'Calc' does not contain a definition for 'Add' and no accessible extension method 'Add' accepting a first argument of type 'Calc' could be found (are you missing a using directive or an assembly reference?)
Lib.Tests/CalcTests.cs(6,54): error CS1061: 'Calc' does not contain a definition for 'Add' and no accessible extension method 'Add' accepting a first argument of type 'Calc' could be found (are you missing a using directive or an assembly reference?)
fuse: 2 error(s) introduced in 2 file(s) (App, Lib.Tests) in 0.47 s; Lib declarations changed, 2 dependent project(s) checked; tree 9f2c41aa07b3 over 1 changed file(s)
```

- Only errors absent from `HEAD` are printed.
- Callers broken by the same declaration change group under one cause header.
- Exit code `0` means clean, `1` means errors to fix, and `2` means Fuse refused or could not answer.
- Edits inside a method body bind only the edited file, answering in tens to hundreds of milliseconds.

## 4. Run Affected Tests

Undo the rename, change a method body so a test fails, and run:

```bash
fuse test
```

```text
FAILED Lib.Tests.CalcTests.Multiplies
  Assert.Equal() Failure: Values differ
  Expected: 6
  Actual:   7
  at Lib.Tests.CalcTests.Multiplies() in Lib.Tests/CalcTests.cs:line 9
fuse: 1 failed, 0 passed in 2.1 s; ran 1 test(s) affected by your changes out of 2; fuse test --all runs everything; from shadow copy (without MSBuild)
```

When only `.cs` files changed and the test project does not walk parent directories from `AppContext.BaseDirectory`, Fuse emits only the changed assemblies into a shadow copy and runs the affected tests without MSBuild. Run `fuse test --all --solution <solution>` whenever you want the full suite.

## 5. Connect Zed Editor (Optional)

If you review or edit the same repository in Zed, install `extensions/zed-fuse` as a dev extension and disable stock C# servers so Zed shares Fuse's warm daemon:

```json
{
  "languages": {
    "CSharp": {
      "language_servers": ["fuse", "!roslyn", "!omnisharp", "!csharp-ls"]
    }
  }
}
```

See [Editor and LSP (Zed)](/docs/editor) for the complete setup, CodeLens configuration, and navigation shortcuts.

## 6. See What Your Agent Receives

Your agent does not need to invoke `fuse check` manually because the registered hooks run on every edit, shell build/test command, and stop event. To inspect the exact payload Claude Code receives after editing `Lib/Calc.cs`:

```bash
echo '{"tool_input":{"file_path":"Lib/Calc.cs"}}' | fuse hook claude post-edit
```

When the edit introduces no errors, the hook prints nothing.

## Next Steps

- [Editor and LSP (Zed)](/docs/editor): configure `fuse lsp`, CodeLens, inheritance navigation, and ILSpy decompilation.
- [Connect Your Agent](/docs/harnesses): inspect the exact files `fuse init` writes for each harness and MCP host.
- [Code Intelligence and Refactoring](/docs/code-intelligence): use `fuse find --all`, `fuse outline`, `fuse refs`, `fuse path`, and `fuse refactor`.
- [Limits](/docs/limits): know what a source check skips and when to run `fuse build`.
