import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const SITE_DIR = path.resolve(__dirname, '..');
const DIST_DIR = path.join(SITE_DIR, 'dist');
const REPO_ROOT = path.resolve(SITE_DIR, '..');

const errors = [];

function walk(dir) {
  const out = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) out.push(...walk(full));
    else out.push(full);
  }
  return out;
}

if (!fs.existsSync(DIST_DIR)) {
  console.error('site/dist does not exist. Run `npm --prefix site run build` first.');
  process.exit(1);
}

const allFiles = walk(DIST_DIR);
const htmlFiles = allFiles.filter((f) => f.endsWith('.html'));

// 1. Required static files and Pagefind output
const requiredPaths = [
  'index.html',
  '404.html',
  'sitemap.xml',
  'robots.txt',
  'llms.txt',
  'llms-full.txt',
  '_headers',
  '_redirects',
  'assets/fuse-icon.svg',
  'assets/og.png',
  'assets/benefits.svg',
  'pagefind/pagefind.js',
  'docs/index.html',
  'docs/editor.html',
  'docs/benchmarks.html',
  'docs/swarms.html',
  'docs/commands.html',
];

for (const rel of requiredPaths) {
  if (!fs.existsSync(path.join(DIST_DIR, rel))) {
    errors.push(`Missing required built artifact: dist/${rel}`);
  }
}

// 2. Check _redirects contains consolidated v9 redirects
const redirectsText = fs.readFileSync(path.join(DIST_DIR, '_redirects'), 'utf8');
for (const expected of ['/docs/parallel-agents /docs/swarms 301', '/docs/planning /docs/swarms 301']) {
  if (!redirectsText.includes(expected)) {
    errors.push(`Missing required redirect in _redirects: ${expected}`);
  }
}

// Helper: resolve internal href against dist/
function resolveHref(href) {
  const clean = href.split('#')[0].split('?')[0];
  if (!clean || clean === '/') return path.join(DIST_DIR, 'index.html');
  const trimmed = clean.startsWith('/') ? clean.slice(1) : clean;
  const candidates = [
    path.join(DIST_DIR, trimmed),
    path.join(DIST_DIR, `${trimmed}.html`),
    path.join(DIST_DIR, trimmed, 'index.html'),
  ];
  return candidates.find((c) => fs.existsSync(c) && fs.statSync(c).isFile()) ?? null;
}

// 3. Internal link checking + stale phrase & purple-remnant audit across all built HTML
const stalePatterns = [
  { name: 'stale .NET 10 requirement', re: /requires? the \.NET 10 SDK|need the \.NET 10 SDK|with the \.NET 10 SDK/i },
  { name: 'stale Fuse 8.1.0 current claim', re: /Fuse 8\.1\.0|v8\.1\.0/i },
  { name: 'stale dotnet fuse.dll claim', re: /dotnet fuse\.dll/i },
  { name: 'stale --worker-cmd flag', re: /--worker-cmd/i },
  { name: 'old purple #6d4aff hex', re: /#6d4aff/i },
];

for (const file of htmlFiles) {
  const rel = path.relative(DIST_DIR, file);
  const html = fs.readFileSync(file, 'utf8');

  // Check internal hrefs and asset srcs
  for (const m of html.matchAll(/(?:href|src)="([^"]+)"/g)) {
    const target = m[1];
    if (
      target.startsWith('http://') ||
      target.startsWith('https://') ||
      target.startsWith('mailto:') ||
      target.startsWith('#') ||
      target.startsWith('data:')
    ) {
      continue;
    }
    if (!target.startsWith('/')) {
      errors.push(`${rel}: non-root relative URL "${target}" (use canonical root-relative paths)`);
      continue;
    }
    if (target.endsWith('.html') && target !== '/404.html') {
      errors.push(`${rel}: canonical link should omit .html ("${target}")`);
    }
    if (!resolveHref(target)) {
      errors.push(`${rel}: broken internal link "${target}"`);
    }
  }

  // Skip historical changelog page for version-number mentions, still check purple hex & broken flags
  const isChangelog = rel === 'docs/changelog.html';
  for (const pat of stalePatterns) {
    if (isChangelog && (pat.name.includes('8.1.0') || pat.name.includes('.NET 10'))) continue;
    if (pat.re.test(html)) {
      errors.push(`${rel}: matched forbidden stale pattern (${pat.name})`);
    }
  }
}

