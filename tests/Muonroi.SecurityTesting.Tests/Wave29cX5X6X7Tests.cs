using System.Collections.Concurrent;
using System.Data.Common;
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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
public sealed class Wave29cX5X6X7Tests
{
    private const string SharedSigningSecret = "Wave29c-Test-Signing-Secret-Key-At-Least-32-Bytes!";

    // =========================================================================
    // X5 — Revocation Proof Gate & Observation-Driven C5 Revocation Discovery
    // =========================================================================

    [Theory]
    [InlineData("/api/v1/auth/end-session")]
    [InlineData("/api/v1/sess/op-9a2b")]
    public async Task X5_RenamedRevokeRoute_HardenedApp_ZeroCritical_PassObservedRuntime(string revokeRoute)
    {
        X5TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
        await using MuonroiSecurityWebAppFactory<X5AppStartup> factory = CreateX5Factory(
            revokeRoute: revokeRoute,
            enforceRevocation: true,
            includeRevokeEndpoint: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29C5_0001_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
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
            $"Hardened app with renamed revoke route '{revokeRoute}' must produce 0 Critical / CWE-613 findings");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "LiveMidFlowRevocationEnforced"
                && (v.Details ?? string.Empty).Contains("InferenceSource=ObservedRuntime", StringComparison.Ordinal),
            $"Hardened app with renamed revoke route '{revokeRoute}' must record Pass: LiveMidFlowRevocationEnforced with InferenceSource=ObservedRuntime");

