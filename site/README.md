# Website

Static site for <https://mbcom.github.io/g-room/>: a landing page and the documentation. No tracking, no external
requests, no framework. `build.mjs` turns Markdown into HTML with [marked](https://marked.js.org/).

```bash
cd site
npm ci
npm run build    # writes dist/
npm run check    # checks internal links, assets and anchors
npm run serve    # http://localhost:8080/g-room/
```

| Path | Content |
|---|---|
| `src/landing.html`, `src/layout.html` | Landing page and shared page frame |
| `src/assets/` | Styles, scripts, logo, favicon, OpenGraph image |
| `src/placeholders/` | Drawn previews, used while a screenshot is missing |
| `content/*.md` | Documentation pages |

Two inputs come from outside `site/`:

- `docs/install.md` becomes the Installation page. If it is missing, `content/installation-placeholder.md` is used.
- `docs/screenshots/{admin,touch,info,idle-participants,idle-presentation}.png` replace the previews in the gallery.

To add a documentation page, create it in `content/` and list it in `DOCS` in `build.mjs`. Write links relative to the
Markdown file; the build rewrites them. Links to other files in the repository point to GitHub.

The site is deployed by `.github/workflows/pages.yml` on every push to `main` that touches `site/` or `docs/`.
