---
title: Frontend and Contracts
pageTitle: TypeScript, Svelte 5, ESLint, Vitest and Cross-Stack Contracts
description: Check TypeScript, Svelte 5 and SvelteKit edits against HEAD with warm ESLint and Vitest sidecars, frontend outlines and references, and cross-stack contracts linking ASP.NET Core endpoints, OpenAPI specs, and generated TypeScript clients.
section: Workflows
intro: "Fuse checks frontend code the same way it checks C#: it keeps warm language services running, subtracts errors already present at HEAD, and links ASP.NET Core endpoints and DTOs to their OpenAPI specs and generated TypeScript clients."
audienceFor: teams with TypeScript, Svelte 5, or SvelteKit code, either standalone or alongside a .NET backend.
audienceAfter: you know what Fuse discovers automatically, what Node.js and package prerequisites apply, how warm ESLint and Vitest workers operate, and how cross-stack contract drift is blocked before landing.
dateModified: "2026-12-28"
---

## What Fuse Discovers

Fuse discovers frontend roots directly from your repository manifests with zero configuration. A frontend root is one package directory (`package.json`), its tsconfig files, package manager (`pnpm`, `npm`, `yarn`, or `bun`), presence of TypeScript, Svelte, SvelteKit, ESLint, or Vitest, declared scripts, and committed OpenAPI artifacts. Inspect discovered roots with `fuse graph --json`.

Fuse checks `.ts`, `.tsx`, `.mts`, `.cts`, `.svelte`, Svelte rune modules (`.svelte.ts`, `.svelte.js`, `.svelte.mts`, `.svelte.mjs`), and plain `.js`/`.jsx`/`.mjs`/`.cjs` files when covered by a `tsconfig.json` or `jsconfig.json` with `allowJs` or `checkJs`. Solution-style `tsconfig.json` files (`"files": []` with `"references"`) expand to their leaf shards automatically.

A repository with no frontend root starts zero Node.js processes. A frontend-only repository requires no `.csproj` files.

## Requirements

Frontend checks run your repository's own installed packages inside an isolated Node.js sidecar managed by the engine:

- **Node.js 20 or later** on `PATH` (or in standard Homebrew, nvm, fnm, or Volta locations on Linux/macOS).
- **Installed packages** in the frontend root: `typescript` for type-checking, `svelte` and `svelte2tsx` for `.svelte` files, `eslint` (v9/v10 flat config) for linting, and `vitest` for affected tests.

When Node.js or required packages are absent, Fuse prints a clear prerequisite advisory instead of guessing and still checks any stack whose prerequisites are met. Fuse never runs `npm install` or `pnpm install` in your main working tree.

## Checking TypeScript and Svelte 5

Each changed frontend file is compared against its `HEAD` baseline so only introduced errors appear (including related locations on the same `CompilerError` model used for C#):

- **TypeScript:** one warm TypeScript language service per leaf tsconfig shard.
- **Svelte 5:** runs both `svelte.compile` (template diagnostics, rune misuse, CSS, accessibility) and `svelte2tsx` transformed type-checking, subtracting `HEAD` diagnostics from both. Rune modules compile via `compileModule`.
- **SvelteKit:** reads `.svelte-kit/tsconfig.json` and generated route types from disk; if `+page`, `+layout`, or `+server` files changed without regenerating route types, Fuse emits an advisory naming `svelte-kit sync`.

## Warm Linting with ESLint

`fuse gate --autofix` and `fuse fix --apply` load flat-config ESLint (`eslint.config.*`, ESLint v9/v10) in a warm worker that caches by file content and recycles automatically when config, `package.json`, tsconfig, or local rules change. Error-severity lint issues surface as compiler errors, and automatic fixes are written by the client only after Fuse proves the fixed text parses (`svelte.parse` for `.svelte`) and strictly lowers introduced errors.

## Affected Frontend Tests with Vitest

`fuse test` and `fuse gate --test` rerun affected specs in a warm Vitest worker with module invalidation, added/removed test discovery, and `vi.mock` tracking. When path aliases or workspace links prevent exact static reachability, Fuse falls back to `vitest run --related`. Browser-mode Vitest or Playwright suites run through explicit CLI stages rather than the warm worker.

## Frontend Navigation

`fuse outline` and `fuse refs` inspect `.ts`, `.tsx`, `.svelte`, and `.svelte.ts` files through the same warm worker, while `fuse find --frontend` and `fuse find --all` search TypeScript/Svelte exports and routes without compiling.

## Cross-Stack Contracts

Fuse indexes all three legs of a backend-to-frontend API contract per workspace generation:

1. **ASP.NET Core endpoints and DTOs** from compiled C# (controller routes, minimal API routes/groups, `JsonPropertyName`, naming policies, ignored properties, polymorphic discriminators).
2. **Committed OpenAPI documents** (`.json`, `.yaml`, `.yml`) diffed against `HEAD` by operation and schema. If none exist, Fuse marks the contract index semantic-only rather than complete.
3. **Generated TypeScript clients** (path-keyed types, function clients, class clients) traced through imports and one wrapper layer.

Each link carries provenance (`semantic`, `artifact`, `inferred`, or `absent`). `fuse graph`, `fuse impact`, `fuse brief`, and `fuse lsp` (CodeLens `K frontend callers` and hover cards) surface these links. `fuse partition` and `fuse plan compile` lift an endpoint, its DTOs, OpenAPI spec, and generated client into wave 0 together, and `fuse judge` / `fuse swarm verify` / `fuse swarm land` refuse stale contract triples where a DTO changed without updating its OpenAPI document or generated client.

## Sidecars and Memory Containment

Worker scripts are embedded inside the Fuse binary and extracted to Fuse's local state directory so no script in your repository can override them. Sidecars run with `NODE_OPTIONS` and `NODE_PATH` scrubbed under the shared machine memory budget (`MachineMemoryBudget`), fold their working set into the engine's memory telemetry, and are shed first under host memory pressure before compiled Roslyn projects.
