using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 2, Step 1 Enterprise integration tests verifying that:
/// 1. Full Enterprise audit (<c>StatefulCrudAttackRunner</c>, business-logic packs, extended IAST probes,
///    and OSS phases) enforces <c>PerRequestTimeout</c>, records <c>NotEvaluated</c> (<c>RequestTimedOut</c>),
///    and hits a never-answering endpoint at most once across all passes.
/// 2. External calls bypassing <c>IHttpClientFactory</c> inside an Enterprise-audited app are blocked in-process
///    and surfaced in <see cref="MSecurityAuditReport.BlockedOutboundExternalCalls"/> with a named reason.
/// </summary>
public sealed class Aspect2Step1EnterpriseTimeoutTests
{
    private const string JwtSigningSecret = "Aspect2Step1EnterpriseTestJwtSigningSecretKey_2026!";

    [Fact]
    public async Task EnterpriseAudit_NeverAnsweringEndpoint_TimesOutOnce_EmitsRequestTimedOut_AndSkipsSubsequentPasses()
    {
        int hungHits = 0;
        int healthyHits = 0;

        await using Step1EnterpriseHost host = await Step1EnterpriseHost.StartAsync(
            configureOptions: opts =>
            {
                opts.ExportComplianceEvidencePack = false;
                opts.EnableBusinessLogicScenarioPacks = true;
                opts.EnableExtendedIastSinkProbes = true;
                opts.PerRequestTimeout = TimeSpan.FromMilliseconds(300);
            },
            mapEndpoints: app =>
            {
                app.MapGet("/api/v1/server/check-for-updates", async (HttpContext http) =>
                {
                    Interlocked.Increment(ref hungHits);
                    await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
                    return Results.Ok(new { version = "never" });
                });

                app.MapGet("/api/v1/server/ping", () =>
                {
                    Interlocked.Increment(ref healthyHits);
                    return Results.Ok(new { alive = true });
                });
            });

        SecurityAuditOrchestrator orchestrator = new();
        MuonroiSecurityTestOptions ossOptions = new()
        {
            EnableBoundaryValidationRunner = true,
            EnableEnterprisePluginIfRegistered = true,
            EnableDeepRuntimeSimulation = true,
            EnableAdaptiveRandomWalk = false,
            EnableCoverageGuidedFuzzing = true,
            MaxCoverageFuzzIterations = 6,
            PerRequestTimeout = TimeSpan.FromMilliseconds(300)
        };

        Stopwatch sw = Stopwatch.StartNew();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(host, ossOptions);
        sw.Stop();

        sw.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(25),
            "a stalled endpoint must not stall the Enterprise + OSS audit");

        Volatile.Read(ref hungHits).Should().Be(
            2,
            "with default MaxTimeoutsPerEndpoint=2 (1 cold-start retry), GET /api/v1/server/check-for-updates must be skipped across all remaining OSS and Enterprise passes after 2 total timeouts");

        Volatile.Read(ref healthyHits).Should().BeGreaterThan(
            0,
            "healthy endpoints must continue to be audited normally");

        report.OracleVerifications.Should().Contain(
            v => string.Equals(v.EndpointId, "GET /api/v1/server/check-for-updates", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnterpriseAudit_RawSocketsHttpHandlerOutboundCall_IsBlockedAndReportedWithNamedReason()
    {
        SandboxOutboundHttpSpy outboundSpy = new();

        await using Step1EnterpriseHost host = await Step1EnterpriseHost.StartAsync(
            configureOptions: opts =>
            {
                opts.ExportComplianceEvidencePack = false;
                opts.EnableBusinessLogicScenarioPacks = false;
                opts.EnableExtendedIastSinkProbes = false;
                opts.PerRequestTimeout = TimeSpan.FromSeconds(5);
            },
            configureServices: services =>
            {
                services.AddSingleton(outboundSpy);
            },
            mapEndpoints: app =>
            {
                app.MapGet("/api/v1/server/check-external", async () =>
                {
                    using SocketsHttpHandler rawHandler = new();
                    using HttpClient rawClient = new(rawHandler);
                    try
                    {
                        using HttpResponseMessage _ = await rawClient.GetAsync("https://plus.enterprise-bypass-test.invalid/api/version");
                        return Results.Ok(new { blocked = false });
                    }
                    catch (HttpRequestException)
                    {
                        return Results.Ok(new { blocked = true });
                    }
                });
            });

        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = outboundSpy.AttemptedRequests;

        SecurityAuditOrchestrator orchestrator = new();
        MuonroiSecurityTestOptions ossOptions = new()
        {
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = true,
            EnableDeepRuntimeSimulation = false,
            PerRequestTimeout = TimeSpan.FromSeconds(5)
        };

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(host, ossOptions);

        report.BlockedOutboundExternalCalls.Should().Contain(
            c => c.RequestUri.Contains("plus.enterprise-bypass-test.invalid/api/version", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(c.Reason, ProcessOutboundHttpGuard.BypassedHttpClientFactoryBlockReason, StringComparison.Ordinal));
    }

    private sealed class Step1EnterpriseHost : IAsyncDisposable, ISecurityTestHostContext
    {
        private readonly WebApplication _app;

        private Step1EnterpriseHost(WebApplication app)
        {
            _app = app;
        }

        public IServiceProvider Services => _app.Services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<Step1EnterpriseHost> StartAsync(
            Action<WebApplication> mapEndpoints,
            Action<EnterpriseSecurityAuditOptions>? configureOptions = null,
            Action<IServiceCollection>? configureServices = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();

            SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes(JwtSigningSecret));
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(jwt =>
                {
                    jwt.MapInboundClaims = false;
                    jwt.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = "muonroi-step1-test",
                        ValidateAudience = true,
                        ValidAudience = "muonroi-step1-test",
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = signingKey,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero
                    };
                });

            builder.Services.AddAuthorization();
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddHttpClient();
            builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
                LicenseTier.Enterprise,
                [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));

            configureServices?.Invoke(builder.Services);

            builder.Services.AddMuonroiSecurityTestingEnterprise(opts =>
            {
                opts.DefaultJwtIssuer = "muonroi-step1-test";
                opts.DefaultJwtAudience = "muonroi-step1-test";
                opts.FallbackSymmetricKey = JwtSigningSecret;
                opts.ExportComplianceEvidencePack = false;
                configureOptions?.Invoke(opts);
            });

            WebApplication app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            mapEndpoints(app);

            await app.StartAsync();
            return new Step1EnterpriseHost(app);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
