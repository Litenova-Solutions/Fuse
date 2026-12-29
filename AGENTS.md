# Fuse: contributor and agent guide

Fuse is a .NET 11 tool (`fuse`) that keeps a warm Roslyn, frontend, and contract compilation engine per repository and gives both AI coding agents and editors (via `fuse lsp`) introduced compiler errors, affected-test runs, code intelligence, and IDE language-server features. [README.md](README.md) describes the product, [site/src/content/docs/index.md](site/src/content/docs/index.md) indexes the documentation, and [site/src/content/docs/how-it-works.md](site/src/content/docs/how-it-works.md) describes how it works.

## Layout

- `src/`: modular capability project pairs enforcing compile-time NativeAOT client isolation from the Roslyn/MSBuild engine daemon. [site/docs/architecture.html](site/docs/architecture.html) lists every layer row and dependency rule enforced by `NamespaceDependencyTests`:
  - **Client and foundation (AOT-compatible, zero Roslyn/MSBuild):**
    - `src/Fuse/`: the packed `Fuse` dotnet tool (`fuse`, NativeAOT client): `Program.cs`, `Cli/`, `Hooks/`, `Mcp/`, `Lsp/` (LSP 3.17 stdio bridge), `Harnesses/`, and `Operations/`.
    - `src/Fuse.Primitives/`: `Identity/`, `Paths/`, `Failures/`, `Telemetry/`, and `Diagnostics/` (`CompilerError`, `DiagnosticRelatedLocation`, `RepairPacket`).
    - `src/Fuse.Protocol/`: pipe wire request/response records (including `Lsp/`), `EngineVersion`, and `ProtocolJson` source-generated serialization.
    - `src/Fuse.Repository.Abstractions/` + `src/Fuse.Repository/`: git tracking, working tree probes, and child process runner (`IProcessRunner`).
    - `src/Fuse.Transport.Abstractions/` + `src/Fuse.Transport/`: named-pipe client, connection pool, launcher (`fuse-engine.dll`), and retry policy (`IEngineTransport`).
  - **Engine capabilities (`Fuse.<Capability>.Abstractions` + `Fuse.<Capability>`):**
    - `Fuse.Workspace*`: MSBuild project graph, immutable workspace generations, compilation blueprints, and per-client `IOpenDocumentOverlay`.
    - `Fuse.Indexing*`: `SyntaxTokenIndex`, `SymbolEdgeIndex` (`ISymbolEdgeGraph`), `SymbolPathFinder`, and `WorkspaceAssetIndex`.
    - `Fuse.Frontend*`: multi-language frontend seam (`IFrontendBackend`) and warm Node.js TypeScript/Svelte/ESLint/Vitest sidecar pool.
    - `Fuse.Contracts*`: ASP.NET Core endpoint extraction, OpenAPI diffs, generated TypeScript client indexing, and `IContractGraph` cross-stack lookups.
    - `Fuse.Diagnostics*`: staged `Checker`, HEAD-delta baseline (`IntroducedErrors`), and repair enrichment.
    - `Fuse.Navigation*`: `SymbolInspector`, `SymbolNavigator` (`ResolveDefinitionAsync`, `ResolveTypeDefinitionAsync`, `FindCallHierarchyAsync`), `IlSpySymbolDecompiler` (`ICSharpCode.Decompiler`), and `SyntaxOutliner`.
    - `Fuse.Testing*`: test impact selection, declaration body equivalence, shadow-copy emitter, and slice test cache.
    - `Fuse.Swarm*`: `CandidateJudge`, AST 3-way merger, delta bisector, `WavePartitioner`, `PlanCompiler`, `PlanLedgerStore`, and `ContextBriefBuilder`.
    - `Fuse.Refactoring*`: verified in-memory `CodeRefactorer` and `AutoFixPlanner` (`IQuickFixPlanner`) returning immutable `WorkspaceEditPlan`.
    - `Fuse.Ide*`: review-first IDE intelligence engine (`FuseIdeIntelligenceService`) powering semantic tokens, inlay hints, Code Lens, hover, navigation, `[introduced]` diagnostics, and non-mutating rename/code-action workspace edits.
    - `src/Fuse.Engine/`: shared-framework daemon host (`fuse-engine.dll`, `UseAppHost=false`) published beside the native `fuse` client, with 3-lane priority scheduling (`Interactive` > `Agent` > `Background`) and per-capability request routes (`LspRoute`, `CheckRoute`, `NavigationRoute`, `PlanRoute`, etc.).
  - Every folder under `src/` holds ten `.cs` files or fewer, one top-level type per file; every namespace follows the dependency row of the longest layer root that encloses it.
