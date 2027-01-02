# Muonroi.Pdf 1.2.2 — Release Notes

Silently-ignored CSS fix pass, from the CSS support matrix audit
(`docs/pdf/css-support.md`). Properties the parser accepted but layout never
read now either work or warn. No new public API, so this is a PATCH under the
per-package SemVer policy (`docs/VERSIONING.md`); only `Muonroi.Pdf` moves to
1.2.2. Still zero third-party code dependencies.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## What changed

- **`box-sizing`** — `border-box` and `content-box` (initial) are honored for
  width/height/min/max across block, flex, grid, table cells, inline-block,
  float and absolute boxes, including percentage sizes. The common
  `* { box-sizing: border-box }` template pattern now sizes as authored.
- **`visibility`** — `hidden`/`collapse` keep layout space and pagination but
  do not paint, extract or tag; a descendant with `visibility:visible` paints
  again. `collapse` on table rows/row-groups removes the row space.
- **Unsupported-property diagnostics** — with
  `PdfRenderOptions.EnablePrintDiagnostics = true`, each unsupported CSS
  property (hyphens, text-shadow, filter, object-fit, logical properties, …)
  produces one `css.unsupported-property` warning in
  `PdfRenderResult.Diagnostics` instead of being silently ignored. Default
  behavior is unchanged (no warnings).
- **Audit extras now consumed:** `text-transform: lowercase/capitalize`,
  `list-style-type` (`none`, disc/circle/square, decimal(-leading-zero),
  alpha/latin, roman) and the `list-style` type token, `inset` shorthand,
  `position:relative` offsets (paint-only, flow unchanged),
  `overflow-x/y` fallback, `grid-column/row-start/end` longhands,
  border width keywords `thin/medium/thick` (1/3/5px), and `aspect-ratio`
  deriving auto height/width for block boxes.

## Breaking changes

No API breaks. Rendering behavior changes where templates already declared
the properties above: `border-box` boxes shrink to their specified size,
`visibility:hidden` content no longer paints, `list-style:none` hides
markers, and flex/grid/table containers now offset items by their own
padding/border. Templates that relied on the old silent-ignore output will
render differently — correctly per CSS. The `box-sizing-padding-border`
golden baseline was regenerated for this reason.

## Verification

- `Muonroi.Pdf.Tests` 1369/1369 (12 new `CssSilentlyIgnoredTests` rendering
  real PDFs and asserting content-stream rectangles, extracted text and
  diagnostics), `Muonroi.Pdf.Governance.Tests` 64/64.
- Sample PDF rendered with `* { box-sizing: border-box }`: border-box inner
  width 252px vs content-box 300px, hidden block absent from extracted text
  with space kept, roman markers, relative offset, and
  `css.unsupported-property` warnings for `hyphens`/`text-shadow`.

## Known limits

- Cell/column `visibility:collapse` is paint-suppression only (row and
  row-group collapse remove space).
- `aspect-ratio: auto && W/H` intrinsic form and `object-fit` remain
  unsupported (warned with diagnostics on).
- Diagnostics cover the listed unsupported properties, not every unsupported
  value of a supported property.
