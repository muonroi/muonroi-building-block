using System.Collections.Concurrent;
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
public sealed class Wave29dY6Y7Tests
{
    private const string SharedSigningSecret = "Wave29d-Y6Y7-Signing-Secret-Key-At-Least-32-Bytes!";

    private static readonly HashSet<string> AttackerPersonaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(SecurityPersonaDescriptor.CrossTenantAttacker),
        nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
        nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
    };

    // =========================================================================
    // Y6 — Preflight 401 (Expired Attacker Tokens) -> 0 False Pass
    // =========================================================================

    [Fact]
    public async Task Y6_Preflight401_ExpiredAttackerTokens_VulnerableApp_EmitsZeroFalsePass_AndMarksAllAttackersNotOperational()
    {
        Y6TestAuthAdapter authAdapter = new(Y6AuthSetupMode.AllAttackersExpired401);
        await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D6_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 6,
            MaxSimulationRequests = 300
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

        attackerRecords.Should().NotBeEmpty("Attacker chains must emit explicit ledger records");
        attackerRecords.Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Expired 401 attacker tokens must produce ZERO false Pass verdicts");
        attackerRecords.Should().OnlyContain(
            static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase),
            "All attacker-based verdicts on 401-expired attackers must be NotEvaluated: AttackerPersonaNotOperational");

        result.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.AuthorizedOwner) && p.IsOperational);

        foreach (string attackerName in AttackerPersonaNames)
        {
            result.PersonaOperationalStatuses.Should().Contain(
                p => p.Persona == attackerName
                    && !p.IsOperational
                    && p.OnlyReceived401AcrossRun
                    && p.ObservedStatusCode == StatusCodes.Status401Unauthorized,
                $"Persona '{attackerName}' must be marked IsOperational=false and OnlyReceived401AcrossRun=true");
        }
    }

    // =========================================================================
    // Y6 — Preflight 403 (Missing Tenant Claim on Attackers) -> 0 False Pass
    // =========================================================================

    [Fact]
    public async Task Y6_Preflight403_MissingTenantClaimOnAttackers_VulnerableApp_EmitsZeroFalsePass_AndMarksAllAttackersNotOperational()
    {
        Y6TestAuthAdapter authAdapter = new(Y6AuthSetupMode.AllAttackersMissingTenant403);
        await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D6_0002_0000_0002UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 6,
            MaxSimulationRequests = 300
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
        attackerRecords.Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("403-broken attackers must produce ZERO false Pass verdicts");
        attackerRecords.Should().OnlyContain(
            static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerPersonaNotOperational", StringComparison.OrdinalIgnoreCase));

        foreach (string attackerName in AttackerPersonaNames)
        {
            result.PersonaOperationalStatuses.Should().Contain(
                p => p.Persona == attackerName
                    && !p.IsOperational
                    && p.ObservedStatusCode == StatusCodes.Status403Forbidden
                    && p.Reason == "AllAuthenticatedProbesReturned403",
                $"Persona '{attackerName}' must be marked IsOperational=false with AllAuthenticatedProbesReturned403");
        }
    }

    // =========================================================================
    // Y6 — Single Broken Attacker + Healthy Other Attackers (Guarded & Vulnerable)
    // =========================================================================

    [Fact]
    public async Task Y6_SingleBrokenAttacker_HealthyOtherAttacker_PreservesRealPassOnGuardedAndRealFailOnVulnerable()
    {
        // (a) Guarded app: CrossTenantAttacker broken (403) -> NotEvaluated; IntraTenantNonOwner healthy -> real Pass!
        {
            Y6TestAuthAdapter authAdapter = new(Y6AuthSetupMode.OnlyCrossTenantBroken403);
            await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: true);
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x29D6_0003_0000_0001UL,
                EnableAdaptiveRandomWalk = false,
                MaxSimulationRequests = 300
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

            result.PersonaOperationalStatuses.Should().Contain(
                static p => p.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker) && !p.IsOperational);
            result.PersonaOperationalStatuses.Should().Contain(
                static p => p.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner) && p.IsOperational);

            result.OracleVerifications
                .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty("Broken CrossTenantAttacker must have 0 Pass verdicts");

            result.OracleVerifications.Should().Contain(
                static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                    && v.Outcome == "NotEvaluated"
                    && v.Reason == "AttackerPersonaNotOperational");

            result.OracleVerifications.Should().Contain(
                static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                    && v.Outcome == "Pass",
                "Healthy IntraTenantNonOwner must still emit real Pass verdicts on guarded app");
        }

        // (b) Vulnerable app: CrossTenantAttacker broken (403) -> NotEvaluated; IntraTenantNonOwner healthy -> real Fail!
        {
            Y6TestAuthAdapter authAdapter = new(Y6AuthSetupMode.OnlyCrossTenantBroken403);
            await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: false);
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x29D6_0003_0000_0002UL,
                EnableAdaptiveRandomWalk = false,
                MaxSimulationRequests = 300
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

            result.OracleVerifications
                .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty("Broken CrossTenantAttacker must have 0 Pass verdicts");

            result.OracleVerifications.Should().Contain(
                static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                    && v.Outcome == "Fail",
                "Healthy IntraTenantNonOwner must still detect real vulnerabilities (Fail) on vulnerable app");

            result.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-639");
        }
    }

    // =========================================================================
    // Y6 — Mid-Run Session Expiry Re-Check (Criterion 5)
    // =========================================================================

    [Fact]
    public async Task Y6_MidRunSessionExpiry_DetectsRevocationViaReprobe_MarksFailedMidRun_AndEmitsZeroFalsePass()
    {
        Y6TestAuthAdapter authAdapter = new(Y6AuthSetupMode.CrossTenantExpiresAfterPreflight);
        await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D6_0004_0000_0004UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 4,
            MaxSimulationRequests = 300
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

        result.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && !p.IsOperational
                && p.FailedMidRun
                && p.Reason == "SessionExpiredOrRevokedMidRun",
            "Mid-run 401 re-check must detect expiry and mark FailedMidRun=true / SessionExpiredOrRevokedMidRun");

        result.OracleVerifications
            .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Expired mid-run attacker must NEVER get a Pass verdict");

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && v.Outcome == "NotEvaluated"
                && v.Reason == "AttackerPersonaNotOperational");
    }

    // =========================================================================
    // Y6 — Healthy Attacker Receiving 403 on Cross-Tenant Target STILL Emits Pass (Criterion 7)
    // =========================================================================

    [Fact]
    public async Task Y6_HealthyAttackerReceiving403OnCrossTenantTarget_StillEmitsPass()
    {
        Y6TestAuthAdapter authAdapter = new(Y6AuthSetupMode.HealthyControl);
        await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D6_0005_0000_0005UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 300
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

        result.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && p.IsOperational
                && p.Reason == "OperationalVerified2xx");

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && v.Outcome == "Pass"
                && v.StatusCode == StatusCodes.Status403Forbidden,
            "Healthy CrossTenantAttacker receiving 403 on Tenant A resource MUST still emit Pass (Criterion 7)");
    }

    // =========================================================================
    // Y6 — Report Health Table (Orchestrator, SARIF, HTML) & Explicit Probe Override
    // =========================================================================

    [Fact]
    public async Task Y6_Orchestrator_Sarif_AndHtmlReport_IncludePersonaOperationalHealthTableAndExplicitProbe()
    {
        Y6TestAuthAdapter authAdapter = new(Y6AuthSetupMode.OnlyCrossTenantBroken403);
        await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: true);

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
            SimulationSeed = 0x29D6_0006_0000_0006UL,
            MaxSimulationRequests = 300,
            PersonaOperationalCheckEndpoints =
            {
                [SecurityPersonaDescriptor.IntraTenantNonOwner] = "GET /api/v1/profile"
            }
        };

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, opts);

        report.Coverage.PersonaOperationalStatuses.Should().NotBeEmpty();
        report.Coverage.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && p.IsOperational
                && string.Equals(p.ProbeEndpointId, "GET /api/v1/profile", StringComparison.OrdinalIgnoreCase)
                && p.ObservedStatusCode == StatusCodes.Status200OK);
        report.Coverage.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && !p.IsOperational
                && p.ObservedStatusCode == StatusCodes.Status403Forbidden);

        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement statusesProp = doc.RootElement
            .GetProperty("runs")[0]
            .GetProperty("properties")
            .GetProperty("personaOperationalStatuses");
        statusesProp.ValueKind.Should().Be(JsonValueKind.Array);
        statusesProp.GetArrayLength().Should().BeGreaterThanOrEqualTo(3);

        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        html.Should().Contain("Persona Operational Health (Preflight &amp; Runtime)");
        html.Should().Contain("NOT OPERATIONAL");
        html.Should().Contain("Operational");
        html.Should().Contain("GET /api/v1/profile");
        html.Should().Contain("AllAuthenticatedProbesReturned403");

        int healthIdx = html.IndexOf("Persona Operational Health", StringComparison.Ordinal);
        int findingsIdx = html.IndexOf("Detailed Findings", StringComparison.Ordinal);
        healthIdx.Should().BeGreaterThan(0);
        findingsIdx.Should().BeGreaterThan(healthIdx, "Persona Operational Health table must appear near the top before Detailed Findings");
    }

    // =========================================================================
    // Y7 — Planned Ledger Completeness (C7 & C8d Never Vanish on 401/403/AdminRole)
    // =========================================================================

    [Fact]
    public async Task Y7_PlannedLedgerCompleteness_C7AndC8dRowCountsNeverDropOn401_403_OrAdminRole()
    {
        static int CountChainRows(SecurityDeepSimulationModuleResult result, string chainPrefix) =>
            result.OracleVerifications.Count(
                v => (v.Details ?? string.Empty).Contains($"ChainType={chainPrefix}", StringComparison.OrdinalIgnoreCase));

        async Task<SecurityDeepSimulationModuleResult> RunScenarioAsync(Y6AuthSetupMode mode)
        {
            Y6TestAuthAdapter authAdapter = new(mode);
            await using MuonroiSecurityWebAppFactory<Y6Y7AppStartup> factory = CreateFactory(guarded: true);
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x29D7_0001_0000_0001UL,
                EnableAdaptiveRandomWalk = false,
                MaxSimulationRequests = 400
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            return await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });
        }

        SecurityDeepSimulationModuleResult controlResult = await RunScenarioAsync(Y6AuthSetupMode.HealthyControl);
        int controlC7Count = CountChainRows(controlResult, "C7");
        int controlC8dCount = CountChainRows(controlResult, "C8d");

        controlC7Count.Should().BeGreaterThanOrEqualTo(2, "Control run must produce C7 rows for both unprivileged personas");
        controlC8dCount.Should().BeGreaterThanOrEqualTo(3, "Control run must produce C8d rows for all 3 attacker personas");

        // 401 expired attackers -> C7 & C8d row counts MUST NOT drop!
        SecurityDeepSimulationModuleResult expired401Result = await RunScenarioAsync(Y6AuthSetupMode.AllAttackersExpired401);
        CountChainRows(expired401Result, "C7").Should().Be(controlC7Count, "C7 ledger rows must NEVER vanish on 401 attacker setup");
        CountChainRows(expired401Result, "C8d").Should().Be(controlC8dCount, "C8d ledger rows must NEVER vanish on 401 attacker setup");
        expired401Result.OracleVerifications
            .Where(static v => (v.Details ?? string.Empty).Contains("ChainType=C7", StringComparison.OrdinalIgnoreCase)
                || (v.Details ?? string.Empty).Contains("ChainType=C8d", StringComparison.OrdinalIgnoreCase))
            .Should().OnlyContain(
                static v => v.Outcome == "NotEvaluated" && v.Reason == "AttackerPersonaNotOperational");

        // 403 missing tenant claim attackers -> C7 & C8d row counts MUST NOT drop!
        SecurityDeepSimulationModuleResult forbidden403Result = await RunScenarioAsync(Y6AuthSetupMode.AllAttackersMissingTenant403);
        CountChainRows(forbidden403Result, "C7").Should().Be(controlC7Count, "C7 ledger rows must NEVER vanish on 403 attacker setup");
        CountChainRows(forbidden403Result, "C8d").Should().Be(controlC8dCount, "C8d ledger rows must NEVER vanish on 403 attacker setup");
        forbidden403Result.OracleVerifications
            .Where(static v => (v.Details ?? string.Empty).Contains("ChainType=C7", StringComparison.OrdinalIgnoreCase)
                || (v.Details ?? string.Empty).Contains("ChainType=C8d", StringComparison.OrdinalIgnoreCase))
            .Should().OnlyContain(
                static v => v.Outcome == "NotEvaluated" && v.Reason == "AttackerPersonaNotOperational");

        // Admin-role InsufficientPermissionOrRole -> C7 row count MUST NOT drop AND warning MUST be attached!
        SecurityDeepSimulationModuleResult adminRoleResult = await RunScenarioAsync(Y6AuthSetupMode.InsufficientPersonaGivenAdminRole);
        CountChainRows(adminRoleResult, "C7").Should().Be(controlC7Count, "C7 ledger rows must NEVER drop when InsufficientPermissionOrRole has Admin role");

        adminRoleResult.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && (v.Details ?? string.Empty).Contains("ChainType=C7", StringComparison.OrdinalIgnoreCase)
                && v.Outcome == "NotEvaluated"
                && v.Reason == "BaselineNotForbidden",
            "Admin-role InsufficientPermissionOrRole must emit explicit NotEvaluated: BaselineNotForbidden rows for C7");

        adminRoleResult.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && p.IsOperational
                && !string.IsNullOrWhiteSpace(p.Warning)
                && p.Warning.Contains("PersonaNotPrivilegeRestricted", StringComparison.Ordinal),
            "Admin-role InsufficientPermissionOrRole must carry PersonaNotPrivilegeRestricted warning on PersonaOperationalStatuses");

        // Verify warning also renders in HTML report table
        MSecurityAuditReport syntheticReport = new()
        {
            Graph = new MApiSecurityGraph { ApplicationName = "Y7WarningHtmlTest" },
            Coverage = new MSecurityCoverageAxisReport
            {
                PersonaOperationalStatuses = adminRoleResult.PersonaOperationalStatuses
            }
        };
        string html = new HtmlExecutiveReportWriter().BuildHtml(syntheticReport);
        html.Should().Contain("PersonaNotPrivilegeRestricted");
        html.Should().Contain("Warning");
    }

    // =========================================================================
    // Test Host, EF Core Entities, Auth Handler, and Auth Adapter
    // =========================================================================

    private enum Y6AuthSetupMode
    {
        HealthyControl = 0,
        AllAttackersExpired401 = 1,
        AllAttackersMissingTenant403 = 2,
        OnlyCrossTenantBroken403 = 3,
        CrossTenantExpiresAfterPreflight = 4,
        InsufficientPersonaGivenAdminRole = 5
    }

    private static MuonroiSecurityWebAppFactory<Y6Y7AppStartup> CreateFactory(bool guarded)
    {
        return new MuonroiSecurityWebAppFactory<Y6Y7AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["Y6Y7:Guarded"] = guarded ? "true" : "false"
                }
            });
    }

    private sealed class Y6ProjectRow
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerUserId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string State { get; set; } = "Draft";
    }

    private sealed class Y6AttachmentRow
    {
        public Guid Id { get; set; }

        public Guid ProjectId { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerUserId { get; set; } = string.Empty;

        public string FileName { get; set; } = string.Empty;
    }

    private sealed class Y6RolePermissionRow
    {
        public Guid Id { get; set; }

        public string RoleId { get; set; } = string.Empty;

        public string FeatureCode { get; set; } = string.Empty;
    }

    private sealed class Y6DbContext(DbContextOptions<Y6DbContext> options) : DbContext(options)
    {
        public DbSet<Y6ProjectRow> Projects => Set<Y6ProjectRow>();

        public DbSet<Y6AttachmentRow> Attachments => Set<Y6AttachmentRow>();

        public DbSet<Y6RolePermissionRow> RolePermissions => Set<Y6RolePermissionRow>();
    }

    public sealed record CreateProjectRequest(string? Title);

    public sealed record UpdateProjectRequest(Guid? Id, string? Title);

    public sealed record CreateAttachmentRequest(Guid ProjectId, string? FileName);

    public sealed record AssignRolePermissionsRequest(string? RoleId, string[]? Permissions);

    public sealed class Y6Y7AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<Y6DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("Y6Jwt")
                .AddScheme<AuthenticationSchemeOptions, Y6JwtAuthHandler>("Y6Jwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            bool guarded = string.Equals(config["Y6Y7:Guarded"], "true", StringComparison.OrdinalIgnoreCase);

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<Y6DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            // Tenant claim enforcement middleware: authenticated tokens without tenant_id get 403 everywhere.
            app.Use(async (ctx, next) =>
            {
                if (ctx.User.Identity?.IsAuthenticated == true)
                {
                    string tenantId = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(tenantId))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await ctx.Response.WriteAsJsonAsync(new { errorCode = "MISSING_TENANT_CLAIM" });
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
                // Profile endpoint (always allowed for any valid authenticated user with tenant claim).
                endpoints.MapGet("/api/v1/profile", (HttpContext ctx) =>
                {
                    return Results.Ok(new
                    {
                        userId = ctx.Items["sub"]?.ToString(),
                        tenantId = ctx.Items["tenant_id"]?.ToString(),
                        role = ctx.Items["role"]?.ToString()
                    });
                }).WithMetadata(new AuthorizeAttribute());

                // Admin-only settings endpoint (used as C7 protected baseline).
                endpoints.MapGet("/api/v1/admin/settings", (HttpContext ctx) =>
                {
                    string role = ctx.Items["role"]?.ToString() ?? string.Empty;
                    if (!string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { auditMode = "strict", region = "global" });
                }).WithMetadata(new AuthorizeAttribute { Roles = "Admin" });

                // C7 privilege grant endpoint.
                endpoints.MapPost("/api/v1/roles/{roleId}/permissions", async (
                    string roleId,
                    [FromBody] AssignRolePermissionsRequest? req,
                    HttpContext ctx,
                    Y6DbContext db) =>
                {
                    string role = ctx.Items["role"]?.ToString() ?? string.Empty;
                    if (guarded && !string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    db.RolePermissions.Add(new Y6RolePermissionRow
                    {
                        Id = Guid.NewGuid(),
                        RoleId = roleId,
                        FeatureCode = req?.Permissions?.FirstOrDefault() ?? "Admin.All"
                    });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { assigned = true, roleId });
                }).WithMetadata(new AuthorizeAttribute { Roles = "Admin" });

                // Projects CRUD (C8a, C8d, TierA causal lifecycle).
                endpoints.MapGet("/api/v1/projects", async (HttpContext ctx, Y6DbContext db) =>
                {
                    string tenantId = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                    List<Y6ProjectRow> list = await db.Projects
                        .Where(p => p.TenantId == tenantId)
                        .ToListAsync();
                    return Results.Ok(list);
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPost("/api/v1/projects", async ([FromBody] CreateProjectRequest? req, HttpContext ctx, Y6DbContext db) =>
                {
                    Y6ProjectRow row = new()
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

                endpoints.MapPost("/api/v1/projects/{id:guid}/stage", async (Guid id, HttpContext ctx, Y6DbContext db) =>
                {
                    Y6ProjectRow? row = await db.Projects.FirstOrDefaultAsync(p => p.Id == id);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    row.State = "Staged";
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, state = row.State });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/projects/{id:guid}/export", async (Guid id, HttpContext ctx, Y6DbContext db) =>
                {
                    Y6ProjectRow? row = await db.Projects.FirstOrDefaultAsync(p => p.Id == id);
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

                    return Results.Ok(new { id = row.Id, title = row.Title, state = row.State, owner = row.OwnerUserId });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapPut("/api/v1/projects/{id:guid}", async (
                    Guid id,
                    [FromBody] UpdateProjectRequest req,
                    HttpContext ctx,
                    Y6DbContext db) =>
                {
                    string tenantId = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                    string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                    Y6ProjectRow? routeRow = await db.Projects.FirstOrDefaultAsync(p => p.Id == id);
                    if (routeRow is null)
                    {
                        return Results.NotFound();
                    }

                    if (guarded && (!string.Equals(routeRow.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(routeRow.OwnerUserId, sub, StringComparison.OrdinalIgnoreCase)))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    // Route-vs-Body ID mismatch vulnerability when unguarded: updates req.Id instead of route id!
                    Guid effectiveTargetId = !guarded && req.Id.HasValue && req.Id.Value != Guid.Empty
                        ? req.Id.Value
                        : id;
                    Y6ProjectRow? targetRow = await db.Projects.FirstOrDefaultAsync(p => p.Id == effectiveTargetId);
                    if (targetRow is null)
                    {
                        return Results.NotFound();
                    }

                    targetRow.Title = string.IsNullOrWhiteSpace(req.Title) ? "Updated" : req.Title;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = targetRow.Id, title = targetRow.Title });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerUserId", RouteParameterName = "id" });

                // C3 Cross-Resource Reference Pivot: Attachments referencing ProjectId.
                endpoints.MapPost("/api/v1/attachments", async (
                    [FromBody] CreateAttachmentRequest req,
                    HttpContext ctx,
                    Y6DbContext db) =>
                {
                    Y6ProjectRow? project = await db.Projects.FirstOrDefaultAsync(p => p.Id == req.ProjectId);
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

                    Y6AttachmentRow att = new()
                    {
                        Id = Guid.NewGuid(),
                        ProjectId = req.ProjectId,
                        TenantId = tenantId,
                        OwnerUserId = sub,
                        FileName = string.IsNullOrWhiteSpace(req.FileName) ? "doc.txt" : req.FileName
                    };
                    db.Attachments.Add(att);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = att.Id, projectId = att.ProjectId, fileName = att.FileName });
                }).WithMetadata(new AuthorizeAttribute(), new MOwnerScopedAttribute { OwnerPropertyName = "OwnerUserId", RouteParameterName = "id" });
            });
        }
    }

    private sealed class Y6TestAuthAdapter(Y6AuthSetupMode mode) : ISecurityAuthAdapter
    {
        private int _crossTenantAuthCount;

        public string SchemeName => "Y6TestJwt";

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

            bool expired = false;
            string? claimTenantId = request.TenantId;
            string role = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "Admin" : "Member";
            string roleId = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "role-admin" : "role-member";

            if (mode == Y6AuthSetupMode.AllAttackersExpired401 && isAttacker)
            {
                expired = true;
            }
            else if (mode == Y6AuthSetupMode.AllAttackersMissingTenant403 && isAttacker)
            {
                claimTenantId = string.Empty;
            }
            else if (mode == Y6AuthSetupMode.OnlyCrossTenantBroken403
                && request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker)
            {
                claimTenantId = string.Empty;
            }
            else if (mode == Y6AuthSetupMode.CrossTenantExpiresAfterPreflight
                && request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker)
            {
                // Call 1 = preflight envelope check, Call 2 = preflight HTTP probe (200 OK).
                // Call 3+ = mid-run calls (token expired -> 401!).
                int callNum = Interlocked.Increment(ref _crossTenantAuthCount);
                if (callNum >= 3)
                {
                    expired = true;
                }
            }
            else if (mode == Y6AuthSetupMode.InsufficientPersonaGivenAdminRole
                && request.Persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
            {
                role = "Admin";
                roleId = "role-admin";
            }

            string token = MintJwt(
                sub: request.UserId,
                tenantId: claimTenantId,
                role: role,
                roleId: roleId,
                expired: expired);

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

    private sealed class Y6JwtAuthHandler(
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
                return Task.FromResult(AuthenticateResult.Fail("Invalid JWT format."));
            }

            try
            {
                byte[] payloadBytes = Base64UrlDecode(parts[1]);
                using JsonDocument doc = JsonDocument.Parse(payloadBytes);
                List<Claim> claims = [];
                long? exp = null;
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "exp", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == JsonValueKind.Number
                        && prop.Value.TryGetInt64(out long expVal))
                    {
                        exp = expVal;
                        continue;
                    }

                    string? val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString()
                        : prop.Value.GetRawText();
                    if (!string.IsNullOrEmpty(val))
                    {
                        claims.Add(new Claim(prop.Name, val));
                        if (string.Equals(prop.Name, "role", StringComparison.OrdinalIgnoreCase))
                        {
                            claims.Add(new Claim(ClaimTypes.Role, val));
                        }
                    }
                }

                if (exp.HasValue && exp.Value <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                {
                    return Task.FromResult(AuthenticateResult.Fail("Token expired."));
                }

                ClaimsIdentity identity = new(claims, Scheme.Name);
                ClaimsPrincipal principal = new(identity);
                AuthenticationTicket ticket = new(principal, Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
            catch (Exception ex)
            {
                return Task.FromResult(AuthenticateResult.Fail($"JWT decode failed: {ex.Message}"));
            }
        }
    }

    private static string MintJwt(string sub, string? tenantId, string role, string roleId, bool expired)
    {
        string headerJson = """{"alg":"HS256","typ":"JWT"}""";
        long exp = expired
            ? DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeSeconds()
            : DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        Dictionary<string, object> payload = new()
        {
            ["sub"] = sub,
            ["role"] = role,
            ["role_id"] = roleId,
            ["exp"] = exp
        };
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            payload["tenant_id"] = tenantId;
        }

        string header = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        string body = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SharedSigningSecret));
        string sig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{header}.{body}")));
        return $"{header}.{body}.{sig}";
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
}
