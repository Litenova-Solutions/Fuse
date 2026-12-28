export interface NavItem {
  slug: string;
  label: string;
  href: string;
  external?: boolean;
}

export interface NavSection {
  title: string;
  items: NavItem[];
}

export const DOC_SECTIONS: NavSection[] = [
  {
    title: 'Start',
    items: [
      { slug: 'index', label: 'Overview', href: '/docs/' },
      { slug: 'getting-started', label: 'Getting Started', href: '/docs/getting-started' },
      { slug: 'editor', label: 'Editor and LSP (Zed)', href: '/docs/editor' },
      { slug: 'harnesses', label: 'Connect Your Agent', href: '/docs/harnesses' },
    ],
  },
  {
    title: 'Workflows',
    items: [
      { slug: 'code-intelligence', label: 'Code Intelligence and Refactoring', href: '/docs/code-intelligence' },
      { slug: 'frontend', label: 'Frontend and Contracts', href: '/docs/frontend' },
      { slug: 'swarms', label: 'Parallel Agents and Swarms', href: '/docs/swarms' },
      { slug: 'best-practices', label: 'Best Practices', href: '/docs/best-practices' },
    ],
  },
  {
    title: 'Proof and Internals',
    items: [
      { slug: 'benchmarks', label: 'Benchmarks', href: '/docs/benchmarks' },
      { slug: 'how-it-works', label: 'How It Works', href: '/docs/how-it-works' },
      { slug: 'limits', label: 'Limits', href: '/docs/limits' },
      { slug: 'faq', label: 'FAQ', href: '/docs/faq' },
    ],
  },
  {
    title: 'Reference',
    items: [
      { slug: 'commands', label: 'Commands', href: '/docs/commands' },
      { slug: 'messages', label: 'Messages and Fixes', href: '/docs/messages' },
      { slug: 'troubleshooting', label: 'Troubleshooting', href: '/docs/troubleshooting' },
      { slug: 'changelog', label: 'Changelog', href: '/docs/changelog' },
    ],
  },
  {
    title: 'Contribute',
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
