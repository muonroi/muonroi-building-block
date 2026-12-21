# Quickstart: Muonroi.SecurityTesting on a Custom Cookie/Session ASP.NET Core API

This runnable sample demonstrates auditing a **plain ASP.NET Core Minimal API** with **zero Muonroi Auth** and **zero third-party NuGet dependencies** — referencing only `Muonroi.SecurityTesting.Abstractions` for `[MPublicEndpoint]` and `[MOwnerScoped]`.

## What This Sample Demonstrates

| Endpoint | Security Control Implemented | Audited Rules |
| --- | --- | --- |
| `GET /api/health` | `[MPublicEndpoint("Liveness health check")]` | `MSEC001` |
| `POST /api/auth/login` | Issues `HttpOnly`, `SameSite=Strict` `sid` cookie | `MSEC001`, `MSEC003`, `MSEC111` |
| `GET /api/notes`, `GET /api/notes/{id:guid}`, `POST /api/notes` | Custom `sid` cookie middleware + `[MOwnerScoped]` owner check (`403` on cross-user access) | `MSEC001` (behavioral), `MSEC003`, `MSEC103`, `MSEC111` |
| `POST /api/coupons/redeem` | `SemaphoreSlim`-guarded single-use redemption (`200` once, `409` on replay/race) | `MSEC201` (TOCTOU burst) |
| `POST /api/webhooks/stripe` | Constant-time `HMACSHA256` signature verification + 5-minute replay window | `MSEC203` (unsigned / forged / stale replay) |
| `POST /api/orders/batch` | Hard 50-item maximum batch cap (`400 BadRequest` on oversized arrays) | `MSEC205` (250-item bulk amplification) |

---

## Running `Muonroi.SecurityTesting` Against This App

Add a test project referencing `Muonroi.SecurityTesting` and `Quickstart.SecurityTesting.CookieSession.Api`, then run `AspNetSecurityAudit.RunAndAssertAsync<Program>` with `CookieSessionAuthAdapter` and `SecurityAuditProfile.SingleTenant`:

```csharp
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Scenarios;

public sealed class CookieSessionSecurityAuditTests
{
    [Fact]
    public async Task CookieSessionApi_ShouldPassFullSecurityAudit_WithZeroFalsePositives()
    {
        ISecurityAttackScenario couponRaceScenario = SecurityScenarioBuilder
            .Create("CouponSingleUseBurst", MSecurityRuleIds.MSEC201)
            .AddConcurrentBurst(
                concurrency: 8,
                method: HttpMethod.Post,
                relativeUri: "/api/coupons/redeem",
                persona: SecurityPersonaDescriptor.AuthorizedOwner,
                jsonBodyFactory: _ => """{"code":"LAUNCH-2026"}""")
            .Build();

        await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
        {
            // Single-tenant profile suppresses cross-tenant checks and tenant-claim MSEC004
            options.Profile = SecurityAuditProfile.SingleTenant;

            // Declare global custom cookie middleware (or omit and rely on EnableBehavioralAuthVerification = true)
            options.GlobalAuthMiddlewareEnabled = true;
            options.EnableBehavioralAuthVerification = true;
            options.EnforceStrictSecurityHeaders = true;

            options.AuthAdapter = new CookieSessionAuthAdapter
            {
                CookieName = "sid",
                IsSingleTenant = true,
                TenantHeaderName = null,
                ValidOwnerCookieValue = "sid-owner-user-a",
                IntraTenantOtherUserCookieValue = "sid-other-user-b",
                ExpiredCookieValue = "sid-expired",
                RevokedCookieValue = "sid-revoked"
            };

            // Add custom domain TOCTOU burst scenario alongside built-in MSEC203 & MSEC205 packs
            options.CustomScenarios.Add(couponRaceScenario);

            options.SarifOutputPath = "artifacts/cookie-session-audit.sarif.json";
            options.HtmlReportOutputPath = "artifacts/cookie-session-audit.html";
            options.ReproducerOutputDirectory = "artifacts/cookie-session-reproducers";
        });
    }
}
```

## Run the Sample Locally

```bash
dotnet run --project samples/Quickstart.SecurityTesting.CookieSession/src/Quickstart.SecurityTesting.CookieSession.Api/Quickstart.SecurityTesting.CookieSession.Api.csproj
```
