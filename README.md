# muonroi-building-block

Muonroi Building Block is the .NET foundation of the Muonroi open-core ecosystem: rule engine, decision tables, governance, tenancy, observability, and the commercial extensions that sit on top of the OSS base.

[![CI](https://github.com/muonroi/muonroi-building-block/actions/workflows/ci.yml/badge.svg)](https://github.com/muonroi/muonroi-building-block/actions/workflows/ci.yml)
[![codecov](https://codecov.io/github/muonroi/muonroi-building-block/graph/badge.svg?token=97f35491-9d56-4c92-918e-aae729589699)](https://codecov.io/github/muonroi/muonroi-building-block)
[![OSS License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](./LICENSE-APACHE)
[![Commercial License](https://img.shields.io/badge/commercial-available-blue.svg)](./LICENSE-COMMERCIAL)

## Install

```bash
dotnet add package Muonroi.RuleEngine.Core
dotnet add package Muonroi.RuleEngine.SourceGenerators
dotnet add package Muonroi.Pdf
```

## Quick Example

Annotate rule logic in normal C#:

```csharp
[MExtractAsRule("HIGH_VALUE_ORDER", DependsOn = new[] { "CREDIT_SCORE" })]
public RuleResult HighValue(OrderContext context, FactBag facts)
{
    if (context.Amount <= 1000m) return RuleResult.Failure("Below threshold.");
    facts["requiresReview"] = true;
    return RuleResult.Success();
}
```

Generate the registration and wire the engine:

```bash
muonroi-rule extract --source src/Rules --output Generated/Rules
muonroi-rule register --rules Generated/Rules --output Generated/RuleEngineRegistrationExtensions.g.cs
```

```csharp
using Muonroi.RuleEngine.Generated;

builder.Services.AddRuleEngine<OrderContext>();
builder.Services.AddGeneratedRules();
```

Result: the rule enters the DI graph without a handwritten registration block, and `muonroi-rule verify` can catch dependency and rule-code mistakes before runtime.

## Muonroi.Pdf — governed documents from HTML/CSS

A pure-managed .NET PDF engine: HTML/CSS in, PDF out — no Chromium, no
wkhtmltopdf, no native binaries. The community engine is **Apache-2.0,
unconditionally** (no revenue cap, no seat cap, no watermark).
Enterprise adds the governance layer: a visual template designer bound
to rule-engine decisions, a versioned template registry, canary
rollout, metering and document trace. The Community engine is free;
Enterprise editions are quoted per deployment — see
[pricing](https://muonroi.com/pricing) or contact us for a quote, and
[enterprise editions & SLA](docs/pdf/enterprise-pricing.md) for terms.

[![Muonroi Studio demo](docs/releases/assets/demo-1.0.0.png)](https://demo.muonroi.com)

**Try it live:** [demo.muonroi.com](https://demo.muonroi.com) — open
Studio → PDF tab for the designer, the 18-template Vietnamese gallery
(invoices, quotations, decision reports, …) and the agent API.

### What's in the bundle

| Capability | Community (Apache-2.0) | Enterprise |
|---|:---:|:---:|
| HTML/CSS → PDF (flex/grid, `var()`/`calc()`, paged media) | ✅ | ✅ |
| Vietnamese + font fallback/subsetting (Arabic, CJK, emoji packages) | ✅ | ✅ |
| Barcode / QR, PDF/A-3 (Factur-X) | ✅ | ✅ |
| Existing PDFs: inspect, merge, split, extract text, redact, stamp | ✅ | ✅ |
| Digital signing (incl. VN diacritic stamps, HSM/LTA) | ✅ | ✅ |
| Searchable OCR + rasterizer | ✅ | ✅ |
| Template designer (Studio) bound to rule decisions | — | ✅ |
| Template registry, versioning, canary rollout | — | ✅ |
| Governance/approval, metering, document trace, agent API | — | ✅ |

<!-- CONFIRM the community/enterprise split row-by-row against
     OSS-BOUNDARY.md before publishing. -->

No JavaScript is executed — by design. Rendering is deterministic and
safe for untrusted templates; render JS-driven state server-side first.

### Benchmark headline (2026-12-29, same templates, Docker-isolated)

| Case | Muonroi.Pdf | QuestPDF | Chromium headless | iText pdfHTML | WeasyPrint |
|---|---:|---:|---:|---:|---:|
| Vietnamese invoice (median) | **5.4 ms** | 5.5 ms | 118.9 ms | 199.3 ms | 108.2 ms |
| 1,000-row table (median) | **414 ms** / 18 pp | 324 ms / 39 pp | 1,016 ms / 18 pp | 6,278 ms / 19 pp | 8,853 ms / 20 pp |

Methodology, file sizes, allocations, signing/merge/decrypt numbers and
the cases where Muonroi is *not* fastest: [docs/pdf/benchmarks.md](docs/pdf/benchmarks.md).

### Quickstart

```bash
dotnet add package Muonroi.Pdf
```

```csharp
// Program.cs — verified against samples/Quickstart.Pdf on develop
builder.Services.AddPdf(builder.Configuration);

app.MapGet("/pdf/invoice", async (IMPdfService pdfService, CancellationToken ct) =>
{
    var html = "<h1>Invoice #INV-2026-001</h1><p>Total: $1,250.00</p>";
    var options = new PdfRenderOptions
    {
        TemplateId = "Invoice-INV-2026-001",
        Margins = PdfMargins.Default10mm
    };
    var (bytes, metadata) = await pdfService.RenderToBytesAsync(html, options, ct);
    return Results.File(bytes, "application/pdf", "invoice.pdf");
});
```

Runnable samples: [Quickstart.Pdf](./samples/Quickstart.Pdf/README.md) ·
[Quickstart.Pdf.Advanced](./samples/Quickstart.Pdf.Advanced) ·
[Quickstart.Pdf.Governance](./samples/Quickstart.Pdf.Governance/README.md) ·
[Muonroi.Pdf.Samples](./samples/Muonroi.Pdf.Samples/README.md)

### Pdf documentation

- Benchmarks & methodology — [docs/pdf/benchmarks.md](docs/pdf/benchmarks.md)
- CSS support matrix — [docs/pdf/css-support.md](docs/pdf/css-support.md)
- Migrating from iText — [docs/pdf/migrate-from-itext.md](docs/pdf/migrate-from-itext.md)
- Migrating from DinkToPdf / wkhtmltopdf — [docs/pdf/migrate-from-dinktopdf.md](docs/pdf/migrate-from-dinktopdf.md)
- Enterprise editions — [COMMERCIAL-EDITIONS.md](./COMMERCIAL-EDITIONS.md) · enterprise editions/SLA — [docs/pdf/enterprise-pricing.md](docs/pdf/enterprise-pricing.md)

## Packages

OSS and commercial packages span core, governance, rule engine, and infrastructure areas. OSS packages must not reference commercial packages.

- Full package list: https://docs.muonroi.com/docs/reference/package-reference
- OSS boundary matrix: [OSS-BOUNDARY.md](./OSS-BOUNDARY.md)

## What To Read First

- Docs: https://docs.muonroi.com/docs/getting-started/introduction
- Rule engine guide: https://docs.muonroi.com/docs/guides/rule-engine/rule-engine-guide
- Rule source generator deep dive: https://docs.muonroi.com/docs/guides/rule-engine/rule-source-generator
- Decision table guide: https://docs.muonroi.com/docs/guides/rule-engine/decision-table-guide
- Samples index: [samples/README.md](./samples/README.md)

## Samples

- [Quickstart.RuleEngine](./samples/Quickstart.RuleEngine/README.md)
- [Quickstart.DecisionTable](./samples/Quickstart.DecisionTable/README.md)
- [FraudDetection](./samples/FraudDetection/README.md)
- [LoanApproval](./samples/LoanApproval/README.md)
- [MultiTenantSaaS](./samples/MultiTenantSaaS/README.md)
- [RuleSourceGen](./samples/RuleSourceGen/README.md)

## Local Development

```bash
dotnet restore Muonroi.BuildingBlock.sln
dotnet build Muonroi.BuildingBlock.sln -c Debug
```

Useful gates before opening a PR:

```bash
pwsh ./scripts/check-modular-boundaries.ps1 -RepoRoot .
dotnet test Muonroi.BuildingBlock.sln -c Debug
```

## Community

- Docs: https://docs.muonroi.com
- Issues: https://github.com/muonroi/muonroi-building-block/issues
- Contributing guide: [CONTRIBUTING.md](./CONTRIBUTING.md)
- Security policy: https://docs.muonroi.com/docs/resources/SECURITY

Discussion templates are prepared under [`.github/DISCUSSION_TEMPLATE`](./.github/DISCUSSION_TEMPLATE) and become active as soon as GitHub Discussions is enabled for the repository.

## License

OSS packages are Apache 2.0. Commercial packages are distributed under the Muonroi commercial license and require activation proof in deployed environments.
