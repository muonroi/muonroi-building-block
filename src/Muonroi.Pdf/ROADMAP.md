# Muonroi.Pdf print quality roadmap

Use the final printed document as the acceptance criterion. A reference renderer can reveal missing content or differences in spacing. Its pixel coordinates, private CSS extensions and scale factors are not product requirements. Keep default zoom at 1 and keep customer-specific behavior in templates.

## Batch printing and configurable pagination

The [qualification report](../../benchmarks/Muonroi.Pdf.Benchmarks/QUALIFICATION.md) covers 99,920 independently verified files, the sustained run and single documents of up to 15,000 verified pages. In the [6e8870d2 comparison](../../benchmarks/Muonroi.Pdf.Benchmarks/peak-results.csv), median peak memory at 5,000 pages fell from 235.42 to 199.25 MiB. DinkToPdf used 221.72 MiB. The [1,000-row batch retest](../../benchmarks/Muonroi.Pdf.Benchmarks/table-batch-results.csv) reduced median p95 from 157.47 to 144.92 ms. Default single-worker peak memory rose from 104.85 to 109.85 MiB. Keep peak memory at 300 and 1,000 pages, single-worker table memory and representative production replay open. See [application settings](README.md#page-limits-for-large-documents) for separate page, element, byte and duration budgets.

## Current evidence

The first set of changes corrects horizontal metrics for remapped TrueType glyphs. Embedded subsets use the [OpenType post 3.0 header](https://learn.microsoft.com/en-us/typography/opentype/spec/post) and omit stale kerning pairs. PDF positioning and Unicode mappings remain explicit. The [horizontal metrics format](https://learn.microsoft.com/en-us/typography/opentype/spec/hmtx) allows multiple glyphs to share an advance width while retaining distinct bearings.

| Local check | Observed result | Interpretation |
| --- | --- | --- |
| 100 committed golden PDFs | 2,842,637 to 834,518 bytes | Identical page rasters at 96 DPI and unchanged non-font streams |
| 264 successful paired renders | 10,463,671 to 6,372,709 bytes | Same filled HTML for both Muonroi builds, unchanged drawing operations |
| 268 offline inputs on A4 landscape | 265 rendered with default configuration, 266 with modern layout enabled | Render counts only. Two templates use fixed positioning. |
| Three revised forms, two data lengths, two landscape sizes | All 12 one-page outputs retained non-whitespace character counts and decoded Code 128 | Synthetic logo, barcode, long fields and four-line notes. Verify reading order and visual fidelity separately. |

On the revised forms the current engine averaged 36,905 bytes, compared with 41,430 for DinkToPdf 1.0.8 with intelligent shrinking. Both used the same filled HTML, 10 mm margins and their own page-number headers. These numbers describe this sample only. The previous Muonroi average of 67,755 bytes used 7.5pt column labels. The revised forms use 8pt labels so that the small-text stroke guard remains intact.

The offline sweep substituted test values for template variables, valid PNGs for image slots and local placeholders for external resources. The paired size comparison predates a correction to the link placeholder. No private templates or filled examples belong in the repository.

## Delivered print capabilities

| Capability | Verification |
| --- | --- |
| Repeated content | Full-width HTML headers and footers, page counters measured using the printed digits, and independent text and image watermarks. Single and merged 10-page documents align page 9 to the same edge as the literal 9/10. |
| Diagnostics | Opt-in warnings identify missing images and glyphs, page overflow and overlapping text by page and element. Tests exercise clean documents and deliberate defects. |
| Long reports | Tests check 105 ordered rows with a repeated header and final signatures, 84 grouped rows with row spans, and a 2,940-character wrapped value on A5. |
| Typography | Opt-in native face embedding for available weights and styles. Tests cover four bundled faces, a missing bold face, and regular and bold Vietnamese text with a per-call resolver in single and merged documents. |
| Performance | Documents without page counters reuse their first layout. Top-aligned cells reuse known row heights. The 160-row, four-caller workload went from 22,380,499 to 14,344,428 managed bytes per request and 196.3 to 117.3 ms p95. |

See [integration tests](../../tests/Muonroi.Pdf.Tests/Service/PrintQualityTests.cs). The explicit image resolver fixture previously embedded zero images. It now embeds the exact 4×4 RGB pixels returned by the resolver and matches the intrinsic data URI fixture byte for byte. This changes the output for callers who previously supplied an ignored resolver. Default CSS policy still rejects fixed positioning.

```csharp
var options = new PdfRenderOptions
{
    Footer = new PdfHeaderFooter(HeightMm: 12)
    {
        FullWidthHtml = "<div style='text-align:right'>Page counter(page)/counter(pages)</div>"
    },
    Watermark = new PdfWatermark("DRAFT"),
    EnablePrintDiagnostics = true,
    PreferNativeFontStyles = true
};
var result = await service.RenderAsync(html, output, options);
var warnings = result.Diagnostics.Where(d => d.RuleId.StartsWith("print.", StringComparison.Ordinal));
```

For a logo, set `ImageWatermark = new PdfImageWatermark(logoDataUri, WidthMm: 70, Opacity: 0.15f)`. The image keeps its aspect ratio. An unresolved watermark fails the render. Ordinary missing images can be reported through `print.missing-image`. Choose either a full-width fragment or the three columns per band. Native styles can enlarge PDFs by embedding more subsets. Print checks use element rectangles, skip transformed text for overlap and bounds checks, and cannot establish visual fidelity, reading order or contrast. A missing-glyph warning calls for appropriate font coverage.

### Offline template verification

With modern layout enabled, two forms were moved from fixed CSS to page bands and a centered logo. An initial sweep then produced 268 PDFs and flagged 63 inputs. Template revisions included replacing floated headers with fixed-layout tables, grouping labels with values, removing duplicate body padding, supplying local logo slots and using printable alternatives for unavailable symbols. The final 268 synthetic renders retained all 308 pages with zero warnings in the four print categories. Poppler found no extracted word outside the paper by more than 0.5pt. The sweep used A4 landscape except for one portrait form. Template loops, remote asset availability, production data lengths and visual approval remain separate checks.

## Docker measurements

Both runs used identical synthetic Vietnamese HTML and A4 portrait with 10 mm margins. Each configuration ran in a fresh Linux amd64 container with four CPUs, 1 GiB memory, no swap beyond that limit and no network. The .NET 8 runtime image included fontconfig, Liberation fonts, libXrender and libXext for the reference engine. The reference used DinkToPdf 1.0.8 with one synchronized converter, intelligent shrinking enabled, JavaScript disabled and zero JS delay. Concurrent calls queue for that converter. Multiple native processes were outside this comparison.

| Rows | Callers | Muonroi docs/s | Dink docs/s | Muonroi p95 ms | Dink p95 ms |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | 1 | 248.7 | 117.2 | 5.8 | 10.3 |
| 8 | 4 | 867.8 | 116.5 | 7.3 | 39.0 |
| 8 | 8 | 974.6 | 116.6 | 11.8 | 73.3 |
| 160 | 1 | 35.6 | 26.0 | 59.5 | 45.8 |
| 160 | 4 | 47.6 | 25.2 | 117.3 | 187.5 |
| 160 | 8 | 44.1 | 29.1 | 219.3 | 294.7 |

Each run timed the first render after setup, warmed up five more times, then measured 80 requests. All 960 measured calls succeeded. Poppler verified ordered item and lot IDs and Vietnamese port names in the 12 first-render samples. Both short samples occupy one page. The long samples occupy five and four pages respectively. Muonroi recorded higher throughput in all six configurations. The single-caller long-report p95 favored Dink. Peak process memory was higher for Muonroi in all six configurations. At four callers on long reports it was 118.4 MiB versus 74.5 MiB. Managed allocation excludes native allocations. Results represent one run per configuration on this host.

[Raw results](../../benchmarks/Muonroi.Pdf.Benchmarks/print-results.csv) include first render, median, p95, CPU time, managed allocations, peak working set and sample sizes. To repeat the Muonroi workload from the repository root in PowerShell with Docker running, use the following commands. The default runtime image is sufficient for Muonroi. Pass `-Image` for a prebuilt shared comparison image. An external reference runner can reuse [PrintWorkload.cs](../../benchmarks/Muonroi.Pdf.Benchmarks/PrintWorkload.cs) with its own render delegate and `-Assembly`.

```powershell
$bench = "benchmarks/Muonroi.Pdf.Benchmarks"
$out = Join-Path $env:TEMP "muonroi-print"
dotnet publish $bench -c Release -o "$out/app"
& "$bench/measure.ps1" -PublishDirectory "$out/app" -OutputDirectory "$out/results"
```

## Release checks

1. Reproduce each layout defect with a small synthetic input. Retain a regression test independent of local files.
2. Run the PDF, governance and source-generator test projects in Release. Review any changed golden files by comparing text, graphics and page count before accepting new baselines.
3. Compare filled forms under both engines only where useful. Check extracted values, bounds, barcode decoding and print legibility. Record the profile, paper size, margins and fonts.
4. Report render failures, policy rejections and visual defects separately. Inspect all flagged cases and a representative sample of successful renders before a rollout decision.
