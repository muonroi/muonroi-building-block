# Migrating from iText 7 to Muonroi.Pdf

The most common reason to leave iText is licensing: iText 7 (including pdfHTML)
is dual-licensed **AGPLv3 / commercial** — if you ship a closed-source product
or a SaaS without a commercial license, the AGPL network clause is a real
problem, and the Bouncy Castle adapter adds its own dependency weight.
Muonroi.Pdf is **Apache-2.0**, pure-managed, with zero third-party dependencies:
use it in closed-source and SaaS products, no copyleft obligations, no license
server, no per-deployment fees. (The optional Enterprise features — template
designer/registry — are separate; everything in this guide is the Apache-2.0
core.)

Scope honesty: Muonroi.Pdf is an HTML/CSS-first engine plus signing and
existing-PDF manipulation. It is **not** a general-purpose low-level PDF SDK:
there is no equivalent of iText's `PdfCanvas` drawing API, `PdfFormField`
object model for editing arbitrary existing forms, or pdfSweep/pdfCalligraph
add-ons. If you build documents with iText's layout API (`Document`, `Paragraph`,
`Table`) rather than HTML, you will rewrite those templates as HTML/CSS.

> All Muonroi.Pdf snippets below are compile-verified against the public API on
> `develop` (`ab60eb52`) in [`samples/MigrationSamples`](samples/MigrationSamples/Program.cs).
> Existing-PDF decryption (`PdfOpenOptions`) landed in 1.2.0 — use a current
> `Muonroi.Pdf` package, not 1.0.1.

## Install and register

```bash
dotnet remove package itext7 itext7.pdfhtml itext7.bouncy-castle-adapter
dotnet add package Muonroi.Pdf
```

```csharp
using Muonroi.Pdf;                        // PdfSigner
using Muonroi.Pdf.Abstractions;           // IMPdfService, PdfRenderOptions, PdfSignatureOptions…
using Muonroi.Pdf.Abstractions.Manipulation; // PdfPageRange, PdfRect…
using Muonroi.Pdf.Extensions;             // AddPdf
using Muonroi.Pdf.Manipulation;           // PdfManipulator, PdfOpenOptions

services.AddPdf();   // registers IMPdfService (singleton, concurrent-safe)
```

`PdfSigner` and `PdfManipulator` are static APIs — no DI registration, mirroring
how most iText signing/merging code is called.

## HTML → PDF: `HtmlConverter` → `IMPdfService`

```csharp
// ── Before: iText pdfHTML ──────────────────────────────────────────────────
using iText.Html2pdf;
using iText.Kernel.Pdf;

var props = new ConverterProperties().SetBaseUri(baseUri);
using var writer = new PdfWriter(outputPath);
using PdfDocument pdfDoc = HtmlConverter.ConvertToDocument(html, writer, props);
pdfDoc.GetDocumentInfo().SetTitle("Hóa đơn INV-2026-001");
pdfDoc.SetDefaultPageSize(iText.Kernel.Geom.PageSize.A4);
```

```csharp
// ── After: Muonroi.Pdf ─────────────────────────────────────────────────────
var options = new PdfRenderOptions
{
    PageSize = PdfPageSize.A4,                 // A4/A5/A3/Letter/Legal
    Orientation = PdfOrientation.Portrait,
    Margins = new PdfMargins(15, 15, 15, 15),  // mm (Top, Right, Bottom, Left)
    Metadata = new PdfDocumentMetadata
    {
        Title = "Hóa đơn INV-2026-001", Author = "Công ty ABC", Language = "vi-VN"
    },
    Header = new PdfHeaderFooter(CenterHtml: "<span>Công ty ABC</span>", HeightMm: 10, ShowLine: true),
    Footer = new PdfHeaderFooter(
        RightHtml: "<span>Trang <span class='p'></span></span>" +
                   "<style>.p::after{content:counter(page) ' / ' counter(pages);}</style>",
        HeightMm: 10)
};

await using FileStream fs = File.Create("invoice.pdf");
PdfRenderResult meta = await pdfService.RenderAsync(html, fs, options, ct);
// or: (byte[] bytes, PdfRenderResult metadata) = await pdfService.RenderToBytesAsync(html, options, ct);
```