// 4. Verify sitemap.xml URLs all exist in dist/
const sitemap = fs.readFileSync(path.join(DIST_DIR, 'sitemap.xml'), 'utf8');
const sitemapLocs = [...sitemap.matchAll(/<loc>https:\/\/fuse\.codes([^<]*)<\/loc>/g)].map((m) => m[1] || '/');
if (sitemapLocs.length < 18) {
  errors.push(`sitemap.xml has too few URLs (${sitemapLocs.length})`);
}
for (const loc of sitemapLocs) {
  if (!resolveHref(loc)) {
    errors.push(`sitemap.xml URL does not exist in dist/: ${loc}`);
  }
}

// 5. CLI subcommand coverage check against src/Fuse/Cli/CommandUsage.cs
const usageCs = fs.readFileSync(path.join(REPO_ROOT, 'src/Fuse/Cli/CommandUsage.cs'), 'utf8');
const topMatch = usageCs.match(/internal const string Top = """([\s\S]*?)""";/);
if (!topMatch) {
  errors.push('Could not parse CommandUsage.Top from src/Fuse/Cli/CommandUsage.cs');
} else {
  const subcommands = new Set();
  for (const line of topMatch[1].split('\n')) {
    const m = line.match(/^\s+fuse\s+([a-z-]+)\b/);
    if (m) subcommands.add(m[1]);
  }
  const commandsHtml = fs.readFileSync(path.join(DIST_DIR, 'docs/commands.html'), 'utf8');
  for (const cmd of subcommands) {
    if (!commandsHtml.includes(`fuse ${cmd}`)) {
      errors.push(`docs/commands.html is missing CLI subcommand from CommandUsage.cs: "fuse ${cmd}"`);
    }
  }
}

// 6. Verify CSS has zero #6d4aff purple remnants
for (const cssFile of allFiles.filter((f) => f.endsWith('.css'))) {
  const css = fs.readFileSync(cssFile, 'utf8');
  if (/#6d4aff/i.test(css)) {
    errors.push(`${path.relative(DIST_DIR, cssFile)}: contains forbidden legacy purple #6d4aff`);
  }
}

// 7. Verify 404.html is noindex and llms bundles are clean and up to date
const html404 = fs.readFileSync(path.join(DIST_DIR, '404.html'), 'utf8');
if (!/<meta\s+name="robots"\s+content="noindex/i.test(html404)) {
  errors.push('404.html must carry <meta name="robots" content="noindex, ...">');
}
for (const llmsFile of ['llms.txt', 'llms-full.txt']) {
  const text = fs.readFileSync(path.join(DIST_DIR, llmsFile), 'utf8');
  const banned = llmsFile === 'llms.txt' ? /review-first|Fuse 8\.1\.0|--worker-cmd|#6d4aff/i : /review-first|--worker-cmd|#6d4aff/i;
  if (banned.test(text)) {
    errors.push(`${llmsFile}: contains stale or banned term`);
  }
  if (llmsFile === 'llms-full.txt') {
    if (/<svg\b/i.test(text)) {
      errors.push('llms-full.txt: contains raw <svg> markup (should be stripped to text summary)');
    }
    if (!text.includes('## Benchmarks')) {
      errors.push('llms-full.txt: missing Benchmarks summary section');
    }
  }
}

if (errors.length > 0) {
  console.error(`site verification failed with ${errors.length} error(s):`);
  for (const e of errors) console.error(`  - ${e}`);
  process.exit(1);
}

console.log(
  `site verification passed: ${htmlFiles.length} HTML pages, ${sitemapLocs.length} sitemap URLs, 0 broken links, 0 stale claims, 100% CLI command coverage.`,
);
