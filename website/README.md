# Basalt website

A static presentation site for the Basalt IDE: `index.html`, `packages.html`,
`features.html` (the searchable index) and one page per feature in
`features/`, plus one stylesheet and one small script. The site is dark by
default; the toggle remembers a choice of light. Visitors need no build step
and no npm. Bootstrap 5.3.3, Bootstrap Icons 1.11.3 and
Alpine.js 3.14.1 load from jsDelivr with Subresource Integrity hashes, and the
headings use the Space Grotesk font from Google Fonts (the page falls back to
system fonts without it). An internet connection is needed for those.

Preview locally:

```bash
python3 -m http.server -d website
```

then open <http://localhost:8000>. The pages also open straight from disk.

The folder is copied to the host by hand: upload the contents of `website/`
as they are. All links are relative, so it works at the root of a domain or in
a sub-folder.

The HTML pages are generated: edit the sources, not the output. The page
shells and the feature list live in `build/website/build_site.py`, the text
of each feature page in `build/website/features/<slug>.html` (format and
rules in `build/website/WRITING.md`). Regenerate with:

```bash
python3 build/website/build_site.py
```

The generator overwrites the pages but does not delete one whose feature was
removed: delete it from `features/` by hand.

- `assets/css/site.css`: the palette (CSS variables, light and dark) and layout.
- `assets/js/site.js`: Alpine components (theme toggle, feature filter, copy
  buttons, operating system tabs).
- `assets/img/basalt.svg`: the logo, copied from `src/Basalt.Shell/Assets`.

The IDE picture on the home page is an HTML and CSS illustration and says so;
the repository holds no screenshots of the IDE to use instead.
