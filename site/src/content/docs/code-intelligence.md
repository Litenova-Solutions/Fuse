---
title: Code Intelligence and Refactoring
pageTitle: Code Intelligence, Discovery and Verified Refactoring
description: "Search C# symbols and non-C# assets with fuse find, outline declarations with fuse outline, trace transitive callers and multi-hop call paths with fuse refs and fuse path, measure symbol blast radius with fuse impact, and apply compiler-verified refactorings and auto-fixes."
section: Workflows
intro: Agents burn context reading full source files and running blind grep loops. Fuse keeps syntax, semantic-edge, and workspace-asset indexes warm in the same daemon that powers fuse check and fuse lsp, so agents can locate symbols, trace multi-hop paths across interfaces, and verify refactorings in memory before touching disk.
audienceFor: developers and agent orchestrators who want fast, compiler-accurate navigation and safe refactoring from the CLI or MCP.
audienceAfter: you know when to use fuse find, fuse outline, fuse refs, fuse path, fuse impact, fuse refactor, and fuse fix, and how preview-first safety works.
dateModified: "2026-12-28"
---

## Find C# Symbols and Non-C# Assets (`fuse find`)

`fuse find` searches Fuse's syntax and workspace-asset indexes without compiling, answering in milliseconds even while the working tree has broken code or unloaded projects.

```bash
fuse find "*Repository" --types
fuse find --derived IRepository --project Billing
```

Pass `--all` to search C# declarations alongside TypeScript/Svelte exports and routes, YAML/OpenAPI specs, Markdown headings, and SQL tables/views/indexes in one grouped response, or filter to specific asset categories with `--assets <kind>`, `--frontend`, `--specs`, `--docs`, or `--sql`:

```bash
fuse find OrderLedger --all
fuse find billing.order_ledger --sql
fuse find UC-ORDER --specs
```

The asset index updates incrementally, respects `.gitignore` and `.fuseignore`, skips `bin/`, `obj/`, `node_modules/`, and lockfiles, and drops transient maps on idle or via `fuse slim`.

## Read Declarations Without Bodies (`fuse outline`)

`fuse outline` prints namespaces, attributes, XML doc summaries, signatures, and 1-based line numbers for C#, TypeScript, and Svelte files without method bodies. Pass `--types` for one line per top-level type when scanning a folder or project:

```bash
fuse outline src/Billing --types
fuse outline src/Billing/OrderService.cs
fuse outline --project Billing --types
```

Skeleton mode covers up to 200 files per call; `--types` covers up to 1,000 files and compresses raw source bytes by 13.5x to 54.5x across the Fuse 9.0.0 benchmark repositories ([Benchmarks](/docs/benchmarks#code-intelligence-and-refactoring)).

## Find Definitions, Implementations, and Transitive Callers (`fuse refs`)

`fuse refs` resolves a symbol by qualified name (`--symbol`) or 1-based location (`--at path:line:col`) against the unsummarized source compilation so cross-project references are never hidden.

```bash
fuse refs --symbol Billing.IPaymentPort.Charge --implementations
fuse refs --symbol Billing.LedgerWriter.Commit --callers --depth 4
fuse refs --at src/Billing/OrderService.cs:42:18 --kind call
```

- `--implementations` expands interface implementations, member overrides, and derived classes.
- `--callers --depth <n>` (1 to 8) walks the persistent symbol-edge index backward across `call`, `implementation`, and `override` edges with cycle detection.
- `--kind <kind>` filters to `call`, `read`, `write`, `type`, `base`, `attribute`, `using`, or `cref`.

## Trace Multi-Hop Call Paths (`fuse path`)

`fuse path <from-symbol> <to-symbol>` computes shortest cycle-free call and dependency paths across project and interface boundaries via bounded breadth-first search over the incremental symbol-edge index:

```bash
fuse path App.OrderController.Place Billing.LedgerWriter.Commit --max-depth 6 --max-paths 5
```

Each hop prints its edge kind (`call`, `implementation`, `override`, `type`, `read`, `write`, `attribute`), confidence (`semantic` from Roslyn or `syntax` fallback for unloaded projects), and file location. Filter edges with `--kinds <list>` and request structured output with `--json`.

## Measure Blast Radius (`fuse impact` and `fuse graph`)

`fuse impact` computes owning projects, transitive dependents, candidate files, affected symbols, and owning test projects before an agent starts editing:

```bash
fuse impact src/Billing/OrderLedger.cs
fuse impact --symbol Billing.LedgerWriter.Commit
```

Non-C# references in YAML specs, Markdown docs, SQL migrations, and frontend files appear as advisory `text-ref` entries beside semantic cross-stack contract links. Use `fuse graph --json` to inspect the full project DAG, frontend roots, coupling clusters, and test ownership map.

## Verified Refactorings (`fuse refactor`)

`fuse refactor` plans `rename`, `move`, `adjust-namespaces`, `fix-usings`, and multi-step `batch` transactions in memory and verifies the transformed solution with Roslyn and analyzers before writing a single byte to disk:

```bash
fuse refactor rename --symbol Billing.OrderService --to OrderCoordinator --diff
fuse refactor rename --symbol Billing.OrderService --to OrderCoordinator --apply
```

- **Preview is the default.** Add `--diff` for a unified git diff (including rename headers); pass `--apply` to write atomically from the client with SHA-256 disk-match checks and full rollback on write failure.
- **Hard conflict refusal.** Plans that edit files owned exclusively by another live session, modify declarations under a frozen surface guard, create ambiguous usings, or lack a project reference are refused cleanly; `--allow-errors` never bypasses conflicts.
- **Non-C# advisories.** Mentions in `.yaml`, `.json`, `.md`, `.ts`, `.svelte`, and `.csproj` files are listed as advisories and never edited automatically.

## Deterministic Auto-Fixes (`fuse fix`)

`fuse fix [paths...]` plans deterministic Roslyn and flat-config ESLint fixes (missing/unused usings, `CS0535` interface stubs, unambiguous distance-1 member typos, and `async` signatures), proves strict error reduction in memory, previews by default, and writes only with `--apply`. Workers can combine checking, auto-fixing, and affected tests in one call with `fuse gate --session <name> --autofix --test`.

Every read-only inspection verb (`find`, `outline`, `refs`, `path`, `graph`, `impact`, `brief`, `partition`) is also exposed under the single read-only MCP tool `fuse_inspect`. See [Commands](/docs/commands#fuse-mcp) for all flags and schemas.
