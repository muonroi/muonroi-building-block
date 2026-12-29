# Muonroi.Pdf 1.1.0 — Release Notes

Performance and layout-polish release for the pure-managed HTML/CSS-to-PDF
engine. Large tables render materially faster with roughly half the managed
allocation and byte-identical output for the benchmark document. This package
is part of the Pdf cluster 1.1.0 batch (`Muonroi.Pdf`,
`Muonroi.Pdf.Governance`, `Muonroi.Pdf.Enterprise`); all other Muonroi
packages stay at their current versions under per-package SemVer
(see `docs/VERSIONING.md`).

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

- ~2x lower allocation and materially faster large-table rendering
  (measured below), with identical output bytes.
- `text-overflow: ellipsis`, opt-in `orphans`/`widows`, and `dir`
  inheritance with `unicode-bidi: isolate` base-direction shaping.
- No breaking API changes; existing documents paginate exactly as before
  unless the author opts into the new layout properties.

## Performance (measured)

1,000-row table (Vietnamese wrapped description cells, repeating header,
`border-collapse: collapse`), isolated Docker, 2 CPU / 2 GB, median of 7
renders after warm-up, two runs each:

| | Before (1.0.1 line) | After (1.1.0) |
|---|---|---|
| Median render | 269–298 ms | 177–265 ms (noisy host) |
| Min render | 184–203 ms | 140–183 ms |
| 39-render loop wall time | 9.6–10.3 s | 7.7–8.2 s |
| Allocation / render | ~33 MB | ~16.4 MB |
| Pages / bytes | 18 / 217,983 | 18 / 217,983 (identical) |

How: a multi-line plain-text fast path in the inline layout engine
(single-style runs no longer pay per-word font itemization on every measure
pass), span-based number/hex formatting and color-parse caching in the PDF
writer, and removal of the word-width cache (allocation budget).

For reference, QuestPDF (code-first, native Skia) rendered a comparable
1,000-row table in ~265 ms / 39 pages in the same Docker limits during the
1.0 market comparison; layouts differ, so treat that as context, not an
apples-to-apples race. Muonroi.Pdf remains pure-managed with zero
third-party code dependencies and HTML/CSS templates.

## Layout polish

- **`text-overflow: ellipsis`** with `white-space: nowrap` and
  `overflow: hidden` (or `scroll`/`auto`) truncates with `…` in blocks and
  table cells.
- **`orphans` / `widows`** are honored when explicitly set on a paragraph:
  a paragraph start stranded at a page bottom moves to the next page, and a
  lone last line pulls the previous line with it. The CSS initial value (2)
  is intentionally not applied, so existing documents paginate exactly as
  before unless the author opts in.
- **`dir` inheritance + `unicode-bidi: isolate`.** `dir`/`direction` now
  inherits to descendants, and each positioned run is shaped with its
  inherited direction as the bidi base direction.

## Breaking changes

- No breaking API changes: no public API was removed or changed, and
  package validation against the 1.0.1 baseline guards binary compatibility.
- Behavior change (designer default policy, in the companion
  `Muonroi.Pdf.Enterprise` / `Muonroi.Pdf.Governance` packages): the
  enterprise designer default policy changes from strict to
  `DesignerPrintPolicy` (`designer-print-v1`), which allows
  `border-collapse`, flex/grid, float and absolute positioning while keeping
  the security checks. Templates previously rejected by the strict policy
  may now render in the designer; direct `Muonroi.Pdf` rendering with an
  explicitly chosen policy is unchanged.
- `orphans`/`widows`/`text-overflow: ellipsis` are opt-in only: they apply
  only when explicitly set in CSS, so existing documents are unaffected.

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Ellipsis applies to single-style, single-font-family runs; mixed-family
  text falls back to the general nowrap path (may overflow).
- Orphans/widows move text lines only; a paragraph background/border
  container is not re-drawn around the moved lines.
- Bidi support is run-level base-direction shaping plus inheritance, not
  full UAX #9 isolate handling across mixed inline siblings.
- Still no JavaScript in core (by design), no OCR/rasterizer, no decryption
  of password-protected input PDFs — see the 1.0.0 notes.

## Verification

- Muonroi.Pdf.Tests: 1292/1292 passing.
- Muonroi.Pdf.Governance.Tests: 64/64 passing.

## Upgrading

Bump `Muonroi.Pdf` to 1.1.0; its dependency on `Muonroi.Pdf.Governance`
becomes `>= 1.1.0` (plain minimum-version range, no upper bound), while
`Muonroi.Pdf.Abstractions` stays `>= 1.0.1`. No code changes required.
