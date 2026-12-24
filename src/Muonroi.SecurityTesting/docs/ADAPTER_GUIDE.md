# Authentication Adapter & Zero-Noise Configuration Guide

`Muonroi.SecurityTesting` audits **any ASP.NET Core authentication architecture** without requiring Muonroi Auth, `[Authorize]`-only metadata, or numeric permission bitmasks.

Use the 5-minute copy-paste recipe below that matches your application.

---

## Quick Reference: Eliminating False Positives

Before picking an adapter, understand the three zero-noise mechanisms built into `MuonroiSecurityTestOptions`:

1. **`SecurityAuditProfile`**:
   - `SingleTenant` — disables tenant-claim `MSEC004`, `TenantHeaderClaimMismatch`, and cross-tenant BOLA probes.
   - `StandardAspNetCore` — suppresses Muonroi-only diagnostics rules when Muonroi diagnostics are not registered.
   - `MuonroiEnterprise` — full Muonroi multi-tenant + diagnostics + bitmask posture (default).
2. **Custom Auth Metadata & Middleware Recognition** (prevents static `MSEC001` noise):
   - `options.RecognizedAuthAttributeNames.Add("RequireSession")` — matches full name, short name (`RequireSessionAttribute`), or suffix-trimmed name (`RequireSession`), case-insensitively.
   - `options.RecognizedAuthFilterTypeNames.Add("SessionAuthorizationFilter")` — matches custom MVC `IAuthorizationFilter` / `IAsyncAuthorizationFilter` / action filters.
   - `options.GlobalAuthMiddlewareEnabled = true` — marks all endpoints without `[AllowAnonymous]` or `[MPublicEndpoint]` as middleware-protected.
3. **Live Behavioral `MSEC001` Verification (`EnableBehavioralAuthVerification = true`, default)**:
   - Even if you forget to register custom middleware or attributes, `SecurityAuditOrchestrator` sends an anonymous HTTP probe to every static `MSEC001` candidate (except `[AllowAnonymous]`).
   - If your middleware rejects the anonymous call with `401 Unauthorized` or `403 Forbidden`, the finding is automatically downgraded to `MSecuritySeverity.Info` with `IsBehavioralVerified = true` (non-blocking). Truly open endpoints returning `200`/`204` remain `Critical` blocking failures!
4. **Unsupported Persona Signaling (`SecurityAuthEnvelope.Unsupported(...)`)**:
   - Adapters explicitly declare which `SecurityPersonaDescriptor` personas apply via `SupportsPersona(...)` and `SecurityAuthEnvelope.Unsupported(persona, reason)`. Inapplicable probes (e.g., JWT `alg: none` on Cookie or API Key apps) are skipped cleanly with zero noise.

---

## 1. Custom Cookie/Session Middleware App

Ideal for ASP.NET Core apps using custom cookie-session middleware (`sid`, `.AspNetCore.Cookies`, BFF sessions, or custom `RequireSession` attributes) with zero `[Authorize]` attributes.

```csharp
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Auth;

[Fact]
public async Task CookieSessionApi_ShouldPassSecurityAudit_WithZeroFalsePositives()
{
    await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
    {
        // Single-tenant profile disables cross-tenant BOLA and tenant-claim MSEC004 checks
        options.Profile = SecurityAuditProfile.SingleTenant;

        // Option A: Declare global cookie middleware explicitly (zero static MSEC001 noise)
        options.GlobalAuthMiddlewareEnabled = true;

        // Option B: Or register custom attribute/filter names instead of global middleware:
        // options.RecognizedAuthAttributeNames.Add("RequireSession");
        // options.RecognizedAuthFilterTypeNames.Add("CustomSessionAuthFilter");

        // Behavioral verification (true by default) also confirms anonymous callers get 401/403
        options.EnableBehavioralAuthVerification = true;

        options.AuthAdapter = new CookieSessionAuthAdapter
        {
            CookieName = "sid",
            IsSingleTenant = true,
            TenantHeaderName = null,

            // Static pre-seeded cookies OR dynamic sign-in via SessionResolverAsync:
            SessionResolverAsync = async (req, ct) =>
            {
                if (req.HttpClient is null)
                {
                    return null;
                }

                using HttpResponseMessage loginResp = await req.HttpClient.PostAsJsonAsync(
                    "/api/auth/login",
                    new { username = req.UserId, password = "dev-password" },
                    ct);

                if (!loginResp.IsSuccessStatusCode
                    || !loginResp.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies))
                {
                    return null;
                }

                string? sidHeader = cookies.FirstOrDefault(c => c.StartsWith("sid=", StringComparison.Ordinal));
                return sidHeader?.Split(';', 2)[0]["sid=".Length..];
            },

            // Optional persona cookies for BOLA, expiration, revocation, and CSRF checks:
            IntraTenantOtherUserCookieValue = "seeded-user-b-session-id",
            ExpiredCookieValue = "seeded-expired-session-id",
            RevokedCookieValue = "seeded-revoked-session-id",
            // ForgedCookieValue = "tampered-sid", // omit to skip JWT alg:none probe cleanly
            CsrfHeaderName = "X-CSRF-Token",
            CsrfTokenValue = "test-csrf-token"
        };

        options.SarifOutputPath = "artifacts/cookie-session.sarif.json";
        options.HtmlReportOutputPath = "artifacts/cookie-session.html";
    });
}
```

