// Builds the static site into site/dist. Run "npm ci && npm run build" in site/.
import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, posix, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Marked } from 'marked';

const SITE = dirname(fileURLToPath(import.meta.url));
const REPO = resolve(SITE, '..');
const DIST = join(SITE, 'dist');
const BASE = '/g-room/';
const ORIGIN = 'https://mbcom.github.io';
const GITHUB = 'https://github.com/MBcom/g-room';

// Docs navigation. "source" is relative to the repository root, the first existing file wins.
const DOCS = [
  { slug: '', nav: 'Getting started', source: ['site/content/getting-started.md'] },
  { slug: 'hardware', nav: 'Hardware', source: ['site/content/hardware.md'] },
  { slug: 'installation', nav: 'Installation', source: ['docs/install.md', 'site/content/installation-placeholder.md'] },
  { slug: 'configuration', nav: 'Configuration', source: ['site/content/configuration.md'] },
  { slug: 'meet-selectors', nav: 'Meet selectors', source: ['site/content/meet-selectors.md'] },
  { slug: 'operations', nav: 'Operations and security', source: ['site/content/operations.md'] },
  { slug: 'api', nav: 'API reference', source: ['site/content/api.md'] },
  { slug: 'development', nav: 'Development', source: ['site/content/development.md'] },
  { slug: 'roadmap', nav: 'Roadmap', source: ['site/content/roadmap.md'] },
  { slug: 'contributing', nav: 'Contributing', source: ['site/content/contributing.md'] },
];

// docs/screenshots/<name>.png replaces the drawn preview as soon as it exists.
const SCREENSHOTS = {
  touch: { alt: 'Room controls with the clock, the room status and the meetings of the day', title: 'Touch controls', text: 'Start the scheduled meeting, enter a code, mute, hang up.' },
  info: { alt: 'Door sign showing the current booking and the next meetings', title: 'Door sign', text: 'Free or busy at a glance, with the bookings of the next days.' },
  'idle-participants': { alt: 'Idle participants display with clock, room name and next meeting', title: 'Participants display, idle', text: 'Clock, room name and what is coming up next.' },
  'idle-presentation': { alt: 'Idle presentation display explaining how to present', title: 'Presentation display, idle', text: 'Tells people how to share their screen.' },
  admin: { alt: 'Admin portal for setting up the room', title: 'Admin portal', text: 'Screens, cameras, audio, calendar, status and logs.' },
};

const read = (...p) => readFileSync(join(...p), 'utf8');
const esc = (s) => s.replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
const docUrl = (slug) => `${BASE}docs/${slug ? `${slug}/` : ''}`;
const warnings = [];

function write(path, content) {
  const file = join(DIST, path);
  mkdirSync(dirname(file), { recursive: true });
  writeFileSync(file, content);
}

function fill(template, values) {
  return template.replace(/\{\{([\w-]+)\}\}/g, (_, key) => {
    if (!(key in values)) throw new Error(`Unknown template value {{${key}}}`);
    return values[key];
  });
}

// ---------- Docs ----------
const pages = DOCS.map((d) => ({ ...d, file: d.source.find((s) => existsSync(join(REPO, s))) }));
const pageByFile = new Map(pages.map((p) => [p.file, p]));
for (const p of pages) for (const s of p.source) if (!pageByFile.has(s)) pageByFile.set(s, p);

