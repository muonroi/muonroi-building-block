# Migrating from DinkToPdf (wkhtmltopdf) to Muonroi.Pdf

DinkToPdf wraps the native `libwkhtmltox` (an old, patched WebKit). That gives you a
browser engine, but also a native binary to ship per OS/architecture, a converter that
must be serialized (`SynchronizedConverter`) because wkhtmltopdf is not thread-safe,
and output that depends on fonts installed on the machine.

Muonroi.Pdf is a pure-managed HTML/CSS → PDF engine for .NET 8+: no native binary,
no third-party dependencies, singleton-safe and async, with fonts embedded/subset
from bundled or explicitly registered font files — so the same HTML produces the
same PDF in a slim Linux container, on Windows, and under NativeAOT.

> All Muonroi.Pdf snippets below are compile-verified against the public API on
> `develop` (`ab60eb52`) in [`samples/MigrationSamples`](samples/MigrationSamples/Program.cs).
> A few options (`Zoom`, `ShrinkToFit`, header/footer `SpacingMm`) are newer than the
> 1.0.1 NuGet release — use a current `Muonroi.Pdf` package.

## Install and register

```bash
dotnet remove package DinkToPdf
dotnet add package Muonroi.Pdf
# delete the libwkhtmltox native binaries from your repo / Docker image
```

```csharp
// Before
using DinkToPdf;
using DinkToPdf.Contracts;
services.AddSingleton<IConverter, SynchronizedConverter>();

// After
using Muonroi.Pdf.Extensions;   // AddPdf
services.AddPdf();              // or AddPdf(builder.Configuration) to bind "PdfConfigs"
```

`IMPdfService` is registered as a singleton and is safe to call concurrently —
there is no equivalent of the `SynchronizedConverter` lock, and no per-call
`PdfTools` native handle to manage.

## Before / after

```csharp
// ── Before: DinkToPdf ──────────────────────────────────────────────────────
var doc = new HtmlToPdfDocument
{
    GlobalSettings = new GlobalSettings
    {
        ColorMode = ColorMode.Color,
        Orientation = Orientation.Portrait,
        PaperSize = PaperKind.A4,
        Margins = new MarginSettings { Top = 15, Bottom = 15, Left = 15, Right = 15 },
        DocumentTitle = "Hóa đơn INV-2026-001"
    },
    Objects =
    {
        new ObjectSettings
        {
            PagesCount = true,
            HtmlContent = html,
            WebSettings = { DefaultEncoding = "utf-8", EnableIntelligentShrinking = true },
            HeaderSettings = { Center = "Công ty ABC", Line = true, Spacing = 4 },
            FooterSettings = { Left = "INV-2026-001", Right = "Trang [page] / [topage]" }
        }
    }
};
byte[] pdf = converter.Convert(doc);   // synchronous, serialized, byte[] only
```

```csharp
// ── After: Muonroi.Pdf ─────────────────────────────────────────────────────
using Muonroi.Pdf.Abstractions;   // IMPdfService, PdfRenderOptions, ...

var options = new PdfRenderOptions
{
    PageSize = PdfPageSize.A4,
    Orientation = PdfOrientation.Portrait,
    Margins = new PdfMargins(15, 15, 15, 15),   // mm, (Top, Right, Bottom, Left)
    Zoom = 0.8f,                                // reproduce wkhtmltopdf scaling (see below)
    ShrinkToFit = true,                         // EnableIntelligentShrinking
    Header = new PdfHeaderFooter(CenterHtml: "<span>Công ty ABC</span>", HeightMm: 10, ShowLine: true)
    {
        SpacingMm = 4
    },
    Footer = new PdfHeaderFooter(
        LeftHtml: "<span>INV-2026-001</span>",
        RightHtml: "<span>Trang <span class='p'></span></span>" +
                   "<style>.p::after{content:counter(page) ' / ' counter(pages);}</style>",
        HeightMm: 10),
    Metadata = new PdfDocumentMetadata { Title = "Hóa đơn INV-2026-001", Language = "vi-VN" }
};

(byte[] bytes, PdfRenderResult metadata) = await pdfService.RenderToBytesAsync(html, options);
```