Differences that matter:

- **No `ConverterProperties.SetBaseUri`.** External resources (`<img src>`,
  CSS `url(...)`) are resolved through `IResourceResolver`, which refuses
  non-`data:` schemes by default. Inline images as `data:` URIs, or register a
  resolver that maps your URIs to bytes. The engine never receives file paths,
  so there is no `file://` escape hatch to audit.
- **No `FontProvider`.** Bundled Liberation fonts (Arial/Times/Courier metrics,
  Vietnamese included) work out of the box; register your own TTF/OTF via
  `PdfConfigs:FontResolver:Fonts`, and add `Muonroi.Pdf.Fonts.NotoCjk` /
  `.NotoArabic` / `.NotoEmoji` fallback packages as needed. Fonts are subset
  and embedded; missing glyphs are reported in `PdfRenderResult.Diagnostics`
  (or throw with `ThrowOnMissingGlyphs = true`) instead of silently falling
  back to a `.notdef` box. iText's standard-14 non-embedded fonts have no
  equivalent — output is always self-contained.
- **CSS subset, fail-loud.** Like pdfHTML, this is not a browser; unlike
  pdfHTML, unsupported CSS aborts with a typed `PdfPolicyException` (rule ids)
  instead of being silently dropped. Check templates against the
  [CSS support matrix](css-support.md). Flexbox/grid need an explicit
  opt-in: `services.AddPdf(cfg => cfg.Policy.AllowModernLayout = true)`.
- **No JavaScript** (same as pdfHTML — if you relied on JS, you were not on
  pdfHTML anyway). Barcodes/QR are native: `<mr-barcode type="qr" value="…">`.
- **Headers/footers** are margin-band HTML fragments (`PdfHeaderFooter`) with
  CSS `counter(page)`/`counter(pages)`, replacing `IEventHandler` page-event
  drawing. There is no per-page canvas callback.
- Multiple fragments: `RenderMultiPageAsync` replaces
  `HtmlConverter.ConvertToElements` + manual `Document.Add` loops when each
  fragment simply starts on a new page.

## Mapping table