/** Markdown links are written relative to the source file, so they also work on GitHub. */
function resolveLink(href, sourceFile) {
  if (/^([a-z]+:|#|\/\/)/i.test(href)) return href;
  const [path, hash] = href.split('#');
  const target = posix.normalize(posix.join(posix.dirname(sourceFile), path));
  const suffix = hash ? `#${hash}` : '';
  const page = pageByFile.get(target);
  if (page) return docUrl(page.slug) + suffix;
  if (!existsSync(join(REPO, target))) warnings.push(`${sourceFile}: link target ${href} is not in this checkout`);
  return `${GITHUB}/blob/main/${target}${suffix}`;
}

function renderDoc(page) {
  const slugs = new Map();
  const toc = [];
  let title = page.nav;
  const marked = new Marked({
    gfm: true,
    renderer: {
      heading({ tokens, depth, text }) {
        const html = this.parser.parseInline(tokens);
        if (depth === 1) { title = text; return `<h1>${html}</h1>\n`; }
        // Same scheme as GitHub, so anchors work in both places
        let id = text.toLowerCase().replace(/<[^>]+>/g, '').replace(/[^\p{L}\p{N}\s_-]/gu, '').trim().replace(/\s/g, '-');
        const n = slugs.get(id) ?? 0;
        slugs.set(id, n + 1);
        if (n) id += `-${n}`;
        if (depth === 2) toc.push({ id, html: html.replace(/<\/?a[^>]*>/g, '') });
        return `<h${depth} id="${id}">${html}<a class="anchor" href="#${id}" aria-label="Link to this section">#</a></h${depth}>\n`;
      },
      link({ href, title: t, tokens }) {
        return `<a href="${esc(resolveLink(href, page.file))}"${t ? ` title="${esc(t)}"` : ''}>${this.parser.parseInline(tokens)}</a>`;
      },
      code({ text, lang }) {
        return `<div class="code"><pre tabindex="0"><code${lang ? ` class="language-${esc(lang)}"` : ''}>${esc(text)}\n</code></pre></div>\n`;
      },
    },
  });
  const body = marked.parse(read(REPO, page.file))
    .replace(/<table>/g, '<div class="table" tabindex="0" role="region" aria-label="Table"><table>')
    .replace(/<\/table>/g, '</table></div>');
  const first = body.match(/<p>([\s\S]*?)<\/p>/)?.[1].replace(/<[^>]+>/g, '').replace(/\s+/g, ' ') ?? '';
  return { title, toc, body, description: first.length > 160 ? `${first.slice(0, 157).replace(/\s\S*$/, '')}…` : first };
}

// ---------- Layout ----------
const css = read(SITE, 'src/assets/style.css');
const logo = read(SITE, 'src/assets/logo.svg').replace(/<\?xml.*?\?>\s*/, '').trim();
const layout = read(SITE, 'src/layout.html');

function page({ path, title, description, main, bodyClass, current }) {
  const nav = [
    [`${BASE}#how-it-works`, 'How it works', false],
    [`${BASE}#hardware`, 'Hardware', false],
    [docUrl(''), 'Docs', current === 'docs'],
    [GITHUB, 'GitHub', false],
  ].map(([href, label, on]) => `<a href="${href}"${on ? ' aria-current="true"' : ''}>${label}</a>`).join('');
  write(path, fill(layout, {
    title: esc(title), description: esc(description.replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&')),
    url: ORIGIN + BASE + path.replace(/index\.html$/, ''),
    origin: ORIGIN, base: BASE, github: GITHUB, nav, logo, main, 'body-class': bodyClass,
  }));
}

// ---------- Screenshots ----------
function pngSize(file) {
  const b = readFileSync(file);
  if (b.toString('latin1', 1, 4) !== 'PNG') throw new Error(`${file} is not a PNG`);
  return [b.readUInt32BE(16), b.readUInt32BE(20)];
}

function figure(name) {
  const s = SCREENSHOTS[name];
  const png = join(REPO, 'docs/screenshots', `${name}.png`);
  const real = existsSync(png);
  const src = real ? png : join(SITE, 'src/placeholders', `${name}.svg`);
  const out = `assets/screenshots/${name}.${real ? 'png' : 'svg'}`;
  const [w, h] = real ? pngSize(png) : read(src).match(/viewBox="0 0 (\d+) (\d+)"/).slice(1);
  mkdirSync(join(DIST, 'assets/screenshots'), { recursive: true });
  cpSync(src, join(DIST, out));
  return `<figure class="shot shot-${name}"><a href="${BASE}${out}"><img src="${BASE}${out}" width="${w}" height="${h}" loading="lazy" decoding="async" alt="${esc(s.alt)}"></a>
<figcaption><strong>${s.title}</strong> ${s.text}${real ? '' : ' <span class="tag">Design preview</span>'}</figcaption></figure>`;
}

// ---------- Build ----------
rmSync(DIST, { recursive: true, force: true });
mkdirSync(join(DIST, 'assets'), { recursive: true });
write('assets/style.css', css);
for (const f of ['site.js', 'theme.js', 'favicon.svg', 'logo.svg', 'og.png']) cpSync(join(SITE, 'src/assets', f), join(DIST, 'assets', f));
const inter = join(SITE, 'node_modules/@fontsource-variable/inter');
cpSync(join(inter, 'files/inter-latin-wght-normal.woff2'), join(DIST, 'assets/inter.woff2'));
cpSync(join(inter, 'LICENSE'), join(DIST, 'assets/inter-LICENSE.txt'));

page({
  path: 'index.html', bodyClass: 'home',
  title: 'G-Room: a self-hosted Google Meet room on standard hardware',
  description: 'Turn a Linux mini-PC, standard monitors, IP cameras and a ceiling microphone into a Google Meet room. Open source, self-hosted, no Meet hardware license per device.',
  main: fill(read(SITE, 'src/landing.html'), {
    base: BASE, github: GITHUB, docs: docUrl(''),
    gallery: Object.keys(SCREENSHOTS).map(figure).join('\n'),
  }),
});

const rendered = pages.map((p) => ({ ...p, ...renderDoc(p) }));
rendered.forEach((p, i) => {
  const items = rendered.map((q) => `<li><a href="${docUrl(q.slug)}"${q === p ? ' aria-current="page"' : ''}>${q.nav}</a></li>`).join('');
  const toc = p.toc.length > 1
    ? `<nav class="toc" aria-label="On this page"><p>On this page</p><ul>${p.toc.map((t) => `<li><a href="#${t.id}">${t.html}</a></li>`).join('')}</ul></nav>` : '<div class="toc"></div>';
  const prev = rendered[i - 1], next = rendered[i + 1];
  page({
    path: `docs/${p.slug ? `${p.slug}/` : ''}index.html`, bodyClass: 'docs', current: 'docs',
    title: `${p.title.replace(/`/g, '')} - G-Room docs`, description: p.description,
    main: `<div class="docs-grid">
<nav class="sidebar" aria-label="Documentation"><details><summary>Documentation: ${p.nav}</summary><ul>${items}</ul></details><ul class="wide">${items}</ul></nav>
<main id="main" class="prose">${p.body}
<div class="pager">${prev ? `<a href="${docUrl(prev.slug)}" rel="prev"><span>Previous</span>${prev.nav}</a>` : '<span></span>'}${next ? `<a href="${docUrl(next.slug)}" rel="next"><span>Next</span>${next.nav}</a>` : ''}</div>
<p class="edit"><a href="${GITHUB}/blob/main/${p.file}">View the source of this page</a></p></main>
${toc}</div>`,
  });
});

page({
  path: '404.html', bodyClass: 'home', title: 'Page not found - G-Room', description: 'This page does not exist.',
  main: `<main id="main" class="wrap missing"><h1>This page does not exist</h1><p>It may have moved. Start from the <a href="${BASE}">home page</a> or the <a href="${docUrl('')}">documentation</a>.</p></main>`,
});

write('sitemap.xml', `<?xml version="1.0" encoding="UTF-8"?>
<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
${[BASE, ...pages.map((p) => docUrl(p.slug))].map((u) => `<url><loc>${ORIGIN}${u}</loc></url>`).join('\n')}
</urlset>
`);

for (const w of warnings) console.warn(`warning: ${w}`);
console.log(`Built ${pages.length + 2} pages into ${relative(process.cwd(), DIST) || '.'} (installation from ${pages[2].file})`);
