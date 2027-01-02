# Muonroi.Pdf.Ocr

OCR abstraction and searchable-PDF pipeline for
[Muonroi.Pdf](https://demo.muonroi.com), tuned for Vietnamese + English
documents. Engine-agnostic: bring any `IPdfOcrEngine` (the bundled adapter is
[Muonroi.Pdf.Ocr.Tesseract](https://www.nuget.org/packages/Muonroi.Pdf.Ocr.Tesseract),
or plug in a cloud OCR service).

```csharp
using Muonroi.Pdf.Ocr;
using Muonroi.Pdf.Ocr.Tesseract;

services.AddTesseractOcr();               // engine + pipeline + rasterizer
IPdfOcrService ocr = provider.GetRequiredService<IPdfOcrService>();

// Searchable copy of a scanned PDF (original scan preserved, invisible
// text layer stamped over each word):
byte[] searchable = await ocr.CreateSearchablePdfAsync(scannedPdf,
    new PdfOcrOptions { Languages = PdfOcrLanguages.Vietnamese | PdfOcrLanguages.English });

// Or just the words:
IReadOnlyList<PdfOcrPageResult> pages = await ocr.OcrPdfAsync(scannedPdf);
foreach (PdfOcrWord word in pages[0].Result.Words)
    Console.WriteLine($"{word.Text} @ {word.Box} ({word.Confidence:F0}%)");
```

## How it works

1. Pages are rasterized with the pure-managed `Muonroi.Pdf.Rasterizer`
   (default 300 DPI).
2. The registered `IPdfOcrEngine` recognizes each page image and returns
   words with pixel boxes and confidences.
3. For searchable output, an invisible text layer (render mode 3,
   Type0/Identity-H with ToUnicode, positioned over each word box) is
   stamped onto the original PDF with `PdfManipulator.OverlayAsync` — the
   scanned image is preserved, and search/copy/paste/text extraction work in
   any reader. `CreateSearchablePdfFromImagesAsync` builds the same from
   PNG/JPEG page images directly.

## Known limits (v1, honest)

- Rotated pages and pages with a non-zero CropBox origin get a text layer in
  display orientation; unrotated scans (the common case) are exact.
- Recognition quality is the engine's; with Tesseract vie+eng at 300 DPI the
  Vietnamese invoice sample scores 96.8% keyword recall at 93.6 mean
  confidence. White-on-color header text can be missed by Tesseract.
- Encrypted PDFs must be decrypted first via `PdfManipulator`.

Live demo: [demo.muonroi.com](https://demo.muonroi.com)


## OCR deep (1.1.0)

- **Preprocessing** (default on, `PdfOcrOptions.Preprocessing`): median
  denoise, contrast stretch, projection-profile deskew, border autocrop,
  2x upscale below 250 DPI, Auto/Otsu/Sauvola binarization — each step
  toggleable; `PdfOcrPreprocessingOptions.None` restores raw behavior.
  Degraded VN invoice (150 DPI, skew 3°, noise, washed contrast):
  0% → 87.5% keyword recall with Tesseract vie; clean 300 DPI: 97.9% → 100%.
- **Layout & tables**: `result.Lines` / `result.Blocks`;
  `PdfOcrTableExtractor.ExtractTables(result[, rgba, w, h])` (ruling-line
  grid + whitespace inference) with `table.ToJson()` / `table.ToCsv()`.
- **Confidence gating**: `ConfidenceMode` Drop/Flag/Keep,
  `word.IsLowConfidence`, `result.LowConfidenceWords`.
- **PSM + languages**: `PageSegmentationMode` (psm 0-13),
  `AdditionalLanguageCodes` pass-through beyond vie/eng.