- `smoke/Fuse.Smoke.Aot`: NativeAOT smoke project proving zero trim or AOT warnings across the client and foundation assemblies.
- `extensions/zed-fuse`: Rust/Wasm Zed editor extension registering `fuse lsp` for C#, TypeScript, and Svelte.
- `tests/Fuse.Tests`: unit, engine, IDE/LSP, and process tests over generated fixture repositories, plus `Architecture/NamespaceDependencyTests` and `PathComparisonTests`.
- `evals/Fuse.Evals`: the correctness, selection and latency evals, and the chart renderer; results in `evals/results`.
- `site/`: the website at fuse.codes, built with Pure Astro (`site/dist`) and Pagefind static search, deployed by Cloudflare Workers Static Assets from `wrangler.jsonc` (`assets.directory = "./site/dist"`).
  - `src/pages/index.astro`, `src/pages/404.astro`, `src/pages/docs/benchmarks.astro`, `src/pages/docs/[...slug].astro`: the home page, not-found page, live JSON-bound benchmarks page, and content-collection docs routes.
  - `src/content/docs/`: Markdown documentation pages, one page per file, with `index.md` as the overview.
  - `src/data/benchmarks.ts` and `src/data/navigation.ts`: build-time JSON loader reading `evals/results/*.json` and single source of truth for sidebar navigation, pagers, `/sitemap.xml`, `/llms.txt`, and `/llms-full.txt`.
  - `public/`: `_headers`, `_redirects`, `robots.txt`, and `assets/` (icons, `og.png`, and `benefits.svg`, which `dotnet run --project evals/Fuse.Evals -c Release -- chart` renders from `evals/results`).
  - `scripts/verify-site.mjs`: automated link, stale-claim, and CLI command coverage verification over `site/dist`.
- `assets/`: the logo and social images, in the Litenova Solutions family: the square frame on a 240 grid around four lines of build output, 14 thick, each shorter than the last, the last one saffron; a 20 cut for icons of 48 pixels and below. `logo/` holds the SVG sources (mark, lockups, icons, avatar) and `favicon.ico`, `logo/png/` their renders at the sizes in their names, and `social/` the Open Graph image and the GitHub social preview, both in the site's style. The site serves `logo/icon-rounded-small.svg` as `site/assets/fuse-icon.svg`, and the package icon `src/Fuse/icon.png` is `logo/png/icon-128.png`. Nothing in it is deployed.
  - `_headers` and `_redirects`: response headers, and redirects from addresses that moved.
  - `robots.txt`, `sitemap.xml` and `llms.txt`: for crawlers and agents.
- Documents outside `site/docs/`: only the files GitHub and the release workflow read, the README, `CONTRIBUTING.md`, `SECURITY.md` and `CHANGELOG.md` in the root, and `CODE_OF_CONDUCT.md` and `SUPPORT.md` in `.github/`.

## Build, test, format

```bash
dotnet build Fuse.slnx -c Release
dotnet test --solution Fuse.slnx -c Release --no-build
dotnet format Fuse.slnx --verify-no-changes
```

Tests generate real git repositories and restore them, so the first run needs NuGet access.

## Rules

- The product answers from the working tree as it is on disk, compared with HEAD. Never report an error that already existed at HEAD as introduced.
- A hook must never break the agent's session: `fuse hook` reports only introduced errors and missing restores, and every internal failure exits 0 with no output and logs to `hook.log` in the state directory.
- No configuration knobs. A behavior that needs a setting is a behavior to decide, not to expose.
- The engine never writes the working tree and never runs `dotnet restore` or a package-manager install on its own. Its state (logs, shadow test output, plan ledgers, worktree pools) lives in the user's local application data, never in the repository. Working-tree and pool writes happen only in client `Operations/` under explicit commands (`fuse refactor --apply`, `fuse fix --apply`, `fuse gate --autofix`, `fuse plan next` and `teardown`, `fuse swarm land --apply` on the main tree).
- The pipe protocol needs no versioning by hand: every request carries `EngineVersion.Build`, and an engine from another build restarts.
- Child processes take argument lists, never shell strings. Variable-length lists (paths, filters) are bounded or chunked. Node.js sidecars run under build containment with `NODE_OPTIONS` and `NODE_PATH` scrubbed, from embedded workers extracted into the engine state folder, never from a file in the repository.
- Release benchmarks run sequentially on a controlled workstation recorded with CPU, RAM, OS, .NET SDK, Node version and NativeAOT client build in every result JSON in `evals/results`, while GitHub Actions runs CI tests, architecture proofs, smoke checks and fixture gates (`evals.yml` remains available for hosted runs). Always commit the exact JSON result files and re-render `site/public/assets/benefits.svg` from them with `dotnet run --project evals/Fuse.Evals -c Release -- chart`.
- Iterate with targeted runs, through the GitHub CLI. While a change is in progress, rerun only what it can affect: `gh workflow run ci.yml --ref <branch> -f filter="--filter-class <class> ..." -f os='["ubuntu-latest"]'` for the test classes it touches, and `gh workflow run evals.yml --ref <branch> -f repos='["<repo>"]' -f suites='["<suite>"]'` (with `-f latency_parts='["main"]'` for one latency part) for the eval that measures it. The full CI run and the full eval set run once the targeted runs pass. A failing job's engine logs are in its artifact (`engine-logs/`), so read them before running it again. When a run is slow, split it: rebalance the CI shards in `.github/workflows/ci.yml` and the truth shards in `evals.yml` so no job waits on one long tail, within the 20 concurrent jobs the repository gets.
- Numbers quoted in docs come from files in `evals/results`. Counts are quoted exactly. Times, sizes and percentages are rounded half up for display: seconds to two decimals below 10 s and one decimal from 10 s, milliseconds and megabytes to whole numbers, percentages to at most one decimal. Each benchmark table names the result files it comes from.
- A file holds one type plus its private helpers.
- Layers follow [site/src/content/docs/architecture.md](site/src/content/docs/architecture.md). A new namespace gets a row in its dependency table and in `NamespaceDependencyTests` in the same change.
- One word per concept, in code, output, comments and docs: the vocabulary in [site/src/content/docs/architecture.md](site/src/content/docs/architecture.md) decides. That means no synonyms, not repeating the full phrase every time: once a thing is named, "it" or a short name is fine. Text says what is true now, in plain sentences, with keyboard punctuation only. Docs address the reader as "you" and explain a mechanism on one page, which other pages link to rather than repeat.
- New tests must run: confirm the test count went up.
- A commit an agent helped write carries an `Assisted-by:` trailer, and its `Signed-off-by:` line is the person's, as [site/src/content/docs/ai-policy.md](site/src/content/docs/ai-policy.md) says.
- Every documentation page shares `DocsLayout.astro`, sidebar navigation in `site/src/data/navigation.ts`, auto-generated `/sitemap.xml`, `/llms.txt`, and `/llms-full.txt`, and Pagefind indexing. Pages link each other by canonical address without `.html` (`/docs/commands#fuse-check`, `/docs/`), which fuse.codes serves directly. Each release gets a section with upgrade steps in [site/src/content/docs/changelog.md](site/src/content/docs/changelog.md) synchronized with [CHANGELOG.md](CHANGELOG.md).

