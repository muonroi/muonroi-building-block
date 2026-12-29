# Muonroi.Pdf 1.3.0 — Release Notes

Complex-text shaping release for the pure-managed HTML/CSS-to-PDF engine:
Arabic, Indic (Devanagari), Thai, Hebrew and emoji text now shape through a
self-written OpenType GSUB/GPOS engine instead of codepoint-by-codepoint
rendering, and CBDT color emoji paint in color. No new public API and no
breaking API changes, so this is a MINOR under the per-package SemVer policy
(`docs/VERSIONING.md`); only `Muonroi.Pdf` moves to 1.3.0, plus three new
optional font packages at 1.0.0 (below). Still zero third-party code
dependencies.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## What changed

- **OpenType shaping subset (GSUB/GPOS), pure-managed.** GSUB lookup types
  1/2/3/4/5/6/7/8 (single, multiple, alternate, ligature, contextual,
  chaining contextual, extension, reverse chaining) and GPOS types
  1/2/4/5/6/7/8/9 (single/pair adjustment, mark-to-base, mark-to-ligature,
  mark-to-mark, contextual, extension), with GDEF glyph classes, lookup
  flags, mark attachment classes and mark filtering sets. Feature order
  follows HarfBuzz: `ccmp`, `locl`, Indic features, Hangul jamo
  (`ljmo`/`vjmo`/`tjmo`), Arabic forms, `rlig`, `calt`, `liga`, `clig`, then
  GPOS `dist`/`kern`/`mark`/`mkmk`/`abvm`/`blwm`. Shaped glyph ids, advances
  and mark offsets match HarfBuzz (`hb-shape`) on the vendored test fonts.
- **Arabic presentation forms complete.** Joining-type analysis assigns
  isolated/initial/medial/final forms per glyph (including extended Arabic
  letters for Urdu/Persian), `rlig` lam-alef forms, `ccmp` decomposition of
  dotted letters with GPOS dot placement, and vowel-mark attachment. Fonts
  without GSUB forms keep the legacy presentation-form path.
- **Indic conjuncts and reordering.** Orthographic-syllable analysis with
  pre-base i-matra reordering (including width-variant matra glyphs), reph
  movement to syllable end, conjunct/half forms, ZWJ-requested half forms
  and ZWNJ explicit halant. Devanagari is verified against HarfBuzz;
  other Indic scripts use the same generic syllable logic best-effort.
- **Thai combining-mark stacking.** Sara-am decomposition with tone marks
  reordered between its components, small tone-mark variants after
  above-vowel marks, and GPOS mark offsets.
- **Emoji sequences itemize and shape as a whole.** ZWJ sequences (family,
  professions), regional-indicator flags, keycaps, skin-tone modifiers,
  VS16 presentation and tag flags resolve to one fallback family and shape
  to a single glyph when the font provides one — the digit of a keycap no
  longer stays in the document font.
- **CBDT color emoji rendering.** CBDT/CBLC bitmap fonts (Noto Color Emoji)
  paint their PNG strikes as image XObjects with alpha, wrapped in
  `/ActualText` so extraction yields the logical emoji sequence. Only used
  glyphs are embedded. The monochrome `Muonroi.Pdf.Fonts.NotoEmoji` pack
  remains the fallback when no color pack is registered. Sub-byte palette
  PNGs (1/2/4-bit, common in CBDT strikes) now decode.
- **Logical text extraction.** Shaped glyphs emit in logical order at visual
  positions; `ToUnicode` maps ligatures to their full logical sequence and
  decomposition components to the empty string; non-RTL shaped runs carry
  `/ActualText`. `PdfManipulator.ExtractTextAsync` now honors `/ActualText`.
- **Mixed-script line order and baselines.** Same-line runs sort by shared
  baseline (stable, logical order) instead of by top, so mixed
  Arabic/Devanagari/Thai/kana/hangul lines extract in reading order;
  fallback runs shift by the ascender difference so they share the Latin
  baseline.
- **Hangul jamo composition** via GSUB `ljmo`/`vjmo`/`tjmo`; kana and
  hangul syllables keep the fast codepoint path.

## New font packages (1.0.0)

- `Muonroi.Pdf.Fonts.NotoSansJP` — Noto Sans JP Regular/Bold (~11 MB, OFL-1.1),
  kana ranges. `services.AddNotoSansJpFonts()`.
- `Muonroi.Pdf.Fonts.NotoSansKR` — Noto Sans KR Regular/Bold (~12 MB, OFL-1.1),
  hangul syllable + jamo ranges. `services.AddNotoSansKrFonts()`.
- `Muonroi.Pdf.Fonts.NotoColorEmoji` — Noto Color Emoji CBDT (~11 MB,
  OFL-1.1), single face. `services.AddNotoColorEmojiFonts()`; register before
  the monochrome NotoEmoji provider to prefer color.

Each has its own release notes file in this directory.

## Breaking changes

No breaking API changes. Observable output changes to be aware of:

- **Complex-script text renders and measures differently** (correctly):
  ligatures/conjuncts/emoji sequences measure as the single glyph they
  render as, so line breaks and table column widths involving Arabic,
  Indic, Thai or emoji text may change. Plain Latin/CJK/kana/hangul-syllable
  documents are byte-identical to 1.2.2 except the two golden cases below.
- **Content-stream order** for mixed-font-size / vertical-align lines and
  one multi-page flow case changed to reading order (golden baselines
  regenerated: `inline-mixed-font-size-baseline`, `inline-vertical-align`,
  `vn-multi-page-flow`). Painting is unchanged.
- **Extraction order** for shaped text is now logical (previously visual
  for Arabic presentation forms and scrambled for Indic). Consumers that
  post-processed extracted Arabic/Indic text to un-reverse it should stop.
- `font.missing-glyph` diagnostics for shaped text now report the logical
  codepoints of `.notdef` clusters only; emoji sequence components
  (ZWJ, skin tones, keycap combiner) no longer warn when the sequence
  shapes to a real glyph.

## Limits

- COLR/CPAL color fonts are not rendered; CBDT is the supported color
  format (the Google Fonts Noto Color Emoji build is COLRv1-only — use the
  new CBDT package). COLR fonts fall back to monochrome outlines if present.
- GPOS cursive attachment (lookup type 3, e.g. Nastaliq) is not applied.
- Language-specific OpenType `LangSys` features are not selected; the
  default language system applies (no `lang` attribute shaping yet).
- No shipped Devanagari/Thai font package yet: shaping works with any
  `@font-face`/provider-supplied face, but the fonts are not bundled.
- Bold complex text in provider packages still shapes with the regular
  subset face plus synthetic bold (pre-existing fallback limitation).
- Thai line breaking without spaces is unchanged (no dictionary breaker).

## Verification

- `Muonroi.Pdf.Tests` and `Muonroi.Pdf.Governance.Tests` green, including
  23 new shaping/package tests with HarfBuzz-checked glyph expectations.
- Multilingual sheet (Arabic + Urdu, Devanagari, Thai, kana, hangul + jamo,
  color emoji ZWJ/flag/keycap/skin-tone/VS16, mixed line) rendered by
  Muonroi.Pdf and Chromium headless in Docker: shaping visually equivalent;
  Muonroi extraction logical for every line.

## Upgrading

Update the `Muonroi.Pdf` package reference to 1.3.0. No code changes are
required. Add the new font packages only for services rendering
Japanese/Korean/color emoji.