| iText 7 | Muonroi.Pdf | Notes |
|---|---|---|
| `HtmlConverter.ConvertToPdf(html, PdfWriter)` | `IMPdfService.RenderAsync(html, stream, options)` | Async; returns `PdfRenderResult` metadata |
| `HtmlConverter.ConvertToPdf(html, stream, ConverterProperties)` | `RenderToBytesAsync(html, options)` | `(byte[], PdfRenderResult)` |
| `ConverterProperties.SetBaseUri` | `IResourceResolver` (DI or `PdfRenderOptions.ResourceResolver`) | `data:` URIs always work; other schemes opt-in |
| `ConverterProperties.SetFontProvider` | `PdfConfigs.FontResolver.Fonts` + font fallback packages | No OS font scanning |
| `PdfWriter(path/stream)` | Caller-owned `Stream` | No writer object to dispose/flush |
| `WriterProperties.SetStandardEncryption(...)` | `PdfRenderOptions.Encryption` (`PdfEncryptionOptions`) | AES-128 (`Aes128`) / AES-256 (`Aes256`), `PdfPermissions` flags |
| `PdfDocument.SetDefaultPageSize(PageSize.A4)` | `PdfRenderOptions.PageSize` + `Orientation` | Fixed size list; no custom `PageSize(w,h)` |
| `PdfDocument.GetDocumentInfo().SetTitle/Author/…` | `PdfRenderOptions.Metadata` (`PdfDocumentMetadata`) | Written to `/Info` and XMP; `Language` included |
| `PdfADocument` + `PdfAConformance` | `PdfRenderOptions.Conformance` (`PdfAConformance.PdfA2b/PdfA3b/PdfA3u/PdfA4…`) | Also `UaConformance` (PDF/UA-1/2), `XConformance` (PDF/X-4 envelope) |
| pdfHTML + manual ZUGFeRD embedding | `PdfRenderOptions.FacturX` (`PdfFacturXOptions { Xml }`) | Implies PDF/A-3; caller supplies EN 16931 XML |
| `PdfDocument.AddFileAttachment` | `PdfRenderOptions.Attachments` (`PdfAttachment`) | Associated files; PDF/A rules enforced |
| `Document`/`Paragraph`/`Table` layout API | HTML/CSS template | No code-first layout API — rewrite as HTML |
| `PdfCanvas` drawing / page event handlers | Header/footer fragments, `Watermark`, `ImageWatermark` | No arbitrary per-page drawing |
| `AcroForm` field creation | `PdfRenderOptions.FormFields` (`PdfFormField`) | Text/checkbox/radio/dropdown at render time; editing existing forms is not supported |
| `PdfReader` + `PdfDocument` (inspect) | `PdfManipulator.Inspect(bytes)` → `PdfDocumentInfo` | Page count/sizes/rotation, encryption, title/author/creator/producer |
| `ReaderProperties.SetPassword` | `PdfOpenOptions { Password, OwnerPassword }` | R=2..6: RC4, AES-128, AES-256; output always unencrypted |
| `PdfMerger` | `PdfManipulator.MergeAsync(IReadOnlyList<byte[]>)` | Preserves outlines, named destinations, AcroForm fields, links |
| `PdfDocument.CopyPagesTo` / split | `PdfManipulator.ExtractPagesAsync` (0-based indexes), `SplitAsync` (`PdfPageRange`, 1-based inclusive) | Mind the index bases — they differ per API, as in iText |
| `PdfTextExtractor.GetTextFromPage` | `PdfManipulator.ExtractTextAsync` → `IReadOnlyList<string>` (per page) | Plain text per page; no location strategies |
| pdfSweep `PdfCleaner` (redaction) | `PdfManipulator.RedactAsync(bytes, PdfRedactionRegion[], PdfRedactOptions)` | Rects in points, **top-left origin**; metadata scrub on by default |
| `PdfFormXObject` stamp / `PdfCanvas.AddXObject` | `PdfManipulator.OverlayAsync(pdf, overlayPdf, PdfOverlayOptions)` | Stamps overlay's first page; target pages, offset, scale |
| `PdfSigner(reader, stream, StampingProperties)` | `PdfSigner.SignAsync(byte[], PdfSignatureOptions)` | Always incremental update (append mode is the only mode) |
| `StampingProperties.UseAppendMode()` | Built in | Sequential multi-signing keeps earlier signatures valid |
| `signer.SetFieldName/Reason/Location/Contact` | `PdfSignatureOptions.FieldName/Reason/Location/ContactInfo` | Taken field names are auto-suffixed |
| `PdfSignatureAppearance.SetPageRect/SetPageNumber` | `PdfSignatureOptions.Appearance` (`PdfSignatureAppearance`) | **Top-left origin**, points; `PageIndex` is **0-based** (iText: bottom-left, 1-based) |
| `SetLayer2Text` / `SetImage` | `Appearance.TextLines` (`PdfSignatureTextLine`) / `Appearance.ImageBytes` | Full Unicode (Vietnamese) via embedded subset font |
| `PrivateKeySignature` + Bouncy Castle chain | `PdfSignatureOptions.CertificatePfxBytes` + `CertificatePassword` | RSA/ECDSA PFX incl. chain; no Bouncy Castle |
| `IExternalSignature` (iText) | `IExternalSignature` (Muonroi) / two-phase `PrepareExternalSignatureAsync` + `CompleteExternalSignatureAsync` | HSM/cloud CA; digest exposed for remote signing |
| `CryptoStandard.CADES` / `CMS` | `PdfSignatureOptions.UseCadesDetached` (default `true`) | `ETSI.CAdES.detached` (PAdES-B) vs `adbe.pkcs7.detached` |
| `ITSAPClient` (`TsaClientBouncyCastle`) | `PdfSignatureOptions.Timestamp` (`PdfTimestampOptions { TsaUrl }`) | RFC 3161 → PAdES-T; custom sync/async providers supported |
| OCSP/CRL clients + `LtvVerifier` data | `LtvValidationData` (`PdfLtvValidationData`) or `FetchRevocationOnline = true` | PAdES-LT `/DSS`; online OCSP/CRL/AIA fetch is opt-in, capped |
| `PdfSigner.SignDetached(..., estimatedSize)` | `ContentsPlaceholderBytes` (optional) | Auto-sized from the CMS estimate by default; explicit value honored exactly |
| Certification (`DocMDP`) / field locks | `CertificationLevel` (`PdfCertificationLevel`), `FieldLockAction` + `LockedFieldNames` | Certification only on the first signature |
| `SignatureUtil` / `PdfPKCS7.Verify` | `PdfSigner.Verify(bytes)` → `PdfSignatureVerificationResult` | Per-signature validity, digest, coverage, chain status |
| AGPLv3 or commercial license | Apache-2.0 | Core engine, signing and manipulation included |