## Documentation Tone and Style

Fuse documentation reads like an experienced engineer explaining the tool to a colleague: plain, literal, present-tense, and direct.

- **Describe the current system, not its history.** Version comparisons (`Fuse 9.0 adds...`, `Earlier versions focused...`, `new ide suite`) belong only in [site/src/content/docs/changelog.md](site/src/content/docs/changelog.md).
- **One idea per sentence; lead with the point.** Put the action or result first. Aim for under 25 words per sentence and split nested parentheticals into separate sentences or list items.
- **Plain verbs over adjective stacks.** Cut filler and promotional terms (`review-first`, `zero-*`, `seamless`, `sharply`, `strictly`, `gracefully`, `robust`, `lightweight`, `modern`). Write `"sends no telemetry"` instead of `"zero telemetry"`, `"no config file required"` instead of `"zero configuration"`, and list LSP features directly instead of `"review-first"`.
- **Explain each mechanism once and link to it.** Keep one authoritative page per topic and link to it instead of repeating the daemon, 3-lane scheduler, `.zst` caches, or `IOpenDocumentOverlay` across pages.
- **Keep benchmark numbers on `/docs/benchmarks` and `/`.** Prose guides describe behavior and trade-offs and link to `/docs/benchmarks` for exact timings and memory figures so numbers never drift across files.
- **Format for scanning.** Keep paragraphs to 3 lines or fewer. Turn multi-condition rules and limits into GFM tables, put caveats into GitHub-style alerts (`> [!NOTE]`, `> [!TIP]`, `> [!IMPORTANT]`, `> [!WARNING]`, `> [!CAUTION]`), and use numbered lists for ordered steps.
- **Active voice and "you".** Address the reader directly (`Run fuse build after editing .csproj files`) and name exact commands, flags, exit codes, class names, and thresholds (`150 ms`, `60 s`, exit `2`) instead of `"fast"`, `"quickly"`, or `"large"`.
- **Keyboard ASCII only in prose.** Use literal Title Case headings and never write em/en dashes, arrows, curly quotes, ellipsis glyphs, or emojis in prose.

## Releases

The version lives in `Directory.Build.props`. A release is a `vX.Y.Z` tag matching it; the publish workflow checks the match. A release description is scoped to one baseline, named in the text: a major and its first preview carry the full changelog for that major, and every later release compares against the immediately previous version only. [CHANGELOG.md](CHANGELOG.md) keeps the cumulative history, and the release workflow reads its section as the release notes. Each release also gets a section with its upgrade steps in [site/src/content/docs/changelog.md](site/src/content/docs/changelog.md), and its row in that page's supported versions table, in the same change.

A changelog is read by a user deciding whether to upgrade and by one checking what changed afterward. Follow the changelog guidance in `~/.config/agent-rules/writing/changelogs.md`. For Fuse, name the immediately previous version at the top, put required upgrade actions near the top, list only the groups that have entries, and end an entry with its issue link and a link to the page that explains the details when one exists. Keep [CHANGELOG.md](CHANGELOG.md) and [site/src/content/docs/changelog.md](site/src/content/docs/changelog.md) synchronized in substance; the site section adds the upgrade steps. Implementation detail belongs in an entry only when it explains observable behavior, a limit or an action the reader must take.
