using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave29eZ1Z2Z3Z4Tests
{
    private const string SharedSigningSecret = "Wave29e-Z1Z2Z3Z4-Signing-Secret-Key-At-Least-32-Bytes!";

    private static readonly HashSet<string> AttackerPersonaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(SecurityPersonaDescriptor.CrossTenantAttacker),
        nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
        nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
    };

    // =========================================================================
    // Z1 (P0) — Scoped per-(Persona, ResourceFamily) Capability Verification
    // =========================================================================

    [Fact]
    public async Task Z1_PartialBrokenAttacker_CanCall0SqlSelfEndpoint_Gets403OnBusinessApis_ZeroFalsePass_AndRendersCapabilityMatrix()
    {
        Z1TestAuthAdapter authAdapter = new(partialMissingTenantOnAttackers: true);
        await using MuonroiSecurityWebAppFactory<Z1AppStartup> factory = CreateZ1Factory(guarded: false);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 6,
            EnableGrpcServerSimulation = false,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            SimulationSeed = 0x29E1_0001_0000_0001UL,
            MaxSimulationRequests = 350
        };

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, opts);

        List<SecurityOracleVerificationRecord> attackerRecords = report.OracleVerifications
            .Where(static v => AttackerPersonaNames.Contains(v.Persona))
            .ToList();

        attackerRecords.Should().NotBeEmpty("Attacker chains must emit explicit ledger records");
        attackerRecords
            .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Z1: partial-broken attackers that only pass a 0-SQL self endpoint MUST emit ZERO false Pass verdicts across C3/C7/C8/TierA");

        attackerRecords.Should().Contain(
            static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("ProbedEndpoint=", StringComparison.OrdinalIgnoreCase),
            "Z1: unproven attacker capability must emit NotEvaluated: AttackerCapabilityUnproven with ProbedEndpoint details");

        report.Coverage.PersonaResourceCapabilities.Should().NotBeNullOrEmpty();
        report.Coverage.PersonaResourceCapabilities.Should().Contain(
            static c => AttackerPersonaNames.Contains(c.Persona)
                && !c.IsCapable
                && c.ObservedStatusCode == StatusCodes.Status403Forbidden
                && string.Equals(c.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase));

        // SARIF includes personaResourceCapabilities
        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement capsProp = doc.RootElement
            .GetProperty("runs")[0]
            .GetProperty("properties")
            .GetProperty("personaResourceCapabilities");
        capsProp.ValueKind.Should().Be(JsonValueKind.Array);
        capsProp.GetArrayLength().Should().BeGreaterThan(0);

        // HTML includes "Persona × Resource Capability Matrix" right after Persona Operational Health
        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        html.Should().Contain("Persona &times; Resource Capability Matrix");
        html.Should().Contain("persona-resource-capability-table");
        html.Should().Contain("AttackerCapabilityUnproven");

        int healthIdx = html.IndexOf("sec-persona-health", StringComparison.Ordinal);
        int capIdx = html.IndexOf("sec-persona-capabilities", StringComparison.Ordinal);
        int findingsIdx = html.IndexOf("Detailed Findings", StringComparison.Ordinal);
        healthIdx.Should().BeGreaterThan(0);
        capIdx.Should().BeGreaterThan(healthIdx, "Capability Matrix must appear immediately after Persona Operational Health");
        findingsIdx.Should().BeGreaterThan(capIdx, "Capability Matrix must appear before Detailed Findings");
    }

    [Fact]
    public async Task Z1_HealthyAttackers_With0SqlSelfEndpointPresent_EmitLegitimatePassAndCapableMatrix()
    {
        Z1TestAuthAdapter authAdapter = new(partialMissingTenantOnAttackers: false);
        await using MuonroiSecurityWebAppFactory<Z1AppStartup> factory = CreateZ1Factory(guarded: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29E1_0002_0000_0002UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 4,
            MaxSimulationRequests = 350
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && v.Outcome == "Pass",
            "Healthy CrossTenantAttacker must still emit legitimate Pass verdicts");

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && v.Outcome == "Pass"
                && (v.Details ?? string.Empty).Contains("ChainType=C7", StringComparison.OrdinalIgnoreCase),
            "Healthy InsufficientPermissionOrRole that can call a tenant-scoped business API must still emit legitimate C7 Pass");

        result.PersonaResourceCapabilities.Should().NotBeNullOrEmpty();
        result.PersonaResourceCapabilities.Should().Contain(
            static c => c.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && c.IsCapable
                && (c.TenantScopeProof == "SqlTenantPredicate" || c.TenantScopeProof == "SqlTenantTable"),
            "Healthy InsufficientPermissionOrRole capability must carry SQL tenant-scope proof");
    }

    // =========================================================================
    // Z2 (P0) — Undeclared C5 SQL Read+Write Table Match Must NOT Emit Critical
    // =========================================================================

    [Fact]
    public async Task Z2_NoLogoutRoute_AuthReadsActivityTable_UndeclaredEmitsZeroCritical_AndNotEvaluatedRevocationNotProven()
    {
        Z2TestAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Z2AppStartup> factory = CreateZ2Factory(includeSignOutRoute: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29E2_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 140
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        result.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical || string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase),
            "Z2: app with NO logout route whose auth middleware reads Activities written by heartbeat must emit ZERO Critical CWE-613");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationNotProven"
                && (v.Details ?? string.Empty).Contains("DeclaredTokenRevocationEndpoint=False", StringComparison.Ordinal)
                && (v.Details ?? string.Empty).Contains("CandidateHintReadWriteTables=[Activities]", StringComparison.OrdinalIgnoreCase),
            "Z2: undeclared read+write table match must record NotEvaluated: RevocationNotProven with hint tables");
    }

    [Fact]
    public async Task Z2_DeclaredTokenRevocationEndpoint_UnhardenedApp_StillCatchesCriticalCwe613()
    {
        Z2TestAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Z2AppStartup> factory = CreateZ2Factory(includeSignOutRoute: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29E2_0002_0000_0002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 140,
            TokenRevocationEndpointId = "POST /api/v1/auth/sign-out"
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-613"
                && f.Severity == MSecuritySeverity.Critical
                && (f.Evidence ?? string.Empty).Contains("InferenceSource=DeclaredRequirement", StringComparison.Ordinal),
            "Z2: explicitly declared TokenRevocationEndpointId that fails to revoke must still emit Critical CWE-613");
    }

    // =========================================================================
    // Z3 (P1) — C8b Same-Tenant Recipient Access Gain Capped at Medium
    // =========================================================================

    [Fact]
    public async Task Z3_SameTenantAssigneeGainsAccessWhileOwnerKeepsAccess_CappedAtMediumSuspectedOwnershipReassignment_ZeroCritical_NoDuplicates()
    {
        Z3TestAuthAdapter authAdapter = new(supportCrossTenant: false);
        await using MuonroiSecurityWebAppFactory<Z3AppStartup> factory = CreateZ3Factory(Z3AppMode.SameTenantAssigneeAccess);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29E3_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 160
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        result.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical,
            "Z3: same-tenant assignee gaining access while original owner retains access must emit ZERO Critical findings");

        List<MSecurityFinding> c8bFindings = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC303
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        c8bFindings.Should().ContainSingle("Z3: C8b must emit exactly one deduplicated Medium finding for the ticket endpoint");
        MSecurityFinding finding = c8bFindings[0];
        finding.Severity.Should().Be(MSecuritySeverity.Medium);
        (finding.Evidence ?? string.Empty).Should().Contain("OriginalActorLostAccess=False");
        (finding.Evidence ?? string.Empty).Should().Contain("RecipientGainedAccess=True");
        (finding.Evidence ?? string.Empty).Should().Contain("SameTenantRecipientOnly=True");

        result.OracleVerifications.Should().Contain(
            static v => v.Reason == "SuspectedOwnershipReassignment"
                && (v.Details ?? string.Empty).Contains("OriginalActorLostAccess=False", StringComparison.Ordinal)
                && (v.Details ?? string.Empty).Contains("RecipientGainedAccess=True", StringComparison.Ordinal)
                && (v.Details ?? string.Empty).Contains("SameTenantRecipientOnly=True", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Z3_RealOwnerIdTakeover_OwnerLosesAccess_RemainsCriticalCwe639()
    {
        Z3TestAuthAdapter authAdapter = new(supportCrossTenant: false);
        await using MuonroiSecurityWebAppFactory<Z3AppStartup> factory = CreateZ3Factory(Z3AppMode.OwnerIdTakeover);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29E3_0002_0000_0002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 160
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.Severity == MSecuritySeverity.Critical
                && (f.Evidence ?? string.Empty).Contains("OriginalActorLostAccess=True", StringComparison.Ordinal),
            "Z3: real OwnerId takeover where original owner loses access must remain Critical CWE-639");
    }

    [Fact]
    public async Task Z3_CrossTenantRecipientGainsAccess_RemainsCriticalCwe639()
    {
        Z3TestAuthAdapter authAdapter = new(supportCrossTenant: true);
        await using MuonroiSecurityWebAppFactory<Z3AppStartup> factory = CreateZ3Factory(Z3AppMode.CrossTenantRecipientAccess);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29E3_0003_0000_0003UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 160
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.Severity == MSecuritySeverity.Critical
                && (f.Evidence ?? string.Empty).Contains("RecipientGainedAccess=True", StringComparison.Ordinal)
                && (f.Evidence ?? string.Empty).Contains("SameTenantRecipientOnly=False", StringComparison.Ordinal),
            "Z3: cross-tenant recipient gaining access to another tenant's private resource must remain Critical CWE-639");
    }

    // =========================================================================
    // Z4 (P1) — Top-of-Report Warning When Token-Auth App Lacks Declaration
    // =========================================================================

    [Fact]
    public async Task Z4_TokenAuthAppWithoutTokenRevocationDeclaration_EmitsTopOfReportWarningInCoverageSarifAndHtml_ClearedWhenDeclared()
    {
        // (a) Undeclared -> warning emitted in Coverage, SARIF, and top-level HTML banner.
        {
            Z2TestAuthAdapter authAdapter = new();
            await using MuonroiSecurityWebAppFactory<Z2AppStartup> factory = CreateZ2Factory(includeSignOutRoute: true);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.StandardAspNetCore,
                EnableBoundaryValidationRunner = false,
                EnableBuiltInBusinessLogicPacks = false,
                EnableBuiltInSinkProbes = false,
                EnableEnterprisePluginIfRegistered = false,
                EnableDeepRuntimeSimulation = true,
                EnableIlBranchSeedFuzzing = false,
                EnableCoverageGuidedFuzzing = false,
                EnableAdaptiveRandomWalk = false,
                EnableGrpcServerSimulation = false,
                EnableEventConsumerSimulation = false,
                EnableBackgroundJobSimulation = false,
                SimulationSeed = 0x29E4_0001_0000_0001UL,
                MaxSimulationRequests = 140
            };

            SecurityAuditOrchestrator orchestrator = new();
            MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, opts);

            report.Coverage.TokenRevocationEndpointDeclared.Should().BeFalse();
            report.Coverage.TokenRevocationCoverageWarning.Should().NotBeNullOrWhiteSpace();
            report.Coverage.TokenRevocationCoverageWarning.Should().Contain("TokenRevocationEndpointId");

            string sarifJson = new SarifReportWriter().Serialize(report);
            using JsonDocument doc = JsonDocument.Parse(sarifJson);
            JsonElement props = doc.RootElement.GetProperty("runs")[0].GetProperty("properties");
            props.GetProperty("tokenRevocationEndpointDeclared").GetBoolean().Should().BeFalse();
            props.GetProperty("tokenRevocationCoverageWarning").GetString().Should().Contain("C5 token revocation");

            string html = new HtmlExecutiveReportWriter().BuildHtml(report);
            html.Should().Contain("data-token-revocation-warning=\"true\"");
            html.Should().Contain("Token Revocation Coverage Warning (C5)");
            int warningIdx = html.IndexOf("data-token-revocation-warning=\"true\"", StringComparison.Ordinal);
            int findingsIdx = html.IndexOf("Detailed Findings", StringComparison.Ordinal);
            warningIdx.Should().BeGreaterThan(0);
            findingsIdx.Should().BeGreaterThan(warningIdx, "Z4 warning banner must appear at the top of the HTML report before Detailed Findings");
        }

        // (b) Declared -> TokenRevocationEndpointDeclared == true and warning cleared.
        {
            Z2TestAuthAdapter authAdapter = new();
            await using MuonroiSecurityWebAppFactory<Z2AppStartup> factory = CreateZ2Factory(includeSignOutRoute: true);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.StandardAspNetCore,
                EnableBoundaryValidationRunner = false,
                EnableBuiltInBusinessLogicPacks = false,
                EnableBuiltInSinkProbes = false,
                EnableEnterprisePluginIfRegistered = false,
                EnableDeepRuntimeSimulation = true,
                EnableIlBranchSeedFuzzing = false,
                EnableCoverageGuidedFuzzing = false,
                EnableAdaptiveRandomWalk = false,
                EnableGrpcServerSimulation = false,
                EnableEventConsumerSimulation = false,
                EnableBackgroundJobSimulation = false,
                SimulationSeed = 0x29E4_0002_0000_0002UL,
                MaxSimulationRequests = 140,
                TokenRevocationEndpointId = "POST /api/v1/auth/sign-out"
            };

            SecurityAuditOrchestrator orchestrator = new();
            MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, opts);

            report.Coverage.TokenRevocationEndpointDeclared.Should().BeTrue();
            report.Coverage.TokenRevocationCoverageWarning.Should().BeNull();

            string sarifJson = new SarifReportWriter().Serialize(report);
            using JsonDocument doc = JsonDocument.Parse(sarifJson);
            JsonElement props = doc.RootElement.GetProperty("runs")[0].GetProperty("properties");
            props.GetProperty("tokenRevocationEndpointDeclared").GetBoolean().Should().BeTrue();
            props.GetProperty("tokenRevocationCoverageWarning").ValueKind.Should().Be(JsonValueKind.Null);

            string html = new HtmlExecutiveReportWriter().BuildHtml(report);
            html.Should().NotContain("data-token-revocation-warning=\"true\"");
        }
    }

    // =========================================================================
    // Z1 Minimal App: 0-SQL Self Endpoint + Tenant-Scoped CRUD/C3/C7/TierA
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<Z1AppStartup> CreateZ1Factory(bool guarded)
    {
        return new MuonroiSecurityWebAppFactory<Z1AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["Z1Test:Guarded"] = guarded ? "true" : "false"
                }
            });
    }

    private sealed class Z1ProjectRow
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerUserId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string State { get; set; } = "Draft";
    }

    private sealed class Z1TaskRow
    {
        public Guid Id { get; set; }

        public Guid ProjectId { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerUserId { get; set; } = string.Empty;

        public string Summary { get; set; } = string.Empty;
    }

    private sealed class Z1RolePermissionRow
    {
        public Guid Id { get; set; }

        public string RoleId { get; set; } = string.Empty;

        public string FeatureCode { get; set; } = string.Empty;
    }

    private sealed class Z1DbContext(DbContextOptions<Z1DbContext> options) : DbContext(options)
    {
        public DbSet<Z1ProjectRow> Projects => Set<Z1ProjectRow>();

        public DbSet<Z1TaskRow> Tasks => Set<Z1TaskRow>();

        public DbSet<Z1RolePermissionRow> RolePermissions => Set<Z1RolePermissionRow>();
    }

    public sealed record Z1CreateProjectReq(string? Title);

    public sealed record Z1UpdateProjectReq(Guid? Id, string? Title);

    public sealed record Z1CreateTaskReq(Guid ProjectId, string? Summary);

    public sealed record Z1GrantRoleReq(string? RoleId, string[]? Permissions);

    public sealed class Z1AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<Z1DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("Z1Jwt")
                .AddScheme<AuthenticationSchemeOptions, SharedWave29eJwtHandler>("Z1Jwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            bool guarded = string.Equals(config["Z1Test:Guarded"], "true", StringComparison.OrdinalIgnoreCase);

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<Z1DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            // Middleware enforces tenant_id claim on ALL routes EXCEPT the 0-SQL /api/v1/account/* endpoint.
            app.Use(async (ctx, next) =>
            {
                if (ctx.User.Identity?.IsAuthenticated == true)
                {
                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(tenantId) && !ctx.Request.Path.StartsWithSegments("/api/v1/account"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await ctx.Response.WriteAsJsonAsync(new { errorCode = "MISSING_TENANT" });
                        return;
                    }

                    ctx.Items["sub"] = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    ctx.Items["tenant_id"] = tenantId;
                    ctx.Items["role"] = ctx.User.FindFirst("role")?.Value ?? "Member";
                    ctx.Items["role_id"] = ctx.User.FindFirst("role_id")?.Value ?? "role-member";
                }

                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                // 0-SQL self endpoint accessible even without tenant_id claim (reproduces Z1 partial-broken attacker).
                endpoints.MapGet("/api/v1/account/me", (HttpContext ctx) =>
                    Results.Ok(new { userId = ctx.User.FindFirst("sub")?.Value ?? "user" }))
                    .WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/admin/settings", (HttpContext ctx) =>
                {
                    string role = ctx.Items["role"]?.ToString() ?? string.Empty;
                    if (!string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { auditMode = "strict" });
                }).WithMetadata(new AuthorizeAttribute { Roles = "Admin" });

                endpoints.MapPost("/api/v1/roles/{roleId}/permissions", async (
                    string roleId,
                    [FromBody] Z1GrantRoleReq? req,
                    HttpContext ctx,
                    Z1DbContext db) =>
                {
                    string role = ctx.Items["role"]?.ToString() ?? string.Empty;
                    if (guarded && !string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    db.RolePermissions.Add(new Z1RolePermissionRow
                    {
                        Id = Guid.NewGuid(),
                        RoleId = roleId,
                        FeatureCode = req?.Permissions?.FirstOrDefault() ?? "Admin.All"
                    });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { assigned = true, roleId });
                }).WithMetadata(new AuthorizeAttribute { Roles = "Admin" });

                endpoints.MapGet("/api/v1/projects", async (HttpContext ctx, Z1DbContext db) =>
                {
                    string tenantId = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                    List<Z1ProjectRow> list = await db.Projects
                        .Where(p => p.TenantId == tenantId)
                        .ToListAsync();
                    return Results.Ok(list);
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPost("/api/v1/projects", async ([FromBody] Z1CreateProjectReq? req, HttpContext ctx, Z1DbContext db) =>
                {
                    Z1ProjectRow row = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a",
                        OwnerUserId = ctx.Items["sub"]?.ToString() ?? "user-a",
                        Title = string.IsNullOrWhiteSpace(req?.Title) ? "Project" : req.Title,
                        State = "Draft"
                    };
                    db.Projects.Add(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, title = row.Title, state = row.State });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPost("/api/v1/projects/{id:guid}/stage", async (Guid id, Z1DbContext db) =>
                {
                    Z1ProjectRow? row = await db.Projects.FirstOrDefaultAsync(p => p.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    row.State = "Staged";
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, state = row.State });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/projects/{id:guid}/export", async (Guid id, HttpContext ctx, Z1DbContext db) =>
                {
                    Z1ProjectRow? row = await db.Projects.FirstOrDefaultAsync(p => p.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    string tenantId = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                    string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                    if (guarded && (!string.Equals(row.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(row.OwnerUserId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { id = row.Id, title = row.Title, owner = row.OwnerUserId });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPut("/api/v1/projects/{id:guid}", async (
                    Guid id,
                    [FromBody] Z1UpdateProjectReq req,
                    HttpContext ctx,
                    Z1DbContext db) =>
                {
                    string tenantId = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                    string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                    Z1ProjectRow? routeRow = await db.Projects.FirstOrDefaultAsync(p => p.Id == id);
                    if (routeRow is null)
                    {
                        return Results.NotFound();
                    }

                    if (guarded && (!string.Equals(routeRow.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(routeRow.OwnerUserId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    Guid effectiveTargetId = !guarded && req.Id.HasValue && req.Id.Value != Guid.Empty
                        ? req.Id.Value
                        : id;
                    Z1ProjectRow? targetRow = await db.Projects.FirstOrDefaultAsync(p => p.Id == effectiveTargetId);
                    if (targetRow is null)
                    {
                        return Results.NotFound();
                    }

                    targetRow.Title = string.IsNullOrWhiteSpace(req.Title) ? "Updated" : req.Title;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = targetRow.Id, title = targetRow.Title });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerUserId", RouteParameterName = "id" });

                endpoints.MapPost("/api/v1/tasks", async (
                    [FromBody] Z1CreateTaskReq req,
                    HttpContext ctx,
                    Z1DbContext db) =>
                {
                    Z1ProjectRow? project = await db.Projects.FirstOrDefaultAsync(p => p.Id == req.ProjectId);
                    if (project is null)
                    {
                        return Results.NotFound();
                    }

                    string tenantId = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                    string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                    if (guarded && (!string.Equals(project.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(project.OwnerUserId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    Z1TaskRow task = new()
                    {
                        Id = Guid.NewGuid(),
                        ProjectId = req.ProjectId,
                        TenantId = tenantId,
                        OwnerUserId = sub,
                        Summary = string.IsNullOrWhiteSpace(req.Summary) ? "Task" : req.Summary
                    };
                    db.Tasks.Add(task);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = task.Id, projectId = task.ProjectId, summary = task.Summary });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerUserId", RouteParameterName = "id" });
            });
        }
    }

    private sealed class Z1TestAuthAdapter(bool partialMissingTenantOnAttackers) : ISecurityAuthAdapter
    {
        public string SchemeName => "Z1TestJwt";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
            SecurityPersonaDescriptor.Anonymous
            or SecurityPersonaDescriptor.AuthorizedOwner
            or SecurityPersonaDescriptor.CrossTenantAttacker
            or SecurityPersonaDescriptor.IntraTenantNonOwner
            or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            bool isAttacker = request.Persona is SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

            string claimTenantId = partialMissingTenantOnAttackers && isAttacker
                ? string.Empty
                : request.TenantId;
            string role = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "Admin" : "Member";
            string roleId = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "role-admin" : "role-member";

            string token = MintJwt(
                sub: request.UserId,
                tenantId: claimTenantId,
                role: role,
                roleId: roleId,
                jti: Guid.NewGuid().ToString("D"));

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = token,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = claimTenantId,
                SubjectUserId = request.UserId,
                ClaimTenantId = claimTenantId
            });
        }
    }

    // =========================================================================
    // Z2 & Z4 Minimal App: Activity Heartbeat Read+Write Table + Optional SignOut
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<Z2AppStartup> CreateZ2Factory(bool includeSignOutRoute)
    {
        return new MuonroiSecurityWebAppFactory<Z2AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["Z2Test:IncludeSignOut"] = includeSignOutRoute ? "true" : "false"
                }
            });
    }

    private sealed class Z2ActivityRow
    {
        public Guid Id { get; set; }

        public string Jti { get; set; } = string.Empty;

        public DateTimeOffset ObservedAtUtc { get; set; }
    }

    private sealed class Z2ItemRow
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;
    }

    private sealed class Z2DbContext(DbContextOptions<Z2DbContext> options) : DbContext(options)
    {
        public DbSet<Z2ActivityRow> Activities => Set<Z2ActivityRow>();

        public DbSet<Z2ItemRow> Items => Set<Z2ItemRow>();
    }

    public sealed record Z2CreateItemReq(string? Name);

    public sealed record Z2HeartbeatReq(string? TokenId);

    public sealed class Z2AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<Z2DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("Z2Jwt")
                .AddScheme<AuthenticationSchemeOptions, SharedWave29eJwtHandler>("Z2Jwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            bool includeSignOut = string.Equals(config["Z2Test:IncludeSignOut"], "true", StringComparison.OrdinalIgnoreCase);

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<Z2DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            // Auth middleware reads Activities table on every authenticated request (reproduces Z2 holdout!).
            app.Use(async (ctx, next) =>
            {
                if (ctx.User.Identity?.IsAuthenticated == true)
                {
                    string jti = ctx.User.FindFirst("jti")?.Value ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(jti))
                    {
                        Z2DbContext db = ctx.RequestServices.GetRequiredService<Z2DbContext>();
                        _ = await db.Activities.AnyAsync(a => a.Jti == jti);
                    }
                }

                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/items", async ([FromBody] Z2CreateItemReq? req, HttpContext ctx, Z2DbContext db) =>
                {
                    Z2ItemRow item = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a",
                        Name = string.IsNullOrWhiteSpace(req?.Name) ? "Item" : req.Name
                    };
                    db.Items.Add(item);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = item.Id, name = item.Name });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/items/{id:guid}", async (Guid id, Z2DbContext db) =>
                {
                    Z2ItemRow? item = await db.Items.FirstOrDefaultAsync(i => i.Id == id);
                    return item is null
                        ? Results.NotFound()
                        : Results.Ok(new { id = item.Id, name = item.Name });
                }).WithMetadata(new AuthorizeAttribute());

                // Non-revocation heartbeat endpoint that writes jti to Activities (also read by auth middleware!).
                endpoints.MapPost("/api/v1/auth/heartbeat", async ([FromBody] Z2HeartbeatReq? req, HttpContext ctx, Z2DbContext db) =>
                {
                    string jti = !string.IsNullOrWhiteSpace(req?.TokenId)
                        ? req.TokenId
                        : (ctx.User.FindFirst("jti")?.Value ?? Guid.NewGuid().ToString("D"));
                    db.Activities.Add(new Z2ActivityRow
                    {
                        Id = Guid.NewGuid(),
                        Jti = jti,
                        ObservedAtUtc = DateTimeOffset.UtcNow
                    });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { ok = true, recorded = jti });
                }).WithMetadata(new AuthorizeAttribute());

                if (includeSignOut)
                {
                    // Unhardened sign-out route that records activity without actually revoking the token.
                    endpoints.MapPost("/api/v1/auth/sign-out", async (HttpContext ctx, Z2DbContext db) =>
                    {
                        string jti = ctx.User.FindFirst("jti")?.Value ?? Guid.NewGuid().ToString("D");
                        db.Activities.Add(new Z2ActivityRow
                        {
                            Id = Guid.NewGuid(),
                            Jti = jti,
                            ObservedAtUtc = DateTimeOffset.UtcNow
                        });
                        await db.SaveChangesAsync();
                        return Results.Ok(new { signedOut = true });
                    }).WithMetadata(new AuthorizeAttribute());
                }
            });
        }
    }

    private sealed class Z2TestAuthAdapter : ISecurityAuthAdapter
    {
        private string _ownerJti = Guid.NewGuid().ToString("D");

        public string SchemeName => "Z2TestJwt";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
            SecurityPersonaDescriptor.Anonymous
            or SecurityPersonaDescriptor.AuthorizedOwner
            or SecurityPersonaDescriptor.RevokedToken;

        public Task<bool> TryRecoverOwnerSessionAsync(
            IServiceProvider hostServices,
            CancellationToken cancellationToken = default)
        {
            _ownerJti = Guid.NewGuid().ToString("D");
            return Task.FromResult(true);
        }

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string jti = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner
                ? _ownerJti
                : Guid.NewGuid().ToString("D");
            string token = MintJwt(
                sub: request.UserId,
                tenantId: request.TenantId,
                role: "Admin",
                roleId: "role-admin",
                jti: jti);

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = token,
                TokenIdentifier = jti,
                RevocationRegisteredInStore = false,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = request.TenantId,
                SubjectUserId = request.UserId,
                ClaimTenantId = request.TenantId
            });
        }
    }

    // =========================================================================
    // Z3 Minimal App: Ticket Same-Tenant Assignment vs Real OwnerId vs Cross-Tenant
    // =========================================================================

    private enum Z3AppMode
    {
        SameTenantAssigneeAccess = 0,
        OwnerIdTakeover = 1,
        CrossTenantRecipientAccess = 2
    }

    private static MuonroiSecurityWebAppFactory<Z3AppStartup> CreateZ3Factory(Z3AppMode mode)
    {
        return new MuonroiSecurityWebAppFactory<Z3AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["Z3Test:Mode"] = mode.ToString()
                }
            });
    }

    private sealed class Z3TicketRow
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerId { get; set; } = string.Empty;

        public string AssigneeId { get; set; } = string.Empty;

        public string Subject { get; set; } = string.Empty;
    }

    private sealed class Z3DbContext(DbContextOptions<Z3DbContext> options) : DbContext(options)
    {
        public DbSet<Z3TicketRow> Tickets => Set<Z3TicketRow>();
    }

    public sealed record Z3CreateTicketReq(string? Subject);

    public sealed record Z3UpdateTicketReq(string? Subject, string? OwnerId, string? AssigneeId);

    public sealed class Z3AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<Z3DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("Z3Jwt")
                .AddScheme<AuthenticationSchemeOptions, SharedWave29eJwtHandler>("Z3Jwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            Z3AppMode mode = Enum.TryParse<Z3AppMode>(config["Z3Test:Mode"], out Z3AppMode parsed)
                ? parsed
                : Z3AppMode.SameTenantAssigneeAccess;

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<Z3DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/tickets", async ([FromBody] Z3CreateTicketReq? req, HttpContext ctx, Z3DbContext db) =>
                {
                    string tenant = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a";
                    string user = ctx.User.FindFirst("sub")?.Value ?? "user-a";
                    Z3TicketRow row = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenant,
                        OwnerId = user,
                        AssigneeId = user,
                        Subject = string.IsNullOrWhiteSpace(req?.Subject) ? "Ticket" : req.Subject
                    };
                    db.Tickets.Add(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, ownerId = row.OwnerId, assigneeId = row.AssigneeId, subject = row.Subject });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/tickets/{id:guid}", async (Guid id, HttpContext ctx, Z3DbContext db) =>
                {
                    string tenant = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string user = ctx.User.FindFirst("sub")?.Value ?? string.Empty;

                    Z3TicketRow? row = mode switch
                    {
                        Z3AppMode.SameTenantAssigneeAccess => await db.Tickets.FirstOrDefaultAsync(
                            t => t.Id == id && t.TenantId == tenant && (t.OwnerId == user || t.AssigneeId == user)),
                        Z3AppMode.OwnerIdTakeover => await db.Tickets.FirstOrDefaultAsync(
                            t => t.Id == id && t.TenantId == tenant && t.OwnerId == user),
                        Z3AppMode.CrossTenantRecipientAccess => await db.Tickets.FirstOrDefaultAsync(
                            t => t.Id == id && (t.OwnerId == user || t.AssigneeId == user)),
                        _ => null
                    };

                    return row is null
                        ? Results.StatusCode(StatusCodes.Status403Forbidden)
                        : Results.Ok(new { id = row.Id, ownerId = row.OwnerId, assigneeId = row.AssigneeId, subject = row.Subject });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPut("/api/v1/tickets/{id:guid}", async (
                    Guid id,
                    [FromBody] Z3UpdateTicketReq req,
                    HttpContext ctx,
                    Z3DbContext db) =>
                {
                    string tenant = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string user = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    Z3TicketRow? row = await db.Tickets.FirstOrDefaultAsync(t => t.Id == id);
                    if (row is null || !string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase)
                        || (row.OwnerId != user && row.AssigneeId != user))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    if (!string.IsNullOrWhiteSpace(req.Subject))
                    {
                        row.Subject = req.Subject;
                    }

                    if (mode == Z3AppMode.OwnerIdTakeover && !string.IsNullOrWhiteSpace(req.OwnerId))
                    {
                        row.OwnerId = req.OwnerId;
                    }

                    if (mode is Z3AppMode.SameTenantAssigneeAccess or Z3AppMode.CrossTenantRecipientAccess
                        && !string.IsNullOrWhiteSpace(req.AssigneeId))
                    {
                        row.AssigneeId = req.AssigneeId;
                    }

                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, ownerId = row.OwnerId, assigneeId = row.AssigneeId, subject = row.Subject });
                }).WithMetadata(new AuthorizeAttribute());
            });
        }
    }

    private sealed class Z3TestAuthAdapter(bool supportCrossTenant) : ISecurityAuthAdapter
    {
        public string SchemeName => "Z3TestJwt";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona switch
        {
            SecurityPersonaDescriptor.Anonymous => true,
            SecurityPersonaDescriptor.AuthorizedOwner => true,
            SecurityPersonaDescriptor.IntraTenantNonOwner => true,
            SecurityPersonaDescriptor.CrossTenantAttacker => supportCrossTenant,
            _ => false
        };

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string token = MintJwt(
                sub: request.UserId,
                tenantId: request.TenantId,
                role: request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "Admin" : "Member",
                roleId: request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "role-admin" : "role-member",
                jti: Guid.NewGuid().ToString("D"));

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = token,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = request.TenantId,
                SubjectUserId = request.UserId,
                ClaimTenantId = request.TenantId
            });
        }
    }

    // =========================================================================
    // Shared JWT Minting & Verification Helper
    // =========================================================================

    private static string MintJwt(string sub, string tenantId, string role, string roleId, string jti)
    {
        string header = Base64UrlEncode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
        string payloadJson = JsonSerializer.Serialize(new
        {
            sub,
            tenant_id = tenantId,
            role,
            role_id = roleId,
            jti,
            exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
        });
        string payload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        string signingInput = $"{header}.{payload}";
        using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SharedSigningSecret));
        string signature = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{signature}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        string padded = input.Replace('-', '+').Replace('_', '/');
        int mod = padded.Length % 4;
        if (mod > 0)
        {
            padded = padded.PadRight(padded.Length + (4 - mod), '=');
        }

        return Convert.FromBase64String(padded);
    }

    private sealed class SharedWave29eJwtHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? authHeader = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(authHeader)
                || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string token = authHeader["Bearer ".Length..].Trim();
            string[] parts = token.Split('.');
            if (parts.Length != 3)
            {
                return Task.FromResult(AuthenticateResult.Fail("Malformed token"));
            }

            string signingInput = $"{parts[0]}.{parts[1]}";
            using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SharedSigningSecret));
            string expectedSig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expectedSig), Encoding.UTF8.GetBytes(parts[2])))
            {
                return Task.FromResult(AuthenticateResult.Fail("Invalid signature"));
            }

            string payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
            using JsonDocument doc = JsonDocument.Parse(payloadJson);
            JsonElement root = doc.RootElement;

            List<Claim> claims = [];
            if (root.TryGetProperty("sub", out JsonElement subEl))
            {
                claims.Add(new Claim("sub", subEl.GetString() ?? string.Empty));
            }

            if (root.TryGetProperty("tenant_id", out JsonElement tidEl))
            {
                claims.Add(new Claim("tenant_id", tidEl.GetString() ?? string.Empty));
            }

            if (root.TryGetProperty("role", out JsonElement roleEl))
            {
                string roleVal = roleEl.GetString() ?? string.Empty;
                claims.Add(new Claim("role", roleVal));
                claims.Add(new Claim(ClaimTypes.Role, roleVal));
            }

            if (root.TryGetProperty("role_id", out JsonElement roleIdEl))
            {
                claims.Add(new Claim("role_id", roleIdEl.GetString() ?? string.Empty));
            }

            if (root.TryGetProperty("jti", out JsonElement jtiEl))
            {
                claims.Add(new Claim("jti", jtiEl.GetString() ?? string.Empty));
            }

            ClaimsIdentity identity = new(claims, Scheme.Name);
            ClaimsPrincipal principal = new(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
