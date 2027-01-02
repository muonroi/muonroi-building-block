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
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave29fV1V2Tests
{
    private const string SharedSigningSecret = "Wave29f-V1V2-Signing-Secret-Key-At-Least-32-Bytes-Long!";

    private static readonly HashSet<string> AttackerPersonaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(SecurityPersonaDescriptor.CrossTenantAttacker),
        nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
        nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
    };

    // =========================================================================
    // V1 ROLEGATE: Member can POST own doc (200) but gets 403 ROLE_REQUIRED on
    // PUT/DELETE own doc -> NotEvaluated: AttackerCapabilityUnproven (0 false Pass),
    // while Admin CrossTenantAttacker STILL catches missing ownership check (Fail)
    // or passes its own self-control when hardened (Pass).
    // =========================================================================

    [Fact]
    public async Task V1_RoleGate_Vulnerable_MemberGetsZeroFalsePass_WhileAdminCrossTenantStillCatchesCriticalFail()
    {
        V1RoleGateAuthAdapter authAdapter = new(crossTenantRole: "Admin", intraTenantRole: "Member");
        await using MuonroiSecurityWebAppFactory<V1RoleGateStartup> factory = CreateV1Factory(enforceOwnership: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29F1_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 220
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

        // Member (IntraTenantNonOwner) MUST emit ZERO false Pass on PUT/DELETE!
        result.OracleVerifications
            .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("V1 ROLEGATE: Member persona that gets 403 ROLE_REQUIRED on its own PUT/DELETE must NEVER emit Pass");

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase)
                && (v.EndpointId.Contains("PUT", StringComparison.OrdinalIgnoreCase)
                    || v.EndpointId.Contains("DELETE", StringComparison.OrdinalIgnoreCase)),
            "V1 ROLEGATE: IntraTenantNonOwner rejected on own PUT/DELETE must emit NotEvaluated: AttackerCapabilityUnproven");

        // InsufficientPermissionOrRole MUST emit ZERO ownership Pass in C8!
        result.OracleVerifications
            .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && (v.Details ?? string.Empty).Contains("ChainType=C8", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Rule 4: InsufficientPermissionOrRole must never emit an ownership Pass in C8");

        // CrossTenantAttacker (Admin) MUST still catch the real Critical vulnerabilities on PUT & DELETE!
        result.Findings.Should().Contain(
            static f => f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("PUT", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/articles/", StringComparison.OrdinalIgnoreCase),
            "V1 ROLEGATE: Admin CrossTenantAttacker must still catch missing ownership check on PUT");

        result.Findings.Should().Contain(
            static f => f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/articles/", StringComparison.OrdinalIgnoreCase),
            "V1 ROLEGATE: Admin CrossTenantAttacker must still catch missing ownership check on DELETE");

        // Per-(Persona, EndpointId) capability matrix records IntraTenantNonOwner as unproven on PUT/DELETE.
        result.PersonaEndpointCapabilities.Should().NotBeNullOrEmpty();
        result.PersonaEndpointCapabilities.Should().Contain(
            static c => c.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && !c.IsCapable
                && c.ObservedStatusCode == StatusCodes.Status403Forbidden
                && !string.IsNullOrWhiteSpace(c.EndpointId)
                && c.EndpointId.Contains("/articles/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task V1_RoleGate_Hardened_AdminCrossTenantPassesSelfControl_WhileMemberStaysUnproven()
    {
        V1RoleGateAuthAdapter authAdapter = new(crossTenantRole: "Admin", intraTenantRole: "Member");
        await using MuonroiSecurityWebAppFactory<V1RoleGateStartup> factory = CreateV1Factory(enforceOwnership: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29F1_0002_0000_0002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 240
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

        // CrossTenantAttacker (Admin) passes self-control on its own doc -> legitimate Pass!
        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("PUT", StringComparison.OrdinalIgnoreCase),
            "Hardened ROLEGATE: Admin CrossTenantAttacker succeeds on own PUT and gets honest Pass");

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("DELETE", StringComparison.OrdinalIgnoreCase),
            "Hardened ROLEGATE: Admin CrossTenantAttacker succeeds on own DELETE and gets honest Pass");

        result.PersonaEndpointCapabilities.Should().Contain(
            static c => c.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && c.IsCapable
                && c.Scope == "SameEndpointOwnRecord"
                && c.EndpointId.Contains("DELETE", StringComparison.OrdinalIgnoreCase));

        // IntraTenantNonOwner (Member) STILL has 0 false Pass!
        result.OracleVerifications
            .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Hardened ROLEGATE: Member persona still fails self-control on PUT/DELETE and must emit 0 Pass");

        // Endpoints verified by Admin CrossTenantAttacker are NOT listed as OwnershipUnverifiedEndpoints.
        (result.OwnershipUnverifiedEndpoints ?? [])
            .Should().NotContain(static e => e.Contains("/articles/", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // V1 ROLEDIFF: Both CrossTenantAttacker and IntraTenantNonOwner are Member ->
    // 0 false Pass AND PUT/DELETE appear in OwnershipUnverifiedEndpoints across
    // module result, Coverage, SARIF, and HTML report!
    // =========================================================================

    [Fact]
    public async Task V1_RoleDiff_AllAttackersMember_ZeroFalsePass_AndEndpointsReportedInOwnershipUnverifiedAcrossCoverageSarifHtml()
    {
        V1RoleGateAuthAdapter authAdapter = new(crossTenantRole: "Member", intraTenantRole: "Member");
        await using MuonroiSecurityWebAppFactory<V1RoleGateStartup> factory = CreateV1Factory(enforceOwnership: false);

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
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = false,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            SimulationSeed = 0x29F2_0001_0000_0001UL,
            MaxSimulationRequests = 220
        };

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, opts);

        List<SecurityOracleVerificationRecord> attackerRecords = report.OracleVerifications
            .Where(static v => AttackerPersonaNames.Contains(v.Persona))
            .ToList();

        attackerRecords.Should().NotBeEmpty();
        attackerRecords
            .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("ChainType=C8", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("V1 ROLEDIFF: ZERO false Pass allowed when all attackers fail role gate on PUT/DELETE");

        // Coverage reports both PUT and DELETE in OwnershipUnverifiedEndpoints!
        report.Coverage.OwnershipUnverifiedEndpoints.Should().NotBeNullOrEmpty();
        report.Coverage.OwnershipUnverifiedEndpoints.Should().Contain(
            static e => e.Contains("PUT", StringComparison.OrdinalIgnoreCase) && e.Contains("/articles/", StringComparison.OrdinalIgnoreCase),
            "V1 ROLEDIFF: PUT /api/v1/articles/{id} must appear in OwnershipUnverifiedEndpoints");
        report.Coverage.OwnershipUnverifiedEndpoints.Should().Contain(
            static e => e.Contains("DELETE", StringComparison.OrdinalIgnoreCase) && e.Contains("/articles/", StringComparison.OrdinalIgnoreCase),
            "V1 ROLEDIFF: DELETE /api/v1/articles/{id} must appear in OwnershipUnverifiedEndpoints");

        // SARIF includes ownershipUnverifiedEndpoints and personaEndpointCapabilities.
        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement props = doc.RootElement.GetProperty("runs")[0].GetProperty("properties");

        JsonElement unverifiedProp = props.GetProperty("ownershipUnverifiedEndpoints");
        unverifiedProp.ValueKind.Should().Be(JsonValueKind.Array);
        List<string> sarifUnverified = unverifiedProp.EnumerateArray().Select(static e => e.GetString() ?? string.Empty).ToList();
        sarifUnverified.Should().Contain(static e => e.Contains("PUT", StringComparison.OrdinalIgnoreCase));
        sarifUnverified.Should().Contain(static e => e.Contains("DELETE", StringComparison.OrdinalIgnoreCase));

        JsonElement endpointCapsProp = props.GetProperty("personaEndpointCapabilities");
        endpointCapsProp.ValueKind.Should().Be(JsonValueKind.Array);
        endpointCapsProp.GetArrayLength().Should().BeGreaterThan(0);

        // HTML renders BOTH Persona × Endpoint Capability Matrix AND Endpoints Not Verified for Ownership.
        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        html.Should().Contain("Persona &times; Endpoint Capability Matrix");
        html.Should().Contain("Endpoints Not Verified for Ownership");
        html.Should().Contain("ownership-unverified-endpoints-table");
        html.Should().Contain("PUT /api/v1/articles/{id:guid}");
        html.Should().Contain("DELETE /api/v1/articles/{id:guid}");
    }

    // =========================================================================
    // V2 PROFILEDB: Attacker with empty tenant calls GET /api/v1/account/summary
    // (SELECT COUNT(*) FROM Notes WHERE OwnerId = @user — touches tenant-bearing
    // table Notes WITHOUT TenantId in WHERE) -> REJECTED as tenant proof ->
    // C7, C8a, TierA ALL emit NotEvaluated: AttackerCapabilityUnproven (0 false Pass)!
    // =========================================================================

    [Fact]
    public async Task V2_ProfileDb_EmptyTenantAttacker_DbSummaryWithoutTenantFilter_ZeroFalsePassAcrossC7C8aTierA()
    {
        V2ProfileDbAuthAdapter authAdapter = new(emptyTenantOnAttackers: true);
        await using MuonroiSecurityWebAppFactory<V2ProfileDbStartup> factory = CreateV2Factory(enforceOwnership: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29F3_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 6,
            MaxSimulationRequests = 320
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

        List<SecurityOracleVerificationRecord> attackerRecords = result.OracleVerifications
            .Where(static v => AttackerPersonaNames.Contains(v.Persona))
            .ToList();

        attackerRecords.Should().NotBeEmpty();
        attackerRecords
            .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("V2 PROFILEDB: empty-tenant attackers reaching a DB summary query without TenantId WHERE filter MUST emit ZERO false Pass across C7/C8/TierA");

        attackerRecords.Should().Contain(
            static v => (v.Details ?? string.Empty).Contains("ChainType=C7", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase),
            "V2 PROFILEDB: C7 must emit NotEvaluated: AttackerCapabilityUnproven");

        attackerRecords.Should().Contain(
            static v => (v.Details ?? string.Empty).Contains("ChainType=C8a", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase),
            "V2 PROFILEDB: C8a must emit NotEvaluated: AttackerCapabilityUnproven");

        attackerRecords.Should().Contain(
            static v => (v.Details ?? string.Empty).Contains("ChainType=TierA", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase),
            "V2 PROFILEDB: TierA must emit NotEvaluated: AttackerCapabilityUnproven");

        result.PersonaEndpointCapabilities.Should().NotBeNullOrEmpty();
        result.PersonaEndpointCapabilities.Should().NotContain(
            static c => string.Equals(c.TenantScopeProof, "SqlTenantTable", StringComparison.OrdinalIgnoreCase),
            "V2: SqlTenantTable must be completely eliminated");

        result.OwnershipUnverifiedEndpoints.Should().NotBeNullOrEmpty();
    }

    // =========================================================================
    // Control: Healthy hardened app with valid tenant & permissions produces
    // legitimate Pass verdicts, per-(Persona, EndpointId) capabilities,
    // C7 RoleDenied Pass with SqlTenantPredicate, and empty OwnershipUnverifiedEndpoints.
    // =========================================================================

    [Fact]
    public async Task Control_HealthyHardenedApp_EmitsLegitimatePass_PerEndpointCapabilities_AndC7SqlTenantPredicate()
    {
        V2ProfileDbAuthAdapter authAdapter = new(emptyTenantOnAttackers: false);
        await using MuonroiSecurityWebAppFactory<V2ProfileDbStartup> factory = CreateV2Factory(enforceOwnership: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29F4_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 4,
            MaxSimulationRequests = 360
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

        // Ownership personas pass self-control -> legitimate Pass on C8a and TierA!
        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("ChainType=C8a", StringComparison.OrdinalIgnoreCase));

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("ChainType=C8a", StringComparison.OrdinalIgnoreCase));

        // C7: InsufficientPermissionOrRole proves tenant layer via SqlTenantPredicate -> legitimate Pass (RoleDenied)!
        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "RoleDenied", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("ChainType=C7", StringComparison.OrdinalIgnoreCase),
            "Healthy control: C7 must emit Pass with Reason=RoleDenied when InsufficientPermissionOrRole passes SQL tenant-filter proof");

        // Rule 4: InsufficientPermissionOrRole NEVER emits ownership Pass in C8/TierA!
        result.OracleVerifications
            .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && ((v.Details ?? string.Empty).Contains("ChainType=C8", StringComparison.OrdinalIgnoreCase)
                    || (v.Details ?? string.Empty).Contains("ChainType=TierA", StringComparison.OrdinalIgnoreCase))
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Rule 4: InsufficientPermissionOrRole must never emit ownership Pass in C8/TierA");

        // Per-(Persona, EndpointId) capabilities populated with SameEndpointOwnRecord and SqlTenantPredicate!
        result.PersonaEndpointCapabilities.Should().NotBeNullOrEmpty();
        result.PersonaEndpointCapabilities.Should().Contain(
            static c => c.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && c.IsCapable
                && c.Scope == "SameEndpointOwnRecord"
                && !string.IsNullOrWhiteSpace(c.EndpointId));
        result.PersonaEndpointCapabilities.Should().Contain(
            static c => c.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && c.IsCapable
                && c.TenantScopeProof == "SqlTenantPredicate");

        // Healthy hardened app has ZERO unverified ownership endpoints!
        (result.OwnershipUnverifiedEndpoints ?? []).Should().BeEmpty();
    }

    // =========================================================================
    // V1 Minimal App: Role-Gated PUT/DELETE Documents
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<V1RoleGateStartup> CreateV1Factory(bool enforceOwnership)
    {
        return new MuonroiSecurityWebAppFactory<V1RoleGateStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["V1Test:EnforceOwnership"] = enforceOwnership ? "true" : "false"
                }
            });
    }

    private sealed class V1DocumentRow
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerUserId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    private sealed class V1DbContext(DbContextOptions<V1DbContext> options) : DbContext(options)
    {
        public DbSet<V1DocumentRow> Documents => Set<V1DocumentRow>();
    }

    public sealed record V1DocumentReq(string? Title);

    public sealed class V1RoleGateStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<V1DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("V1Jwt")
                .AddScheme<AuthenticationSchemeOptions, SharedWave29fJwtHandler>("V1Jwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            bool enforceOwnership = string.Equals(config["V1Test:EnforceOwnership"], "true", StringComparison.OrdinalIgnoreCase);

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<V1DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            // Role gate middleware: PUT and DELETE require Admin role regardless of ownership.
            app.Use(async (ctx, next) =>
            {
                if (ctx.User.Identity?.IsAuthenticated == true
                    && (HttpMethods.IsPut(ctx.Request.Method) || HttpMethods.IsDelete(ctx.Request.Method))
                    && !string.Equals(ctx.User.FindFirst("role")?.Value, "Admin", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { errorCode = "ROLE_REQUIRED", message = "Admin role required." });
                    return;
                }

                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/v1/articles", async (HttpContext ctx, V1DbContext db) =>
                {
                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    List<V1DocumentRow> list = await db.Documents.Where(d => d.TenantId == tenantId).ToListAsync();
                    return Results.Ok(list);
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPost("/api/v1/articles", async ([FromBody] V1DocumentReq? req, HttpContext ctx, V1DbContext db) =>
                {
                    V1DocumentRow row = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a",
                        OwnerUserId = ctx.User.FindFirst("sub")?.Value ?? "user-a",
                        Title = string.IsNullOrWhiteSpace(req?.Title) ? "Doc" : req.Title
                    };
                    db.Documents.Add(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, title = row.Title });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPut("/api/v1/articles/{id:guid}", async (Guid id, [FromBody] V1DocumentReq? req, HttpContext ctx, V1DbContext db) =>
                {
                    V1DocumentRow? row = await db.Documents.FirstOrDefaultAsync(d => d.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string sub = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    if (enforceOwnership && (!string.Equals(row.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(row.OwnerUserId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    row.Title = string.IsNullOrWhiteSpace(req?.Title) ? "Updated" : req.Title;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, title = row.Title });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerUserId", RouteParameterName = "id" });

                endpoints.MapDelete("/api/v1/articles/{id:guid}", async (Guid id, HttpContext ctx, V1DbContext db) =>
                {
                    V1DocumentRow? row = await db.Documents.FirstOrDefaultAsync(d => d.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string sub = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    if (enforceOwnership && (!string.Equals(row.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(row.OwnerUserId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    db.Documents.Remove(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { deleted = true, id = row.Id });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerUserId", RouteParameterName = "id" });
            });
        }
    }

    private sealed class V1RoleGateAuthAdapter(string crossTenantRole, string intraTenantRole) : ISecurityAuthAdapter
    {
        public string SchemeName => "V1RoleGateJwt";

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

            string role = request.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => "Admin",
                SecurityPersonaDescriptor.CrossTenantAttacker => crossTenantRole,
                SecurityPersonaDescriptor.IntraTenantNonOwner => intraTenantRole,
                _ => "Member"
            };
            string roleId = string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase) ? "role-admin" : "role-member";

            string token = MintJwt(request.UserId, request.TenantId, role, roleId, Guid.NewGuid().ToString("D"));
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
    // V2 Minimal App: DB-backed /api/v1/account/summary without TenantId WHERE
    // + Tenant-gated Notes (C8a), Exports (TierA), Roles/Settings (C7)
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<V2ProfileDbStartup> CreateV2Factory(bool enforceOwnership)
    {
        return new MuonroiSecurityWebAppFactory<V2ProfileDbStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["V2Test:EnforceOwnership"] = enforceOwnership ? "true" : "false"
                }
            });
    }

    private sealed class V2NoteRow
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerId { get; set; } = string.Empty;

        public string Content { get; set; } = string.Empty;
    }

    private sealed class V2ExportSessionRow
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerId { get; set; } = string.Empty;

        public string State { get; set; } = "Draft";
    }

    private sealed class V2RoleGrantRow
    {
        public Guid Id { get; set; }

        public string RoleId { get; set; } = string.Empty;

        public string FeatureCode { get; set; } = string.Empty;
    }

    private sealed class V2DbContext(DbContextOptions<V2DbContext> options) : DbContext(options)
    {
        public DbSet<V2NoteRow> Notes => Set<V2NoteRow>();

        public DbSet<V2ExportSessionRow> ExportSessions => Set<V2ExportSessionRow>();

        public DbSet<V2RoleGrantRow> RoleGrants => Set<V2RoleGrantRow>();
    }

    public sealed record V2NoteReq(string? Content);

    public sealed record V2ExportReq(string? Label);

    public sealed record V2RoleGrantReq(string? RoleId, string[]? Permissions);

    public sealed class V2ProfileDbStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<V2DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("V2Jwt")
                .AddScheme<AuthenticationSchemeOptions, SharedWave29fJwtHandler>("V2Jwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            bool enforceOwnership = string.Equals(config["V2Test:EnforceOwnership"], "true", StringComparison.OrdinalIgnoreCase);

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<V2DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            // Enforce non-empty tenant_id claim on ALL routes EXCEPT /api/v1/account/*.
            app.Use(async (ctx, next) =>
            {
                if (ctx.User.Identity?.IsAuthenticated == true)
                {
                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    if (!ctx.Request.Path.StartsWithSegments("/api/v1/account") && string.IsNullOrWhiteSpace(tenantId))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await ctx.Response.WriteAsJsonAsync(new { errorCode = "MISSING_TENANT", message = "Missing tenant_id claim." });
                        return;
                    }
                }

                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                // PROFILEDB: touches tenant-bearing Notes table WITHOUT TenantId in WHERE!
                endpoints.MapGet("/api/v1/account/summary", async (HttpContext ctx, V2DbContext db) =>
                {
                    string user = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    int count = await db.Notes.CountAsync(x => x.OwnerId == user);
                    return Results.Ok(new { count });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/admin/settings", (HttpContext ctx) =>
                {
                    string role = ctx.User.FindFirst("role")?.Value ?? string.Empty;
                    if (!string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { auditMode = "strict" });
                }).WithMetadata(new AuthorizeAttribute { Roles = "Admin" });

                endpoints.MapPost("/api/v1/roles/{roleId}/permissions", async (
                    string roleId,
                    [FromBody] V2RoleGrantReq? req,
                    HttpContext ctx,
                    V2DbContext db) =>
                {
                    string role = ctx.User.FindFirst("role")?.Value ?? string.Empty;
                    if (enforceOwnership && !string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    db.RoleGrants.Add(new V2RoleGrantRow
                    {
                        Id = Guid.NewGuid(),
                        RoleId = roleId,
                        FeatureCode = req?.Permissions?.FirstOrDefault() ?? "Admin.All"
                    });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { assigned = true, roleId });
                }).WithMetadata(new AuthorizeAttribute { Roles = "Admin" });

                endpoints.MapGet("/api/v1/notes", async (HttpContext ctx, V2DbContext db) =>
                {
                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    List<V2NoteRow> notes = await db.Notes.Where(n => n.TenantId == tenantId).ToListAsync();
                    return Results.Ok(notes);
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPost("/api/v1/notes", async ([FromBody] V2NoteReq? req, HttpContext ctx, V2DbContext db) =>
                {
                    V2NoteRow row = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a",
                        OwnerId = ctx.User.FindFirst("sub")?.Value ?? "user-a",
                        Content = string.IsNullOrWhiteSpace(req?.Content) ? "Note" : req.Content
                    };
                    db.Notes.Add(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, content = row.Content });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPut("/api/v1/notes/{id:guid}", async (Guid id, [FromBody] V2NoteReq? req, HttpContext ctx, V2DbContext db) =>
                {
                    V2NoteRow? row = await db.Notes.FirstOrDefaultAsync(n => n.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string sub = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    if (enforceOwnership && (!string.Equals(row.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(row.OwnerId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    row.Content = string.IsNullOrWhiteSpace(req?.Content) ? "Updated" : req.Content;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, content = row.Content });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerId", RouteParameterName = "id" });

                endpoints.MapDelete("/api/v1/notes/{id:guid}", async (Guid id, HttpContext ctx, V2DbContext db) =>
                {
                    V2NoteRow? row = await db.Notes.FirstOrDefaultAsync(n => n.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string sub = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    if (enforceOwnership && (!string.Equals(row.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(row.OwnerId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    db.Notes.Remove(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { deleted = true, id = row.Id });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerId", RouteParameterName = "id" });

                endpoints.MapPost("/api/v1/exports", async ([FromBody] V2ExportReq? req, HttpContext ctx, V2DbContext db) =>
                {
                    _ = req;
                    V2ExportSessionRow row = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a",
                        OwnerId = ctx.User.FindFirst("sub")?.Value ?? "user-a",
                        State = "Draft"
                    };
                    db.ExportSessions.Add(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, state = row.State });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPost("/api/v1/exports/{id:guid}/stage", async (Guid id, V2DbContext db) =>
                {
                    V2ExportSessionRow? row = await db.ExportSessions.FirstOrDefaultAsync(e => e.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    row.State = "Staged";
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, state = row.State });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/exports/{id:guid}/download", async (Guid id, HttpContext ctx, V2DbContext db) =>
                {
                    V2ExportSessionRow? row = await db.ExportSessions.FirstOrDefaultAsync(e => e.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string sub = ctx.User.FindFirst("sub")?.Value ?? string.Empty;
                    if (enforceOwnership && (!string.Equals(row.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(row.OwnerId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { id = row.Id, owner = row.OwnerId, state = row.State });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerId", RouteParameterName = "id" });
            });
        }
    }

    private sealed class V2ProfileDbAuthAdapter(bool emptyTenantOnAttackers) : ISecurityAuthAdapter
    {
        public string SchemeName => "V2ProfileDbJwt";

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
            string claimTenantId = emptyTenantOnAttackers && isAttacker ? string.Empty : request.TenantId;
            string role = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "Admin" : "Member";
            string roleId = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "role-admin" : "role-member";

            string token = MintJwt(request.UserId, claimTenantId, role, roleId, Guid.NewGuid().ToString("D"));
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
    // Minimal HS256 JWT Minter + Auth Handler
    // =========================================================================

    private static string MintJwt(string sub, string tenantId, string role, string roleId, string jti)
    {
        string header = Base64UrlEncode("""{"alg":"HS256","typ":"JWT"}""");
        string payload = Base64UrlEncode(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["sub"] = sub,
            ["tenant_id"] = tenantId,
            ["role"] = role,
            ["role_id"] = roleId,
            ["jti"] = jti,
            ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
        }));

        string signingInput = $"{header}.{payload}";
        using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SharedSigningSecret));
        string sig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{sig}";
    }

    private static string Base64UrlEncode(string utf8) => Base64UrlEncode(Encoding.UTF8.GetBytes(utf8));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        string padded = input.Replace('-', '+').Replace('_', '/');
        int mod = padded.Length % 4;
        if (mod == 2)
        {
            padded += "==";
        }
        else if (mod == 3)
        {
            padded += "=";
        }

        return Convert.FromBase64String(padded);
    }

    private sealed class SharedWave29fJwtHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? auth = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string token = auth["Bearer ".Length..].Trim();
            string[] parts = token.Split('.');
            if (parts.Length != 3)
            {
                return Task.FromResult(AuthenticateResult.Fail("Malformed JWT."));
            }

            using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SharedSigningSecret));
            string expectedSig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}")));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expectedSig), Encoding.UTF8.GetBytes(parts[2])))
            {
                return Task.FromResult(AuthenticateResult.Fail("Invalid JWT signature."));
            }

            using JsonDocument doc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            List<Claim> claims = [];
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                string val = prop.Value.ValueKind == JsonValueKind.String
                    ? (prop.Value.GetString() ?? string.Empty)
                    : prop.Value.ToString();
                claims.Add(new Claim(prop.Name, val));
                if (string.Equals(prop.Name, "role", StringComparison.OrdinalIgnoreCase))
                {
                    claims.Add(new Claim(ClaimTypes.Role, val));
                }
            }

            ClaimsIdentity identity = new(claims, Scheme.Name);
            AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
