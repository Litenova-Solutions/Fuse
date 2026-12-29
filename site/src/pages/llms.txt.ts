import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';
import { DOC_SECTIONS, getCanonicalDocUrl } from '../data/navigation';
import { PROVENANCE, SUMMARY, fmtMb, fmtMsPrecise, fmtSeconds, fmtTimes } from '../data/benchmarks';

export const GET: APIRoute = async () => {
  const entries = await getCollection('docs');
  const descMap = new Map(entries.map((e) => [e.id, e.data.description]));

  const lines: string[] = [
    '# Fuse',
    '',
    `> One shared .NET 11 and frontend workspace engine for AI coding agents and editors (Fuse ${PROVENANCE.version}, .NET ${PROVENANCE.dotnetSdk}, Apache-2.0).`,
    '',
    'Fuse keeps a repository compiled in one background process (`fuse-engine.dll`) shared across its NativeAOT CLI client (`fuse`), agent hooks, 12 MCP tools, git worktrees, and an LSP 3.17 language server (`fuse lsp` for Zed and other editors). It compares the working tree with HEAD to report only introduced errors across C#, TypeScript, Svelte 5, SvelteKit, and ESLint, runs affected tests without MSBuild when only C# changed, traces multi-hop call paths and cross-stack ASP.NET Core to TypeScript contracts, and coordinates parallel agent swarms.',
    '',
    '## Quick Facts',
    '',
    `- Version: ${PROVENANCE.version} (.NET 11 SDK required; Node.js 20+ for frontend packages)`,
    '- Install: `dotnet tool install -g Fuse`, then `fuse init` for agents or `fuse lsp` (with `extensions/zed-fuse`) for Zed',
    `- Benchmarks (${PROVENANCE.date}): ${fmtTimes(SUMMARY.checkSpeedupMin)} to ${fmtTimes(SUMMARY.checkSpeedupMax)} faster median checks on NodaTime, Polly, and Jellyfin; ${fmtSeconds(SUMMARY.orchardWarmRestartSec)} warm-cache LSP restart vs ${fmtSeconds(SUMMARY.orchardBaselineSec)} for csharp-ls on 263-project OrchardCore (${fmtTimes(SUMMARY.orchardRestartSpeedup)} faster, ${fmtMb(SUMMARY.orchardIdleMb)} idle vs ${fmtMb(SUMMARY.orchardBaselineMb)}); ${SUMMARY.orchardImplCount} derived types in ${fmtMsPrecise(SUMMARY.orchardImplMs)}; ${SUMMARY.totalFalseGreen} false greens across ${SUMMARY.totalCorrectnessCases} correctness cases`,
    '- Full documentation bundle: https://fuse.codes/llms-full.txt',
    '- Sitemap: https://fuse.codes/sitemap.xml',
    '- Crawler policy: https://fuse.codes/robots.txt',
    '',
  ];

  for (const section of DOC_SECTIONS) {
    lines.push(`## ${section.title}`, '');
    for (const item of section.items) {
      if (item.external) {
        lines.push(`- [${item.label}](${item.href})`);
        continue;
      }
      const url = getCanonicalDocUrl(item.slug);
      const desc =
        descMap.get(item.slug) ??
        (item.slug === 'benchmarks'
          ? 'Measured speed, accuracy, IDE/LSP head-to-head vs csharp-ls, memory and swarm results on NodaTime, Polly, Jellyfin and OrchardCore.'
          : '');
      lines.push(`- [${item.label}](${url}): ${desc}`);
    }
    lines.push('');
  }

  return new Response(lines.join('\n'), {
    headers: { 'Content-Type': 'text/plain; charset=utf-8' },
  });
};
