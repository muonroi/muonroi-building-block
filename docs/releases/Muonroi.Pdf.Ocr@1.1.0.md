# Muonroi.Pdf.Ocr 1.1.0 — Release Notes

OCR deep: pure-managed image preprocessing for degraded scans, layout and
table extraction, confidence gating, page-segmentation modes and language
pass-through. Companion: `Muonroi.Pdf.Ocr.Tesseract` 1.1.0 (consumes the new
PSM/language options).

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

- **Preprocessing pipeline** (`PdfOcrPreprocessor`, on by default via
  `PdfOcrOptions.Preprocessing`): median denoise → percentile contrast
  stretch → projection-profile **deskew** → border **autocrop** → **2×
  upscale** below 250 DPI → binarization. Every step toggleable
  (`PdfOcrPreprocessingOptions`, presets `None` / `ForDegradedScan`).
  Binarization defaults to `Auto`: Sauvola adaptive threshold for
  low-contrast/washed-out scans, grayscale for clean pages (forcing binary
  measurably hurt Vietnamese diacritics); `Otsu`/`Sauvola`/`None` selectable.
  Word boxes are mapped back to original page coordinates, so the
  searchable text layer stays aligned; `PdfOcrPageResult` reports
  `DeskewAngleDegrees` and the preprocessed image size.
- **Layout**: `PdfOcrResult.Lines` / `.Blocks` group words by geometry
  (engine-independent), `PdfOcrLayoutAnalyzer` for explicit use.
- **Table extraction** (`PdfOcrTableExtractor`): ruling-line grid inference
  when a page image is supplied (`DetectRulingLines` is public), whitespace
  inference (gap-split cells, aligned columns) as fallback and for
  words-only input. `PdfOcrTable.ToJson()` (grid + per-cell box/confidence)
  and `.ToCsv()` (RFC 4180). Border artifacts recognized as words (`|`) are
  filtered.
- **Confidence gating**: `PdfOcrConfidenceMode.Drop` (1.0.0 behavior),
  `.Flag` (keep all, set `PdfOcrWord.IsLowConfidence` below
  `LowConfidenceThreshold`, default 60 — route to human review), `.Keep`
  (raw). `PdfOcrResult.LowConfidenceWords` convenience.
- **PSM modes**: `PdfOcrOptions.PageSegmentationMode`
  (`PdfOcrPageSegmentationMode`, Tesseract --psm 0–13; null = engine
  default).
- **Languages**: vie/eng plus pass-through codes via
  `AdditionalLanguageCodes` (e.g. `"fra"`, `"chi_sim"`; validated,
  deduplicated; `ResolveLanguageCodes()`).

```csharp
var options = new PdfOcrOptions
{
    ConfidenceMode = PdfOcrConfidenceMode.Flag,
    PageSegmentationMode = PdfOcrPageSegmentationMode.FullyAutomatic,
    AdditionalLanguageCodes = ["fra"],
    // Preprocessing defaults already target degraded scans.
};
byte[] searchable = await ocr.CreateSearchablePdfAsync(scannedPdf, options);
var tables = PdfOcrTableExtractor.ExtractTables(pages[0].Result);
Console.WriteLine(tables[0].ToCsv());
```

## Breaking changes

- No public API removed or signature changed. **Behavior change**:
  preprocessing is ON by default, so engines now receive a grayscale,
  deskewed, autocropped (and below 250 DPI, 2× upscaled) image instead of
  the raw page; recognized boxes are mapped back to original coordinates.
  Set `Preprocessing = PdfOcrPreprocessingOptions.None` for exact 1.0.0
  behavior. Custom `IPdfOcrEngine` implementations need no changes.

## Deprecated (Obsolete) APIs

- None.

## Verification (Docker, tesseract 5.3.0 + vie, synthetic VN invoice)

48-keyword recall / mean confidence / character accuracy vs ground truth:

| Case | Recall | Mean conf | Char acc |
|---|---|---|---|
| Clean 300 DPI, raw (1.0.0) | 97.9% | 95.3 | 93.2% |
| Clean 300 DPI, preprocessed | **100%** | 95.5 | 97.5% |
| Degraded 150 DPI (skew 3°, salt-pepper + gaussian noise, washed contrast), raw | **0%** (0 words) | 0 | 0% |
| Degraded, preprocessed (default) | **87.5%** | 90.2 | 87.5% |
| Degraded, no binarization | 60.4% | 75.7 | 76.7% |
| Degraded, Otsu | 54.2% | 70.0 | 71.7% |

Detected skew: 3.00° (synthetic 3°). Searchable PDF from the degraded scan
extracts 87.5% of keywords. Table extraction: clean page 4×4 including
header, degraded page 3×4 line items, all cells correct (one OCR typo in a
cell). Unit tests: `OcrDeepTests` + `OcrTests` green (deskew estimate,
median denoise, Sauvola/Otsu, contrast/autocrop/upscale, box inverse
mapping, confidence modes, language validation, layout, ruled + whitespace
tables, CSV escaping).

## Known limits (honest)

- White-on-color table headers: Sauvola turns the header band into noise on
  degraded scans (header row lost there; data rows extract fine). Clean
  pages keep grayscale and the header reads.
- Ruling-line grid needs reasonably continuous borders; fragmented borders
  (e.g. under a colored header band) fall back to whitespace inference,
  which needs aligned columns and ≥2 rows with the same segment count.
  Merged cells / nested tables are not modeled.
- Deskew searches ±10° by default; 90°/180° rotation is the engine's OSD
  job (`AutomaticWithOsd` PSM).
- Preprocessing is grayscale: color stamps/signatures lose color cues
  (original scan in the searchable PDF is untouched).

## Upgrading

`dotnet add package Muonroi.Pdf.Ocr --version 1.1.0` (and
`Muonroi.Pdf.Ocr.Tesseract` 1.1.0 for the adapter). No code changes
required; opt out of preprocessing per call if needed.
