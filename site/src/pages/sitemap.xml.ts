import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';
import { DOC_SECTIONS, getCanonicalDocUrl } from '../data/navigation';
import { PROVENANCE } from '../data/benchmarks';

export const GET: APIRoute = async () => {
  const entries = await getCollection('docs');
  const modifiedMap = new Map(entries.map((e) => [e.id, e.data.dateModified]));

  const urls: Array<{ loc: string; lastmod: string }> = [
    { loc: 'https://fuse.codes/', lastmod: PROVENANCE.date },
  ];

  for (const section of DOC_SECTIONS) {
    for (const item of section.items) {
      if (item.external) continue;
      urls.push({
        loc: getCanonicalDocUrl(item.slug),
        lastmod: modifiedMap.get(item.slug) ?? PROVENANCE.date,
      });
    }
  }

  const xml = `<?xml version="1.0" encoding="UTF-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
${urls.map((u) => `  <url><loc>${u.loc}</loc><lastmod>${u.lastmod}</lastmod></url>`).join('\n')}
</urlset>
`;

  return new Response(xml, {
    headers: { 'Content-Type': 'application/xml; charset=utf-8' },
  });
};