Prefer the stream overload in production paths — it avoids buffering the whole
document, which DinkToPdf cannot do:

```csharp
await using FileStream fs = File.Create("invoice.pdf");
PdfRenderResult meta = await pdfService.RenderAsync(html, fs, options, ct);
// meta.PageCount / ByteCount / Elapsed / Diagnostics (policy + missing-glyph warnings)
```

Multiple `ObjectSettings` (each starting on a new page) map to
`RenderMultiPageAsync(IReadOnlyList<string> htmlPages, Stream, PdfRenderOptions)`.

## Mapping table

| DinkToPdf / wkhtmltopdf | Muonroi.Pdf | Notes |
|---|---|---|
| `SynchronizedConverter` / `IConverter` singleton | `services.AddPdf()` + inject `IMPdfService` | Concurrent calls are safe; no native lock |
| `HtmlToPdfDocument` | HTML string + `PdfRenderOptions` | Options are per-call, not a document object |
| `GlobalSettings.PaperSize` (`PaperKind.A4`…) | `PdfRenderOptions.PageSize` (`PdfPageSize.A4/A5/A3/Letter/Legal`) | Custom sizes (e.g. `PaperKind` custom mm) are not supported |
| `GlobalSettings.Orientation` | `PdfRenderOptions.Orientation` (`PdfOrientation.Portrait/Landscape`) | |
| `GlobalSettings.Margins` (`MarginSettings`, mm) | `PdfRenderOptions.Margins` (`PdfMargins(top,right,bottom,left)`, mm) | Default 10 mm uniform; clamped to 0–100 mm |
| `GlobalSettings.DocumentTitle` | `PdfRenderOptions.Metadata.Title` | Also `Author`, `Subject`, `Keywords`, `Creator`, `Language` (written to `/Info` + XMP) |
| `GlobalSettings.Out` (file path) | `RenderAsync(html, stream, options)` | Caller owns the stream; no temp files |
| `GlobalSettings.DPI` / `--dpi` | — | Vector output; use `Zoom` for scale (below) |
| `GlobalSettings.ColorMode.Grayscale` | — | No grayscale mode; adjust CSS colors |
| `ObjectSettings.HtmlContent` | `html` argument | UTF-8 string; see encoding note |
| `ObjectSettings.Page` (URL / file path) | Fetch the HTML yourself, pass the string | The engine never fetches URLs for the document itself |
| Multiple `ObjectSettings` | `RenderMultiPageAsync(...)` | Each fragment starts on a new page; one shared `PdfRenderOptions` |
| `ObjectSettings.PagesCount` | Always on | `counter(pages)` works without opting in |
| `WebSettings.DefaultEncoding` | `PdfRenderOptions.DefaultEncoding` (default `"utf-8"`) | Input is a .NET string, already decoded |
| `WebSettings.EnableIntelligentShrinking` | `PdfRenderOptions.ShrinkToFit` (+ `MinZoom`, default `0.5`) | Same semantics: re-layout wider, paint smaller |
| `--zoom` / `WebSettings.ZoomFactor` | `PdfRenderOptions.Zoom` | See "Matching wkhtmltopdf scale" |
| `WebSettings.UserStyleSheet` (file path) | `PdfRenderOptions.UserStyleSheet` (inline CSS string) | Cascade follows the CSS spec (author origin); wkhtmltopdf forced it last regardless of specificity |
| `WebSettings.LoadImages = false` | — | Images are always resolved through the resource resolver (below) |
| `WebSettings.PrintMediaType` | — | Print CSS is the only medium; `@media print` rules apply |
| `WebSettings.Background` | Always painted | Use CSS if you don't want backgrounds |
| `WebSettings.MinimumFontSize` | — | Enforce in your CSS |
| `HeaderSettings.Left/Center/Right` (plain text + tokens) | `PdfHeaderFooter(LeftHtml, CenterHtml, RightHtml)` (HTML fragments) | Tokens `[page]`, `[topage]`, `[date]` are **not** supported — use CSS counters |
| `HeaderSettings.Line` | `PdfHeaderFooter.ShowLine` | |
| `HeaderSettings.Spacing` | `PdfHeaderFooter.SpacingMm` | Gap between band and body, in mm |
| `HeaderSettings.FontName/FontSize` | Inline CSS in the fragment (`style="font:…"`) | Fragments are HTML, styled like the body |
| `FooterSettings.*` | `PdfRenderOptions.Footer` (same `PdfHeaderFooter` type) | `HeightMm` (default 12) reserves the margin band |
| `--header-html` / `--footer-html` files | `PdfHeaderFooter.FullWidthHtml` | One fragment across the printable width, mutually exclusive with the three columns |
| `converter.Convert(doc)` → `byte[]` | `RenderToBytesAsync` → `(byte[], PdfRenderResult)` | Or stream with `RenderAsync` |
| `--enable-local-file-access`, `--allow` | `IResourceResolver` / policy `AllowedSchemes`, `AllowedFileRoots` | Bytes-only contract; `file://` is refused by default |

