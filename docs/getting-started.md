---
title: Getting Started
pageTitle: Get Started with Fuse 9.0
description: "Install Fuse with dotnet tool install, register agent hooks with fuse init, connect Zed with fuse lsp, and run your first check and affected test pass."
section: Start
intro: Install Fuse, register hooks in two commands, run your first introduced-error check and affected test pass, and optionally connect Zed to the same engine.
audienceFor: a developer with a .NET, TypeScript, or Svelte repository who wants faster agent checks and editor navigation.
audienceAfter: your agents run Fuse through hooks, and you can invoke checks, tests, or LSP sessions directly. Read Editor and LSP (Zed) or Connect Your Agent next.
dateModified: "2026-12-30"
---

## Requirements

- Install the **.NET 11 SDK**. Your solution projects can target older frameworks.
- Use a **git repository** with at least one commit (`HEAD`).
- Run `dotnet restore` for `.NET` projects, and install `node_modules` on **Node.js 20+** if you check frontend packages.

## 1. Install Fuse

```bash
dotnet tool install -g Fuse
```

NuGet installs the NativeAOT `fuse` client and ReadyToRun `fuse-engine.dll` for your platform. Keep `~/.dotnet/tools` (`%USERPROFILE%\.dotnet\tools` on Windows) on your `PATH` and your harness's `PATH`.

Verify the install:

```bash
fuse --version
```

## 2. Register Repository Hooks

Run `fuse init` from your repository root:

```bash
fuse init
```

```text
wrote .claude/settings.json
wrote .gitignore
fuse: hooks registered by Fuse 9.0.0; after each edit your agent gets the compiler errors the edit introduced, `dotnet test` runs the affected tests, and `dotnet build` prints only its errors
```

`fuse init` detects agent harnesses in the repository root and writes Fuse entries for each one. If it finds none, it writes Claude Code settings. Pass `--instructions` to add a short Fuse section to `AGENTS.md` (and `CLAUDE.md` or `GEMINI.md` when present).

The first command starts `fuse-engine.dll` in the background. Later hooks, CLI calls, MCP calls, and `fuse lsp` sessions share that running engine; see [How It Works](/docs/how-it-works).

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

- Fuse prints only errors absent from `HEAD`.
- Callers broken by the same declaration change group under one header.
- Exit code `0` is clean, `1` means errors to fix, and `2` means Fuse refused or could not answer.
- Edits inside a method body bind only the edited file.

## 4. Run Affected Tests

Undo the rename, break a method body so a test fails, and run:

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

For C#-only edits, Fuse emits changed assemblies into a shadow copy and skips MSBuild when the test project does not walk parent directories from `AppContext.BaseDirectory`. Run `fuse test --all --solution <solution>` for the full suite.

## 5. Connect Zed (Optional)

Install Zed's official **C#** extension (for `.cs` syntax detection) and `extensions/zed-fuse` as a dev extension. Zed starts `fuse` automatically alongside `roslyn` (keeping `roslyn` autocomplete). To enable CodeLens and run Fuse as the sole C# server sharing one engine, add `"!roslyn"` in `settings.json`:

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

See [Editor and LSP (Zed)](/docs/editor) for build steps, CodeLens, and LSP capabilities.

## 6. Inspect Hook Output

Registered hooks run automatically on edits, shell build/test commands, and stop events. To preview what Claude Code receives after editing `Lib/Calc.cs`:

```bash
echo '{"tool_input":{"file_path":"Lib/Calc.cs"}}' | fuse hook claude post-edit
```

If the edit introduces no errors, the hook prints nothing.

## Next Steps

- [Editor and LSP (Zed)](/docs/editor): configure `fuse lsp`, CodeLens, inheritance navigation, and ILSpy decompilation.
- [Connect Your Agent](/docs/harnesses): check the files `fuse init` writes for each harness and MCP host.
- [Code Intelligence](/docs/code-intelligence): use `fuse find`, `fuse outline`, `fuse refs`, `fuse path`, and `fuse refactor`.
- [Limits](/docs/limits): learn what source checks skip and when to run `fuse build`.
