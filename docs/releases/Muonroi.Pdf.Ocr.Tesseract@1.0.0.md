# Muonroi.Pdf.Ocr.Tesseract 1.0.0 — Release Notes

First release of the Tesseract adapter for `Muonroi.Pdf.Ocr`: invokes the
`tesseract` CLI as an external process (PNG on stdin, TSV word
boxes/confidences on stdout), Vietnamese + English by default (`-l vie+eng`).
New package under per-package SemVer (see `docs/VERSIONING.md`).

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

- `AddTesseractOcr()` registers `TesseractOcrEngine` as `IPdfOcrEngine`
  plus the full OCR pipeline.
- Options: `ExecutablePath`, `TessdataPath`, `PageSegmentationMode`
  (--psm, default 3), `Timeout` (default 120 s/page, process killed on
  expiry).
- `IsAvailableAsync()` probes the host (binary + installed languages)
  without throwing.
- Missing binary or missing `vie` language pack throws the typed
  `TesseractNotAvailableException` with install guidance.

## Native dependency (honest)

This package bundles **no native binaries**. The host must provide
tesseract + language data, e.g. `apt install tesseract-ocr
tesseract-ocr-vie` (Debian/Ubuntu) or `apk add tesseract-ocr
tesseract-ocr-data-vie` (Alpine). That keeps the Muonroi.Pdf core
zero-dependency and AOT-friendly; OCR is opt-in.

## Breaking changes

- None. This is a new package; no existing public API was removed or changed.

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Recognition quality is Tesseract's: 96.8% keyword recall / 93.6 mean
  confidence on the Vietnamese invoice sample at 300 DPI; white-on-color
  header text can be missed. Handwriting is out of scope.
- One process per page; very large batches should pool/parallelize at the
  host level.

## Verification

- Docker image with tesseract 5.3.0 + `vie`: end-to-end Vietnamese OCR and
  searchable-PDF creation; extracted text matches the invoice (one word,
  "chẵn" → "chan", and the white-on-blue "STT" header missed).
- Missing-executable path covered by unit tests (typed exception, probe
  returns unavailable); the real-engine test self-skips on hosts without
  tesseract/vie so CI stays green.

## Upgrading

New package: `dotnet add package Muonroi.Pdf.Ocr.Tesseract`, then install
tesseract + `vie` data on the host. Depends on `Muonroi.Pdf.Ocr >= 1.0.0`.
