<p align="center">
  <a href="https://demo.muonroi.com/studio/?lang=en">
    <img src="assets/readme/hero-ecosystem-banner.svg" alt="Muonroi Building Block — Open-Core .NET Ecosystem" width="100%" />
  </a>
</p>

<p align="center">
  <a href="https://github.com/muonroi/muonroi-building-block/actions/workflows/ci.yml"><img src="https://github.com/muonroi/muonroi-building-block/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="https://codecov.io/github/muonroi/muonroi-building-block"><img src="https://codecov.io/github/muonroi/muonroi-building-block/graph/badge.svg?token=97f35491-9d56-4c92-918e-aae729589699" alt="Codecov" /></a>
  <a href="https://www.nuget.org/profiles/muonroi"><img src="https://img.shields.io/badge/NuGet-Muonroi%20Packages-004880.svg?logo=nuget" alt="NuGet Packages" /></a>
  <a href="./LICENSE-APACHE"><img src="https://img.shields.io/badge/Core-Apache%202.0-16C2A5.svg" alt="Apache 2.0 License" /></a>
  <a href="./LICENSE-COMMERCIAL"><img src="https://img.shields.io/badge/Enterprise-Commercial-0B4F9E.svg" alt="Commercial License" /></a>
  <a href="https://demo.muonroi.com/studio/?lang=en"><img src="https://img.shields.io/badge/Live%20Demo-demo.muonroi.com-00D563.svg" alt="Live Demo" /></a>
  <a href="https://docs.muonroi.com"><img src="https://img.shields.io/badge/Docs-docs.muonroi.com-62A8FF.svg" alt="Docs" /></a>
</p>

<p align="center">
  <b>Production-grade, open-core .NET ecosystem</b> for deterministic business rules, pure-managed governed PDFs, automated OWASP API security testing, and multi-tenant distributed primitives.
</p>

<p align="center">
  <a href="https://demo.muonroi.com/studio/?lang=en"><b>Launch Live Studio</b></a> ·
  <a href="https://demo.muonroi.com/studio/trust?product=security&lang=en"><b>Live Security Audit &amp; OpenAPI Tester</b></a> ·
  <a href="https://pdf.muonroi.com/en/"><b>16 Free PDF Tools</b></a> ·
  <a href="https://demo.muonroi.com/studio/trust?product=pdf&lang=en"><b>PDF Benchmarks</b></a> ·
  <a href="https://docs.muonroi.com"><b>Docs</b></a> ·
  <a href="https://demo.muonroi.com/studio/pricing?lang=en"><b>Editions &amp; Quote</b></a>
</p>

---

## Live Interactive Demos

Every flagship package in this repository is running live in production — no sign-up required.

<p align="center">
  <a href="https://demo.muonroi.com/studio/?lang=en">
    <img src="assets/readme/live-demo-showcase.svg" alt="Muonroi Live Demos: Rule Engine Studio, Security Audit Explorer, and 16 Online PDF Tools" width="100%" />
  </a>
</p>