## Signing: before / after

```csharp
// ── Before: iText ──────────────────────────────────────────────────────────
using var reader = new PdfReader(inputPath);
using var output = new FileStream(outputPath, FileMode.Create);
var signer = new PdfSigner(reader, output, new StampingProperties().UseAppendMode());
signer.SetFieldName("Signature1");
signer.SetReason("Ký hóa đơn điện tử");
signer.SetLocation("TP. Hồ Chí Minh, VN");
signer.GetSignatureAppearance()
      .SetPageRect(new iText.Kernel.Geom.Rectangle(340, 100, 230, 64)) // bottom-left origin
      .SetPageNumber(1);                                               // 1-based
var pks = new PrivateKeySignature(privateKey, DigestAlgorithms.SHA256);
signer.SignDetached(pks, chain, null, null, tsaClient, 0, PdfSigner.CryptoStandard.CADES);
```

```csharp
// ── After: Muonroi.Pdf ─────────────────────────────────────────────────────
var signOptions = new PdfSignatureOptions
{
    CertificatePfxBytes = pfxBytes,          // CA-issued PFX (RSA or ECDSA, chain included)
    CertificatePassword = pfxPassword,
    FieldName = "Signature1",
    Reason = "Ký hóa đơn điện tử",
    Location = "TP. Hồ Chí Minh, VN",
    // Vietnamese CA-style stamp: red text, green tick, no card border.
    // Coordinates: points, TOP-left origin; PageIndex is 0-based.
    Appearance = PdfSignatureAppearance.Vietnamese(pageIndex: 0, x: 340, y: 700, width: 230, height: 64)
};
byte[] signed = await PdfSigner.SignAsync(pdfBytes, signOptions, ct);
```

Notes:

- **Vietnamese appearance.** `PdfSignatureAppearance.Vietnamese(...)` mirrors
  common VN CA stamps ("Ký bởi: … / Ngày ký: …", red text, green tick). For full
  control use `Appearance.TextLines` with per-line `Text`, `FontSize`, `Color`,
  `Bold`, `Alignment` — text is rendered with an embedded subset TrueType font,
  so diacritics survive (iText's layer-2 text with a standard font often did
  not). `ImageBytes` (PNG/JPEG), custom `FontBytes`, colors and tick options
  are on the same record.
- **Sign during render.** If you generate the PDF yourself, skip the second
  pass: `options with { Signature = signOptions }` on `PdfRenderOptions`.