> **Runnable Example**: See [samples/Quickstart.SecurityTesting.CookieSession](../../../samples/Quickstart.SecurityTesting.CookieSession/README.md).

---

## 2. Standard ASP.NET Core JWT Bearer (Auth0 / Keycloak / ASP.NET Identity)

`StandardJwtAuthAdapter` mints real HS256 JWT tokens using pure .NET `HMACSHA256` and `Utf8JsonWriter` with **zero third-party dependencies** and **no Muonroi permission bitmask**.

For Auth0/Keycloak apps that normally validate RS256 JWKS in production, override `JwtBearerOptions` inside `configureTestServices` to trust the test symmetric signing key (while keeping issuer, audience, lifetime, role, and tenant claim checks identical to production):

```csharp
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Auth;

[Fact]
public async Task StandardJwtApi_ShouldPassSecurityAudit()
{
    const string testSigningSecret = "StandardJwt-Test-Signing-Key-At-Least-32-Bytes!!";
    const string testIssuer = "https://auth.example.com";
    const string testAudience = "orders-api";

    HashSet<string> revokedJtis = new(StringComparer.Ordinal);

    await AspNetSecurityAudit.RunAndAssertAsync<Program>(
        configure: options =>
        {
            options.Profile = SecurityAuditProfile.StandardAspNetCore;
            options.AuthAdapter = new StandardJwtAuthAdapter
            {
                SigningSecret = testSigningSecret,
                Issuer = testIssuer,
                Audience = testAudience,

                // Map to your IdP's claim names (Auth0 org_id, Keycloak realm roles, etc.)
                TenantClaimType = "tenant_id",        // set null + IsSingleTenant = true for single-tenant
                RoleClaimType = "role",
                PermissionClaimType = "permissions",
                TenantHeaderName = "X-Tenant-Id",
                IsSingleTenant = false,
                IncludeAlgNoneProbe = true,           // verifies alg:none tokens are rejected
                DefaultOwnerRoles = ["User"],
                AdditionalClaims = new Dictionary<string, string>
                {
                    ["scope"] = "orders.read orders.write"
                },

                // Wire into your host's revocation store to enable RevokedToken (MSEC101) probing:
                RevokeCallback = (jti, _) => revokedJtis.Add(jti)
            };

            options.SarifOutputPath = "artifacts/jwt-api.sarif.json";
            options.HtmlReportOutputPath = "artifacts/jwt-api.html";
            options.ReproducerOutputDirectory = "artifacts/jwt-reproducers";
        },
        configureTestServices: services =>
        {
            // Optional: For Auth0/Keycloak RS256 apps, swap only the signing key in-process:
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
            {
                jwt.Authority = null;
                jwt.MetadataAddress = string.Empty;
                jwt.TokenValidationParameters.ValidIssuer = testIssuer;
                jwt.TokenValidationParameters.ValidAudience = testAudience;
                jwt.TokenValidationParameters.IssuerSigningKey =
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(testSigningSecret));
                jwt.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.HmacSha256];
            });
        });
}
```

