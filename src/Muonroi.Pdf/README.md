# Muonroi.Pdf

> HTML/CSS to PDF layout engine: box-tree construction, pagination, and rendering coordination.

[![NuGet](https://img.shields.io/nuget/v/Muonroi.Pdf.svg)](https://www.nuget.org/packages/Muonroi.Pdf/)
[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Overview

The `Muonroi.Pdf` package is the core layout and rendering engine for converting HTML/CSS into portable PDF documents. Built entirely in managed C# without reliance on native browser binaries (like Puppeteer or wkhtmltopdf), it offers high-performance, deterministic PDF generation ideal for server-side environments.

The library implements a full CSS box-tree layout model via `MPdfService`, handling complex scenarios such as tables, floating elements, multi-page pagination, running headers/footers, and true inline text formatting. With recent additions, it also fully supports modern CSS layout paradigms like Flexbox and CSS Grid natively, enabled via an opt-in policy flag.

## Features

- **Zero Third-Party Dependencies**: 100% pure-managed C# with an owned HTML5/CSS3 parser, owned TrueType font metrics & subsetter, owned PDF 1.7 writer, and full NativeAOT compatibility — zero browser binaries, zero native libraries, zero third-party NuGet packages.
- **Standalone & Ecosystem-Agnostic**: Runs anywhere with zero Muonroi core dependencies — either via direct factory (`MPdf.RenderToBytesAsync(...)`) without DI or via standard `services.AddPdf(...)`. For Muonroi multi-tenant + telemetry integration, install the optional bridge package `Muonroi.Pdf.Extensions.Muonroi` (`services.AddMuonroiPdf(config)`).
- **Managed Layout Engine**: Implements the CSS box model natively in C#. Parses HTML/CSS and builds a layout tree composed of block, inline, table, and inline `<svg>` boxes.
- **Modern Layouts (Flexbox & Grid)**: True CSS Flexbox and CSS Grid layout algorithms (opt-in). Supports flex directions, wrapping, grid tracks, repeating tracks, and fractional (`fr`) units.
- **Pagination & Multi-Page Tables**: Intelligent pagination with `page-break-before`, `page-break-after`, `page-break-inside`, and automatic `<thead>` repetition across continuation pages.
- **Advanced Text Layout**: Real TrueType metrics & glyph subsetting (`Identity-H` CID Type0 fonts), full Unicode/Vietnamese diacritic rendering, line breaking, alignment, and justification.
- **Running Headers/Footers**: Dynamic headers and footers with programmatic page numbering (`counter(page)` / `counter(pages)`).
- **Graphics, Alpha, Shadows & Inline SVG**: Rounded corners (`border-radius`), CSS `box-shadow`, `z-index` stacking, CSS `opacity` and `rgba(...)` alpha (`/ExtGState`), linear/radial gradients, JPEG + real transparent PNG (`/SMask`), and native inline `<svg>` vector rendering.
- **Typography, BiDi & Lean AOT Footprint**: Pure-managed TrueType metrics + `kern` table parsing, UAX #9 BiDi RTL visual reordering + Arabic contextual shaping, and optional font splitting (`-p:PdfEmbedBundledFonts=false` shrinks `Muonroi.Pdf.dll` by ~3.6 MB; opt back in via `Muonroi.Pdf.Fonts.Liberation` / `AddLiberationFonts()`).
- **Streaming & Object Stream Compression**: Choose `PdfWriterMode.Buffered` (default), `PdfWriterMode.Streaming` (direct incremental stream flush for large documents), or `PdfWriterMode.CompressedObjectStreams` (PDF 1.5 `/ObjStm` + binary `/XRef` streams).
- **Security, Compliance, Accessibility & Digital Signatures**: Pure-BCL ISO 32000-1 AES-128-CBC (V=4 R=4) & ISO 32000-2 AES-256-CBC (V=5 R=6) encryption, ISO 19005 PDF/A-2b/-3b/-3u and PDF/A-4/-4e/-4f (PDF 2.0) archival conformance (XMP + ICC v2.1 sRGB OutputIntent), ISO 14289 PDF/UA-1 and PDF/UA-2 Tagged PDF (`UaConformance` / legacy `EnableTaggedPdf = true`: `/StructTreeRoot`, `/ParentTree`, `/MarkInfo`, `BDC`/`EMC`, artifact-marked decoration, `pdfuaid:part=1|2`), basic ISO 15930-7 PDF/X-4 print envelope, and a structural `PdfValidator`, and PAdES-B/T/LT (`ETSI.CAdES.detached` + RFC 3161 TSA timestamping + `/DSS` LTV store + visible `/AP` signature stamp) & PKCS#7 RSA/ECDSA signatures.

## Page limits for large documents

Set `PdfConfigs:Limits:MaxPages` in the host that calls `services.AddPdf(configuration)`. The default is 1,000. Any positive Int32 can be configured. Each render checks the actual physical page count after layout, including a pass for page counters. A merged render counts the pages of all fragments together. Exceeding the budget raises `PdfInputLimitException` with rule `PAGE-MAX-PAGES` before the writer starts. The limit is independent of the number of PDFs in a batch.

For a simple document, changing `MaxPages` alone is sufficient. The equivalent direct factory call is `MPdf.Create(c => c.Limits.MaxPages = 10000)`. The setting does not reserve memory or guarantee that every document will fit.

For a trusted worker processing the [10,000-page test form](../../benchmarks/Muonroi.Pdf.Benchmarks/QUALIFICATION.md), use this application configuration.

```json
{
  "PdfConfigs": {
    "Limits": {
      "MaxPages": 10000,
      "MaxElementCount": 200000,
      "MaxHtmlBytes": 8388608,
      "MaxRenderDurationMs": 120000
    },
    "Policy": {
      "UseConfiguredDocumentLimits": true
    }
  }
}
```

By default, the built-in print policy retains its separate 50,000-element and 2 MiB limits. With the opt-in, the parser and `LegacyPrintPolicy` use the configured element and byte budgets per HTML input. The service checks UTF-8 bytes and the parser also checks two bytes per UTF-16 code unit. DOM depth and CSS checks remain in effect. Custom policies can impose their own limits. Keep the opt-in off for untrusted templates and measure peak memory before increasing concurrency. The layout step can allocate memory before the page-count check runs.

## Installation

```bash
dotnet add package Muonroi.Pdf
```

## Quick Start

### Zero-DI Direct Usage (`MPdf`)

For CLI tools, serverless functions, background workers, or NativeAOT binaries without a DI container:

```csharp
using Muonroi.Pdf;
using Muonroi.Pdf.Abstractions;

(byte[] pdfBytes, PdfRenderResult result) = await MPdf.RenderToBytesAsync(
    "<html><body><h1>Hello PDF</h1><p>Zero third-party dependencies.</p></body></html>",
    new PdfRenderOptions
    {
        PageSize = PdfPageSize.A4,
        Margins = PdfMargins.Uniform(15),
        Conformance = PdfAConformance.PdfA2b,
        Metadata = new PdfDocumentMetadata { Title = "Invoice #1001", Author = "Acme Corp" }
    });
await File.WriteAllBytesAsync("invoice.pdf", pdfBytes);
Console.WriteLine($"Rendered {result.PageCount} page(s), {result.ByteCount} bytes");
```

### Standard .NET DI Usage

The following example demonstrates how to set up the engine with `Microsoft.Extensions.DependencyInjection`, enable modern layouts, and generate a PDF with CSS Grid and Flexbox.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Extensions;

// 1. Setup DI container and configuration
HostApplicationBuilder builder = Host.CreateApplicationBuilder();

// Enable modern layouts (Flexbox/Grid) via configuration
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["PdfConfigs:Policy:AllowModernLayout"] = "true"
});

builder.Services.AddPdf(builder.Configuration);
using IHost host = builder.Build();

// 2. Retrieve the PDF service
IMPdfService pdfService = host.Services.GetRequiredService<IMPdfService>();

// 3. Define HTML content with modern layout
string html = """
<!DOCTYPE html>
<html><head><style>
    body { font-family: Arial, sans-serif; padding: 16px; }
    .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 10px; }
    .card { display: flex; flex-direction: column; border: 1px solid #ccc; padding: 12px; }
    .card h3 { color: #0c6b6b; margin-top: 0; }
</style></head>
<body>
    <h1>Business Dashboard</h1>
    <div class="grid">
        <div class="card">
            <h3>Revenue</h3>
            <p>$2.64M</p>
        </div>
        <div class="card">
            <h3>Growth</h3>
            <p>12.4%</p>
        </div>
    </div>
</body></html>
""";

// 4. Render to a stream
string outPath = Path.Combine(AppContext.BaseDirectory, "dashboard.pdf");
using FileStream outputStream = File.Create(outPath);

PdfRenderOptions options = new PdfRenderOptions
{
    PageSize = PdfPageSize.A4,
    Margins = PdfMargins.Uniform(15)
};

PdfRenderResult result = await pdfService.RenderAsync(html, outputStream, options);
Console.WriteLine($"Generated PDF: {result.PageCount} pages, {result.ByteCount} bytes");
```

## Configuration

Configuration is managed via `PdfConfigs` bound to the `PdfConfigs` configuration section.

Key settings under `PdfConfigs:Policy`:
- `AllowModernLayout` (bool, default `false`): Enables parsing and rendering of `display: flex` and `display: grid`. When `false`, these properties fall back to block or are stripped by the policy gate.

## API Reference

### `IMPdfService`
The primary facade for rendering documents. Implemented by `MPdfService`.
- `Task<PdfRenderResult> RenderAsync(string html, Stream output, PdfRenderOptions options, CancellationToken ct)`: Renders a single HTML document to the output stream.

### `PdfRenderOptions`
Defines layout boundaries and enterprise output options.
- `PageSize`: Standard sizes (`A4`, `Letter`, `Legal`).
- `Orientation`: `Portrait` or `Landscape`.
- `Margins`: Defines top, right, bottom, and left margins.
- `Zoom`: Uniform content scale (default `1`, range `(0, 10]`). Layout runs on a virtual page of `size / Zoom` and is painted back scaled, so page size and margins stay physical. `0.8` reproduces wkhtmltopdf/DinkToPdf sizing (its page stream applies a 0.8 scale: 1 CSS px ≈ 0.6 pt).
- `ShrinkToFit` / `MinZoom`: Like DinkToPdf `EnableIntelligentShrinking`. A document whose content is wider than the printable width is laid out once more on a wider virtual page and painted at the smaller scale that fits it, never below `MinZoom` (default `0.5`). Each document of `RenderMultiPageAsync` shrinks on its own. Off by default.
- `PdfHeaderFooter.SpacingMm`: Like DinkToPdf `HeaderSettings.Spacing` / `FooterSettings.Spacing`. The header sits in the top margin with its bottom this far above the body (the footer mirrors it below the body); the margin grows only when the band and the gap do not fit. Null keeps the band anchored to the page edge.
- `position: fixed` (LegacyPrintPolicy): printed like wkhtmltopdf. The box leaves the flow, is positioned against the page area (inside the margins) and repeats on every page, e.g. page footers and watermarks. DefaultStrictPolicy still rejects it.
- `Encryption`: Optional `PdfEncryptionOptions` for ISO 32000-1 AES-128 or ISO 32000-2 AES-256 password protection and `PdfPermissions`.
- `Conformance`: Optional archival mode — `PdfA2b`/`PdfA3b`/`PdfA3u` (PDF 1.7) or `PdfA4`/`PdfA4e`/`PdfA4f` (ISO 19005-4:2020, PDF 2.0, XMP `pdfaid:part=4`/`rev=2020`, no `/Info` dictionary; arbitrary attachments only under `PdfA4f`, PDF/A-4 documents only under `PdfA4`/`PdfA4e`). Encryption is rejected for every PDF/A level.
- `EnableTaggedPdf`: Legacy switch emitting ISO 14289-1 PDF/UA-1 structure (`pdfuaid:part=1`). Prefer `UaConformance`.
- `UaConformance`: `PdfUa1` or `PdfUa2` (ISO 14289-2:2024, PDF 2.0, `pdfuaid:part=2`/`rev=2024`, PDF 2.0 standard structure namespace, table header `/Scope`, decoration marked `/Artifact`). PDF/UA-2 requires explicit `Metadata.Language`/`Title`, image `alt` text and table header cells — violations throw typed `PdfFormatException` (`PDFUA2-*`) instead of fabricating values. Combines with PDF/A-4 (`Conformance = PdfA4` + `UaConformance = PdfUa2`) for archival + accessible files.
- `XConformance`: `PdfX4` basic ISO 15930-7 envelope (PDF 1.6, `pdfxid:GTS_PDFXVersion` XMP + Info, `/Trapped /False`, `GTS_PDFX` output intent, TrimBox/BleedBox, no encryption/attachments/signatures/forms; requires a title). Limit: sRGB output intent and DeviceRGB content colours — structural envelope, not a CMYK press workflow.
- `PdfValidator.Validate(bytes, PdfValidationProfile.PdfA4)` (also `PdfA2b/A3b/A3u/A4e/A4f`, `PdfUa1/Ua2`, `PdfX4`): structural in-process conformance gate returning typed issues (`Code`/`Severity`/`Message`); never throws on malformed input. Not a replacement for veraPDF.
- `WriterMode`: `Buffered` (default), `Streaming`, or `CompressedObjectStreams` (`/ObjStm` + `/XRef`).
- `Metadata`: Optional `PdfDocumentMetadata` (`/Info` + XMP).
- `Signature`: Optional `PdfSignatureOptions` for PAdES-B/T/LT or PKCS#7 RSA/ECDSA signing, visible `/AP` stamp, RFC 3161 TSA, and `/DSS` LTV.
- `FormFields`: Optional fillable AcroForm fields (`PdfFormField.Text/CheckBox/Radio/DropDown`) with default values, read-only/required flags and generated appearances; composes with `Signature` in one `/AcroForm`.

### Master-Detail Reports (`PdfReportBuilder<T>`)
Grouped detail rows with subtotals and a grand total, computed in the core model and rendered through the normal pipeline (repeating column header, running page header/footer, group/subtotal rows kept with their neighbours across page breaks):

```csharp
PdfReportDocument report = new PdfReportBuilder<OrderLine>("Báo cáo bán hàng")
    .MasterField("Khách hàng", order.CustomerName)
    .Column("Sản phẩm", x => x.Name)
    .Column("SL", x => x.Quantity, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
    .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
    .GroupBy(x => x.Region)     // call GroupBy repeatedly for nested
    .GroupBy(x => x.Category)   // grouping (outermost → innermost)
    .Culture("vi-VN")
    .Rows(lines)
    .Build();
(byte[] pdf, _) = await MPdf.RenderReportToBytesAsync(report); // or service.RenderReportAsync(...)
```

Each grouping level gets its own header row and subtotal (aggregated over all descendant rows); active group headers repeat under the column header on continuation pages, and header/subtotal chains never orphan at page breaks. The same report HTML exports to Excel/Word — the Excel grand-total `SUM` covers detail rows only, so nested subtotals are never double-counted.

### Fillable Forms (AcroForm)

```csharp
var options = new PdfRenderOptions
{
    FormFields = new[]
    {
        PdfFormField.Text("customer_name", pageIndex: 0, x: 36, y: 120, width: 220, required: true),
        PdfFormField.CheckBox("agree", 0, 36, 160, isChecked: true),
        PdfFormField.Radio("payment", "cash", 0, 36, 190, selectedExportValue: "card"),
        PdfFormField.Radio("payment", "card", 0, 70, 190),
        PdfFormField.DropDown("province", new[] { "Ha Noi", "Da Nang" }, 0, 36, 220, defaultValue: "Da Nang"),
    },
};
```

Fields can also anchor to placeholders in the HTML template instead of absolute coordinates — the widget page/rectangle is computed from where the placeholder lands after layout and pagination, so template edits never misalign the form:

```html
<p>Họ và tên: <span data-mr-field="customer_name" style="display:inline-block;width:240pt;height:20pt"></span></p>
<p>Ghi chú: {{note}}</p>
```

```csharp
PdfFormField.Text("customer_name", 0, 0, 0, required: true)
    .AnchoredTo("customer_name", matchPlaceholderSize: true),
PdfFormField.Text("note", 0, 0, 0, width: 300, multiline: true)
    .AnchoredTo("note"), // {{note}} text token; the token text is hidden
```

A missing placeholder fails the render (`FORM-ANCHOR-NOT-FOUND`) instead of silently misplacing the field. Anchored and absolute fields compose in one render.

### Excel / Word export (`Muonroi.Pdf.Export`)
The same HTML template can also be exported to Excel (.xlsx) or Word (.docx) — pure BCL OpenXML (`ZipArchive` + `XmlWriter`), still zero third-party dependencies. Headings, paragraphs, lists and tables (header/data/total rows, merged cells) are preserved; CSS layout is not reproduced — Office formats reflow natively (automatic wrap and page breaks, repeating table headers). Vietnamese/invariant numbers, percentages and currency amounts become typed Excel cells, and `tfoot` totals become live `SUM` formulas.

```csharp
using Muonroi.Pdf.Export;

(byte[] xlsx, DocumentExportResult meta) = await MDocumentExport.ExportToExcelAsync(html);
(byte[] docx, _) = await MDocumentExport.ExportToWordAsync(html,
    new DocumentExportOptions { Title = "Hóa đơn bán hàng" });
```

With DI, `services.AddPdf(...)` also registers `IDocumentExporter`.

## Ecosystem Combinations

### + Muonroi.Pdf.Extensions.Muonroi -> Muonroi Platform Integration
Optional thin bridge package that wires `ITenantContext` into `IPdfTenantResolver` and registers `PdfTelemetryDescriptor` with `Muonroi.Governance` / `Muonroi.Logging`:
```csharp
builder.Services.AddMuonroiPdf(builder.Configuration);
```

### + Muonroi.Pdf.Governance -> Secured PDF Generation Pipeline
When combined with Governance, the PDF engine can sanitize all user-supplied CSS payloads through `DefaultStrictPolicy` or `LegacyPrintPolicy`, stripping out potentially dangerous expressions or unsupported properties before they reach `MPdfService`, ensuring deterministic layout boundaries.

### + Muonroi.Pdf.DesignSystem.Default -> Pre-built Document Templating
Combines the raw engine power with out-of-the-box styled templates. Instead of hand-writing HTML layouts, you can supply your data model to a Design System template which dynamically generates the HTML payload for `IMPdfService`.

### Full Muonroi PDF Production Stack
```csharp
builder.Services
    .AddMuonroiPdf(config)
    .AddPdfDesignSystem(config);
```

## Samples
- [`Muonroi.Pdf.AotSample`](../../samples/Muonroi.Pdf.AotSample)
- [`Quickstart.Pdf`](../../samples/Quickstart.Pdf)

## License

Apache 2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
