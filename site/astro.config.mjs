import { defineConfig } from 'astro/config';

export default defineConfig({
  site: 'https://fuse.codes',
  output: 'static',
  build: {
    format: 'preserve',
  },
  trailingSlash: 'ignore',
  markdown: {
    shikiConfig: {
      themes: {
        light: 'github-light',
        dark: 'github-dark-default',
      },
      defaultColor: false,
    },
  },
});
