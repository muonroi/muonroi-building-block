# Quickstart: Muonroi.SecurityTesting on a Standard ASP.NET Core Multi-Tenant JWT API

This runnable sample demonstrates auditing a **standard ASP.NET Core HS256 JWT Bearer multi-tenant API** with **zero Muonroi Auth** — using `Microsoft.AspNetCore.Authentication.JwtBearer`, `StandardJwtAuthAdapter`, `SecurityAuditProfile.StandardAspNetCore`, and full SARIF + HTML + Auto-Reproducer reporting.

## What This Sample Demonstrates

| Endpoint | Security Control Implemented | Audited Rules |
| --- | --- | --- |
| `GET /api/health` | `[MPublicEndpoint("Liveness health check")]` | `MSEC001` |
| `GET /api/invoices`, `GET /api/invoices/{id:guid}`, `POST /api/invoices` | `[Authorize]` HS256 JWT Bearer (`ValidAlgorithms = [HS256]`), `jti` revocation check, `X-Tenant-Id` vs `tenant_id` claim middleware, strict tenant scoping | `MSEC001`, `MSEC003`, `MSEC101`, `MSEC103`, `MSEC104`, `MSEC111` |
| `GET /api/redirect` | Local-only relative URL validation (`Results.LocalRedirect`) rejecting external & protocol-relative hosts | `MSEC113` (Open Redirect + strict security headers) |
| `POST /api/files/upload` | Strict `.pdf` / `.png` allowlist, MIME match, double-extension & path-traversal rejection, UUID storage key | `MSEC109` (Path Traversal & Dangerous Upload) |

---

## Running `Muonroi.SecurityTesting` Against This App

Add a test project referencing `Muonroi.SecurityTesting` and `Quickstart.SecurityTesting.JwtMultiTenant.Api`, then run `AspNetSecurityAudit.RunAndAssertAsync<Program>` with `StandardJwtAuthAdapter` and `SecurityAuditProfile.StandardAspNetCore`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Auth;

public sealed class JwtMultiTenantSecurityAuditTests
{
    [Fact]
    public async Task JwtMultiTenantApi_ShouldPassAudit_AndExportSarifHtmlAndReproducers()
    {
        RevokedJwtTokenStore? revokedStore = null;

        await AspNetSecurityAudit.RunAndAssertAsync<Program>(
            configure: options =>
            {
                // StandardAspNetCore profile disables Muonroi-only diagnostics rules
                // while enforcing full multi-tenant JWT isolation and OWASP gates
                options.Profile = SecurityAuditProfile.StandardAspNetCore;
                options.EnforceStrictSecurityHeaders = true;

                options.AuthAdapter = new StandardJwtAuthAdapter
                {
                    SigningSecret = "Quickstart-JwtMultiTenant-HS256-Signing-Key-32Bytes!",
                    Issuer = "https://security-test.local",
                    Audience = "jwt-multitenant-api",
                    TenantClaimType = "tenant_id",
                    RoleClaimType = "role",
                    PermissionClaimType = "permissions",
                    TenantHeaderName = "X-Tenant-Id",
                    IsSingleTenant = false,
                    IncludeAlgNoneProbe = true,
                    RevokeCallback = (jti, expiresAt) => revokedStore?.Revoke(jti, expiresAt)
                };

                // Export all three developer & AppSec report formats
                options.SarifOutputPath = "artifacts/jwt-multitenant.sarif.json";
                options.HtmlReportOutputPath = "artifacts/jwt-multitenant.html";
                options.ReproducerOutputDirectory = "artifacts/jwt-multitenant-reproducers";
            },
            configureTestServices: services =>
            {
                // Capture the in-process revocation store so RevokedToken probes register live revocations
                revokedStore = new RevokedJwtTokenStore();
                services.AddSingleton(revokedStore);
            });
    }
}
```

## Run the Sample Locally

```bash
dotnet run --project samples/Quickstart.SecurityTesting.JwtMultiTenant/src/Quickstart.SecurityTesting.JwtMultiTenant.Api/Quickstart.SecurityTesting.JwtMultiTenant.Api.csproj
```
