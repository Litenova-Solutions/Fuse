import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';
import { DOC_SECTIONS, getCanonicalDocUrl } from '../data/navigation';
import { PROVENANCE } from '../data/benchmarks';

export const GET: APIRoute = async () => {
  const entries = await getCollection('docs');
  const entryMap = new Map(entries.map((e) => [e.id, e]));

  const parts: string[] = [
    `# Fuse ${PROVENANCE.version} Complete Documentation`,
    '',
    'Source: https://fuse.codes/docs/',
    '',
  ];

  for (const section of DOC_SECTIONS) {
    for (const item of section.items) {
      if (item.external) continue;
      const entry = entryMap.get(item.slug);
      if (!entry) continue;
      parts.push(
        '---',
        `## ${entry.data.title}`,
        `URL: ${getCanonicalDocUrl(item.slug)}`,
        '',
        entry.data.intro,
        '',
        entry.body ?? '',
        '',
      );
    }
  }

  return new Response(parts.join('\n'), {
    headers: { 'Content-Type': 'text/plain; charset=utf-8' },
  });
};
