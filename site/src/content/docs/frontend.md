---
title: Frontend and Contracts
pageTitle: TypeScript, Svelte 5, ESLint, Vitest, and Cross-Stack Contracts
description: Check TypeScript, Svelte 5, and SvelteKit edits against HEAD with warm ESLint and Vitest sidecars, frontend navigation, and cross-stack contract tracking.
section: Workflows
intro: Fuse checks frontend code the same way it checks C#. It runs your repository's own TypeScript, Svelte, ESLint, and Vitest packages in warm Node.js sidecars, subtracts errors already present at HEAD, and links backend endpoints to generated TypeScript clients.
audienceFor: teams with TypeScript, Svelte 5, or SvelteKit code, standalone or alongside a .NET backend.
audienceAfter: you know what Fuse discovers automatically, which Node.js prerequisites apply, how ESLint and Vitest workers run, and how cross-stack contract drift is blocked.
dateModified: "2026-12-28"
---

## Automatic Discovery

Fuse discovers frontend roots from repository manifests with no config file required. Each root records its `package.json` directory, tsconfig files, package manager (`pnpm`, `npm`, `yarn`, or `bun`), installed tooling, scripts, and committed OpenAPI artifacts. Run `fuse graph --json` to inspect discovered roots.

| File Types | Handling |
| --- | --- |
| `.ts`, `.tsx`, `.mts`, `.cts` | One warm TypeScript language service per leaf tsconfig shard. |
| `.svelte` | Both `svelte.compile` and `svelte2tsx` type-checking, diffed against `HEAD`. |
| `.svelte.ts`, `.svelte.js`, `.svelte.mts`, `.svelte.mjs` | Compiled via `compileModule` before TypeScript checking. |
| `.js`, `.jsx`, `.mjs`, `.cjs` | Checked when covered by `tsconfig.json` or `jsconfig.json` with `allowJs` or `checkJs`. |

Solution-style `tsconfig.json` files (`"files": []` with `"references"`) expand to their leaf shards automatically. Repositories with no frontend root start no Node.js processes. Frontend-only repositories need no `.csproj` files.

## Prerequisites

Frontend checks load packages installed in your repository inside an isolated Node.js sidecar:

- **Node.js 20 or later** on `PATH` (or standard Homebrew, nvm, fnm, or Volta locations on Linux and macOS).
- **Installed packages** in the frontend root: `typescript`, `svelte` and `svelte2tsx` for `.svelte` files, `eslint` (v9/v10 flat config) for linting, and `vitest` for affected tests.

If Node.js or a required package is missing, Fuse prints a prerequisite advisory and still checks any stack whose prerequisites are met. Fuse never runs `npm install` or `pnpm install` in your working tree.

## TypeScript, Svelte 5, and SvelteKit Checks

Each changed file is checked against its `HEAD` baseline using the same `CompilerError` model as C#, so only introduced errors appear:

- **TypeScript:** runs `ts.createLanguageService` per leaf tsconfig shard over a shared `DocumentRegistry`.
- **Svelte 5:** runs `svelte.compile` (template, rune, CSS, and accessibility diagnostics) and `svelte2tsx` type-checking, subtracting `HEAD` diagnostics from both.
- **SvelteKit:** reads `.svelte-kit/tsconfig.json` and generated route types from disk. If `+page`, `+layout`, or `+server` files changed without regenerating types, Fuse emits an advisory naming `svelte-kit sync`.

## Warm ESLint and Vitest Workers

| Worker | Trigger | Behavior |
| --- | --- | --- |
| ESLint (`eslint-runner.mjs`) | `fuse gate --autofix`, `fuse fix --apply` | Loads flat-config ESLint (`eslint.config.*`), caches by file content, and recycles when config, `package.json`, tsconfig, or local rules change. Writes fixes only after proving the result parses (`svelte.parse` for `.svelte`) and lowers introduced errors. |
| Vitest (`vitest-runner.mjs`) | `fuse test`, `fuse gate --test` | Reruns affected specs with module invalidation, added/removed test discovery, and `vi.mock` tracking. Falls back to `vitest run --related` when aliases or workspace links block static reachability. |

Browser-mode Vitest and Playwright suites run through explicit CLI stages rather than the warm worker.

## Frontend Navigation

`fuse outline` and `fuse refs` inspect `.ts`, `.tsx`, `.svelte`, and `.svelte.ts` files through the same warm worker. `fuse find --frontend` and `fuse find --all` search TypeScript and Svelte exports and routes without compiling. See [Code Intelligence and Refactoring](/docs/code-intelligence) for full flags.

## Cross-Stack Contracts

Fuse indexes three legs of a backend-to-frontend API contract for each workspace generation:

