# Muonroi.SecurityTesting

Standalone, Apache-2.0 in-process API security scanner, runtime business-logic attack engine, IAST sink probe runner, 1-at-a-time validation boundary fuzzer, and multi-format AppSec reporter (SARIF v2.1.0, HTML Executive Report, Auto-Reproducer bundle) for **any ASP.NET Core application** — with **zero Muonroi Auth dependency** and **zero third-party NuGet dependencies**.

- Works out of the box on **plain ASP.NET Core Minimal APIs & MVC Controllers** (Cookie/Session, standard JWT Bearer, API Keys, OIDC, or custom middleware).
- Runs completely in-process via `WebApplicationFactory<TEntryPoint>` in seconds inside `dotnet test` / CI pipelines — no live staging server, no DAST proxy, no brittle UI scripts.
- Zero-noise profiles (`SingleTenant`, `StandardAspNetCore`, `MuonroiEnterprise`) plus behavioral `MSEC001` verification eliminate false positives on custom authentication architectures.

---

## 1-Line Quickstart (Any ASP.NET Core App — Zero Muonroi Auth Required)

Add `Muonroi.SecurityTesting` to your test project and invoke `AspNetSecurityAudit.RunAndAssertAsync<Program>()` inside any xUnit/NUnit/MSTest test:

```csharp
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Auth;

[Fact]
public async Task Api_Should_Pass_Security_And_Validation_Audit()
{
    await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
    {
        options.Profile = SecurityAuditProfile.StandardAspNetCore;
        options.AuthAdapter = new StandardJwtAuthAdapter
        {
            SigningSecret = "your-test-hs256-signing-secret-at-least-32-bytes!",
            Issuer = "https://auth.example.com",
            Audience = "my-api"
        };
        options.SarifOutputPath = "artifacts/security-audit.sarif.json";
        options.HtmlReportOutputPath = "artifacts/security-audit.html";
        options.ReproducerOutputDirectory = "artifacts/reproducers";
    });
}
```

Inspect the report without throwing:

```csharp
MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<Program>(options =>
{
    options.Profile = SecurityAuditProfile.SingleTenant;
});
```

For reusable test classes with custom `ISecurityDataSeeder` or test DI overrides, subclass `MuonroiSecuritySuiteBase<TEntryPoint>`:

```csharp
public sealed class OrdersApiSecuritySuite : MuonroiSecuritySuiteBase<Program>
{
    protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
    {
        options.Profile = SecurityAuditProfile.StandardAspNetCore;
        options.SarifOutputPath = "artifacts/orders-security.sarif.json";
        options.HtmlReportOutputPath = "artifacts/orders-security.html";
        options.ReproducerOutputDirectory = "artifacts/orders-reproducers";
        options.BaselineFilePath = "security-baseline.json"; // optional, static MSEC002-004 only
    }

    [Fact]
    public async Task FullAudit_ShouldHaveZeroBlockingFindings()
    {
        MSecurityAuditReport report = await ExecuteSecurityAuditAsync();
        AssertZeroBlockingFindings(report);
    }
}
```

---

## Auth Adapters & Audit Profiles Quickstart Matrix

`Muonroi.SecurityTesting` decouples security probing from any specific auth stack via `ISecurityAuthAdapter` and `SecurityAuditProfile`.

### Audit Profiles (`SecurityAuditProfile`)

| Profile | Best For | Behavior |
| --- | --- | --- |
| `SecurityAuditProfile.SingleTenant` | Single-tenant ASP.NET Core apps (cookie, JWT, API key) | Disables tenant-claim `MSEC004`, `TenantHeaderClaimMismatch`, and cross-tenant BOLA probes; retains auth, BFLA, intra-tenant `[MOwnerScoped]` BOLA, Mass Assignment, boundary, business-logic, and IAST probes. |
| `SecurityAuditProfile.StandardAspNetCore` | Standard multi-tenant ASP.NET Core APIs (non-Muonroi) | Suppresses Muonroi-only diagnostics rules when Muonroi diagnostics are not registered; honors `RecognizedAuthAttributeNames`, `RecognizedAuthFilterTypeNames`, `GlobalAuthMiddlewareEnabled`, and behavioral `MSEC001` verification. |
| `SecurityAuditProfile.MuonroiEnterprise` | Muonroi BuildingBlock multi-tenant hosts (default) | Enforces full tenant-claim policy, Muonroi deep-trace checks, cross-tenant BOLA, permission bitmasks, and all 7+1 personas. |

### Built-In Auth Adapters (`Muonroi.SecurityTesting.Auth`)

