---
title: Code Intelligence and Refactoring
pageTitle: Code Intelligence, Navigation, and Verified Refactoring
description: "Search C# symbols and assets with fuse find, outline types, trace callers and paths with fuse refs and fuse path, and run verified refactorings."
section: Workflows
intro: Fuse keeps syntax, symbol-edge, and workspace-asset indexes warm in the shared engine daemon. Agents query symbols, trace call paths, and verify refactorings in memory before editing disk.
audienceFor: developers and agent orchestrators who need compiler-accurate navigation and refactoring from the CLI or MCP.
audienceAfter: you know when to use fuse find, fuse outline, fuse refs, fuse path, fuse impact, fuse refactor, and fuse fix.
dateModified: "2026-12-28"
---

## Command Summary

| Command | Requires Compile | Purpose |
| --- | --- | --- |
| `fuse find` | No | Search C# declarations and non-C# workspace assets. |
| `fuse outline` | No | Print signatures and 1-based line numbers without bodies. |
| `fuse refs` | Yes (Roslyn) | Find definitions, implementations, overrides, and transitive callers. |
| `fuse path` | Edge index | Trace shortest cycle-free call and dependency paths between two symbols. |
| `fuse impact` | Yes (Roslyn + assets) | List affected projects, files, symbols, tests, and cross-asset references. |
| `fuse graph` | Yes | Print the project DAG, frontend roots, coupling clusters, and test ownership. |
| `fuse refactor` | Yes (Roslyn) | Preview or apply `rename`, `move`, `adjust-namespaces`, `fix-usings`, and `batch`. |
| `fuse fix` | Yes (Roslyn / ESLint) | Preview or apply deterministic fixes for introduced errors. |

All read-only inspection commands (`find`, `outline`, `refs`, `path`, `graph`, `impact`, `brief`, `partition`) are also available through the `fuse_inspect` MCP tool. See [Commands](/docs/commands#fuse-mcp) for schemas.

## Search Symbols and Assets (`fuse find`)

`fuse find` queries syntax and workspace-asset indexes without compiling, even when the working tree has errors.

```bash
fuse find "*Repository" --types
fuse find --derived IRepository --project Billing
```

Pass `--all` to search C# declarations alongside TypeScript/Svelte exports and routes, YAML/OpenAPI specs, Markdown headings, and SQL tables, views, and indexes. Filter by asset category with `--assets <kind>`, `--frontend`, `--specs`, `--docs`, or `--sql`:

```bash
fuse find OrderLedger --all
fuse find billing.order_ledger --sql
fuse find UC-ORDER --specs
```

The index updates incrementally, honors `.gitignore` and `.fuseignore`, and skips `bin/`, `obj/`, `node_modules/`, and lockfiles. Run `fuse slim` to drop transient index maps before heavy external builds.

## Outline Declarations (`fuse outline`)

`fuse outline` prints namespaces, attributes, XML doc summaries, signatures, and 1-based line numbers for C#, TypeScript, and Svelte files without method bodies. Add `--types` for one line per top-level type:

```bash
fuse outline src/Billing --types
fuse outline src/Billing/OrderService.cs
fuse outline --project Billing --types
```

Skeleton mode covers up to 200 files per call; `--types` covers up to 1,000 files. See [Benchmarks](/docs/benchmarks#code-intelligence-and-refactoring) for measured byte-reduction ratios.

## Trace References and Call Paths (`fuse refs`, `fuse path`)

`fuse refs` resolves a symbol by `--symbol` or `--at path:line:col` against the full Roslyn compilation:

```bash
fuse refs --symbol Billing.IPaymentPort.Charge --implementations
fuse refs --symbol Billing.LedgerWriter.Commit --callers --depth 4
fuse refs --at src/Billing/OrderService.cs:42:18 --kind call
```

- `--implementations` lists interface implementations, member overrides, and derived classes.
- `--callers --depth <n>` (1 to 8) walks backward across `call`, `implementation`, and `override` edges with cycle detection.
- `--kind <kind>` filters to `call`, `read`, `write`, `type`, `base`, `attribute`, `using`, or `cref`.

`fuse path <from-symbol> <to-symbol>` finds shortest cycle-free paths across project and interface boundaries via bounded breadth-first search:

```bash
fuse path App.OrderController.Place Billing.LedgerWriter.Commit --max-depth 6 --max-paths 5
```

Each hop prints its edge kind, confidence (`semantic` from Roslyn or `syntax` fallback for unloaded projects), and location. Filter edges with `--kinds <list>` and add `--json` for structured output.

## Measure Blast Radius (`fuse impact`, `fuse graph`)

Run `fuse impact` before editing to see owning projects, transitive dependents, affected symbols, and owning test projects:

```bash
fuse impact src/Billing/OrderLedger.cs
fuse impact --symbol Billing.LedgerWriter.Commit
```

Non-C# matches in YAML specs, Markdown docs, SQL migrations, and frontend files appear as advisory `text-ref` entries beside cross-stack contract links. Run `fuse graph --json` for the full project DAG and coupling clusters.

## Verified Refactorings (`fuse refactor`)

`fuse refactor` plans `rename`, `move`, `adjust-namespaces`, `fix-usings`, and `batch` edits in memory. Roslyn and analyzers verify the transformed solution before anything is written:

```bash
fuse refactor rename --symbol Billing.OrderService --to OrderCoordinator --diff
fuse refactor rename --symbol Billing.OrderService --to OrderCoordinator --apply
```

- **Preview by default:** pass `--diff` for a unified git diff. Pass `--apply` to write atomically from the client with SHA-256 disk-match checks and rollback on failure.
- **Conflict refusal:** plans that touch files owned by another live session, violate a frozen surface guard, create ambiguous usings, or lack a project reference are refused. `--allow-errors` never bypasses conflicts.
- **Advisories:** mentions in `.yaml`, `.json`, `.md`, `.ts`, `.svelte`, and `.csproj` files are reported only and never edited.

## Deterministic Auto-Fixes (`fuse fix`)

`fuse fix [paths...]` plans deterministic Roslyn and flat-config ESLint fixes: missing or unused usings, `CS0535` interface stubs, unambiguous distance-1 member typos, and `async` signatures. It proves error reduction in memory, previews by default, and writes only with `--apply`.

Combine checking, auto-fixing, and affected tests in one call with `fuse gate --session <name> --autofix --test`.