## Gotchas

### No JavaScript — at all
wkhtmltopdf runs a (very old) JavaScript engine; templates that build tables,
charts or barcodes with JS, or that wait on `--javascript-delay` / `window.status`,
will render empty. Muonroi.Pdf never executes script. Move that work server-side:
render the final HTML (including inline SVG or a server-generated chart image)
before calling `RenderAsync`. For barcodes/QR there is a native element —
`<mr-barcode type="qr|code128|ean13|upca|code39" value="…">` — no JS library needed.

### CSS is a governed subset, not WebKit
This is the biggest migration cost. Muonroi.Pdf implements a print-oriented CSS
subset and **fails loud** (typed `PdfPolicyException` with rule ids) on features
outside it, instead of silently mis-rendering like an old WebKit. Check your
templates against the [CSS support matrix](css-support.md) first.
Practical notes:

- The default policy registered by `AddPdf()` is `LegacyPrintPolicy`
  (`legacy-print-v1`): block/table/float/absolute layout, gradients and transforms
  are in; `display:flex`/`grid` are rejected unless you opt in to the real
  flexbox/grid engines:
  ```csharp
  services.AddPdf(cfg => cfg.Policy.AllowModernLayout = true);
  ```
  (Or `PdfConfigs:Policy:AllowModernLayout` in configuration.) During migration,
  `cfg.Policy.SoftDegradeUnknownDisplay = true` downgrades flex/grid to block
  layout with a warning instead of an error — a useful stepping stone, not a
  permanent setting.
- Modern CSS that wkhtmltopdf never supported either (custom properties
  `var()`, `calc()`) is supported here, so some templates get *better*, not worse.
- Page breaks: use `page-break-before/after/inside: avoid` and repeating
  `<thead>` rows as you did for wkhtmltopdf; verify long tables visually —
  pagination will not be pixel-identical to WebKit.

### Matching wkhtmltopdf scale (`Zoom = 0.8`)
wkhtmltopdf paints the page stream at a 0.8 scale, so 1 CSS px ≈ 0.6 pt.
Muonroi.Pdf defaults to the CSS-standard 1 px = 0.75 pt, which makes migrated
templates look ~25% larger and reflow. Set `Zoom = 0.8f` to reproduce the
DinkToPdf look, then decide per template whether to keep it or fix the CSS
to true print sizes and drop back to `Zoom = 1`.

### Headers/footers: HTML + CSS counters, no tokens
`[page]`, `[topage]`, `[date]`, `[title]` tokens do not exist. Headers/footers
are HTML fragments in a margin band (`HeightMm`, default 12 mm); page numbers
come from CSS counters — `counter(page)` / `counter(pages)` are the only
supported counters. Dates and titles are just values you interpolate into the
fragment string. If your header HTML is taller than `HeightMm`, increase it —
the band does not auto-grow the way wkhtmltopdf's separate header document did.

