# Muonroi.Pdf print quality roadmap

Use the final printed document as the acceptance criterion. A reference renderer can reveal missing content or differences in spacing. Its pixel coordinates, private CSS extensions and scale factors are not product requirements. Keep default zoom at 1 and keep customer-specific behavior in templates.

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

## Next milestones

| Priority | Capability | Acceptance evidence |
| --- | --- | --- |
| 1 | Repeated content and watermarks | Use the existing running footer for counters. Support a page-relative watermark independently of body flow. Verify one occurrence per intended page on portrait and landscape, including pages with repeated table headers. Preserve default CSS policy. |
| 2 | Print diagnostics | Report clipped content, missing images, unavailable glyphs and overlapping labels with page and element location. Check against deliberately broken and clean synthetic fixtures. Avoid including field values in logs. |
| 3 | Long business documents | Exercise multi-page rows, row spans, repeated group headers, long unbroken values and signature blocks. Check row order, totals, counter alignment at pages 9 and 10, and no duplicate or missing rows. |
| 4 | Typography | Select available native weight and style variants before synthetic styling. Check Vietnamese marks, missing glyph fallback, width measurement and small labels with both embedded and caller-provided fonts. |
| 5 | Throughput and resource use | Extend the existing BenchmarkDotNet fixtures with representative short forms and long reports. Record cold start, warm median and p95 latency, allocations, peak working set, throughput and errors at 1, 4 and 8 concurrent callers. Compare equivalent workloads on the same host. |

## Release checks

1. Reproduce each layout defect with a small synthetic input. Retain a regression test independent of local files.
2. Run the PDF, governance and source-generator test projects in Release. Review any changed golden files by comparing text, graphics and page count before accepting new baselines.
3. Compare filled forms under both engines only where useful. Check extracted values, bounds, barcode decoding and print legibility. Record the profile, paper size, margins and fonts.
4. Report render failures, policy rejections and visual defects separately. Inspect all flagged cases and a representative sample of successful renders before a rollout decision.
