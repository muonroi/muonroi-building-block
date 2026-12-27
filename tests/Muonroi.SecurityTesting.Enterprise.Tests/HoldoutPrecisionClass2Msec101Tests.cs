using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Auth.Jwt;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Precision Class 2 (<c>MSEC101</c>): verifies that:
/// <list type="number">
/// <item>Public-by-design auth-flow, OpenAPI document, and front-end catch-all routes emit zero <c>MSEC101</c> Critical findings.</item>
/// <item>On ANY endpoint that accepts <c>Anonymous</c> (no credentials) with HTTP 2xx, accepting
/// <c>ExpiredToken</c>/<c>TamperedAlgorithm</c>/<c>RevokedToken</c> with HTTP 2xx is NOT broken authentication —
/// zero token-lifecycle <c>MSEC101</c> Critical findings, recorded as <c>NotEvaluated: PublicEndpointAcceptsAnonymous</c>.</item>
/// <item>On a genuinely <c>[Authorize]</c>-protected endpoint where <c>Anonymous</c> is rejected (401) and
/// <c>ExpiredToken</c> is accepted (200), <c>MSEC101</c> Critical is STILL reported.</item>
/// </list>
/// </summary>
public sealed class HoldoutPrecisionClass2Msec101Tests
{
    private const string SigningSecret = "precision-class2-test-hmac-sha256-signing-secret-key-64-bytes!!";
    private const string JwtIssuer = "https://precision-class2.local";
    private const string JwtAudience = "precision-class2-api";

    [Fact]
    public async Task Class2_Msec101_SuppressesTokenLifecycleCriticalWhenAnonymousAccepted_AndSkipsPublicByDesignRoutes()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = JwtIssuer,
                    ValidateAudience = true,
                    ValidAudience = JwtAudience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningSecret)),
                    // Intentional broken auth vulnerability for protected endpoints: expired tokens accepted!
                    ValidateLifetime = false,
                    ClockSkew = TimeSpan.Zero
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<ITokenRevocationStore, SimpleRevocationStore>();
        builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
            LicenseTier.Enterprise,
            [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));
        builder.Services.AddMuonroiSecurityTestingEnterprise(opts =>
        {
            opts.ExportComplianceEvidencePack = false;
            opts.EnableBusinessLogicScenarioPacks = false;
            opts.EnableExtendedIastSinkProbes = false;
        });

        await using WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapGet("/account/login", () => Results.Ok(new { page = "login" }));
        app.MapPost("/account/register", () => Results.Ok(new { page = "register" }));
        app.MapGet("/swagger/v1/swagger.json", () => Results.Ok(new { openapi = "3.0.1" }));
        app.MapGet("/{*slug}", (string? slug) => Results.Ok(new { page = slug ?? "home" }));
        app.MapGet("/cms/public-feed", () => Results.Ok(new { items = new[] { "hello" } }));
        app.MapGet("/api/protected/secrets", (HttpContext http) =>
            http.User.Identity?.IsAuthenticated == true
                ? Results.Ok(new { secret = "classified" })
                : Results.Unauthorized())
            .RequireAuthorization();

        await app.StartAsync();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(
            app.Services,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });

        ISecuritySuiteEnterprisePlugin plugin = app.Services.GetRequiredService<ISecuritySuiteEnterprisePlugin>();
        SimpleHostContext hostContext = new(app);
        MSecurityEnterpriseRunResult result = await plugin.ExecuteEnterpriseAuditAsync(hostContext, graph);

        await app.StopAsync();

        // 1. Auth-flow, OpenAPI document, and front-end catch-all routes -> 0 MSEC101 findings across all personas.
        result.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && (f.EndpointId.Contains("/account/login", StringComparison.OrdinalIgnoreCase)
                || f.EndpointId.Contains("/account/register", StringComparison.OrdinalIgnoreCase)
                || f.EndpointId.Contains("/swagger/v1/swagger.json", StringComparison.OrdinalIgnoreCase)
                || f.EndpointId.Contains("{*slug}", StringComparison.OrdinalIgnoreCase)));

        // 2. Unrecognized custom public route GET /cms/public-feed (accepts Anonymous 200 AND bad tokens 200):
        // ExpiredToken, TamperedAlgorithm, and RevokedToken MUST NOT emit MSEC101 Critical, and MUST record
        // NotEvaluated with Reason = PublicEndpointAcceptsAnonymous.
        result.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && f.EndpointId == "GET /cms/public-feed"
            && (f.Message.Contains("ExpiredToken", StringComparison.Ordinal)
                || f.Message.Contains("TamperedAlgorithm", StringComparison.Ordinal)
                || f.Message.Contains("RevokedToken", StringComparison.Ordinal)));

        result.OracleVerifications.Should().NotBeNull();
        result.OracleVerifications!.Should().Contain(v =>
            v.RuleId == MSecurityRuleIds.MSEC101
            && v.EndpointId == "GET /cms/public-feed"
            && v.Persona == nameof(SecurityPersonaDescriptor.ExpiredToken)
            && v.Outcome == "NotEvaluated"
            && v.Reason == "PublicEndpointAcceptsAnonymous");

        // 3. Protected [Authorize] endpoint where Anonymous gets 401 and ExpiredToken gets 200 (ValidateLifetime=false):
        // MUST STILL emit MSEC101 Critical for ExpiredToken (zero false negatives on real broken auth!).
        result.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && f.Severity == MSecuritySeverity.Critical
            && f.EndpointId == "GET /api/protected/secrets"
            && f.Message.Contains("ExpiredToken", StringComparison.Ordinal));
    }

    private sealed class SimpleHostContext(WebApplication app) : ISecurityTestHostContext
    {
        public IServiceProvider Services => app.Services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => app.GetTestClient();
    }

    private sealed class SimpleRevocationStore : ITokenRevocationStore
    {
        private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);

        public void Revoke(string jti, DateTime expiresAt) => _revoked.Add(jti);

        public bool IsRevoked(string jti) => _revoked.Contains(jti);
    }
}
