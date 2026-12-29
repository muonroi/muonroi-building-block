# ADR: PDF rasterizer + OCR packages

Status: accepted (implemented in `muse/pdf-ocr-rasterizer`, 2026-12-29).
Packages: `Muonroi.Pdf.Rasterizer` 1.0.0, `Muonroi.Pdf.Ocr` 1.0.0,
`Muonroi.Pdf.Ocr.Tesseract` 1.0.0; companion changes in unreleased
`Muonroi.Pdf` 1.2.0 and `Muonroi.Pdf.Enterprise` 1.1.0.

## Context

Muonroi.Pdf is pure-managed with zero third-party dependencies. Two gaps
remained: (1) the Enterprise canary gate could only do structural comparison
unless the host supplied a native rasterizer (PDFium/Poppler sidecar);
(2) scanned PDFs could not be OCR'd or made searchable. Clara's positioning:
governed documents from rule-engine decisions — inbound scanned documents
(invoices, contracts) are the mirror image and need the same treatment.

## Decisions

1. **Own parser in the rasterizer.** `Muonroi.Pdf`'s parser internals are
   internal, and MUON1004 forbids library-to-library `InternalsVisibleTo`
   (mixed-version unsafe). Exposing a public `[EditorBrowsable(Never)]`
   parsed-document surface would freeze low-level shapes into the 1.2.0 API.
   The rasterizer therefore carries a compact read-only parser (xref
   tables/streams, object streams, damaged-xref scan). Encrypted input is
   rejected with guidance to decrypt via `PdfManipulator` first.
2. **Canary adapter lives in Enterprise, not in the rasterizer.** Putting
   `IPdfPageRasterizer` implementation in `Muonroi.Pdf.Rasterizer` would make
   the OSS rasterizer depend on the commercial Enterprise package (license
   acceptance for every consumer). Instead Enterprise references the OSS
   rasterizer (`ManagedPdfPageRasterizer`, `AddPdfCanaryRasterizer()`); no
   cycle, OSS stays clean.
3. **OCR engine is an interface; Tesseract is an external process.** Bundling
   native Tesseract/Leptonica binaries per-RID would break the
   zero-dependency/AOT story and bloat packages. `Muonroi.Pdf.Ocr` defines
   `IPdfOcrEngine` (words + boxes + confidence, vi/en); the Tesseract adapter
   shells out to the host CLI (stdin PNG → stdout TSV) and fails with a typed
   `TesseractNotAvailableException` + install guidance when absent. Cloud OCR
   can implement the same interface.
4. **Searchable PDF = invisible text overlay, original scan preserved.**
   Words are stamped as render-mode-3 text (Type0/Identity-H, ToUnicode,
   codes = Unicode code units, no embedded font program) via
   `PdfManipulator.OverlayAsync`, instead of re-encoding the scan. Font size
   is chosen so text advance equals the word box width, so extractors that
   ignore `Tz` still see correct word spacing.
5. **Extractor recurses into form XObjects.** Overlay stamps are form
   XObjects; without recursion the OCR layer would be invisible to
   `ExtractTextAsync` (and to any stamped text). Landed in `Muonroi.Pdf`
   1.2.0 (unreleased) with spacing heuristics preserved.
6. **Fallback outlines for non-embedded fonts.** Standard-14/CFF/Type1 fonts
   render with bundled Liberation Sans/Serif/Mono (OFL-1.1, linked from
   `Muonroi.Pdf` resources, ~1.6 MB) mapped via ToUnicode/encoding.
   Embedded TrueType always uses its own outlines.

## Consequences / limits (v1)

- No font hinting; supersampling AA (SSIM 0.985 vs Poppler @150 DPI).
- Progressive JPEG / JPX / JBIG2 / CCITT images rejected (typed error);
  mesh shadings flat; blend modes/soft masks/transparency groups/OC layers
  approximated.
- OCR quality = engine quality (Tesseract vie+eng: 96.8% keyword recall,
  93.6 mean confidence on the Vietnamese invoice sample @300 DPI).
- Enterprise package now depends on `Muonroi.Pdf.Rasterizer >= 1.0.0`;
  publish order must pack Rasterizer before Enterprise (per-package delta
  publish resolves dependency order).

## Alternatives rejected

- PDFium/SkiaSharp dependency: native, breaks AOT/zero-dependency positioning.
- Public low-level parser API in `Muonroi.Pdf`: API freeze risk (see 1).
- Rebuilding searchable PDFs from rasterized pages: loses original scan
  quality and metadata (see 4).