- **Sequential signing** is just calling `SignAsync` again on the result with a
  new `FieldName`; each call appends an incremental revision.
- **PAdES levels.** Default is PAdES-B (`ETSI.CAdES.detached`, SHA-256;
  `HashAlgorithm`/`RsaPadding` configurable, RSA-PSS supported). Add
  `Timestamp = new PdfTimestampOptions { TsaUrl = "https://…" }` for PAdES-T,
  `LtvValidationData` or `FetchRevocationOnline = true` for PAdES-LT, and
  `PdfSigner.AddDocTimeStampAsync` for the LTA archival timestamp.
- **HSM / cloud CA (VN remote signing).** Implement `IExternalSignature`
  (certificate chain DER + sign the CMS signed attributes) for one-shot
  signing, or use the two-phase flow when the CA signs a pre-computed digest:

  ```csharp
  PdfPreparedSignature prepared = await PdfSigner.PrepareExternalSignatureAsync(
      pdfBytes, new PdfSignatureOptions { ExternalCertificateChainDer = chainDer }, ct);
  byte[] signatureValue = await signDigest(prepared.DigestToSign, ct); // your cloud-CA call
  byte[] signed = await PdfSigner.CompleteExternalSignatureAsync(prepared, signatureValue, timestamp: null, ct);
  ```

  `PdfPreparedSignature` is self-contained (placeholder PDF + digest + chain),
  so it can be persisted between phases — the usual OTP-confirmation flow.
  If your provider returns a complete CMS instead of a raw signature value,
  use `CompleteExternalSignatureWithCmsAsync`.
- **Verify** without iText's `SignatureUtil` ceremony:

  ```csharp
  PdfSignatureVerificationResult result = PdfSigner.Verify(signed);
  foreach (PdfSignatureInfo sig in result.Signatures)
      Console.WriteLine($"{sig.FieldName}: valid={sig.SignatureValid}, " +
                        $"digest={sig.DocumentDigestValid}, coversWhole={sig.CoversWholeDocument}, chain={sig.ChainStatus}");
  ```

  Chain status is offline trust evaluation (`Trusted`/`UntrustedRoot`/…) —
  it does not check revocation; that is what the embedded DSS data is for.

## Existing PDFs: merge / split / extract / redact / stamp

```csharp
PdfDocumentInfo info = PdfManipulator.Inspect(bytes);              // pages, sizes, encrypted?, metadata
byte[] merged   = await PdfManipulator.MergeAsync(new[] { a, b }); // outlines/forms/links preserved
IReadOnlyList<byte[]> parts = await PdfManipulator.SplitAsync(
    merged, new[] { PdfPageRange.Single(1), new PdfPageRange(2, 2) }); // 1-based inclusive
byte[] first    = await PdfManipulator.ExtractPagesAsync(merged, new[] { 0 }); // 0-based
IReadOnlyList<string> texts = await PdfManipulator.ExtractTextAsync(bytes);    // per page

// Password-protected input: decrypted on open, output unencrypted.
byte[] opened = await PdfManipulator.ExtractPagesAsync(
    encrypted, new[] { 0 }, new PdfOpenOptions { Password = sampleUserPassword // generated at runtime in the sample });

byte[] redacted = await PdfManipulator.RedactAsync(bytes,
    new[] { new PdfRedactionRegion(0, new PdfRect(40, 40, 220, 30)) },  // points, top-left origin
    new PdfRedactOptions { ScrubMetadata = true });
byte[] stamped  = await PdfManipulator.OverlayAsync(bytes, stampPdf,
    new PdfOverlayOptions { TargetPageIndexes = new[] { 0 }, Scale = 0.5 });
```

Encryption on output is a render-time option (`PdfRenderOptions.Encryption`
with `PdfEncryptionAlgorithm.Aes128/Aes256` and `PdfPermissions` flags —
the equivalent of `WriterProperties.SetStandardEncryption`); manipulation
output is always written unencrypted, so re-encrypt by rendering, or treat
manipulated output as the working copy it is.

