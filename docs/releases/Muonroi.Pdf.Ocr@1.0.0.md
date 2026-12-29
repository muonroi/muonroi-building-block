# Muonroi.Pdf.Ocr 1.0.0 — Release Notes

First release of the OCR abstraction and searchable-PDF pipeline for
Muonroi.Pdf, tuned for Vietnamese + English documents. Engine-agnostic:
register any `IPdfOcrEngine` (bundled adapter:
`Muonroi.Pdf.Ocr.Tesseract` 1.0.0, or a cloud OCR service). New package
under per-package SemVer (see `docs/VERSIONING.md`).

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

- **`IPdfOcrEngine`**: recognize one page image → words with pixel boxes,
  block/paragraph/line indexes and confidences (`PdfOcrResult.Text`,
  `MeanConfidence`).
- **`IPdfOcrService.OcrPdfAsync`**: rasterize (pure-managed, default
  300 DPI) → recognize, per page, with language selection
  (`PdfOcrLanguages.Vietnamese | English`) and confidence filtering.
- **`CreateSearchablePdfAsync`**: stamps an invisible text layer (render
  mode 3, Type0/Identity-H + ToUnicode, positioned over each word) onto the
  original scanned PDF via `PdfManipulator.OverlayAsync` — the scan itself
  is preserved; search/copy/paste/extraction work in any reader.
- **`CreateSearchablePdfFromImagesAsync`**: searchable PDF directly from
  PNG/JPEG page images (JPEG embedded unchanged).
- DI: `AddPdfOcr()` / `AddPdfOcr<TEngine>()`.

```csharp
services.AddTesseractOcr();
byte[] searchable = await ocr.CreateSearchablePdfAsync(scannedPdf);
```

## Breaking changes

- None. This is a new package; no existing public API was removed or changed.
  (Companion change in unreleased `Muonroi.Pdf` 1.2.0: text extraction now
  recurses into form XObjects, so overlay/OCR text layers extract — see
  `Muonroi.Pdf@1.2.0.md`.)

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Rotated pages / non-zero CropBox origin: text layer is placed in display
  orientation (unrotated scans are exact).
- Recognition quality is the engine's. Tesseract vie+eng at 300 DPI on the
  Vietnamese invoice sample: 96.8% keyword recall, 93.6 mean confidence
  (white-on-blue header text missed).
- Encrypted PDFs must be decrypted first via `PdfManipulator`.

## Verification

- `Muonroi.Pdf.Rasterizer.Tests` OCR suite: searchable-from-scan and
  searchable-from-images extract the OCR keywords (incl. Vietnamese
  diacritics) via `PdfManipulator.ExtractTextAsync`; image-only scan
  extracts empty before OCR.
- Docker (tesseract 5.3.0 + vie): end-to-end OCR + searchable PDF;
  `qpdf --check` clean; Poppler `pdftotext` extracts the Vietnamese text
  layer.

## Upgrading

New package: `dotnet add package Muonroi.Pdf.Ocr` plus an engine package.
Depends on `Muonroi.Pdf >= 1.2.0` and `Muonroi.Pdf.Rasterizer >= 1.0.0`.
