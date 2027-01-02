# Muonroi.Pdf.Governance 1.1.0 — Release Notes

CSS policy and cascade release accompanying `Muonroi.Pdf` 1.1.0: a new
designer print policy profile that allows the layout template authors
actually write, while keeping every security check. Part of the Pdf cluster
1.1.0 batch under per-package SemVer (see `docs/VERSIONING.md`); all other
Muonroi packages stay at their current versions.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Added

- **`DesignerPrintPolicy`** (`Muonroi.Pdf.Governance.Policies`, id
  `designer-print-v1`): keeps the strict structural limits and security
  checks (no script, no external `@import`, no animation/transition, safe
  link schemes, barcode whitelist) while allowing
  `border-collapse: collapse`, flex/grid, float and absolute positioning.
- Cascade/DOM support for the 1.1.0 layout polish in `Muonroi.Pdf`:
  `text-overflow: ellipsis`, opt-in `orphans`/`widows`, and `dir`/
  `direction` inheritance with `unicode-bidi: isolate` base-direction
  shaping.

## Performance

The companion `Muonroi.Pdf` 1.1.0 large-table work (1,000-row table,
isolated Docker 2 CPU / 2 GB) moved median render from 269–298 ms to
177–265 ms, a 39-render loop from 9.6–10.3 s to 7.7–8.2 s, and allocation
from ~33 MB to ~16.4 MB per render, with identical 18-page output bytes.
See `Muonroi.Pdf@1.1.0.md` for the full table.

## Breaking changes

- No breaking API changes: no public API was removed or changed, and
  package validation against the 1.0.1 baseline guards binary compatibility.
- Behavior change: the enterprise designer default policy changes from
  strict to `DesignerPrintPolicy` (`designer-print-v1`), which allows
  `border-collapse`/flex/grid/float/absolute positioning and keeps the
  security checks. The strict policy itself is unchanged and remains
  available for explicit use; only the designer default changes (see
  `Muonroi.Pdf.Enterprise` 1.1.0).
- `orphans`/`widows`/`text-overflow: ellipsis` are opt-in only (explicit CSS
  required), so existing documents paginate exactly as before.

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Bidi support is run-level base-direction shaping plus inheritance, not
  full UAX #9 isolate handling across mixed inline siblings.
- Ellipsis and orphans/widows limits are documented in
  `Muonroi.Pdf@1.1.0.md`.

## Verification

- Muonroi.Pdf.Governance.Tests: 64/64 passing.
- Muonroi.Pdf.Tests: 1292/1292 passing.

## Upgrading

Bump `Muonroi.Pdf.Governance` to 1.1.0 (or let `Muonroi.Pdf` 1.1.0 pull it
via its `>= 1.1.0` minimum-version dependency). No code changes required;
pin the strict policy explicitly if you relied on the designer rejecting
`border-collapse`/flex/grid/float/absolute.