> **Enterprise Note**: When using `Muonroi.SecurityTesting.Enterprise` with `StandardJwtAuthAdapter`, the runner automatically uses your configured `options.AuthAdapter`. If you instead use `PersonaTokenMinter` against a non-Muonroi JWT host, set `EmitMuonroiPermissionBitmask = false` and configure `CustomTenantClaimType`, `CustomRoleClaimType`, and `CustomPermissionClaimType` on `EnterpriseSecurityAuditOptions`.
>
> **Runnable Example**: See [samples/Quickstart.SecurityTesting.JwtMultiTenant](../../../samples/Quickstart.SecurityTesting.JwtMultiTenant/README.md).

---

## 3. API Key Microservices (Header or Query String)

`ApiKeyAuthAdapter` supports both HTTP header keys (default `X-Api-Key`) and query-string keys (`QueryParameterName = "api_key"`). It automatically marks `TamperedAlgorithm` and any unconfigured persona keys as unsupported (`IsSupported = false`) to eliminate inapplicable-probe noise.

### Header-Based API Key (Default `X-Api-Key`)

```csharp
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Auth;

[Fact]
public async Task InternalApiKeyService_ShouldPassSecurityAudit()
{
    await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
    {
        options.Profile = SecurityAuditProfile.StandardAspNetCore;
        options.RecognizedAuthAttributeNames.Add("RequireApiKey");

        options.AuthAdapter = new ApiKeyAuthAdapter
        {
            HeaderName = "X-Api-Key",
            TenantHeaderName = "X-Tenant-Id",
            IsSingleTenant = false,
            ValidOwnerKey = "key_tenantA_owner_live_001",
            InsufficientScopeKey = "key_tenantA_readonly_002",
            CrossTenantKey = "key_tenantB_attacker_003",
            IntraTenantOtherUserKey = "key_tenantA_other_user_004",
            ExpiredKey = "key_expired_005",
            RevokedKey = "key_revoked_006"
        };
    });
}
```

### Query-Parameter API Key (Single-Tenant)

```csharp
options.Profile = SecurityAuditProfile.SingleTenant;
options.AuthAdapter = new ApiKeyAuthAdapter
{
    QueryParameterName = "api_key",
    IsSingleTenant = true,
    TenantHeaderName = null,
    ValidOwnerKey = "svc_single_tenant_valid_key",
    RevokedKey = "svc_single_tenant_revoked_key"
};
```

---

## 4. Completely Bespoke Auth in 5 Lines (`DelegateAuthAdapter`)

For custom HMAC request signing, mTLS client-certificate headers (`X-Client-Cert-Thumbprint`), gateway identity headers, or opaque tokens, wire `DelegateAuthAdapter` in 5 lines. Return `SecurityAuthEnvelope.Unsupported(persona, reason)` for personas that do not exist in your auth model:

```csharp
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Auth;

options.Profile = SecurityAuditProfile.StandardAspNetCore;
options.GlobalAuthMiddlewareEnabled = true;

options.AuthAdapter = new DelegateAuthAdapter(
    schemeName: "CustomGatewayHmac",
    authenticate: req => req.Persona switch
    {
        SecurityPersonaDescriptor.Anonymous => SecurityAuthEnvelope.Anonymous(),
        SecurityPersonaDescriptor.AuthorizedOwner => new SecurityAuthEnvelope
        {
            Persona = req.Persona,
            TenantHeaderName = "X-Org-Id",
            TenantHeaderValue = req.HeaderTenantId ?? req.TenantId,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-User-Id"] = req.UserId,
                ["X-Gateway-Sig"] = ComputeGatewayHmac(req.UserId, req.TenantId)
            },
            SubjectUserId = req.UserId,
            ClaimTenantId = req.TenantId
        },
        SecurityPersonaDescriptor.CrossTenantAttacker => new SecurityAuthEnvelope
        {
            Persona = req.Persona,
            TenantHeaderName = "X-Org-Id",
            TenantHeaderValue = req.TenantId,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-User-Id"] = req.UserId,
                ["X-Gateway-Sig"] = ComputeGatewayHmac(req.UserId, req.TenantId)
            },
            SubjectUserId = req.UserId,
            ClaimTenantId = req.TenantId
        },
        // Eliminate noise for personas not modeled by your gateway scheme:
        _ => SecurityAuthEnvelope.Unsupported(
            req.Persona,
            $"CustomGatewayHmac does not model persona '{req.Persona}'.")
    },
    supportsPersona: persona => persona is
        SecurityPersonaDescriptor.Anonymous or
        SecurityPersonaDescriptor.AuthorizedOwner or
        SecurityPersonaDescriptor.CrossTenantAttacker);
```

