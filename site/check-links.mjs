// Checks every internal link, asset and anchor in dist/. External links are listed with --external.
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const DIST = join(dirname(fileURLToPath(import.meta.url)), 'dist');
const HOST = 'https://mbcom.github.io';
const BASE = '/g-room/';
const html = readdirSync(DIST, { recursive: true }).filter((f) => f.endsWith('.html'));
const load = (f) => readFileSync(join(DIST, f), 'utf8');
const ids = new Map(html.map((f) => [f, [...load(f).matchAll(/\sid="([^"]+)"/g)].map((m) => m[1])]));
const errors = [];
const external = new Set();
let count = 0;

for (const f of html) {
  const dup = ids.get(f).filter((id, i, a) => a.indexOf(id) !== i);
  if (dup.length) errors.push(`${f}: duplicate id ${dup.join(', ')}`);
  const own = BASE + f.replace(/index\.html$/, '');
  for (const [, link, meta] of load(f).matchAll(/\s(?:(?:href|src)="((?:https?:|\/|#|\.)[^"]*)"|content="(https?:[^"]*)")/g)) {
    const raw = link ?? meta;
    const url = new URL(raw.replace(/&amp;/g, '&'), HOST + own);
    if (url.origin !== HOST) { external.add(url.href); continue; }
    count++;
    if (!url.pathname.startsWith(BASE)) { errors.push(`${f}: ${raw} leaves ${BASE}`); continue; }
    let file = join(DIST, decodeURIComponent(url.pathname.slice(BASE.length)));
    if (existsSync(file) && statSync(file).isDirectory()) {
      if (!url.pathname.endsWith('/')) errors.push(`${f}: ${raw} lacks the trailing slash`);
      file = join(file, 'index.html');
    }
    if (!existsSync(file)) { errors.push(`${f}: ${raw} not found`); continue; }
    const target = relative(DIST, file);
    if (url.hash && !ids.get(target)?.includes(decodeURIComponent(url.hash.slice(1)))) errors.push(`${f}: ${raw} has no such anchor`);
  }
}
if (process.argv.includes('--external')) console.log([...external].sort().join('\n'));
if (errors.length) { console.error(errors.join('\n')); process.exit(1); }
console.log(`${count} internal links in ${html.length} pages are fine (${external.size} external URLs not checked)`);
