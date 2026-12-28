import { defineCollection } from 'astro:content';
import { glob } from 'astro/loaders';
import { z } from 'astro/zod';

const docs = defineCollection({
  loader: glob({ pattern: '**/*.md', base: './src/content/docs' }),
  schema: z.object({
    title: z.string(),
    pageTitle: z.string().optional(),
    description: z.string(),
    section: z.enum(['Start', 'Workflows', 'Proof and Internals', 'Reference', 'Contribute']),
    intro: z.string(),
    audienceFor: z.string(),
    audienceAfter: z.string(),
    dateModified: z.string().default('2026-12-28'),
    keyPoints: z.array(z.string()).optional(),
  }),
});

export const collections = { docs };