> `DelegateAuthAdapter` also provides an async constructor `(string schemeName, Func<SecurityPersonaAuthRequest, CancellationToken, Task<SecurityAuthEnvelope>> authenticateAsync, Func<SecurityPersonaDescriptor, bool>? supportsPersona = null)` when credential issuance requires an asynchronous call (such as hitting an in-process token endpoint via `req.HttpClient`).

---

## 5. Muonroi BuildingBlock Enterprise Hosts

For services built on Muonroi BuildingBlock (`Muonroi.Auth`, `Muonroi.Tenancy`, `Muonroi.Mediator`, `Muonroi.Logging`, `Muonroi.RuleEngine`), install:

- `Muonroi.SecurityTesting` (core OSS runner)
- `Muonroi.SecurityTesting.Extensions.Muonroi` (auto-discovered `MuonroiSecurityHostCustomizer`)
- `Muonroi.SecurityTesting.Enterprise` (auto-discovered `ISecuritySuiteEnterprisePlugin` with 7+1 persona `PersonaTokenMinter`, BOLA/BFLA/Mass Assignment, deep IAST sinks, business-logic packs, and SHA-256 Compliance Evidence Pack)

Both add-on packages are **auto-discovered** by `MuonroiSecurityWebAppFactory<TEntryPoint>` — you only customize options when needed:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Options;

public sealed class BillingEnterpriseSecuritySuite : MuonroiSecuritySuiteBase<Program>
{
    protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
    {
        options.Profile = SecurityAuditProfile.MuonroiEnterprise;
        options.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
        options.SarifOutputPath = "artifacts/billing-enterprise.sarif.json";
        options.HtmlReportOutputPath = "artifacts/billing-enterprise.html";
        options.ReproducerOutputDirectory = "artifacts/billing-reproducers";
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        // Optional: seed domain entities owned by Tenant A / User A before BOLA/BFLA probes
        services.AddSingleton<ISecurityDataSeeder, BillingSecurityDataSeeder>();

        // Optional: customize Enterprise options (defaults work automatically via auto-wire)
        services.AddMuonroiSecurityTestingEnterprise(enterprise =>
        {
            enterprise.ExportComplianceEvidencePack = true;
            enterprise.EvidenceOutputDirectory = "artifacts/compliance";
            enterprise.RaceConditionBurstSize = 8;
            enterprise.EnableBusinessLogicScenarioPacks = true;
            enterprise.EnableExtendedIastSinkProbes = true;
        });
    }

    [Fact]
    public async Task FullEnterpriseAudit_ShouldPass_AndProduceTamperEvidentPack()
    {
        MSecurityAuditReport report = await ExecuteSecurityAuditAsync();

        AssertZeroBlockingFindings(report);

        // Verify cryptographic SHA-256 hash chain on the exported compliance evidence pack
        Assert.False(string.IsNullOrWhiteSpace(report.EvidencePackFilePath));
        bool valid = SecurityComplianceEvidenceExporter.VerifyEvidencePack(
            report.EvidencePackFilePath ?? string.Empty,
            out string? error);
        Assert.True(valid, error);
    }
}
```

### What `Muonroi.SecurityTesting.Extensions.Muonroi` Auto-Wires
- Replaces async `LogBackgroundProcessor` / `DiskBufferStore` with synchronous `AddMuonroiLogging(useAsyncQueue: false)` so every `IMLog<T>` event is captured deterministically during `MSEC107` leak inspection.
- Replaces `IMessageRouter<T>` with `SandboxMessageRouterSpy<T>` and `IBackgroundJobScheduler` with `MuonroiSandboxBackgroundJobScheduler` so BFLA side-effect checks (`MSEC102`) never reach external RabbitMQ/Kafka/Hangfire brokers.
