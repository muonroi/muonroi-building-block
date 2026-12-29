# Muonroi.Pdf.Enterprise 1.1.0 — Release Notes

Enterprise designer release accompanying `Muonroi.Pdf` /
`Muonroi.Pdf.Governance` 1.1.0: the designer now defaults to the print
policy profile template authors expect, on top of the 1.1.0 performance and
layout-polish work. Part of the Pdf cluster 1.1.0 batch under per-package
SemVer (see `docs/VERSIONING.md`); all other Muonroi packages stay at their
current versions.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Changed

- **Designer default policy: strict → `DesignerPrintPolicy`**
  (`designer-print-v1`, from `Muonroi.Pdf.Governance` 1.1.0). It allows
  `border-collapse: collapse`, flex/grid, float and absolute positioning —
  previously the designer defaulted to the strict policy, which rejected
  `border-collapse` — while keeping the strict structural limits and
  security checks (no script, no external `@import`, no
  animation/transition, safe link schemes, barcode whitelist).
- Inherits the `Muonroi.Pdf` 1.1.0 engine improvements: large-table
  performance (1,000-row table, isolated Docker 2 CPU / 2 GB: median render
  269–298 ms → 177–265 ms, 39-render loop 9.6–10.3 s → 7.7–8.2 s,
  allocation ~33 MB → ~16.4 MB per render, identical 18-page output bytes)
  and layout polish (`text-overflow: ellipsis`, opt-in `orphans`/`widows`,
  `dir` inheritance). See `Muonroi.Pdf@1.1.0.md`.

## Canary SSIM: built-in managed rasterizer

- New `ManagedPdfPageRasterizer` + `AddPdfCanaryRasterizer()` registration:
  the canary publish gate now runs true SSIM comparison using the
  pure-managed `Muonroi.Pdf.Rasterizer` 1.0.0 package — no PDFium/Poppler
  sidecar required. Hosts may still register their own
  `IPdfPageRasterizer`; without any rasterizer the gate keeps its structural
  fallback. `Muonroi.Pdf.Enterprise` gains a dependency on
  `Muonroi.Pdf.Rasterizer >= 1.0.0` (OSS, Apache-2.0).

## Breaking changes

- No breaking API changes: no public API was removed or changed, and
  package validation against the 1.0.1 baseline guards binary compatibility.
- Behavior change: the designer default policy changes from strict to
  `DesignerPrintPolicy` (`designer-print-v1`), allowing
  `border-collapse`/flex/grid/float/absolute while keeping security checks.
  Templates previously rejected by the designer may now render. If you
  relied on strict rejection, configure the strict policy explicitly.
- `orphans`/`widows`/`text-overflow: ellipsis` are opt-in only (explicit CSS
  required), so existing templates render exactly as before.

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Designer Studio UI and gallery/Agent API remain future work; this release
  changes the default policy and engine, not the Studio surface.
- Engine limits (ellipsis single-family runs, orphans/widows line moves,
  run-level bidi) are documented in `Muonroi.Pdf@1.1.0.md`.

## Verification

- Muonroi.Pdf.Tests: 1292/1292 passing.
- Muonroi.Pdf.Governance.Tests: 64/64 passing.

## Upgrading

Bump `Muonroi.Pdf.Enterprise` to 1.1.0. Its dependencies become
`Muonroi.Pdf >= 1.1.0`, `Muonroi.Pdf.Extensions.Muonroi >= 1.0.1` and
`Muonroi.Governance.Enterprise >= 1.0.1` (plain minimum-version ranges, no
upper bounds). No code changes required unless you pin the designer policy.