## Gotchas

- **Coordinate flips.** iText rectangles are bottom-left origin; Muonroi.Pdf
  appearance/redaction/overlay coordinates are **top-left origin** in points.
  Convert with `y_muonroi = pageHeightPt − y_itext − height`. Signature
  `PageIndex` is 0-based (iText `SetPageNumber` is 1-based). Getting this
  wrong puts the stamp in the wrong corner — check visually.
- **No low-level object model.** No `PdfDictionary`/`PdfStream` surgery, no
  editing annotations or form fields of arbitrary existing PDFs, no
  `PdfCanvas`. If a workflow depends on that, keep iText (and its license) for
  that workflow only, or re-express it as render + manipulate + sign.
- **Layout API templates must become HTML.** `Document`/`Paragraph`/`Table`
  code has no direct equivalent; the upside is templates become diffable HTML
  shared with your web UI.
- **CSS subset is enforced.** Unsupported CSS throws instead of degrading
  silently — budget time to run every template through the
  [CSS support matrix](css-support.md) and fix violations; enable
  `AllowModernLayout` for flex/grid.
- **Fonts are always embedded/subset.** File sizes differ from iText
  standard-14 output (usually smaller than full embedding, larger than
  non-embedded). Register brand fonts explicitly; add Noto CJK/Arabic/emoji
  fallback packages if your content needs them.
- **Async + bytes.** APIs are `Task<byte[]>` / stream-based rather than
  reader/writer object graphs. Large files are held in memory as `byte[]` for
  manipulation/signing (limits in `PdfManipulationLimits`, default 100 MB) —
  iText's streaming `PdfWriter` with smart mode has no equivalent there.
- **License cleanup.** Removing the packages is not enough for AGPL hygiene:
  also drop `itext7.bouncy-castle-adapter`, any `LicenseKey` loading code, and
  iText-generated template assets you no longer use. Muonroi.Pdf needs no
  license key for the Apache-2.0 core.

## Migration checklist

- [ ] Inventory iText usage: pdfHTML only, signing, manipulation, or low-level `PdfCanvas`/object model (the last one may block migration)
- [ ] Remove `itext7`, `itext7.pdfhtml`, `itext7.bouncy-castle-adapter` and license-key code; `dotnet add package Muonroi.Pdf`
- [ ] Register `services.AddPdf()`; replace `HtmlConverter` calls with `IMPdfService.RenderAsync`/`RenderToBytesAsync`
- [ ] Replace `ConverterProperties` base-URI/font-provider setup with `data:` URIs or an `IResourceResolver`, and explicit font registration (+ Noto fallback packages)
- [ ] Check templates against the [CSS support matrix](css-support.md); enable `AllowModernLayout` for flex/grid; convert layout-API documents to HTML
- [ ] Move page-event headers/footers/watermarks to `PdfHeaderFooter` / `Watermark` options with CSS counters
- [ ] Translate encryption, PDF/A, attachments/Factur-X to `PdfRenderOptions` (`Encryption`, `Conformance`, `Attachments`, `FacturX`)
- [ ] Replace `PdfMerger`/`CopyPagesTo`/extraction/redaction/stamping with `PdfManipulator`; fix 0-based vs 1-based page indexes and top-left coordinates
- [ ] Replace `PdfSigner` + Bouncy Castle with `PdfSigner.SignAsync` + PFX (or `IExternalSignature` for HSM/cloud CA); flip appearance Y coordinates; use the Vietnamese preset or `TextLines`
- [ ] Re-verify signed output in Adobe/Foxit and with `PdfSigner.Verify`; confirm PAdES level (B/T/LT/LTA) matches your compliance requirement
- [ ] Visually diff representative documents (pagination will differ from pdfHTML) and load-test — rendering is concurrent-safe, no license server in the path