| Auth Architecture | Adapter Class | Key Configuration | Guide & Sample |
| --- | --- | --- | --- |
| **Cookie / Session Middleware** | `CookieSessionAuthAdapter` | `CookieName`, `IsSingleTenant`, `ValidOwnerCookieValue` or `SessionResolverAsync`, `IntraTenantOtherUserCookieValue`, `ExpiredCookieValue`, `RevokedCookieValue`, `CsrfHeaderName` | [ADAPTER_GUIDE.md](docs/ADAPTER_GUIDE.md#1-custom-cookiesession-middleware-app) · [CookieSession Sample](../../samples/Quickstart.SecurityTesting.CookieSession/README.md) |
| **Standard JWT Bearer** (Auth0 / Keycloak / ASP.NET Identity) | `StandardJwtAuthAdapter` | Pure-BCL HS256 minter (`SigningSecret`, `Issuer`, `Audience`, `TenantClaimType`, `RoleClaimType`, `PermissionClaimType`, `IsSingleTenant`, `RevokeCallback`, `IncludeAlgNoneProbe`) | [ADAPTER_GUIDE.md](docs/ADAPTER_GUIDE.md#2-standard-aspnet-core-jwt-bearer-auth0--keycloak--aspnet-identity) · [JwtMultiTenant Sample](../../samples/Quickstart.SecurityTesting.JwtMultiTenant/README.md) |
| **API Key Microservices** | `ApiKeyAuthAdapter` | `HeaderName` (`X-Api-Key`) or `QueryParameterName` (`api_key`), `ValidOwnerKey`, `InsufficientScopeKey`, `ExpiredKey`, `RevokedKey`, `CrossTenantKey`, `IsSingleTenant` | [ADAPTER_GUIDE.md](docs/ADAPTER_GUIDE.md#3-api-key-microservices-header-or-query-string) |
| **Custom / Bespoke Auth** (mTLS, HMAC, OAuth introspection, etc.) | `DelegateAuthAdapter` | 5-line sync or async lambda returning `SecurityAuthEnvelope` (use `SecurityAuthEnvelope.Unsupported(...)` to skip inapplicable personas cleanly) | [ADAPTER_GUIDE.md](docs/ADAPTER_GUIDE.md#4-completely-bespoke-auth-in-5-lines-delegateauthadapter) |

---

## Complete Rule Catalog (`MSEC001`–`MSEC205`)

Every finding carries structured OWASP API Security Top 10:2023, OWASP Top 10:2025, and CWE metadata across SARIF, HTML, and Compliance Evidence outputs.

| Rule ID | Check / Vulnerability Detected | OWASP API 2023 | OWASP Top 10:2025 | CWE | Tier |
| --- | --- | --- | --- | --- | --- |
| `MSEC001` | Missing authentication/authorization metadata without `[MPublicEndpoint("reason")]` (behaviorally verified against live anonymous probes) | `API5:2023` | `A01:2025` | `CWE-306` | **OSS** |
| `MSEC002` | Direct domain `MEntity` request binding (Mass Assignment risk) or direct response exposure containing `[MTraceSensitive]` fields | `API3:2023` | `A01:2025` | `CWE-915` | **OSS** |
| `MSEC003` | DTO/FluentValidation vs EF Core column drift, unbounded pagination query parameters, or runtime 5xx crash under 1-at-a-time boundary mutation | `API4:2023` | `A10:2025` | `CWE-20` | **OSS** |
| `MSEC004` | Insecure host runtime posture (public Swagger in non-Dev, external `X-Muonroi-Trace` deep trace in non-Dev, lax tenant claim policy) | `API8:2023` | `A02:2025` | `CWE-16` | **OSS** |
| `MSEC101` | Runtime Broken Authentication (Anonymous, Expired, Revoked, `alg: none`, or Tenant Header/Claim mismatch accepted) | `API2:2023` | `A07:2025` | `CWE-287` | **Enterprise** |
| `MSEC102` | Runtime Broken Function Level Authorization (BFLA) — unauthorized persona executes action or triggers side effects (DB/bus/jobs) | `API5:2023` | `A01:2025` | `CWE-285` | **Enterprise** |
| `MSEC103` | Runtime Broken Object Level Authorization (Cross-Tenant BOLA and intra-tenant `[MOwnerScoped]` BOLA) | `API1:2023` | `A01:2025` | `CWE-639` | **Enterprise** |
| `MSEC104` | Runtime Mass Assignment mutating protected columns (`TenantId`, `IsDeleted`, `CreatorUserId`, or sensitive properties) | `API3:2023` | `A01:2025` | `CWE-915` | **Enterprise** |
| `MSEC105` | IAST SQL / Rule Expression Injection sink receiving unparameterized canary taint token | `API8:2023` | `A05:2025` | `CWE-89` | **Enterprise** |
| `MSEC106` | IAST Outbound HTTP SSRF sink receiving taint or targeting loopback, link-local, or cloud metadata IP ranges | `API7:2023` | `A01:2025` | `CWE-918` | **Enterprise** |
| `MSEC107` | IAST Sensitive Data Leak — `[MTraceSensitive]` canary leaked to HTTP response, logs, trace store, or message bus | `API3:2023` | `A02:2025` | `CWE-200` | **Enterprise** |
| `MSEC108` | IAST Expression, Template (SSTI), or Rule-Engine Injection evaluating attacker arithmetic (`1337*7331 -> 9801547`) | `API8:2023` | `A05:2025` | `CWE-94` | **Enterprise** |
| `MSEC109` | IAST File Upload Path Traversal (`CWE-22`), Zip-Slip, dangerous double extension (`.pdf.exe`), or active SVG/HTML upload (`CWE-434`) | `API8:2023` | `A01:2025` | `CWE-434` / `CWE-22` | **Enterprise** |
| `MSEC110` | IAST PDF / HTML Renderer SSRF (`169.254.169.254`) or Local File Inclusion (`file:///etc/passwd`) | `API7:2023` | `A01:2025` | `CWE-918` | **Enterprise** |
| `MSEC111` | IAST Unsafe Polymorphic `$type` Deserialization or unhandled deep JSON nesting DoS (128-level nesting 5xx crash) | `API8:2023` | `A08:2025` | `CWE-502` | **OSS** |
| `MSEC112` | SignalR / Real-Time Hub missing authorization gate and permitting anonymous `/negotiate` connection tokens | `API2:2023` | `A01:2025` | `CWE-306` | **OSS** |
| `MSEC113` | Unvalidated external Open Redirect (`CWE-601`) on redirect query parameters, plus optional strict security response headers (`CWE-693`) | `API8:2023` | `A05:2025` | `CWE-601` / `CWE-693` | **OSS** |
| `MSEC201` | Business Logic: Concurrency race condition, TOCTOU double-spend, or quota bypass under simultaneous burst requests | `API6:2023` | `A04:2025` | `CWE-362` | **Enterprise**\* |
| `MSEC202` | Business Logic: Vertical/horizontal privilege escalation or unauthorized user/tenant impersonation | `API5:2023` | `A01:2025` | `CWE-269` | **Enterprise**\* |
| `MSEC203` | Business Logic: Webhook / callback forgery — unsigned payload, forged HMAC signature, or stale timestamp replay accepted | `API8:2023` | `A07:2025` | `CWE-345` | **OSS** |
| `MSEC204` | Business Logic: Workflow state-machine skipping or duplicate sequential terminal transition (`refund`, `cancel`, `approve`, `finalize`) | `API6:2023` | `A04:2025` | `CWE-841` | **Enterprise**\* |
| `MSEC205` | Business Logic: Unbounded bulk/batch amplification payload accepted (2xx) or causing 5xx crash on `/batch`, `/bulk`, `/import`, `/mass` | `API4:2023` | `A04:2025` | `CWE-770` | **OSS** |

> \* **OSS Extensibility**: `SecurityScenarioBuilder` and `ISecurityAttackScenario` ship in OSS (`Muonroi.SecurityTesting`), so any team can author custom domain scenarios emitting `MSEC201`–`MSEC205` (including synchronized simultaneous bursts via `AddConcurrentBurst`) without an Enterprise license.

**Baseline Waiver Policy (`SecurityBaselineStore`)**: `security-baseline.json` supports time-bounded waivers **only** for static `MSEC002`, `MSEC003`, and `MSEC004`. Critical authentication (`MSEC001`), runtime 5xx crashes, IAST sink findings, business-logic findings, and Enterprise findings can **never** be baselined.

---

## Reporting & Evidence Outputs

Configure all four reporting channels directly via `MuonroiSecurityTestOptions` (plus `EnterpriseSecurityAuditOptions` for cryptographic compliance packs):

```csharp
await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
{
    options.Profile = SecurityAuditProfile.StandardAspNetCore;

    // 1. OASIS SARIF v2.1.0 (GitHub Code Scanning, Azure DevOps, VS Code / Rider SARIF Viewer)
    options.SarifOutputPath = "artifacts/security-audit.sarif.json";

    // 2. Self-contained Executive & AppSec HTML Report (severity charts, coverage metrics, evidence)
    options.HtmlReportOutputPath = "artifacts/security-audit.html";

    // 3. Auto-Reproducer Bundle (reproduce.http + reproduce.sh + SecurityRegressionReproducerTests.cs)
    options.ReproducerOutputDirectory = "artifacts/reproducers";
    options.ReproducerBaseUrl = "http://localhost:5000"; // default
});
```

| Output | Option / Setting | Format & Contents |
| --- | --- | --- |
| **SARIF v2.1.0** | `options.SarifOutputPath` | OASIS SARIF 2.1.0 JSON (`SarifReportWriter`) with full `MSEC001`–`MSEC205` rule definitions, logical locations, OWASP/CWE tags, baseline suppressions, and coverage telemetry. |
| **HTML Executive Report** | `options.HtmlReportOutputPath` | Single-file, offline-viewable HTML report (`HtmlExecutiveReportWriter`) summarizing pass/fail verdict, severity distribution, endpoint & probe coverage axes, OWASP/CWE breakdown, and concrete runtime evidence. |
| **Auto-Reproducer Bundle** | `options.ReproducerOutputDirectory` (+ `ReproducerBaseUrl`) | Generates `reproduce.http` (VS Code / Rider REST Client), `reproduce.sh` (`curl` commands), and `SecurityRegressionReproducerTests.cs` (xUnit regression tests) via `SecurityFindingReproducerWriter` when blocking failures exist. |
| **Enterprise SHA-256 Compliance Evidence Pack** | `EnterpriseSecurityAuditOptions.ExportComplianceEvidencePack` & `EvidenceOutputDirectory` | Tamper-evident `GENESIS`-anchored SHA-256 hash-chained JSON pack (`evidence-pack-security-*.json`) covering the scanned `MApiSecurityGraph` hash and every finding record. Verify offline via `SecurityComplianceEvidenceExporter.VerifyEvidencePack(report.EvidencePackFilePath, out string? error)`. |

---

## Optional Add-On Packages (Auto-Discovered)

Install any optional bridge package alongside `Muonroi.SecurityTesting` — `MuonroiSecurityWebAppFactory<TEntryPoint>` discovers and wires them automatically:

| Package | License | Purpose |
| --- | --- | --- |
| `Muonroi.SecurityTesting.Abstractions` | Apache-2.0 | Zero-dependency attributes (`[MPublicEndpoint]`, `[MOwnerScoped]`) and extension contracts (`ISecurityAuthAdapter`, `ISecurityAttackScenario`, `ISecurityIastProbe`, `ISecurityDataSeeder`) for production API projects. |
| `Muonroi.SecurityTesting.Extensions.Muonroi` | Apache-2.0 | Auto-discovered `MuonroiSecurityHostCustomizer` wiring synchronous `Muonroi.Logging` (`IMLog<T>`), `IMessageRouter<T>` sandbox spy, and `IBackgroundJobScheduler` sandbox spy for Muonroi BuildingBlock hosts. |
| `Muonroi.SecurityTesting.Testcontainers` | Apache-2.0 | Auto-discovered `ISecurityDatabaseContainerProvider` enabling `SecurityDatabaseProvider.PostgreSqlTestcontainer` and `SecurityDatabaseProvider.MsSqlTestcontainer`. |
| `Muonroi.SecurityTesting.Enterprise` | Commercial | Auto-discovered `ISecuritySuiteEnterprisePlugin` adding 7+1 persona BOLA/BFLA (`MSEC101`–`MSEC103`), Mass Assignment (`MSEC104`), deep IAST sinks (`MSEC105`–`MSEC110`), Enterprise business-logic packs (`MSEC201`, `MSEC202`, `MSEC204`), and SHA-256 hash-chained compliance evidence packs. |

---

## Deep-Dive Documentation & Runnable Samples

- **[Adapter & Zero-Noise Configuration Guide](docs/ADAPTER_GUIDE.md)** — 5-minute copy-paste recipes for Cookie/Session middleware, Standard JWT Bearer (Auth0/Keycloak/Identity), API Keys, bespoke `DelegateAuthAdapter`, and Muonroi BuildingBlock Enterprise hosts.
- **[Business-Logic Scenario Packs & Extended IAST Probes Guide](docs/SCENARIO_PACKS.md)** — Complete reference for `MSEC201`–`MSEC205` and `MSEC108`–`MSEC113`, plus step-by-step guides to authoring custom domain scenarios with `SecurityScenarioBuilder` and custom `ISecurityIastProbe` plugins.
- **[Sample 1: Cookie/Session Single-Tenant API](../../samples/Quickstart.SecurityTesting.CookieSession/README.md)** — Zero Muonroi Auth, zero third-party deps: custom `sid` cookie middleware, owner-scoped notes, `SemaphoreSlim`-guarded coupon redemption, HMAC-SHA256 Stripe webhook, and bounded batch orders.
- **[Sample 2: Standard JWT Bearer Multi-Tenant API](../../samples/Quickstart.SecurityTesting.JwtMultiTenant/README.md)** — Standard ASP.NET Core HS256 JWT Bearer, `X-Tenant-Id` vs `tenant_id` claim middleware, tenant-isolated invoices, hardened local-only redirect, safe `.pdf`/`.png` file upload, and SARIF + HTML + Reproducer export.
