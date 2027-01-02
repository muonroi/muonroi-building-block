# Muonroi.Pdf.Rasterizer 1.0.0 — Release Notes

First release of the pure-managed PDF page rasterizer: PDF page → RGBA/PNG
with zero third-party dependencies and NativeAOT compatibility. It gives the
Enterprise canary gate true SSIM comparison without a PDFium/Poppler sidecar
and feeds the new OCR pipeline (`Muonroi.Pdf.Ocr`). New package under
per-package SemVer (see `docs/VERSIONING.md`); no other package changes
version for this release except `Muonroi.Pdf.Enterprise` 1.1.0 (canary
adapter, still unreleased) and `Muonroi.Pdf` 1.2.0 (text-extraction
improvement, still unreleased).

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

- **Content-stream interpreter**: path fill/stroke (caps/joins/miter/dash),
  clipping (nonzero + even-odd), transforms, form XObjects, inline images,
  tiling patterns.
- **Color**: DeviceGray/RGB/CMYK, CalGray/CalRGB, ICCBased, Indexed,
  Separation/DeviceN tint transforms, Lab, ExtGState alpha.
- **Images**: Flate/raw (1/2/4/8/16 bpc), baseline JPEG with chroma
  upsampling and Adobe CMYK, ASCII85/Hex, RunLength, LZW, SMask alpha,
  color-key/stencil/image masks.
- **Text from glyph outlines**: embedded TrueType (simple + Type0/CIDFontType2
  with CIDToGIDMap, composite glyphs), Type3 CharProcs, render modes;
  non-embedded standard-14/CFF fonts fall back to bundled Liberation
  outlines (OFL-1.1) via ToUnicode/encoding — Vietnamese diacritics render
  exactly.
- **Shading**: axial/radial with exponential/sampled/stitching functions.
- Page rotation/CropBox/UserUnit, supersampling anti-aliasing (default 2×2),
  input/pixel limits with typed errors. PNG (`PdfPngCodec`) and baseline
  JPEG (`PdfJpegCodec`) helpers included.
- DI: `AddPdfRasterizer()` → `IPdfRasterizer`.

```csharp
var page = await new PdfRasterizer().RasterizePageAsync(pdf, 0,
    new PdfRasterizeOptions { Dpi = 150 });
byte[] png = page.ToPng();
```

## Breaking changes

- None. This is a new package; no existing public API was removed or changed.

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Encrypted input must be decrypted first via `PdfManipulator`.
- Progressive JPEG, JPX/JBIG2/CCITT images: typed `PdfFormatException`.
- Mesh shadings render flat; blend modes other than Normal, ExtGState soft
  masks, transparency groups and optional-content visibility are painted
  normally.
- No font hinting (outline + supersampling): SSIM 0.985 vs Poppler at
  150 DPI on the Vietnamese invoice sample.

## Verification

- New `Muonroi.Pdf.Rasterizer.Tests`: 15/15 passing (invoice raster
  non-blank, SSIM identical = 1.0 / changed < 1.0, canary gate pass/block,
  vector/clip/alpha/CMYK pixel assertions, shading + form XObject +
  standard-font text, rotation, DI, PNG round-trip, searchable-PDF and OCR
  pipeline).
- Cross-checked against Poppler `pdftoppm` in Docker (SSIM 0.9854, PSNR
  28.6 dB at 150 DPI; differences are anti-aliasing/hinting).
- Allocation: q/Q clip snapshots are copy-on-write (previously every `q`
  cloned a whole canvas), supersampled pixel/clip/mask buffers are pooled
  and reused across pages, glyph outlines are cached, and PNG encode
  streams rows into the compressor. A4 invoice at 150 DPI
  (`GC.GetAllocatedBytesForCurrentThread`, best of 5): SS=1 110.8 -> 11.1 MiB
  and SS=2 432.3 -> 11.1 MiB allocated, 80 -> ~40 ms and 173 -> ~100 ms,
  with byte-identical output pixels (SSIM unchanged). The remaining
  ~11 MiB is mostly the caller-owned 8.7 MiB RGBA result.

## Upgrading

New package: `dotnet add package Muonroi.Pdf.Rasterizer`. Depends only on
`Muonroi.Pdf.Abstractions >= 1.2.0` and
`Microsoft.Extensions.DependencyInjection.Abstractions`.
