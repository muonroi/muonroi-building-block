# Muonroi.SecurityTesting

Standalone, Apache-2.0 runtime API security anatomy scanner, OWASP API Security Top 10:2023 / OWASP Top 10:2025 static policy gate (`MSEC001`–`MSEC004`), 1-at-a-time validation boundary coverage runner, and SARIF v2.1.0 exporter for **any ASP.NET Core application** — with **zero third-party NuGet dependencies**.

## 1-Line Standalone Usage (Any ASP.NET Core App)

```csharp
using Muonroi.SecurityTesting;

[Fact]
public async Task Api_Should_Pass_Security_And_Validation_Audit()
{
    await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
    {
        options.SarifOutputPath = "artifacts/security-audit.sarif.json";
        options.BaselineFilePath = "security-baseline.json"; // optional, static MSEC002-004 only
    });
}
```

Or inspect the report directly without throwing:

```csharp
MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<Program>();
```

For reusable test suites with custom test services or `ISecurityDataSeeder` hooks, subclass `MuonroiSecuritySuiteBase<TEntryPoint>`:

```csharp
public sealed class OrdersApiSecuritySuite : MuonroiSecuritySuiteBase<Program>
{
    protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
    {
        options.SarifOutputPath = "artifacts/orders-security.sarif.json";
    }

    [Fact]
    public async Task FullAudit_ShouldHaveZeroBlockingFindings()
    {
        MSecurityAuditReport report = await ExecuteSecurityAuditAsync();
        AssertZeroBlockingFindings(report);
    }
}
```

## What Ships in Core (Zero Third-Party Dependencies)

- **In-Process Sandboxed Host (`MuonroiSecurityWebAppFactory<TEntryPoint>`)**: SQLite in-memory relational EF Core provider, deterministic `IDistributedCache`, and outbound `HttpClient` interceptor spy (`SandboxOutboundHttpSpy`).
- **5-Layer API Anatomy Scanner (`ApiAnatomyScanner`)**: Discovers controllers, minimal APIs, `[Authorize]`/`[AllowAnonymous]`/`[MPublicEndpoint]`, DataAnnotations, reflection-discovered FluentValidation rules (when present), and EF Core column constraints.
- **Static OWASP Policy Gate (`StaticPolicyAuditor`)**: Emits `MSEC001` (missing auth), `MSEC002` (direct entity exposure), `MSEC003` (DTO vs DB validation/pagination drift), and `MSEC004` (insecure runtime posture).
- **1-at-a-Time Boundary Runner (`ValidationCoverageRunner`)**: Mutates one field/parameter at a time and flags HTTP 5xx / unhandled crashes as non-baselinable runtime `MSEC003`.
- **Baseline & SARIF v2.1.0 (`SecurityBaselineStore`, `SarifReportWriter`)**: Time-bounded waivers for eligible static findings; never suppresses `MSEC001`, runtime crashes, or Enterprise findings.

## Optional Add-On Packages (Auto-Discovered)

Install any optional bridge package alongside `Muonroi.SecurityTesting` — no extra wiring required:

| Package | Purpose |
| --- | --- |
| `Muonroi.SecurityTesting.Extensions.Muonroi` | Auto-discovered `ISecurityHostCustomizer` wiring synchronous `Muonroi.Logging`, `IMessageRouter<T>` sandbox spy, and `IBackgroundJobScheduler` sandbox spy for Muonroi BuildingBlock hosts. |
| `Muonroi.SecurityTesting.Testcontainers` | Auto-discovered `ISecurityDatabaseContainerProvider` enabling `SecurityDatabaseProvider.PostgreSqlTestcontainer` and `SecurityDatabaseProvider.MsSqlTestcontainer`. |
| `Muonroi.SecurityTesting.Enterprise` | Auto-discovered `ISecuritySuiteEnterprisePlugin` adding 7-persona BOLA/BFLA (`MSEC101`–`MSEC103`), Mass Assignment (`MSEC104`), IAST SQL/SSRF/Leak sinks (`MSEC105`–`MSEC107`), and signed compliance evidence packs. |
