# Muonroi.Pdf.Rasterizer

Pure-managed PDF page rasterizer for [Muonroi.Pdf](https://demo.muonroi.com):
PDF page → RGBA pixels / PNG, with **zero third-party dependencies** and
NativeAOT compatibility. It powers the Enterprise canary SSIM gate (no
PDFium/Poppler sidecar) and the `Muonroi.Pdf.Ocr` pipeline.

```csharp
using Muonroi.Pdf.Rasterizer;

var rasterizer = new PdfRasterizer();
RasterizedPage page = await rasterizer.RasterizePageAsync(pdfBytes, 0,
    new PdfRasterizeOptions { Dpi = 150 });
byte[] png = page.ToPng();          // PNG bytes
byte[] rgb = page.ToRgb();          // RGB triplets (e.g. for SSIM)
```

DI: `services.AddPdfRasterizer();` registers `IPdfRasterizer` (singleton).

## What it renders

- Content-stream interpreter: path fill/stroke (caps/joins/miter/dash),
  clipping (nonzero + even-odd), `cm` transforms, form XObjects, inline images.
- Colors: DeviceGray/RGB/CMYK, CalGray/CalRGB, ICCBased (by component count),
  Indexed, Separation/DeviceN tint transforms, Lab, ExtGState alpha (`ca`/`CA`).
- Images: Flate/raw samples (1/2/4/8/16 bpc), baseline JPEG (DCTDecode,
  chroma upsampling, Adobe CMYK), ASCII85/Hex, RunLength, LZW, SMask alpha,
  color-key and stencil masks, image masks.
- Text: embedded TrueType outlines (simple fonts and Type0/CIDFontType2 with
  CIDToGIDMap, composite glyphs), Type3 CharProcs, render modes 0/1/2
  (3 = invisible), Tc/Tw/Tz/TL/Tr/Ts. Non-embedded standard-14 and CFF/Type1
  fonts fall back to bundled Liberation Sans/Serif/Mono outlines (OFL-1.1)
  mapped through ToUnicode/encoding.
- Shading: axial (type 2) and radial (type 3) with exponential/sampled/
  stitching functions, extend + background; shading and tiling patterns.
- Page rotation, CropBox/MediaBox, UserUnit; supersampling anti-aliasing
  (default 2×2).

Also includes pure-managed PNG encode/decode (`PdfPngCodec`) and baseline
JPEG decode (`PdfJpegCodec`) helpers.

## Known limits (v1, honest)

- Encrypted PDFs must be decrypted first (`PdfManipulator` with
  `PdfOpenOptions`; its output is unencrypted).
- Progressive JPEG, JPEG2000 (JPX), JBIG2 and CCITT images are rejected with
  a typed `PdfFormatException`.
- Mesh shadings (types 1, 4–7) render as a flat first-function color.
- Blend modes other than Normal, ExtGState soft masks, transparency groups
  and optional-content (layer) visibility are painted normally.
- No font hinting: text is outline-rendered with supersampling, so output
  differs slightly from hinted renderers (SSIM ≈ 0.985 vs Poppler at 150 DPI
  on the invoice sample).

Live demo: [demo.muonroi.com](https://demo.muonroi.com)
