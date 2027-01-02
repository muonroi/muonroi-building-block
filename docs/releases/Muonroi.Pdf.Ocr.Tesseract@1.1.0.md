# Muonroi.Pdf.Ocr.Tesseract 1.1.0 — Release Notes

Adapter update for `Muonroi.Pdf.Ocr` 1.1.0 (OCR deep): the Tesseract CLI
adapter now consumes the per-call page-segmentation mode and language
pass-through codes from `PdfOcrOptions`.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

- `PdfOcrOptions.PageSegmentationMode` (`PdfOcrPageSegmentationMode`,
  --psm 0–13) overrides the adapter-level `TesseractOcrOptions`
  `PageSegmentationMode` per call; null keeps the adapter default (3).
- `PdfOcrOptions.AdditionalLanguageCodes` pass through to `-l`
  (vie+eng+…), validated in `PdfOcrOptions.ResolveLanguageCodes()`;
  missing language packs still throw the typed
  `TesseractNotAvailableException`.
- Preprocessing (deskew/denoise/contrast/autocrop/upscale/Sauvola) happens
  in `Muonroi.Pdf.Ocr` before the image reaches this adapter; the reported
  DPI reflects upscaling so Tesseract's `--dpi` stays truthful.

## Breaking changes

- None. No public API removed or changed; defaults unchanged (vie+eng,
  psm 3). Behavior note: with `Muonroi.Pdf.Ocr` 1.1.0 defaults the adapter
  receives preprocessed images — see that package's notes.

## Deprecated (Obsolete) APIs

- None.

## Verification

- Docker (tesseract 5.3.0 + vie): degraded Vietnamese invoice (150 DPI,
  skew 3°, noise, washed contrast) goes from 0% keyword recall raw to
  87.5% with preprocessing (mean confidence 90.2); clean 300 DPI improves
  97.9% → 100%. Full table in `Muonroi.Pdf.Ocr@1.1.0.md`.

## Upgrading

`dotnet add package Muonroi.Pdf.Ocr.Tesseract --version 1.1.0`. Host still
provides tesseract + language data (not bundled).
