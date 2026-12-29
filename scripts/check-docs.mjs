#!/usr/bin/env node
// Standalone docs-parity gate for the Fuse repository.
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const docsDir = path.join(root, 'docs');
const errors = [];

if (!existsSync(docsDir)) {
  console.error('Missing docs/ directory');
  process.exit(1);
}

const files = readdirSync(docsDir).filter((f) => f.endsWith('.md'));
const commandsPath = path.join(docsDir, 'commands.md');
const usagePath = path.join(root, 'src', 'Fuse', 'Cli', 'CommandUsage.cs');

if (!existsSync(commandsPath)) {
  errors.push('Missing docs/commands.md');
} else if (existsSync(usagePath)) {
  const usageCs = readFileSync(usagePath, 'utf8');
  const commandsMd = readFileSync(commandsPath, 'utf8');
  const topMatch = usageCs.match(/internal const string Top = """([\s\S]*?)""";/);
  if (topMatch) {
    for (const line of topMatch[1].split('\n')) {
      const m = line.match(/^\s+fuse\s+([a-z-]+)\b/);
      if (m && !commandsMd.includes(`fuse ${m[1]}`)) {
        errors.push(`docs/commands.md is missing CLI subcommand from CommandUsage.cs: "fuse ${m[1]}"`);
      }
    }
  }
}

for (const file of files) {
  const text = readFileSync(path.join(docsDir, file), 'utf8');
  const fmMatch = text.match(/^---\r?\n([\s\S]*?)\r?\n---/);
  const hasFrontmatterTitle = fmMatch ? /^title:\s*\S/m.test(fmMatch[1]) : false;
  if (!hasFrontmatterTitle && !/^#\s+\S/m.test(text)) {
    errors.push(`docs/${file}: missing frontmatter title or # H1 heading`);
  }
  const prose = text.replace(/```[\s\S]*?```/g, '');
  if (/[—–“”’…]/.test(prose)) {
    errors.push(`docs/${file}: contains smart typography or non-ASCII dashes in prose`);
  }
}

if (errors.length > 0) {
  console.error(`Fuse docs checks failed (${errors.length}):`);
  for (const err of errors) console.error(`  - ${err}`);
  process.exit(1);
}

console.log(`Fuse docs checks passed (${files.length} Markdown files verified).`);
