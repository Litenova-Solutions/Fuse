export interface NavItem {
  slug: string;
  label: string;
  href: string;
  external?: boolean;
}

export interface NavSection {
  title: string;
  icon: string;
  items: NavItem[];
}

export const DOC_SECTIONS: NavSection[] = [
  {
    title: 'Start',
    icon: '<circle cx="12" cy="12" r="9"/><polygon points="10.5 9.5 16 8 14 13.5 8.5 15 10.5 9.5"/>',
    items: [
      { slug: 'index', label: 'Overview', href: '/docs/' },
      { slug: 'getting-started', label: 'Getting Started', href: '/docs/getting-started' },
      { slug: 'editor', label: 'Editor (Zed LSP)', href: '/docs/editor' },
      { slug: 'harnesses', label: 'Connect Your Agent', href: '/docs/harnesses' },
    ],
  },
  {
    title: 'Workflows',
    icon: '<path d="M12 3 3 7.5 12 12l9-4.5L12 3ZM3 12l9 4.5 9-4.5M3 16.5 12 21l9-4.5"/>',
    items: [
      { slug: 'code-intelligence', label: 'Code Intelligence', href: '/docs/code-intelligence' },
      { slug: 'frontend', label: 'Frontend and Contracts', href: '/docs/frontend' },
      { slug: 'swarms', label: 'Parallel Swarms', href: '/docs/swarms' },
      { slug: 'best-practices', label: 'Best Practices', href: '/docs/best-practices' },
    ],
  },
  {
    title: 'Internals',
    icon: '<rect x="6" y="6" width="12" height="12" rx="2"/><path d="M9 2v4M15 2v4M9 18v4M15 18v4M2 9h4M2 15h4M18 9h4M18 15h4"/>',
    items: [
      { slug: 'benchmarks', label: 'Benchmarks', href: '/docs/benchmarks' },
      { slug: 'how-it-works', label: 'How It Works', href: '/docs/how-it-works' },
      { slug: 'limits', label: 'Limits', href: '/docs/limits' },
      { slug: 'faq', label: 'FAQ', href: '/docs/faq' },
    ],
  },
  {
    title: 'Reference',
    icon: '<path d="M4 5.5A2.5 2.5 0 0 1 6.5 3H20v17H6.5A2.5 2.5 0 0 0 4 22V5.5ZM4 19.5A2.5 2.5 0 0 1 6.5 17H20"/>',
    items: [
      { slug: 'commands', label: 'Commands', href: '/docs/commands' },
      { slug: 'messages', label: 'Messages and Fixes', href: '/docs/messages' },
      { slug: 'troubleshooting', label: 'Troubleshooting', href: '/docs/troubleshooting' },
      { slug: 'changelog', label: 'Changelog', href: '/docs/changelog' },
    ],
  },
  {
    title: 'Contribute',
    icon: '<circle cx="6" cy="6" r="2.5"/><circle cx="18" cy="18" r="2.5"/><path d="M6 8.5V15a3 3 0 0 0 3 3h4M18 15.5V9a3 3 0 0 0-3-3h-3.5M14 3.5 11.5 6 14 8.5"/>',
    items: [
      { slug: 'contributing-ext', label: 'Contributing', href: 'https://github.com/Litenova-Solutions/Fuse/blob/main/CONTRIBUTING.md', external: true },
      { slug: 'architecture', label: 'Architecture', href: '/docs/architecture' },
      { slug: 'evals', label: 'Evals', href: '/docs/evals' },
      { slug: 'ai-policy', label: 'AI Policy', href: '/docs/ai-policy' },
      { slug: 'security-ext', label: 'Security', href: 'https://github.com/Litenova-Solutions/Fuse/blob/main/SECURITY.md', external: true },
    ],
  },
];

const INTERNAL_ITEMS: NavItem[] = DOC_SECTIONS.flatMap((s) => s.items.filter((i) => !i.external));

export function getPager(slug: string): { prev?: NavItem; next?: NavItem } {
  const index = INTERNAL_ITEMS.findIndex((i) => i.slug === slug);
  if (index < 0) return {};
  return {
    prev: index > 0 ? INTERNAL_ITEMS[index - 1] : undefined,
    next: index < INTERNAL_ITEMS.length - 1 ? INTERNAL_ITEMS[index + 1] : undefined,
  };
}

export function getSectionTitle(slug: string): string {
  for (const section of DOC_SECTIONS) {
    if (section.items.some((i) => i.slug === slug)) return section.title;
  }
  return 'Documentation';
}

export function getCanonicalDocUrl(slug: string): string {
  if (slug === 'index' || slug === '') return 'https://fuse.codes/docs/';
  return `https://fuse.codes/docs/${slug}`;
}

export function getSourceGitHubUrl(slug: string): string {
  const base = 'https://github.com/Litenova-Solutions/Fuse/blob/main/site/src';
  if (slug === 'benchmarks') return `${base}/pages/docs/benchmarks.astro`;
  return `${base}/content/docs/${slug}.md`;
}
