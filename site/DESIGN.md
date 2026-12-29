# Fuse Site Design Contract

Shared visual rules for the landing page, documentation pages, and standalone pages under `site/`. Update this file when changing any site-wide datum, font, or layout rule in `site/src/styles/global.css`.

## Frame and Grid Datums

- **Outer frame (`--frame`):** `1400px` at `85em`, `1520px` at `100em`, and `1640px` at `140em`, framed by full-height `1px` vertical hairlines (`body::before`).
- **One horizontal inset (`--gutter`):** `2rem` (`32px`) on desktop and `1rem` (`16px`) on phones (`<= 42em`). The header, landing sections, docs shell, and footer all share this single datum.
- **Optical left edge:** On every page, the header logo mark (`Fuse`), landing `h1` and section headings, footer tagline, and docs sidebar group icons align to the same vertical line (`frameLeft + --gutter`). The docs sidebar hover background bleeds `0.5rem` (`8px`) into the gutter so icon ink stays aligned while pills stay padded.
- **Optical right edge:** On every page, the header `Get Started` button, footer `Built by LiteNova Solutions` mark, and docs right rail content align to `frameRight - --gutter`.
- **Horizontal top baseline on docs:** The docs sidebar first group label, the article breadcrumb (`Docs > Section`), and the right-rail heading (`On this page`) all start at the same vertical offset (`2rem` below the header bottom border).
- **Horizontal dividers:** Section dividers and the footer top border span edge-to-edge between the outer frame rails, with crosshairs centered on the rail intersections.

## Header and Search

- **Height (`--header-h`):** `4rem` (`64px`), `4.25rem` (`68px`) at `100em+`.
- **Desktop search trigger (`.search-trigger`):** `15rem` (`240px`) wide at `64em+`, left-aligned icon plus `Search docs` label, `<kbd>Ctrl+K</kbd>` pinned right with `margin-left: auto`.
- **Compact search trigger:** Collapses to an icon-only `2.125rem` button at `42em` and below.
- **Responsive header links:** `Changelog` hides at `56em`; `Editor` and `Get Started` hide at `42em` so `768px` tablets keep core navigation visible.

## Typography

- **Sans (`--font-sans`):** Self-hosted `Geist` variable font (`400 700`) from `site/public/assets/fonts/geist-latin.woff2` with `font-feature-settings: 'ss01', 'cv11'`.
- **Mono (`--font-mono`):** Self-hosted `Geist Mono` variable font (`400 500`) from `site/public/assets/fonts/geist-mono-latin.woff2`.
- **Inline SVG diagrams:** Use `Geist, ui-sans-serif, system-ui, sans-serif` so diagrams match prose.
- **Zoom safety:** Keep `html { font-size: 100%; }` and scale headings, prose, and code using `rem + vw` inside `clamp()`.

## Color and Emphasis

- **Neutral base:** Flat neutral surfaces in light (`#ffffff` / `#09090b`) and dark (`oklch(0.215 0 0)` / `#fafafa`) themes with `1px` borders. Avoid glows, gradients, eyebrow labels, and badge pills above section headings.
- **One accent:** LiteNova Saffron (`#efa73a` for underlines, indicator bars, and chart highlights; `#9a5f0a` light / `#f3b859` dark for AA text).
- **Code blocks:** Keep dark code frames (`.code-frame`) in both themes with a language bar, accessible Copy button, horizontal scrolling (never soft-wrap), and a pinned right-edge fade cue.

## Docs Shell and Tables

- **3-column threshold:** The right rail displays from `74em` (`1184px`) upward so `1280px` laptops show navigation, prose, and `On this page` together.
- **Wide data pages:** Pages such as `benchmarks.astro` pass `wide={true}` (`is-wide` on `.docs`) to narrow the right rail slightly and tighten table typography (`0.82em`) and cell padding (`0.46rem 0.56rem`).
- **Numeric tables:** Mark numeric headers and cells with `.num` (`text-align: right`, `font-variant-numeric: tabular-nums`, `white-space: nowrap`) and wrap tool names that contain hyphens in `<span class="nowrap">` inside narrow headers.
