// The GitHub Pages site. Acre shows the same Markdown files under Documentation (Web/Documentation.cs).
// Sections and page order come from ../nav.json, a page's title from its first heading.
import fs from 'node:fs';
import path from 'node:path';

const root = path.resolve(import.meta.dirname, '..');
const nav = JSON.parse(fs.readFileSync(path.join(root, 'nav.json'), 'utf8'));
const titleOf = (page) => /^#\s+(.+)$/m.exec(fs.readFileSync(path.join(root, `${page}.md`), 'utf8'))?.[1].trim() ?? page;
const link = (page) => (page === 'index' ? '/' : `/${page}`);
// The same anchors as inside Acre (Documentation.Slug), so links to a section work in both.
const slugify = (text) => text.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, '-').replace(/^-|-$/g, '');
const base = process.env.DOCS_BASE || '/acre/';

export default {
  title: 'Acre',
  description: 'Self-hosted access reviews for Active Directory and Microsoft Entra ID groups',
  lang: 'en',
  base,
  srcExclude: ['node_modules/**'],
  cleanUrls: true,
  lastUpdated: true,
  head: [['link', { rel: 'icon', type: 'image/svg+xml', href: `${base}favicon.svg` }]],
  markdown: { anchor: { slugify }, toc: { slugify } },
  themeConfig: {
    nav: nav.filter((s) => ['Getting started', 'Using Acre', 'Operations'].includes(s.title)).map((s) => ({ text: s.title, link: link(s.pages[0]) })),
    sidebar: nav.map((s) => ({ text: s.title, items: s.pages.map((p) => ({ text: titleOf(p), link: link(p) })) })),
    outline: [2, 3],
    search: { provider: 'local' },
    socialLinks: [{ icon: 'github', link: 'https://github.com/eliasthecactus/acre' }],
    editLink: { pattern: 'https://github.com/eliasthecactus/acre/edit/main/docs/:path', text: 'Edit this page on GitHub' },
    footer: { message: 'Released under the MIT License.' },
  },
  // Addresses of the earlier site ended in a slash. Each gets a small page that leads to the new address.
  buildEnd({ outDir }) {
    fs.copyFileSync(path.join(root, 'assets', 'favicon.svg'), path.join(outDir, 'favicon.svg'));
    for (const page of nav.flatMap((s) => s.pages).filter((p) => p !== 'index')) {
      const target = `../${path.basename(page)}.html`;
      fs.mkdirSync(path.join(outDir, page), { recursive: true });
      fs.writeFileSync(path.join(outDir, page, 'index.html'),
        `<!doctype html><meta charset="utf-8"><title>Moved</title><meta http-equiv="refresh" content="0; url=${target}"><a href="${target}">This page has moved</a>\n`);
    }
  },
};