| Live Experience | URL | What You Can Test Immediately |
|---|---|---|
| **Visual Rule Engine Studio** | [demo.muonroi.com/studio](https://demo.muonroi.com/studio/?lang=en) | Drag-and-drop workflows (Order Pricing, Loan Approval, Fraud CEP), inline FEEL Decision Tables, live dry-runs with full decision traces, Canary hot-reload & Proliferation fuzzing. |
| **Security Audit Explorer + OpenAPI Analyzer** | [demo.muonroi.com/studio/trust?product=security](https://demo.muonroi.com/studio/trust?product=security&lang=en) | Live dogfooding proof (**205 endpoints · 37 MSEC rules · 0 Findings / 0 5xx**), real HTML & SARIF 2.1.0 downloads, plus **paste/upload your own `openapi.json`** to map OWASP API risks and generate `SecurityAuditTests.cs`. |
| **16 Online PDF Tools (Zero Chromium)** | [pdf.muonroi.com/en](https://pdf.muonroi.com/en/) | Edit PDF inline, Vietnamese PAdES digital signing, signature verification, PDF/A-4 & UA-2 validation, Vietnamese OCR, merge/split/compress/redact, Word & Excel → PDF. |
| **PDF Benchmarks & veraPDF Evidence** | [demo.muonroi.com/studio/trust?product=pdf](https://demo.muonroi.com/studio/trust?product=pdf&lang=en) | Docker-isolated benchmarks vs QuestPDF, Chromium headless, iText pdfHTML & WeasyPrint, downloadable sample PDFs, and veraPDF conformance matrix. |
| **Live Runtime Ecosystem Inventory** | [demo.muonroi.com/studio/trust?product=ecosystem](https://demo.muonroi.com/studio/trust?product=ecosystem&lang=en) | Real-time inventory of loaded `Muonroi.*` assemblies, active Enterprise modules, and verified security coverage running in production. |
| **Editions & Enterprise Quote** | [demo.muonroi.com/studio/pricing](https://demo.muonroi.com/studio/pricing?lang=en) | Clear Community (Apache-2.0) vs Enterprise capability comparison and direct quote form. |
| **Documentation & Author Profile** | [docs.muonroi.com](https://docs.muonroi.com) · [muonroi.com](https://muonroi.com/) | Reference guides, architecture decisions, and interactive portfolio lab. |

---

## Architecture & Open-Core Boundary

Muonroi follows a strict **Apache-2.0 Core + Commercial Enterprise** architecture: OSS packages have **zero references** to commercial packages (enforced in CI via `scripts/check-modular-boundaries.ps1`).

```mermaid
flowchart TB
  subgraph OSS["Apache-2.0 Open-Source Core (Free, Unconditional)"]
    RE["Muonroi.RuleEngine.Core<br/>SourceGenerators · DecisionTable"]
    PDF["Muonroi.Pdf<br/>HTML/CSS · PAdES · PDF/A · OCR · Rasterizer"]
    SEC["Muonroi.SecurityTesting<br/>MSEC001–005 · Boundary Fuzzer · OpenAPI Analyzer · SARIF"]
    CORE["Foundational Primitives<br/>Mediator/CQRS · Tenancy · Outbox/Inbox · Resilience · Logging/ECS · Auth"]
  end

  subgraph ENT["Commercial Enterprise Extensions (LICENSE-COMMERCIAL)"]
    REE["RuleEngine.Runtime · CEP · Proliferation · AuthZ<br/>Hot-Reload · Canary · Visual Studio"]
    PDFE["Muonroi.Pdf.Enterprise<br/>Template Designer · Registry · Canary · Metering · Trace"]
    SECE["Muonroi.SecurityTesting.Enterprise<br/>7-Persona BOLA/BFLA · IAST Sinks · TOCTOU · Brute-Force · Deep Simulation"]
    GOV["Muonroi.Governance.Enterprise<br/>Signed Policies · License Server · Audit Chain"]
  end

  OSS --> ENT
```

---

## Quick Install

```bash
# Rule Engine + Roslyn Source Generators + FEEL Decision Tables
dotnet add package Muonroi.RuleEngine.Core
dotnet add package Muonroi.RuleEngine.SourceGenerators
dotnet add package Muonroi.RuleEngine.DecisionTable

# Pure-Managed PDF Engine (+ optional OCR / Rasterizer)
dotnet add package Muonroi.Pdf
dotnet add package Muonroi.Pdf.Ocr

# Automated API Security Testing (+ OpenAPI Attack-Surface Analyzer)
dotnet add package Muonroi.SecurityTesting
```

---

## 1. Muonroi.RuleEngine — Explainable, Compile-Time Verified Rules

Write business rules in normal C#, FEEL Decision Tables, or visual Studio workflows. Every execution returns an auditable step-by-step trace.

```csharp
[MExtractAsRule("HIGH_VALUE_ORDER", DependsOn = new[] { "CREDIT_SCORE" })]
public RuleResult HighValue(OrderContext context, FactBag facts)
{
    if (context.Amount <= 1000m) return RuleResult.Failure("Below threshold.");
    facts["requiresReview"] = true;
    return RuleResult.Success();
}
```

```csharp
using Muonroi.RuleEngine.Generated;

builder.Services.AddRuleEngine<OrderContext>();
builder.Services.AddGeneratedRules();
```

- **Community (Apache-2.0):** Roslyn compile-time rule graph verification, Decision Tables (`FEEL` expressions & hit policies), deterministic execution traces, EF Core persistence, xUnit `GoldenSet` regression testing.
- **Enterprise:** Signed hot-reload ruleset store (zero-restart updates), tenant-percentage Canary rollouts, CEP event windows, Proliferation chaos/boundary test generator, rule-driven AuthZ shadow evaluator, and visual Studio.
- **Try it live:** [Order Pricing Studio](https://demo.muonroi.com/studio/workflow/pricing?lang=en) · [Loan Approval](https://demo.muonroi.com/studio/workflow/loan?lang=en) · [Fraud CEP](https://demo.muonroi.com/studio/workflow/fraud?lang=en) · [Dynamic Rulesets & AuthZ](https://demo.muonroi.com/studio/advanced?lang=en)

---

## 2. Muonroi.Pdf — Pure-Managed HTML/CSS to Governed PDF

A pure-managed .NET PDF engine built for high-throughput enterprise workloads: **HTML/CSS in, governed PDF out — no Chromium, no wkhtmltopdf, no native browser binaries**. Community is **Apache-2.0 unconditionally** (no revenue cap, no seat cap, no watermark).

```csharp
// Program.cs — verified against samples/Quickstart.Pdf
builder.Services.AddPdf(builder.Configuration);

app.MapGet("/pdf/invoice", async (IMPdfService pdfService, CancellationToken ct) =>
{
    const string html = "<h1>Invoice #INV-2026-001</h1><p>Total: $1,250.00</p>";
    var options = new PdfRenderOptions
    {
        TemplateId = "Invoice-INV-2026-001",
        Margins = PdfMargins.Default10mm
    };
    var (bytes, _) = await pdfService.RenderToBytesAsync(html, options, ct);
    return Results.File(bytes, "application/pdf", "invoice.pdf");
});
```

### Benchmark Headline (Docker-Isolated, Identical Templates)

| Workload | **Muonroi.Pdf** | QuestPDF | Chromium headless | iText pdfHTML | WeasyPrint |
|---|---:|---:|---:|---:|---:|
| Vietnamese Invoice (median) | **5.4 ms** *(19 KB)* | 5.5 ms *(21 KB)* | 118.9 ms *(65 KB)* | 199.3 ms *(31 KB)* | 108.2 ms *(12 KB)* |
| 1,000-Row Table (median) | **414 ms** *(18 pp)* | 324 ms *(39 pp)* | 1,016 ms *(18 pp)* | 6,278 ms *(19 pp)* | 8,853 ms *(20 pp)* |

### Multilingual Shaping & Standards Conformance

Verified with **veraPDF** (`PDF/A-2b`, `PDF/A-3b Factur-X`, `PDF/A-4/4e/4f`, `PDF/UA-1`, `PDF/A-4 + UA-2` **PASS**) and **1,392 automated tests** covering Vietnamese diacritics, Arabic RTL, Devanagari, Thai, Japanese kana, Korean hangul, and color emoji — rendered natively in .NET:

<p align="center">
  <img src="assets/readme/pdf-multilingual-shaping.png" alt="Muonroi.Pdf native multilingual shaping — Arabic RTL, Devanagari, Thai, Japanese, Korean, and Color Emoji" width="680" />
</p>

| Capability | Community (Apache-2.0) | Enterprise |
|---|:---:|:---:|
| HTML/CSS → PDF (Flex/Grid, `var()`/`calc()`, Paged Media, Barcode/QR) | ✅ | ✅ |
| Multilingual shaping & font subsetting (Vietnamese, Arabic, Indic, CJK, Emoji) | ✅ | ✅ |
| PDF manipulation: merge, split, compress, redact, encrypt/decrypt, inline edit | ✅ | ✅ |
| Digital signing (PAdES, Vietnamese visual stamps, HSM/LTA), OCR & Rasterizer | ✅ | ✅ |
| PDF/A-2b/3b/4 & PDF/UA-2 archival compliance + validator | ✅ | ✅ |
| Visual Template Designer (Studio) bound to Rule Engine decisions | — | ✅ |
| Versioned Template Registry, Canary rollout, Metering & Document Trace | — | ✅ |

- **Try it live:** [16 Free Online PDF Tools](https://pdf.muonroi.com/en/) · [Benchmarks & Samples](https://demo.muonroi.com/studio/trust?product=pdf&lang=en) · [Full Benchmark Methodology](docs/pdf/benchmarks.md) · [CSS Support Matrix](docs/pdf/css-support.md) · [Migrate from iText](docs/pdf/migrate-from-itext.md) · [Migrate from DinkToPdf](docs/pdf/migrate-from-dinktopdf.md)

---

## 3. Muonroi.SecurityTesting — Automated API Security Gate in CI (`1.1.0` / Enterprise `1.1.1`)

Drop a single xUnit test into your ASP.NET Core `WebApplicationFactory<Program>` suite and run **37 automated OWASP API Security 2023 rules (`MSEC001–MSEC313`)** in-process with **verified outbound isolation (0 escapes)** and **SARIF 2.1.0 + Executive HTML** reports.

```csharp
using Microsoft.AspNetCore.Mvc.Testing;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Options;
using Xunit;

public sealed class SecurityAuditTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Api_PassesMuonroiSecurityGate_ZeroBlockingFindings()
    {
        var options = new MuonroiSecurityTestOptions
        {
            EnableBoundaryValidationRunner = true,
            MaxBoundaryMutationsPerEndpoint = 30,
            EnableEnterprisePluginIfRegistered = true,
            EnableBuiltInBusinessLogicPacks = true,
            EnableBuiltInSinkProbes = true,
            SarifOutputPath = "TestResults/security-audit.sarif",
            HtmlReportOutputPath = "TestResults/security-audit.html"
        };

        var report = await AspNetSecurityAudit.RunAsync(factory, options);
        Assert.False(report.HasBlockingFailures,
            $"Blocking findings: {report.Findings.Count}, 5xx: {report.Coverage.UnhandledServerErrors}");
    }
}
```

Or analyze any existing OpenAPI 3.x / Swagger 2.0 document statically (100% in-memory, 0 outbound calls, **10/10 OWASP crAPI benchmark with 0 false positives**):

```csharp
using Muonroi.SecurityTesting.OpenApi;

OpenApiAttackSurfaceReport surface = OpenApiAttackSurfaceAnalyzer.Analyze(
    File.ReadAllText("openapi.json"),
    new OpenApiAnalysisOptions { ProjectName = "MyCompany.Orders.Api" });
```

### Live Dogfooding Proof on `demo.muonroi.com` (`Muonroi.SecurityTesting 1.1.0 + Enterprise`)

| Rule Suite | Tier | Scope Covered | Live `demo.muonroi.com` Result |
|---|:---:|---|:---:|
| **`MSEC001–005`** | OSS (Apache-2.0) | Endpoint auth gates, `MEntity` binding, DTO/pagination bounds, host posture, `[Obsolete]`/Deprecated Shadow APIs (OWASP API9), 30x boundary fuzzing | **PASS** *(205 endpoints · 1,295 mutations · 0 5xx)* |
| **`MSEC101–113`** | Enterprise | 7-Persona BOLA/IDOR (`MSEC103`), BFLA (`MSEC102`), Mass Assignment incl. POCO `IsAdmin`/`Role` (`MSEC104`), SQL/SSRF/SSTI/PDF/Upload/SignalR IAST Sinks (`MSEC105–113`) | **PASS** *(801 persona · 999 IAST probes · 0 findings)* |
| **`MSEC201–206`** | Enterprise | TOCTOU concurrency race bursts (`MSEC201`: coupons, refunds, billing, quotas), privilege escalation (`MSEC202`), webhook HMAC (`MSEC203`), workflow state skipping (`MSEC204`), bulk DoS (`MSEC205`), Auth/OTP brute-force rate-limit (`MSEC206`) | **PASS** *(1,462 business-logic probes · 0 findings)* |
| **`MSEC301–313`** | Enterprise | DI lifecycle, middleware state bleed, multi-step flow fuzzing, IL branch-seeded fuzzing, second-order taint, gRPC, Event Consumers & Background Jobs | **PASS** *(108 flow chains · 0 findings)* |

- **Inspect the real live reports:** [Live Security Audit Explorer & OpenAPI Tester](https://demo.muonroi.com/studio/trust?product=security&lang=en) · [Real HTML Audit Report](https://demo.muonroi.com/api/studio/security-audit/report.html) · [SARIF 2.1.0 Download](https://demo.muonroi.com/api/studio/security-audit/report.sarif)

---

## 4. Foundational .NET Building Blocks

All foundational blocks ship as focused, composable NuGet packages targeting `.NET 8+` with automated public-API compatibility checks (`EnablePackageValidation`):

| Area | Key Packages | Highlights |
|---|---|---|
| **CQRS & Messaging** | `Muonroi.Mediator`, `Muonroi.Messaging.MassTransit`, `Muonroi.Data.EntityFrameworkCore` | Source-generated mediator, transactional Outbox, idempotent Inbox consumers, EF Core Sagas |
| **Multi-Tenancy & Auth** | `Muonroi.Tenancy.Core`, `Muonroi.Auth`, `Muonroi.AuthZ`, `Muonroi.Secrets` | Ambient tenant isolation, JWT/BCrypt auth, rule-driven AuthZ shadow policies, secret resolution |
| **Observability & Resilience** | `Muonroi.Logging`, `Muonroi.Logging.Console`, `Muonroi.Diagnostics`, `Muonroi.Resilience` | Structured ECS logging with sensitive-data masking, trace sessions, Polly v8 pipelines |
| **Realtime, Caching & Jobs** | `Muonroi.SignalR`, `Muonroi.Caching.Memory`, `Muonroi.Caching.Redis`, `Muonroi.BackgroundJobs.Quartz` | Tenant-scoped SignalR hub filter, distributed cache abstractions, Quartz/Hangfire schedulers |
| **Governance & SaaS** | `Muonroi.Governance`, `Muonroi.Billing.Abstractions`, `Muonroi.Quota.Abstractions` | Feature capability gating, signed policy verification, usage metering & quota presets |

Full package directory: [docs.muonroi.com/docs/reference/package-reference](https://docs.muonroi.com/docs/reference/package-reference) · OSS Boundary Matrix: [OSS-BOUNDARY.md](./OSS-BOUNDARY.md)

---

## Runnable Samples

| Category | Samples |
|---|---|
| **Rule Engine** | [Quickstart.RuleEngine](./samples/Quickstart.RuleEngine) · [Quickstart.DecisionTable](./samples/Quickstart.DecisionTable) · [FraudDetection](./samples/FraudDetection) · [LoanApproval](./samples/LoanApproval) · [RuleSourceGen](./samples/RuleSourceGen) |
| **PDF Engine** | [Quickstart.Pdf](./samples/Quickstart.Pdf) · [Quickstart.Pdf.Advanced](./samples/Quickstart.Pdf.Advanced) · [Quickstart.Pdf.Governance](./samples/Quickstart.Pdf.Governance) · [Muonroi.Pdf.Samples](./samples/Muonroi.Pdf.Samples) |
| **Security Testing** | [Quickstart.SecurityTesting.JwtMultiTenant](./samples/Quickstart.SecurityTesting.JwtMultiTenant) · [Quickstart.SecurityTesting.CookieSession](./samples/Quickstart.SecurityTesting.CookieSession) · [Quickstart.SecurityTesting.FlowBenchmark](./samples/Quickstart.SecurityTesting.FlowBenchmark) |
| **Architecture** | [MultiTenantSaaS](./samples/MultiTenantSaaS) · [Full Samples Index](./samples/README.md) |

---

## Local Development & Quality Gates

```bash
dotnet restore Muonroi.BuildingBlock.sln
dotnet build Muonroi.BuildingBlock.sln -c Release
```

Before opening a PR, run the modular boundary check and test suite:

```bash
pwsh ./scripts/check-modular-boundaries.ps1 -RepoRoot .
dotnet test Muonroi.BuildingBlock.sln -c Release
```

---

## Community, Docs & Support

- **Documentation:** https://docs.muonroi.com
- **Live Platform & Studio:** https://demo.muonroi.com/studio/?lang=en
- **Online PDF Tools:** https://pdf.muonroi.com/en/
- **Issues & Feature Requests:** https://github.com/muonroi/muonroi-building-block/issues
- **Contributing Guide:** [CONTRIBUTING.md](./CONTRIBUTING.md)
- **Security Policy:** https://docs.muonroi.com/docs/resources/SECURITY
- **Enterprise Editions & Quote:** [COMMERCIAL-EDITIONS.md](./COMMERCIAL-EDITIONS.md) · [docs/pdf/enterprise-pricing.md](./docs/pdf/enterprise-pricing.md) · [Request a Quote](https://demo.muonroi.com/studio/pricing?lang=en#quote)

## License

- **OSS Core Packages:** Licensed under the [Apache License 2.0](./LICENSE-APACHE) — free for commercial and production use.
- **Commercial Enterprise Packages (`*.Enterprise`, governance & Studio extensions):** Distributed under the [Muonroi Commercial License](./LICENSE-COMMERCIAL) and require license activation in deployed environments.