### Fonts: explicit, embedded, deterministic
wkhtmltopdf uses whatever fonts the OS has (the classic "works on my Windows,
tofu in the Linux container" bug). Muonroi.Pdf embeds subset fonts and never
reads OS font directories implicitly:

- Bundled Liberation fonts cover Arial/Times New Roman/Courier New metrics,
  including Vietnamese diacritics, out of the box.
- Register your own TTF/OTF via configuration
  (`PdfConfigs:FontResolver:Fonts` — `Family`, `Path`, `Weight`, `Style`) or
  `services.AddPdf(cfg => cfg.FontResolver.Fonts.Add(new PdfFontEntry { … }))`.
- CJK / Arabic / emoji fallback are separate packages:
  `Muonroi.Pdf.Fonts.NotoCjk` (`AddNotoCjkFonts()`),
  `Muonroi.Pdf.Fonts.NotoArabic` (`AddNotoArabicFonts()`),
  `Muonroi.Pdf.Fonts.NotoEmoji` (`AddNotoEmojiFonts()`). Only glyphs actually
  used are subset and embedded.
- Missing glyphs surface as `font.missing-glyph` warnings in
  `PdfRenderResult.Diagnostics`; set `ThrowOnMissingGlyphs = true` in CI to
  catch tofu before production. `@font-face` with remote URLs is not fetched —
  register the font file instead.

### Images and external resources are opt-in
`<img src="https://…">` and `file://` paths are refused by the default
`IResourceResolver`. Inline images as `data:` URIs (what most DinkToPdf
templates already do for logos/signatures), or register a custom
`IResourceResolver` that maps your URIs to bytes under your own allow-list.
This replaces `--enable-local-file-access`, and it is deliberately harder to
shoot yourself in the foot with (no `url(file:///etc/passwd)` escapes).

### Things DinkToPdf never had (now available in the same call)
Digital signing (PAdES/PKCS#7, Vietnamese appearance preset), AES-128/256
encryption, PDF/A-2b/3b/3u/4, PDF/UA tagged output, Factur-X/ZUGFeRD
embedding, AcroForm fields, watermarks, and existing-PDF manipulation
(merge/split/redact/overlay via `PdfManipulator`) — see
[migrate-from-itext.md](migrate-from-itext.md) for those APIs. If you currently
chain DinkToPdf → iText for signing, that second dependency can go too.

### License
DinkToPdf itself is MIT, but it is a wrapper: the native wkhtmltopdf binary it
ships is LGPLv3, with the relinking/source obligations that come with
distributing it. Muonroi.Pdf is Apache-2.0, pure-managed, with no native
component — nothing to relink, no per-platform binary in your deployment.

## Migration checklist

- [ ] Remove `DinkToPdf` package and all `libwkhtmltox` binaries from repo/Dockerfile; `dotnet add package Muonroi.Pdf`
- [ ] Replace `IConverter` injection with `IMPdfService`; make call sites `async`
- [ ] Translate each `GlobalSettings`/`ObjectSettings` to `PdfRenderOptions` (table above); merge multi-object docs into `RenderMultiPageAsync`
- [ ] Grep templates for `<script>` — pre-render JS-built content server-side; swap JS barcodes for `<mr-barcode>`
- [ ] Check templates against the [CSS support matrix](css-support.md); enable `AllowModernLayout` if you use flex/grid (or soft-degrade temporarily and log warnings)
- [ ] Start with `Zoom = 0.8f` + `ShrinkToFit` matching your old settings; visually diff a representative invoice/report, then tune
- [ ] Rewrite header/footer tokens (`[page]`…) as HTML fragments with `counter(page)`/`counter(pages)`; set `HeightMm`/`SpacingMm`
- [ ] Inline images as `data:` URIs or register an `IResourceResolver`; remove local-file-access assumptions
- [ ] Register brand fonts explicitly; add CJK/Arabic/emoji fallback packages if needed; enable `ThrowOnMissingGlyphs` in tests
- [ ] Prefer `RenderAsync` (stream) over `RenderToBytesAsync` on hot paths; log `PdfRenderResult.Diagnostics`
- [ ] Load-test concurrency: no serialized converter anymore — but set `PdfConfigs:Limits` (HTML size, pages, render duration) for untrusted input
