# Muonroi.Pdf.Ocr.Tesseract

[Tesseract OCR](https://github.com/tesseract-ocr/tesseract) adapter for
[Muonroi.Pdf.Ocr](https://www.nuget.org/packages/Muonroi.Pdf.Ocr): invokes
the `tesseract` CLI as an external process (PNG on stdin, TSV word
boxes/confidences on stdout), Vietnamese + English by default (`-l vie+eng`).

```csharp
using Muonroi.Pdf.Ocr.Tesseract;

services.AddTesseractOcr();   // or AddTesseractOcr(new TesseractOcrOptions { ... })
```

## Native dependency (optional, not bundled)

This package contains **no native binaries**. The host must provide the
`tesseract` executable and language data:

```bash
# Debian/Ubuntu
apt install tesseract-ocr tesseract-ocr-vie
# Alpine
apk add tesseract-ocr tesseract-ocr-data-vie
```

Probe at startup with `TesseractOcrEngine.IsAvailableAsync()`; when the
binary or the `vie` pack is missing, recognition throws the typed
`TesseractNotAvailableException` with install guidance instead of failing
obscurely. Options: `ExecutablePath`, `TessdataPath`,
`PageSegmentationMode` (--psm, default 3), `Timeout` (default 120 s/page).

Verified in Docker (tesseract 5.3.0, vie+eng): Vietnamese invoice sample at
300 DPI — 87 words, 93.6 mean confidence, 96.8% keyword recall.

Live demo: [demo.muonroi.com](https://demo.muonroi.com)