1. **ASP.NET Core endpoints and DTOs** from compiled C# (controller routes, minimal API routes and groups, `JsonPropertyName`, naming policies, ignored properties, and polymorphic discriminators).
2. **Committed OpenAPI documents** (`.json`, `.yaml`, `.yml`) diffed against `HEAD` by operation and schema.
3. **Generated TypeScript clients** (path-keyed types, function clients, and class clients) traced through imports and one wrapper layer.

Each edge carries a `ContractProvenance` value: `Semantic`, `SchemaArtifact`, `Inferred`, or `Absent` (when no committed OpenAPI document exists). `fuse graph`, `fuse impact`, `fuse brief`, and `fuse lsp` (CodeLens `K frontend callers` and hover cards) surface these links.

`fuse partition` and `fuse plan compile` lift an endpoint, its DTOs, OpenAPI spec, and generated client into wave 0 together. `fuse judge`, `fuse swarm verify`, and `fuse swarm land` refuse stale contracts where a DTO changed without updating its OpenAPI document or generated client. See [Parallel Agents and Swarms](/docs/swarms) for wave execution.

<figure class="diagram-frame">
<svg viewBox="0 0 720 132" width="100%" role="img" aria-labelledby="contract-diag-title contract-diag-desc" xmlns="http://www.w3.org/2000/svg" font-family="Geist, ui-sans-serif, system-ui, sans-serif">
  <title id="contract-diag-title">Cross-Stack Contract Graph</title>
  <desc id="contract-diag-desc">Fuse links ASP.NET Core DTOs and endpoints through committed OpenAPI documents to generated TypeScript clients, Svelte 5 components, and Vitest specs.</desc>
  <defs>
    <marker id="ct-arr" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
      <path d="M2 2 8 5 2 8" fill="none" stroke="var(--line-strong)" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>
    </marker>
    <marker id="ct-saf" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
      <path d="M2 2 8 5 2 8" fill="none" stroke="var(--saffron-bar)" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>
    </marker>
  </defs>
  <rect x="14" y="30" width="142" height="62" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="85" y="57" text-anchor="middle" font-size="12" font-weight="600" fill="var(--fg)">ASP.NET Core</text>
  <text x="85" y="74" text-anchor="middle" font-size="10.5" fill="var(--muted)">Endpoints &amp; DTOs</text>
  <line x1="156" y1="61" x2="192" y2="61" stroke="var(--saffron-bar)" stroke-width="1.5" marker-end="url(#ct-saf)"/>
  <rect x="196" y="30" width="136" height="62" rx="6" fill="var(--saffron-tint)" stroke="var(--saffron-bar)" stroke-width="1.3"/>
  <text x="264" y="57" text-anchor="middle" font-size="12" font-weight="600" fill="var(--saffron-ink)">OpenAPI Spec</text>
  <text x="264" y="74" text-anchor="middle" font-size="10.5" fill="var(--body)">Diffed vs HEAD</text>
  <line x1="332" y1="61" x2="368" y2="61" stroke="var(--saffron-bar)" stroke-width="1.5" marker-end="url(#ct-saf)"/>
  <rect x="372" y="30" width="144" height="62" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="444" y="57" text-anchor="middle" font-size="12" font-weight="600" fill="var(--fg)">TS Client</text>
  <text x="444" y="74" text-anchor="middle" font-size="10.5" fill="var(--muted)">Types &amp; wrappers</text>
  <line x1="516" y1="61" x2="552" y2="61" stroke="var(--line-strong)" stroke-width="1.4" marker-end="url(#ct-arr)"/>
  <rect x="556" y="30" width="150" height="62" rx="6" fill="var(--surface)" stroke="var(--line-strong)" stroke-width="1.2"/>
  <text x="631" y="57" text-anchor="middle" font-size="12" font-weight="600" fill="var(--fg)">Svelte 5 &amp; Vitest</text>
  <text x="631" y="74" text-anchor="middle" font-size="10.5" fill="var(--muted)">Callers &amp; specs</text>
  <text x="360" y="114" text-anchor="middle" font-size="10.5" fill="var(--muted)">Provenance: Semantic | SchemaArtifact | Inferred | Absent</text>
</svg>
<figcaption>A C# DTO change traces through OpenAPI to TypeScript clients, Svelte 5 callers, and affected Vitest specs.</figcaption>
</figure>

## Sidecars and Memory Containment

Worker scripts are embedded in the Fuse binary and extracted to Fuse's local state directory, so repository files cannot override them. Sidecars run with `NODE_OPTIONS` and `NODE_PATH` scrubbed under the shared machine memory budget and are shed before compiled Roslyn projects under host memory pressure. See [How It Works](/docs/how-it-works) and [Limits](/docs/limits) for memory details.