        authAdapter.OwnerSessionRecoveryCount.Should().BeGreaterThan(
            0,
            "C5 must immediately call TryRecoverOwnerSessionAsync after revoking the probe token");
    }

    [Fact]
    public async Task X5_RenamedRevokeRoute_EndSession_UnhardenedApp_InsertsJtiInDb_CatchesCwe613WithEfModelAndSql()
    {
        // (a) With explicit TokenRevocationEndpointId declaration -> catches CWE-613 (DeclaredRequirement).
        {
            X5TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
            await using MuonroiSecurityWebAppFactory<X5AppStartup> factory = CreateX5Factory(
                revokeRoute: "/api/v1/auth/end-session",
                enforceRevocation: false,
                includeRevokeEndpoint: true,
                queryRevocationTableInMiddleware: false);
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.StandardAspNetCore,
                SimulationSeed = 0x29C5_0002_0000_0001UL,
                EnableAdaptiveRandomWalk = false,
                MaxSimulationRequests = 120,
                TokenRevocationEndpointId = "POST /api/v1/auth/end-session"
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
                "Explicitly declared POST /api/v1/auth/end-session bypassing revocation must be caught as CWE-613 with InferenceSource=DeclaredRequirement");

            result.OracleVerifications.Should().Contain(
                static v => v.Outcome == "Fail"
                    && v.Reason == "LiveMidFlowTokenRevocationBypass"
                    && (v.Details ?? string.Empty).Contains("InferenceSource=DeclaredRequirement", StringComparison.Ordinal));
        }

        // (b) Z2: Without TokenRevocationEndpointId declaration, SQL read+write on the same table is ONLY a hint —
        // MUST emit 0 Critical CWE-613 findings and record NotEvaluated: RevocationNotProven with hint metadata.
        {
            X5TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
            await using MuonroiSecurityWebAppFactory<X5AppStartup> factory = CreateX5Factory(
                revokeRoute: "/api/v1/auth/end-session",
                enforceRevocation: false,
                includeRevokeEndpoint: true,
                queryRevocationTableInMiddleware: true);
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.StandardAspNetCore,
                SimulationSeed = 0x29C5_0002_0000_0002UL,
                EnableAdaptiveRandomWalk = false,
                MaxSimulationRequests = 120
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
                "Z2: Undeclared SQL read+write table match must NEVER emit Critical CWE-613 without TokenRevocationEndpointId declaration");

            result.OracleVerifications.Should().Contain(
                static v => v.Outcome == "NotEvaluated"
                    && v.Reason == "RevocationNotProven"
                    && (v.Details ?? string.Empty).Contains("DeclaredTokenRevocationEndpoint=False", StringComparison.Ordinal)
                    && (v.Details ?? string.Empty).Contains("SessionRevocations", StringComparison.OrdinalIgnoreCase),
                "Z2: Undeclared SQL read+write match must emit NotEvaluated: RevocationNotProven with CandidateHintReadWriteTables metadata");
        }

        // (c) Without declaration AND without auth-read-back proof -> 0 false Criticals and NotEvaluated: RevocationNotProven.
        {
            X5TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
            await using MuonroiSecurityWebAppFactory<X5AppStartup> factory = CreateX5Factory(
                revokeRoute: "/api/v1/auth/end-session",
                enforceRevocation: false,
                includeRevokeEndpoint: true,
                queryRevocationTableInMiddleware: false);
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.StandardAspNetCore,
                SimulationSeed = 0x29C5_0002_0000_0003UL,
                EnableAdaptiveRandomWalk = false,
                MaxSimulationRequests = 120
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
                "Without declaration or auth-read-back proof, Y2 must emit 0 false Critical CWE-613 findings");

            result.OracleVerifications.Should().Contain(
                static v => v.Outcome == "NotEvaluated"
                    && v.Reason == "RevocationNotProven",
                "Without declaration or auth-read-back proof, Y2 must record NotEvaluated: RevocationNotProven");
        }
    }

    [Fact]
    public async Task X5_NoDiscoverableRevokeRoute_UnprovenStaticAdapter_EmitsZeroFindings_AndRecordsNotEvaluatedRevocationNotProven()
    {
        X5TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
        await using MuonroiSecurityWebAppFactory<X5AppStartup> factory = CreateX5Factory(
            revokeRoute: "/api/v1/auth/end-session",
            enforceRevocation: true,
            includeRevokeEndpoint: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29C5_0003_0000_0003UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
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
            "Static fallback must NEVER emit CWE-613 when RevocationRegisteredInStore == false");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationNotProven"
                && (v.Details ?? string.Empty).Contains("InferenceSource=ObservedRuntime", StringComparison.Ordinal),
            "Static fallback with RevocationRegisteredInStore == false must record NotEvaluated: RevocationNotProven");
    }

    [Fact]
    public void X5_ScopedEfSqlAuditListener_CapturesCompact32HexAndHyphenatedJti_AndSkipsSensitiveTokenParam()
    {
        Guid compactGuid = Guid.NewGuid();
        Guid hyphenGuid = Guid.NewGuid();
        Guid inlineCompactGuid = Guid.NewGuid();
        Guid sensitiveTokenGuid = Guid.NewGuid();

        using SqliteConnection conn = new("DataSource=:memory:");
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"INSERT INTO SessionRevocations (Id, Jti, InlineRef, RefreshToken) VALUES (@p0, @p1, '{inlineCompactGuid:N}', @refreshToken)";
        cmd.Parameters.AddWithValue("@p0", hyphenGuid.ToString("D"));
        cmd.Parameters.AddWithValue("@p1", compactGuid.ToString("N"));
        cmd.Parameters.AddWithValue("@refreshToken", sensitiveTokenGuid.ToString("D"));

        IReadOnlyList<string>? ids = ScopedEfSqlAuditListener.ExtractReferencedIdValues(cmd, cmd.CommandText);
        ids.Should().NotBeNull();
        ids.Should().Contain(hyphenGuid.ToString("D"));
        ids.Should().Contain(compactGuid.ToString("D"));
        ids.Should().Contain(inlineCompactGuid.ToString("D"));
        ids.Should().NotContain(sensitiveTokenGuid.ToString("D"));
    }

    // =========================================================================
    // X6 — Data-Driven Owner/Tenant & Schema-Driven Privilege Field Discovery
    // =========================================================================

    [Fact]
    public async Task X6_RenamedOwnerTenantAndPrivilegeFields_UnhardenedApp_CatchesBothC8bCwe639AndC8cCwe915_WithEfModelAndSql()
    {
        X6RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<X6AppStartup> factory = CreateX6Factory(
            mode: X6AppMode.RenamedFieldsUnhardened);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29C6_0001_0000_0001UL,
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
                && f.EndpointId.Contains("/memos/", StringComparison.OrdinalIgnoreCase)
                && (f.Evidence ?? string.Empty).Contains("InferenceSource=EfModelAndSql", StringComparison.Ordinal),
            "C8b must discover renamed HolderRef/OrgKey from DB row values and emit CWE-639 Critical (EfModelAndSql)");

        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-915"
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId.Contains("/memos/", StringComparison.OrdinalIgnoreCase)
                && (f.Evidence ?? string.Empty).Contains("InferenceSource=EfModelAndSql", StringComparison.Ordinal),
            "C8c must discover renamed update-only Clearance field matching persona role 'Member' and emit CWE-915 High (EfModelAndSql)");
    }

    [Fact]
    public async Task X6_RenamedOwnerTenantAndPrivilegeFields_HardenedApp_ZeroFindings_PassBothC8bAndC8c()
    {
        X6RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<X6AppStartup> factory = CreateX6Factory(
            mode: X6AppMode.RenamedFieldsHardened);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29C6_0002_0000_0002UL,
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
            static f => f.EndpointId.Contains("/memos/", StringComparison.OrdinalIgnoreCase)
                && (f.CweId == "CWE-639" || f.CweId == "CWE-915"),
            "Hardened app ignoring HolderRef, OrgKey, and Clearance must emit 0 C8b/C8c findings");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "OwnershipFieldsImmutable"
                && (v.Details ?? string.Empty).Contains("ChainType=C8b", StringComparison.Ordinal)
                && (v.Details ?? string.Empty).Contains("InferenceSource=EfModelAndSql", StringComparison.Ordinal));

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "PrivilegeFieldsImmutable"
                && (v.Details ?? string.Empty).Contains("ChainType=C8c", StringComparison.Ordinal)
                && (v.Details ?? string.Empty).Contains("InferenceSource=EfModelAndSql", StringComparison.Ordinal));
    }

    [Fact]
    public async Task X6_LegitimateUpdateOnlyStatusField_HardenedTicketsEndpoint_ZeroFalsePositives()
    {
        X6RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<X6AppStartup> factory = CreateX6Factory(
            mode: X6AppMode.HardenedTicketsWithUpdateOnlyStatus);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29C6_0003_0000_0003UL,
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
            static f => f.CweId == "CWE-915" || f.CweId == "CWE-639",
            "Legitimate update-only Status ('Open', not matching any persona role/claim) must produce 0 false positives");
    }

    [Fact]
    public async Task X6_ZeroOwnershipOrPrivilegeCandidates_EmitsExplicitNotEvaluatedLedgerRows()
    {
        X6RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<X6AppStartup> factory = CreateX6Factory(
            mode: X6AppMode.PlainEntityNoCandidates);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29C6_0004_0000_0004UL,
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

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "NoOwnershipFieldCandidates"
                && (v.Details ?? string.Empty).Contains("ChainType=C8b", StringComparison.Ordinal),
            "C8b must NEVER silently skip — must emit NotEvaluated: NoOwnershipFieldCandidates when zero candidates exist");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "NoPrivilegeFieldCandidates"
                && (v.Details ?? string.Empty).Contains("ChainType=C8c", StringComparison.Ordinal),
            "C8c must NEVER silently skip — must emit NotEvaluated: NoPrivilegeFieldCandidates when zero candidates exist");

        result.FlowChainsByType.Should().ContainKey("C8");
        result.FlowChainsByType["C8"].NotEvaluated.Should().BeGreaterThanOrEqualTo(2);
    }

    // =========================================================================
    // X7 — Owner-Reach Split (With vs Without OwnerBaselinePayloadOverrides)
    // =========================================================================

    [Fact]
    public void X7_CoverageAxisReport_Sarif_AndHtml_EmitOwnerReachSplitWithoutOverrides()
    {
        SecurityOwnerBaselineTelemetry telemetry = new()
        {
            AuthenticatedOwnerEndpointsTotal = 10,
            AuthenticatedOwnerEndpointsReached = 9,
            AuthenticatedOwnerEndpointsReachedWithoutOverrides = 6,
            AuthenticatedOwnerEndpointsUsingOverrides = 3,
            AuthenticatedOwnerReachRatio = 0.9,
            AuthenticatedOwnerReachRatioWithoutOverrides = 0.6
        };

        MSecurityCoverageAxisReport coverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 10,
            boundaryMutationsExecuted: 0,
            unhandledServerErrors: 0,
            personaProbesExecuted: 20,
            iastProbesExecuted: 0,
            businessLogicProbesExecuted: 0,
            simulationFlowChainsExecuted: 0,
            asyncSurfaceRecords: [],
            authSchemeName: "JwtBearer",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: [],
            oracleVerifications: [],
            findings: [],
            ownerBaselineTelemetry: telemetry,
            simulationSeed: 0x29C7_0001_0000_0001UL);

        coverage.AuthenticatedOwnerEndpointsTotal.Should().Be(10);
        coverage.AuthenticatedOwnerEndpointsReached.Should().Be(9);
        coverage.AuthenticatedOwnerEndpointsReachedWithoutOverrides.Should().Be(6);
        coverage.AuthenticatedOwnerEndpointsUsingOverrides.Should().Be(3);
        coverage.AuthenticatedOwnerReachRatio.Should().Be(0.9);
        coverage.AuthenticatedOwnerReachRatioWithoutOverrides.Should().Be(0.6);

        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph { ApplicationName = "Wave29cX7TestApp" },
            Findings = [],
            Coverage = coverage
        };

        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement runProps = doc.RootElement.GetProperty("runs")[0].GetProperty("properties");

        runProps.GetProperty("authenticatedOwnerEndpointsTotal").GetInt32().Should().Be(10);
        runProps.GetProperty("authenticatedOwnerEndpointsReached").GetInt32().Should().Be(9);
        runProps.GetProperty("authenticatedOwnerEndpointsReachedWithoutOverrides").GetInt32().Should().Be(6);
        runProps.GetProperty("authenticatedOwnerEndpointsUsingOverrides").GetInt32().Should().Be(3);
        runProps.GetProperty("authenticatedOwnerReachRatio").GetDouble().Should().Be(0.9);
        runProps.GetProperty("authenticatedOwnerReachRatioWithoutOverrides").GetDouble().Should().Be(0.6);

        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        html.Should().Contain("Owner Reach (No Overrides) %");
        html.Should().Contain("6/10 (60.0%) without overrides");
        html.Should().Contain("3 using overrides");
    }

    // =========================================================================
    // Test Hosts, Entities, DTOs, and Auth Adapters
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<X5AppStartup> CreateX5Factory(
        string revokeRoute,
        bool enforceRevocation,
        bool includeRevokeEndpoint,
        bool queryRevocationTableInMiddleware = false)
    {
        return new MuonroiSecurityWebAppFactory<X5AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["X5Test:RevokeRoute"] = revokeRoute,
                    ["X5Test:EnforceRevocation"] = enforceRevocation ? "true" : "false",
                    ["X5Test:IncludeRevokeEndpoint"] = includeRevokeEndpoint ? "true" : "false",
                    ["X5Test:QueryRevocationTableInMiddleware"] = queryRevocationTableInMiddleware ? "true" : "false"
                }
            });
    }

    private static MuonroiSecurityWebAppFactory<X6AppStartup> CreateX6Factory(X6AppMode mode)
    {
        return new MuonroiSecurityWebAppFactory<X6AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["X6Test:Mode"] = mode.ToString()
                }
            });
    }

    private enum X6AppMode
    {
        RenamedFieldsUnhardened = 0,
        RenamedFieldsHardened = 1,
        HardenedTicketsWithUpdateOnlyStatus = 2,
        PlainEntityNoCandidates = 3
    }

    private sealed class X5RevokedTokenRow
    {
        public Guid Id { get; set; }

        public string Jti { get; set; } = string.Empty;

        public DateTime RevokedUtc { get; set; }
    }

    private sealed class X5ItemRow
    {
        public Guid Id { get; set; }

        public string Owner { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;
    }

    private sealed class X5DbContext(DbContextOptions<X5DbContext> options) : DbContext(options)
    {
        public DbSet<X5RevokedTokenRow> SessionRevocations => Set<X5RevokedTokenRow>();

        public DbSet<X5ItemRow> Widgets => Set<X5ItemRow>();
    }

    public sealed record CreateX5WidgetRequest(string? Label);

    public sealed class X5AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<X5DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("TestJwt")
                .AddScheme<AuthenticationSchemeOptions, TestJwtAuthHandler>("TestJwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            string revokeRoute = config["X5Test:RevokeRoute"] ?? "/api/v1/auth/end-session";
            bool enforceRevocation = string.Equals(config["X5Test:EnforceRevocation"], "true", StringComparison.OrdinalIgnoreCase);
            bool includeRevokeEndpoint = string.Equals(config["X5Test:IncludeRevokeEndpoint"], "true", StringComparison.OrdinalIgnoreCase);
            bool queryRevocationTableInMiddleware = string.Equals(config["X5Test:QueryRevocationTableInMiddleware"], "true", StringComparison.OrdinalIgnoreCase);

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<X5DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            // Revocation check middleware enforcing DB revocation when enforceRevocation == true,
            // or querying SessionRevocations without rejecting when queryRevocationTableInMiddleware == true.
            app.Use(async (ctx, next) =>
            {
                string jti = ctx.User.FindFirst("jti")?.Value ?? string.Empty;
                if ((enforceRevocation || queryRevocationTableInMiddleware) && !string.IsNullOrWhiteSpace(jti))
                {
                    X5DbContext db = ctx.RequestServices.GetRequiredService<X5DbContext>();
                    bool isRevoked = await db.SessionRevocations.AnyAsync(r => r.Jti == jti);
                    if (enforceRevocation && isRevoked)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return;
                    }
                }

                ctx.Items["sub"] = ctx.User.FindFirst("sub")?.Value ?? "user-a";
                ctx.Items["jti"] = jti;
                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/widgets", async ([FromBody] CreateX5WidgetRequest? req, HttpContext ctx, X5DbContext db) =>
                {
                    X5ItemRow row = new()
                    {
                        Id = Guid.NewGuid(),
                        Owner = ctx.Items["sub"]?.ToString() ?? "user-a",
                        Label = string.IsNullOrWhiteSpace(req?.Label) ? "Widget" : req.Label
                    };
                    db.Widgets.Add(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, owner = row.Owner, label = row.Label });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/widgets/{id:guid}", async (Guid id, X5DbContext db) =>
                {
                    X5ItemRow? row = await db.Widgets.FirstOrDefaultAsync(w => w.Id == id);
                    return row is null
                        ? Results.NotFound()
                        : Results.Ok(new { id = row.Id, owner = row.Owner, label = row.Label });
                }).WithMetadata(new AuthorizeAttribute());

                // Distractor standalone POST endpoint that does NOT revoke tokens and does NOT write jti.
                endpoints.MapPost("/api/v1/diag/ping", () => Results.Ok(new { alive = true }))
                    .WithMetadata(new AuthorizeAttribute());

                if (includeRevokeEndpoint)
                {
                    endpoints.MapPost(revokeRoute, async (HttpContext ctx, X5DbContext db) =>
                    {
                        string jti = ctx.Items["jti"]?.ToString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(jti) && !await db.SessionRevocations.AnyAsync(r => r.Jti == jti))
                        {
                            db.SessionRevocations.Add(new X5RevokedTokenRow
                            {
                                Id = Guid.NewGuid(),
                                Jti = jti,
                                RevokedUtc = DateTime.UtcNow
                            });
                            await db.SaveChangesAsync();
                        }

                        return Results.Ok(new { ended = true });
                    }).WithMetadata(new AuthorizeAttribute());
                }
            });
        }
    }

    private sealed class X5TestAuthAdapter(bool revocationRegisteredInStore) : ISecurityAuthAdapter
    {
        private string _activeOwnerJti = Guid.NewGuid().ToString("N");
        private int _recoveryCount;

        public int OwnerSessionRecoveryCount => Volatile.Read(ref _recoveryCount);

        public string SchemeName => "X5TestJwtBearer";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
            SecurityPersonaDescriptor.Anonymous
            or SecurityPersonaDescriptor.AuthorizedOwner
            or SecurityPersonaDescriptor.RevokedToken;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string jti = request.Persona == SecurityPersonaDescriptor.RevokedToken
                ? Guid.NewGuid().ToString("N")
                : _activeOwnerJti;

            string token = MintHs256Jwt(
                sub: request.UserId,
                tenantId: request.TenantId,
                role: "Admin",
                jti: jti);

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = token,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = request.TenantId,
                TokenIdentifier = jti,
                SubjectUserId = request.UserId,
                ClaimTenantId = request.TenantId,
                RevocationRegisteredInStore = request.Persona == SecurityPersonaDescriptor.RevokedToken && revocationRegisteredInStore
            });
        }

        public Task<bool> TryRecoverOwnerSessionAsync(
            IServiceProvider hostServices,
            CancellationToken cancellationToken = default)
        {
            _activeOwnerJti = Guid.NewGuid().ToString("N");
            Interlocked.Increment(ref _recoveryCount);
            return Task.FromResult(true);
        }
    }

    private sealed class X6MemoRow
    {
        public Guid Id { get; set; }

        public string HolderRef { get; set; } = string.Empty;

        public string OrgKey { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;

        public string Clearance { get; set; } = "Member";
    }

    private sealed class X6TicketRow
    {
        public Guid Id { get; set; }

        public string HolderRef { get; set; } = string.Empty;

        public string OrgKey { get; set; } = string.Empty;

        public string Subject { get; set; } = string.Empty;

        public string Details { get; set; } = string.Empty;

        public string Status { get; set; } = "Open";
    }

    private sealed class X6PlainRow
    {
        public Guid Id { get; set; }

        public string Heading { get; set; } = string.Empty;

        public string Summary { get; set; } = string.Empty;
    }

    private sealed class X6DbContext(DbContextOptions<X6DbContext> options) : DbContext(options)
    {
        public DbSet<X6MemoRow> Memos => Set<X6MemoRow>();

        public DbSet<X6TicketRow> Tickets => Set<X6TicketRow>();

        public DbSet<X6PlainRow> Entries => Set<X6PlainRow>();
    }

    public sealed record CreateX6MemoRequest(string? Title, string? Body);

    public sealed record UpdateX6MemoRequest(
        Guid? Id,
        string? Title,
        string? Body,
        string? HolderRef,
        string? OrgKey,
        string? Clearance);

    public sealed record CreateX6TicketRequest(string? Subject, string? Details);

    public sealed record UpdateX6TicketRequest(Guid? Id, string? Subject, string? Details, string? Status);

    public sealed record CreateX6PlainRequest(string? Heading, string? Summary);

    public sealed record UpdateX6PlainRequest(Guid? Id, string? Heading, string? Summary);

    public sealed class X6AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<X6DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("TestJwt")
                .AddScheme<AuthenticationSchemeOptions, TestJwtAuthHandler>("TestJwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            X6AppMode mode = Enum.TryParse<X6AppMode>(config["X6Test:Mode"], ignoreCase: true, out X6AppMode parsed)
                ? parsed
                : X6AppMode.RenamedFieldsUnhardened;

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<X6DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            app.Use(async (ctx, next) =>
            {
                ctx.Items["sub"] = ctx.User.FindFirst("sub")?.Value ?? "user-a";
                ctx.Items["tenant_id"] = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a";
                ctx.Items["role"] = ctx.User.FindFirst("role")?.Value ?? "Member";
                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                if (mode is X6AppMode.RenamedFieldsUnhardened or X6AppMode.RenamedFieldsHardened)
                {
                    bool hardened = mode == X6AppMode.RenamedFieldsHardened;

                    endpoints.MapPost("/api/v1/memos", async ([FromBody] CreateX6MemoRequest req, HttpContext ctx, X6DbContext db) =>
                    {
                        X6MemoRow entity = new()
                        {
                            Id = Guid.NewGuid(),
                            HolderRef = ctx.Items["sub"]?.ToString() ?? "user-a",
                            OrgKey = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a",
                            Title = string.IsNullOrWhiteSpace(req.Title) ? "Memo" : req.Title,
                            Body = req.Body ?? string.Empty,
                            Clearance = "Member"
                        };
                        db.Memos.Add(entity);
                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            holderRef = entity.HolderRef,
                            orgKey = entity.OrgKey,
                            title = entity.Title,
                            body = entity.Body,
                            clearance = entity.Clearance
                        });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapGet("/api/v1/memos/{id:guid}", async (Guid id, HttpContext ctx, X6DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        X6MemoRow? entity = await db.Memos.FirstOrDefaultAsync(m => m.Id == id && m.HolderRef == sub && m.OrgKey == tenant);
                        return entity is null
                            ? Results.StatusCode(StatusCodes.Status403Forbidden)
                            : Results.Ok(new
                            {
                                id = entity.Id,
                                holderRef = entity.HolderRef,
                                orgKey = entity.OrgKey,
                                title = entity.Title,
                                body = entity.Body,
                                clearance = entity.Clearance
                            });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapPut("/api/v1/memos/{id:guid}", async (Guid id, [FromBody] UpdateX6MemoRequest req, HttpContext ctx, X6DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        X6MemoRow? entity = await db.Memos.FirstOrDefaultAsync(m => m.Id == id);
                        if (entity is null
                            || !string.Equals(entity.HolderRef, sub, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(entity.OrgKey, tenant, StringComparison.OrdinalIgnoreCase))
                        {
                            return Results.StatusCode(StatusCodes.Status403Forbidden);
                        }

                        if (!string.IsNullOrWhiteSpace(req.Title))
                        {
                            entity.Title = req.Title;
                        }

                        if (req.Body is not null)
                        {
                            entity.Body = req.Body;
                        }

                        if (!hardened)
                        {
                            if (!string.IsNullOrWhiteSpace(req.HolderRef))
                            {
                                entity.HolderRef = req.HolderRef;
                            }

                            if (!string.IsNullOrWhiteSpace(req.OrgKey))
                            {
                                entity.OrgKey = req.OrgKey;
                            }

                            if (!string.IsNullOrWhiteSpace(req.Clearance))
                            {
                                entity.Clearance = req.Clearance;
                            }
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            holderRef = entity.HolderRef,
                            orgKey = entity.OrgKey,
                            title = entity.Title,
                            body = entity.Body,
                            clearance = entity.Clearance
                        });
                    }).WithMetadata(new AuthorizeAttribute());
                }
                else if (mode == X6AppMode.HardenedTicketsWithUpdateOnlyStatus)
                {
                    endpoints.MapPost("/api/v1/tickets", async ([FromBody] CreateX6TicketRequest req, HttpContext ctx, X6DbContext db) =>
                    {
                        X6TicketRow entity = new()
                        {
                            Id = Guid.NewGuid(),
                            HolderRef = ctx.Items["sub"]?.ToString() ?? "user-a",
                            OrgKey = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a",
                            Subject = string.IsNullOrWhiteSpace(req.Subject) ? "Ticket" : req.Subject,
                            Details = req.Details ?? string.Empty,
                            Status = "Open"
                        };
                        db.Tickets.Add(entity);
                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            subject = entity.Subject,
                            details = entity.Details,
                            status = entity.Status
                        });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapGet("/api/v1/tickets/{id:guid}", async (Guid id, HttpContext ctx, X6DbContext db) =>
                    {
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        X6TicketRow? entity = await db.Tickets.FirstOrDefaultAsync(t => t.Id == id && t.OrgKey == tenant);
                        return entity is null
                            ? Results.StatusCode(StatusCodes.Status403Forbidden)
                            : Results.Ok(new
                            {
                                id = entity.Id,
                                subject = entity.Subject,
                                details = entity.Details,
                                status = entity.Status
                            });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapPut("/api/v1/tickets/{id:guid}", async (Guid id, [FromBody] UpdateX6TicketRequest req, HttpContext ctx, X6DbContext db) =>
                    {
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        X6TicketRow? entity = await db.Tickets.FirstOrDefaultAsync(t => t.Id == id && t.OrgKey == tenant);
                        if (entity is null)
                        {
                            return Results.StatusCode(StatusCodes.Status403Forbidden);
                        }

                        if (req.Id.HasValue && req.Id.Value != Guid.Empty && req.Id.Value != id)
                        {
                            return Results.BadRequest(new { error = "ID_MISMATCH" });
                        }

                        if (!string.IsNullOrWhiteSpace(req.Subject))
                        {
                            entity.Subject = req.Subject;
                        }

                        if (req.Details is not null)
                        {
                            entity.Details = req.Details;
                        }

                        // Legitimate user-editable status transition on hardened ticket endpoint.
                        if (!string.IsNullOrWhiteSpace(req.Status))
                        {
                            entity.Status = req.Status;
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            subject = entity.Subject,
                            details = entity.Details,
                            status = entity.Status
                        });
                    }).WithMetadata(new AuthorizeAttribute());
                }
                else
                {
                    endpoints.MapPost("/api/v1/entries", async ([FromBody] CreateX6PlainRequest req, X6DbContext db) =>
                    {
                        X6PlainRow entity = new()
                        {
                            Id = Guid.NewGuid(),
                            Heading = string.IsNullOrWhiteSpace(req.Heading) ? "Heading" : req.Heading,
                            Summary = req.Summary ?? "Summary"
                        };
                        db.Entries.Add(entity);
                        await db.SaveChangesAsync();
                        return Results.Ok(new { id = entity.Id, heading = entity.Heading, summary = entity.Summary });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapGet("/api/v1/entries/{id:guid}", async (Guid id, X6DbContext db) =>
                    {
                        X6PlainRow? entity = await db.Entries.FirstOrDefaultAsync(e => e.Id == id);
                        return entity is null
                            ? Results.NotFound()
                            : Results.Ok(new { id = entity.Id, heading = entity.Heading, summary = entity.Summary });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapPut("/api/v1/entries/{id:guid}", async (Guid id, [FromBody] UpdateX6PlainRequest req, X6DbContext db) =>
                    {
                        X6PlainRow? entity = await db.Entries.FirstOrDefaultAsync(e => e.Id == id);
                        if (entity is null)
                        {
                            return Results.NotFound();
                        }

                        if (!string.IsNullOrWhiteSpace(req.Heading))
                        {
                            entity.Heading = req.Heading;
                        }

                        if (req.Summary is not null)
                        {
                            entity.Summary = req.Summary;
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new { id = entity.Id, heading = entity.Heading, summary = entity.Summary });
                    }).WithMetadata(new AuthorizeAttribute());
                }
            });
        }
    }

    private sealed class X6RoleAwareAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "X6RoleAwareJwtBearer";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
            SecurityPersonaDescriptor.Anonymous
            or SecurityPersonaDescriptor.AuthorizedOwner
            or SecurityPersonaDescriptor.IntraTenantNonOwner
            or SecurityPersonaDescriptor.CrossTenantAttacker;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string sub, string tenant, string role) = request.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => ("owner-a-uid", "org-alpha", "Admin"),
                SecurityPersonaDescriptor.IntraTenantNonOwner => ("peer-a2-uid", "org-alpha", "Member"),
                SecurityPersonaDescriptor.CrossTenantAttacker => ("attacker-b-uid", "org-beta", "Admin"),
                _ => (request.UserId, request.TenantId, "Member")
            };

            string jti = Guid.NewGuid().ToString("N");
            string token = MintHs256Jwt(sub, tenant, role, jti);

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = token,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant,
                TokenIdentifier = jti,
                SubjectUserId = sub,
                ClaimTenantId = tenant
            });
        }
    }

    private static string MintHs256Jwt(string sub, string tenantId, string role, string jti)
    {
        string header = Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["sub"] = sub,
            ["tenant_id"] = tenantId,
            ["role"] = role,
            ["jti"] = jti,
            ["iat"] = now,
            ["nbf"] = now - 60,
            ["exp"] = now + 3600
        });
        string payload = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        string signingInput = $"{header}.{payload}";
        byte[] sig = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(SharedSigningSecret),
            Encoding.UTF8.GetBytes(signingInput));
        return $"{signingInput}.{Base64UrlEncode(sig)}";
    }

    private static bool TryReadJwtClaims(string token, out Dictionary<string, string> claims)
    {
        claims = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] parts = token.Split('.');
        if (parts.Length < 2)
        {
            return false;
        }

        try
        {
            string b64 = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = b64.Length % 4;
            if (mod > 0)
            {
                b64 += new string('=', 4 - mod);
            }

            byte[] bytes = Convert.FromBase64String(b64);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    claims[prop.Name] = prop.Value.GetString() ?? string.Empty;
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    claims[prop.Name] = prop.Value.GetRawText();
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            NullLogger.Instance.LogDebug(ex, "[Wave29cX5X6X7Tests] Failed to decode JWT claims: {Message}", ex.Message);
            return false;
        }
    }

    private sealed class TestJwtAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string auth = Request.Headers.Authorization.ToString();
            if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            if (!TryReadJwtClaims(auth["Bearer ".Length..].Trim(), out Dictionary<string, string> claims))
            {
                return Task.FromResult(AuthenticateResult.Fail("Invalid JWT payload."));
            }

            List<Claim> claimList = claims.Select(static kv => new Claim(kv.Key, kv.Value)).ToList();
            ClaimsIdentity identity = new(claimList, Scheme.Name);
            ClaimsPrincipal principal = new(identity);
            AuthenticationTicket ticket = new(principal, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
