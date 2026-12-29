import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';
import { DOC_SECTIONS, getCanonicalDocUrl } from '../data/navigation';
import {
  PROVENANCE,
  REPO_BENCHMARKS,
  SUMMARY,
  fmtMb,
  fmtMsPrecise,
  fmtSeconds,
  fmtTimes,
} from '../data/benchmarks';

function stripInlineDiagrams(markdown: string): string {
  return markdown.replace(
    /<figure\s+class="diagram-frame">[\s\S]*?<title[^>]*>([^<]+)<\/title>[\s\S]*?<\/figure>/g,
    (_, title: string) => `[Diagram: ${title.trim()}]`,
  );
}

function renderBenchmarksSummary(): string[] {
  const lines: string[] = [
    '---',
    '## Benchmarks',
    `URL: ${getCanonicalDocUrl('benchmarks')}`,
    '',
    `Measured on Fuse ${PROVENANCE.version} (.NET ${PROVENANCE.dotnetSdk}, ${PROVENANCE.date}) on ${PROVENANCE.host}. Baseline LSP: ${PROVENANCE.baselineLsp}.`,
    '',
    `- Median C# check speedup (NodaTime, Polly, Jellyfin): ${fmtTimes(SUMMARY.checkSpeedupMin)} to ${fmtTimes(SUMMARY.checkSpeedupMax)} vs dotnet build (${SUMMARY.totalFalseGreen} false greens, ${SUMMARY.totalFalseRed} false reds across ${SUMMARY.totalCorrectnessCases} correctness cases).`,
    `- Test selection: 0 missed failing tests across ${SUMMARY.totalSelectionCases} mutation-selection cases.`,
    `- OrchardCore (263 projects) warm-cache LSP restart: ${fmtSeconds(SUMMARY.orchardWarmRestartSec)} vs ${fmtSeconds(SUMMARY.orchardBaselineSec)} for csharp-ls (${fmtTimes(SUMMARY.orchardRestartSpeedup)} faster), ${fmtMb(SUMMARY.orchardIdleMb)} idle RAM vs ${fmtMb(SUMMARY.orchardBaselineMb)}.`,
    `- OrchardCore implementations lookup: ${SUMMARY.orchardImplCount} derived types in ${fmtMsPrecise(SUMMARY.orchardImplMs)}.`,
    '',
    '| Repository | Projects | Check (Fuse vs dotnet build) | Warm LSP Restart vs csharp-ls | Idle RSS vs csharp-ls |',
    '| --- | --- | --- | --- | --- |',
  ];

  for (const r of REPO_BENCHMARKS) {
    const ide = r.ide.data;
    const base = ide.baselineLsp;
    const check = r.correctness.data;
    const checkCell = `${fmtSeconds(check.fuseStats.median)} vs ${fmtSeconds(check.dotnetStats.median)}`;
    const lspCell = `${fmtSeconds(ide.warmCacheReadyMs / 1000)} vs ${base ? fmtSeconds(base.coldReadyMs / 1000) : 'n/a'}`;
    const ramCell = `${fmtMb(ide.engineIdleWorkingSetMb)} vs ${base ? fmtMb(base.workingSetMb) : 'n/a'}`;
    lines.push(`| ${r.meta.name} | ${ide.projects} | ${checkCell} | ${lspCell} | ${ramCell} |`);
  }

  lines.push('');
  return lines;
}

export const GET: APIRoute = async () => {
  const entries = await getCollection('docs');
  const entryMap = new Map(entries.map((e) => [e.id, e]));

  const parts: string[] = [
    `# Fuse ${PROVENANCE.version} Complete Documentation`,
    '',
    'Source: https://fuse.codes/docs/',
    'Index: https://fuse.codes/llms.txt',
    'Sitemap: https://fuse.codes/sitemap.xml',
    '',
  ];

  for (const section of DOC_SECTIONS) {
    for (const item of section.items) {
      if (item.external) continue;
      if (item.slug === 'benchmarks') {
        parts.push(...renderBenchmarksSummary());
        continue;
      }
      const entry = entryMap.get(item.slug);
      if (!entry) continue;
      parts.push(
        '---',
        `## ${entry.data.title}`,
        `URL: ${getCanonicalDocUrl(item.slug)}`,
        '',
        entry.data.intro,
        '',
        stripInlineDiagrams(entry.body ?? ''),
        '',
      );
    }
  }

  return new Response(parts.join('\n'), {
    headers: { 'Content-Type': 'text/plain; charset=utf-8' },
  });
};
