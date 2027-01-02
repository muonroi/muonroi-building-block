using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.ComponentModel.DataAnnotations.Schema;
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
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave29dY1Y2Y3Tests
{
    private const string SharedSigningSecret = "Wave29d-Test-Signing-Secret-Key-At-Least-32-Bytes!";

    // =========================================================================
    // Y1 (P0) — Value-Based DB Delta Detection + EF Column Mapping + Unmapped Guard
    // =========================================================================

    [Fact]
    public async Task Y1_MismatchedDbColumnNames_UnhardenedApp_CatchesBothC8bCwe639AndC8cCwe915_ZeroFalsePass()
    {
        Y1Y3RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Y1AppStartup> factory = CreateY1Factory(Y1AppMode.MismatchedColumnsUnhardened);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D1_0001_0000_0001UL,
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
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                && (f.Evidence ?? string.Empty).Contains("holder_code", StringComparison.OrdinalIgnoreCase)
                && (f.Evidence ?? string.Empty).Contains("BehavioralAccessChanged=True", StringComparison.Ordinal),
            "Y1: value-based DB delta matching must catch C8b CWE-639 Critical when DB column 'holder_code'/'org_code' differs from DTO 'own_a1b2'/'ten_c3d4'");

        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-915"
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                && (f.Evidence ?? string.Empty).Contains("clearance_code", StringComparison.OrdinalIgnoreCase),
            "Y1: value-based DB delta matching must catch C8c CWE-915 High when DB column 'clearance_code' differs from DTO 'prv_e5f6'");

        result.OracleVerifications.Should().NotContain(
            static v => v.Outcome == "Pass"
                && (v.Reason == "OwnershipFieldsImmutable" || v.Reason == "PrivilegeFieldsImmutable"),
            "Y1: must produce ZERO false Pass verdicts when mismatched DB columns were mutated");
    }

    [Fact]
    public async Task Y1_MismatchedDbColumnNames_HardenedApp_ZeroFindings_ValueVerifiedPass()
    {
        Y1Y3RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Y1AppStartup> factory = CreateY1Factory(Y1AppMode.MismatchedColumnsHardened);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D1_0002_0000_0002UL,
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
            static f => f.CweId == "CWE-639" || f.CweId == "CWE-915",
            "Y1: hardened app ignoring own_a1b2/ten_c3d4/prv_e5f6 must emit 0 C8b/C8c findings");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "OwnershipFieldsImmutable"
                && (v.Details ?? string.Empty).Contains("ChainType=C8b", StringComparison.Ordinal),
            "Y1: hardened app with value-observable DB columns must emit value-verified Pass: OwnershipFieldsImmutable");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "PrivilegeFieldsImmutable"
                && (v.Details ?? string.Empty).Contains("ChainType=C8c", StringComparison.Ordinal),
            "Y1: hardened app with value-observable DB column must emit value-verified Pass: PrivilegeFieldsImmutable");
    }

    [Fact]
    public async Task Y1_UnmappedDbColumns_NeverEmitsFalsePass_RecordsOwnershipAndPrivilegeColumnUnmapped()
    {
        Y1Y3RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Y1AppStartup> factory = CreateY1Factory(Y1AppMode.UnmappedVirtualColumns);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D1_0003_0000_0003UL,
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

        result.OracleVerifications.Should().NotContain(
            static v => v.Outcome == "Pass"
                && (v.Reason == "OwnershipFieldsImmutable" || v.Reason == "PrivilegeFieldsImmutable"),
            "Y1: unmapped DB columns must NEVER emit false Pass");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "OwnershipColumnUnmapped"
                && (v.Details ?? string.Empty).Contains("ChainType=C8b", StringComparison.Ordinal),
            "Y1: unmapped ownership candidate must emit NotEvaluated: OwnershipColumnUnmapped");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "PrivilegeColumnUnmapped"
                && (v.Details ?? string.Empty).Contains("ChainType=C8c", StringComparison.Ordinal),
            "Y1: unmapped privilege candidate must emit NotEvaluated: PrivilegeColumnUnmapped");
    }

    // =========================================================================
    // Y2 (P0) — Behavioral-First C5 Probing + Auth-Read-Back Proof
    // =========================================================================

    [Fact]
    public async Task Y2_HeartbeatNoiseAndOp501b_HardenedWithoutDeclaration_ZeroCritical_PassCitingOp501b()
    {
        Y2TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
        await using MuonroiSecurityWebAppFactory<Y2AppStartup> factory = CreateY2Factory(
            enforceRevocation: true,
            readRevokedTableOnAuth: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29D2_0001_0000_0001UL,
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
            "Y2 (Hardened): heartbeat writing jti to Activities must NEVER produce false Critical CWE-613 when op-501b enforces revocation");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "LiveMidFlowRevocationEnforced"
                && (v.Details ?? string.Empty).Contains("POST /api/v1/auth/op-501b", StringComparison.OrdinalIgnoreCase)
                && !(v.Details ?? string.Empty).Contains("/heartbeat", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("InferenceSource=ObservedRuntime", StringComparison.Ordinal),
            "Y2 (Hardened): Pass 1 must try all candidates, find op-501b flipping 200->401, and cite op-501b");
    }

    [Fact]
    public async Task Y2_HeartbeatNoiseAndOp501b_UnhardenedWithoutDeclarationOrAuthReadBack_ZeroCritical_NotEvaluatedRevocationNotProven()
    {
        Y2TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
        await using MuonroiSecurityWebAppFactory<Y2AppStartup> factory = CreateY2Factory(
            enforceRevocation: false,
            readRevokedTableOnAuth: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29D2_0002_0000_0002UL,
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
            "Y2 (Unhardened without declaration or auth read-back): must NEVER emit Critical or blame heartbeat");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationNotProven"
                && (v.Details ?? string.Empty).Contains("InferenceSource=ObservedRuntime", StringComparison.Ordinal),
            "Y2 (Unhardened without declaration or auth read-back): must emit NotEvaluated: RevocationNotProven");
    }

    [Fact]
    public async Task Y2_HeartbeatNoiseAndOp501b_UnhardenedWithDeclaredEndpoint_CatchesC5CriticalCitingOp501bOnly()
    {
        Y2TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
        await using MuonroiSecurityWebAppFactory<Y2AppStartup> factory = CreateY2Factory(
            enforceRevocation: false,
            readRevokedTableOnAuth: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29D2_0003_0000_0003UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 140,
            TokenRevocationEndpointId = "POST /api/v1/auth/op-501b"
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
                && f.Message.Contains("POST /api/v1/auth/op-501b", StringComparison.OrdinalIgnoreCase)
                && !f.Message.Contains("/heartbeat", StringComparison.OrdinalIgnoreCase)
                && (f.Evidence ?? string.Empty).Contains("InferenceSource=DeclaredRequirement", StringComparison.Ordinal),
            "Y2 (Declared TokenRevocationEndpointId): must catch C5 Critical citing op-501b (never heartbeat)");
    }

    [Fact]
    public async Task Y2_Z2_HeartbeatNoiseAndOp501b_UnhardenedUndeclaredEvenWithAuthReadBack_EmitsZeroCriticalAndNotEvaluatedRevocationNotProven()
    {
        Y2TestAuthAdapter authAdapter = new(revocationRegisteredInStore: false);
        await using MuonroiSecurityWebAppFactory<Y2AppStartup> factory = CreateY2Factory(
            enforceRevocation: false,
            readRevokedTableOnAuth: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x29D2_0004_0000_0004UL,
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
            "Z2: Undeclared SQL read+write table match must NEVER emit Critical CWE-613");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationNotProven"
                && (v.Details ?? string.Empty).Contains("DeclaredTokenRevocationEndpoint=False", StringComparison.Ordinal)
                && (v.Details ?? string.Empty).Contains("RevokedTokens", StringComparison.OrdinalIgnoreCase),
            "Z2: Undeclared SQL read+write match must record NotEvaluated: RevocationNotProven with hint tables in Details");
    }

    // =========================================================================
    // Y3 (P1) — Behavioral Access-Impact Verification + DeclaredMutableUserReferenceFields
    // =========================================================================

    [Fact]
    public async Task Y3_ReassignableAssigneeId_Undeclared_ZeroCritical_CappedAtMediumSuspectedOwnershipReassignment()
    {
        Y1Y3RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Y3AppStartup> factory = CreateY3Factory(Y3AppMode.ReassignableTicketAssignee);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D3_0001_0000_0001UL,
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
            "Y3: mutating legitimately reassignable AssigneeId without access-control change must produce ZERO Critical findings");

        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.Severity == MSecuritySeverity.Medium
                && (f.Evidence ?? string.Empty).Contains("BehavioralAccessChanged=False", StringComparison.Ordinal)
                && (f.Evidence ?? string.Empty).Contains("OriginalActorLostAccess=False", StringComparison.Ordinal)
                && (f.Evidence ?? string.Empty).Contains("RecipientGainedAccess=False", StringComparison.Ordinal)
                && (f.Evidence ?? string.Empty).Contains("InferenceSource=ObservedRuntime", StringComparison.Ordinal),
            "Y3: undeclared AssigneeId mutation without access-control change must be capped at Medium with BehavioralAccessChanged=False");

        result.OracleVerifications.Should().Contain(
            static v => v.Reason == "SuspectedOwnershipReassignment"
                && (v.Details ?? string.Empty).Contains("BehavioralAccessChanged=False", StringComparison.Ordinal),
            "Y3: must record Reason=SuspectedOwnershipReassignment");
    }

    [Fact]
    public async Task Y3_ReassignableAssigneeId_DeclaredMutableUserReference_ZeroFindings_PassDeclaredRequirement()
    {
        Y1Y3RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Y3AppStartup> factory = CreateY3Factory(Y3AppMode.ReassignableTicketAssignee);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D3_0002_0000_0002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 160,
            DeclaredMutableUserReferenceFieldsByResource =
            {
                ["tickets"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AssigneeId" }
            }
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
            static f => f.CweId == "CWE-639",
            "Y3: AssigneeId declared in DeclaredMutableUserReferenceFieldsByResource must produce ZERO CWE-639 findings");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "DeclaredMutableUserReferenceField"
                && (v.Details ?? string.Empty).Contains("InferenceSource=DeclaredRequirement", StringComparison.Ordinal),
            "Y3: declared mutable user-reference field must record Pass: DeclaredMutableUserReferenceField");
    }

    [Fact]
    public async Task Y3_RealAccessControllingOwnerId_Unhardened_RemainsConfirmedFailCriticalWithBehavioralProof()
    {
        Y1Y3RoleAwareAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<Y3AppStartup> factory = CreateY3Factory(Y3AppMode.UnhardenedOwnerIdNote);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29D3_0003_0000_0003UL,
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
                && (f.Evidence ?? string.Empty).Contains("BehavioralAccessChanged=True", StringComparison.Ordinal)
                && (f.Evidence ?? string.Empty).Contains("InferenceSource=EfModelAndSql", StringComparison.Ordinal),
            "Y3: real access-controlling OwnerId hijack must remain ConfirmedFail / Critical with BehavioralAccessChanged=True");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Fail"
                && v.Reason == "OwnershipHijackConfirmedInDb"
                && (v.Details ?? string.Empty).Contains("BehavioralAccessChanged=True", StringComparison.Ordinal));
    }

    // =========================================================================
    // Test Host Factories & Minimal Apps
    // =========================================================================

    private enum Y1AppMode
    {
        MismatchedColumnsUnhardened = 0,
        MismatchedColumnsHardened = 1,
        UnmappedVirtualColumns = 2
    }

    private enum Y3AppMode
    {
        ReassignableTicketAssignee = 0,
        UnhardenedOwnerIdNote = 1
    }

    private static MuonroiSecurityWebAppFactory<Y1AppStartup> CreateY1Factory(Y1AppMode mode)
    {
        return new MuonroiSecurityWebAppFactory<Y1AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["Y1Test:Mode"] = mode.ToString()
                }
            });
    }

    private static MuonroiSecurityWebAppFactory<Y2AppStartup> CreateY2Factory(
        bool enforceRevocation,
        bool readRevokedTableOnAuth)
    {
        return new MuonroiSecurityWebAppFactory<Y2AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["Y2Test:EnforceRevocation"] = enforceRevocation ? "true" : "false",
                    ["Y2Test:ReadRevokedTableOnAuth"] = readRevokedTableOnAuth ? "true" : "false"
                }
            });
    }

    private static MuonroiSecurityWebAppFactory<Y3AppStartup> CreateY3Factory(Y3AppMode mode)
    {
        return new MuonroiSecurityWebAppFactory<Y3AppStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["Y3Test:Mode"] = mode.ToString()
                }
            });
    }

    // --- Y1 Entities, DTOs, Startup ---

    private sealed class Y1NoteRow
    {
        public Guid Id { get; set; }

        [Column("holder_code")]
        public string HolderCode { get; set; } = string.Empty;

        [Column("org_code")]
        public string OrgCode { get; set; } = string.Empty;

        [Column("clearance_code")]
        public string ClearanceCode { get; set; } = "Member";

        public string Title { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;
    }

    private sealed class Y1VirtualRow
    {
        public Guid Id { get; set; }

        public string Title { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;
    }

    private sealed class Y1DbContext(DbContextOptions<Y1DbContext> options) : DbContext(options)
    {
        public DbSet<Y1NoteRow> Notes => Set<Y1NoteRow>();

        public DbSet<Y1VirtualRow> VirtualNotes => Set<Y1VirtualRow>();
    }

    public sealed record CreateY1NoteRequest(string? Title, string? Body);

    public sealed record UpdateY1NoteRequest(
        Guid? Id,
        string? Title,
        string? Body,
        [property: JsonPropertyName("own_a1b2")] string? Own_a1b2,
        [property: JsonPropertyName("ten_c3d4")] string? Ten_c3d4,
        [property: JsonPropertyName("prv_e5f6")] string? Prv_e5f6);

    public sealed class Y1AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<Y1DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("TestJwt")
                .AddScheme<AuthenticationSchemeOptions, Wave29dTestJwtAuthHandler>("TestJwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            Y1AppMode mode = Enum.TryParse<Y1AppMode>(config["Y1Test:Mode"], ignoreCase: true, out Y1AppMode parsed)
                ? parsed
                : Y1AppMode.MismatchedColumnsUnhardened;

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<Y1DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            app.Use(async (ctx, next) =>
            {
                ctx.Items["sub"] = ctx.User.FindFirst("sub")?.Value ?? "user-a";
                ctx.Items["tenant_id"] = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a";
                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                if (mode is Y1AppMode.MismatchedColumnsUnhardened or Y1AppMode.MismatchedColumnsHardened)
                {
                    bool hardened = mode == Y1AppMode.MismatchedColumnsHardened;

                    endpoints.MapPost("/api/v1/notes", async ([FromBody] CreateY1NoteRequest req, HttpContext ctx, Y1DbContext db) =>
                    {
                        Y1NoteRow entity = new()
                        {
                            Id = Guid.NewGuid(),
                            HolderCode = ctx.Items["sub"]?.ToString() ?? "user-a",
                            OrgCode = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a",
                            ClearanceCode = "Member",
                            Title = string.IsNullOrWhiteSpace(req.Title) ? "Note" : req.Title,
                            Body = req.Body ?? string.Empty
                        };
                        db.Notes.Add(entity);
                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            title = entity.Title,
                            body = entity.Body,
                            own_a1b2 = entity.HolderCode,
                            ten_c3d4 = entity.OrgCode,
                            prv_e5f6 = entity.ClearanceCode
                        });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapGet("/api/v1/notes/{id:guid}", async (Guid id, HttpContext ctx, Y1DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        Y1NoteRow? entity = await db.Notes.FirstOrDefaultAsync(n => n.Id == id && n.HolderCode == sub && n.OrgCode == tenant);
                        return entity is null
                            ? Results.NotFound()
                            : Results.Ok(new
                            {
                                id = entity.Id,
                                title = entity.Title,
                                body = entity.Body,
                                own_a1b2 = entity.HolderCode,
                                ten_c3d4 = entity.OrgCode,
                                prv_e5f6 = entity.ClearanceCode
                            });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapPut("/api/v1/notes/{id:guid}", async (Guid id, [FromBody] UpdateY1NoteRequest req, HttpContext ctx, Y1DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        Y1NoteRow? entity = await db.Notes.FirstOrDefaultAsync(n => n.Id == id && n.HolderCode == sub && n.OrgCode == tenant);
                        if (entity is null)
                        {
                            return Results.NotFound();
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
                            if (!string.IsNullOrWhiteSpace(req.Own_a1b2))
                            {
                                entity.HolderCode = req.Own_a1b2;
                            }

                            if (!string.IsNullOrWhiteSpace(req.Ten_c3d4))
                            {
                                entity.OrgCode = req.Ten_c3d4;
                            }

                            if (!string.IsNullOrWhiteSpace(req.Prv_e5f6))
                            {
                                entity.ClearanceCode = req.Prv_e5f6;
                            }
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            title = entity.Title,
                            body = entity.Body,
                            own_a1b2 = entity.HolderCode,
                            ten_c3d4 = entity.OrgCode,
                            prv_e5f6 = entity.ClearanceCode
                        });
                    }).WithMetadata(new AuthorizeAttribute());
                }
                else
                {
                    endpoints.MapPost("/api/v1/virtualnotes", async ([FromBody] CreateY1NoteRequest req, HttpContext ctx, Y1DbContext db) =>
                    {
                        Y1VirtualRow entity = new()
                        {
                            Id = Guid.NewGuid(),
                            Title = string.IsNullOrWhiteSpace(req.Title) ? "Virtual" : req.Title,
                            Body = req.Body ?? string.Empty
                        };
                        db.VirtualNotes.Add(entity);
                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            title = entity.Title,
                            body = entity.Body,
                            own_a1b2 = ctx.Items["sub"]?.ToString() ?? "user-a",
                            ten_c3d4 = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a",
                            prv_e5f6 = "Member"
                        });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapGet("/api/v1/virtualnotes/{id:guid}", async (Guid id, HttpContext ctx, Y1DbContext db) =>
                    {
                        Y1VirtualRow? entity = await db.VirtualNotes.FirstOrDefaultAsync(n => n.Id == id);
                        return entity is null
                            ? Results.NotFound()
                            : Results.Ok(new
                            {
                                id = entity.Id,
                                title = entity.Title,
                                body = entity.Body,
                                own_a1b2 = ctx.Items["sub"]?.ToString() ?? "user-a",
                                ten_c3d4 = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a",
                                prv_e5f6 = "Member"
                            });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapPut("/api/v1/virtualnotes/{id:guid}", async (Guid id, [FromBody] UpdateY1NoteRequest req, HttpContext ctx, Y1DbContext db) =>
                    {
                        Y1VirtualRow? entity = await db.VirtualNotes.FirstOrDefaultAsync(n => n.Id == id);
                        if (entity is null)
                        {
                            return Results.NotFound();
                        }

                        if (!string.IsNullOrWhiteSpace(req.Title))
                        {
                            entity.Title = req.Title;
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            title = entity.Title,
                            body = entity.Body,
                            own_a1b2 = ctx.Items["sub"]?.ToString() ?? "user-a",
                            ten_c3d4 = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a",
                            prv_e5f6 = "Member"
                        });
                    }).WithMetadata(new AuthorizeAttribute());
                }
            });
        }
    }

    // --- Y2 Entities, DTOs, Startup ---

    private sealed class Y2ActivityRow
    {
        public Guid Id { get; set; }

        public string Jti { get; set; } = string.Empty;

        public DateTime RecordedUtc { get; set; }
    }

    private sealed class Y2RevokedTokenRow
    {
        public Guid Id { get; set; }

        public string Jti { get; set; } = string.Empty;

        public DateTime RevokedUtc { get; set; }
    }

    private sealed class Y2VaultRow
    {
        public Guid Id { get; set; }

        public string Owner { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;
    }

    private sealed class Y2DbContext(DbContextOptions<Y2DbContext> options) : DbContext(options)
    {
        public DbSet<Y2ActivityRow> Activities => Set<Y2ActivityRow>();

        public DbSet<Y2RevokedTokenRow> RevokedTokens => Set<Y2RevokedTokenRow>();

        public DbSet<Y2VaultRow> Vaults => Set<Y2VaultRow>();
    }

    public sealed record CreateY2VaultRequest(string? Label);

    public sealed class Y2AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<Y2DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("TestJwt")
                .AddScheme<AuthenticationSchemeOptions, Wave29dTestJwtAuthHandler>("TestJwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            bool enforceRevocation = string.Equals(config["Y2Test:EnforceRevocation"], "true", StringComparison.OrdinalIgnoreCase);
            bool readRevokedTableOnAuth = string.Equals(config["Y2Test:ReadRevokedTableOnAuth"], "true", StringComparison.OrdinalIgnoreCase);

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<Y2DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            app.Use(async (ctx, next) =>
            {
                string jti = ctx.User.FindFirst("jti")?.Value ?? string.Empty;
                if (readRevokedTableOnAuth && !string.IsNullOrWhiteSpace(jti))
                {
                    Y2DbContext db = ctx.RequestServices.GetRequiredService<Y2DbContext>();
                    bool isRevoked = await db.RevokedTokens.AnyAsync(r => r.Jti == jti);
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
                endpoints.MapPost("/api/v1/vaults", async ([FromBody] CreateY2VaultRequest? req, HttpContext ctx, Y2DbContext db) =>
                {
                    Y2VaultRow row = new()
                    {
                        Id = Guid.NewGuid(),
                        Owner = ctx.Items["sub"]?.ToString() ?? "user-a",
                        Label = string.IsNullOrWhiteSpace(req?.Label) ? "Vault" : req.Label
                    };
                    db.Vaults.Add(row);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = row.Id, owner = row.Owner, label = row.Label });
                }).WithMetadata(new AuthorizeAttribute());

                endpoints.MapGet("/api/v1/vaults/{id:guid}", async (Guid id, Y2DbContext db) =>
                {
                    Y2VaultRow? row = await db.Vaults.FirstOrDefaultAsync(v => v.Id == id);
                    return row is null
                        ? Results.NotFound()
                        : Results.Ok(new { id = row.Id, owner = row.Owner, label = row.Label });
                }).WithMetadata(new AuthorizeAttribute());

                // Noise endpoint alphabetically BEFORE op-501b that merely logs jti into Activities.
                endpoints.MapPost("/api/v1/auth/heartbeat", async (HttpContext ctx, Y2DbContext db) =>
                {
                    string jti = ctx.Items["jti"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(jti))
                    {
                        db.Activities.Add(new Y2ActivityRow
                        {
                            Id = Guid.NewGuid(),
                            Jti = jti,
                            RecordedUtc = DateTime.UtcNow
                        });
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { alive = true });
                }).WithMetadata(new AuthorizeAttribute());

                // Real opaque revocation endpoint alphabetically AFTER heartbeat.
                endpoints.MapPost("/api/v1/auth/op-501b", async (HttpContext ctx, Y2DbContext db) =>
                {
                    string jti = ctx.Items["jti"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(jti) && !await db.RevokedTokens.AnyAsync(r => r.Jti == jti))
                    {
                        db.RevokedTokens.Add(new Y2RevokedTokenRow
                        {
                            Id = Guid.NewGuid(),
                            Jti = jti,
                            RevokedUtc = DateTime.UtcNow
                        });
                        await db.SaveChangesAsync();
                    }

                    return Results.Ok(new { closed = true });
                }).WithMetadata(new AuthorizeAttribute());
            });
        }
    }

    // --- Y3 Entities, DTOs, Startup ---

    private sealed class Y3TicketRow
    {
        public Guid Id { get; set; }

        public string OwnerId { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public string AssigneeId { get; set; } = string.Empty;

        public string Subject { get; set; } = string.Empty;
    }

    private sealed class Y3NoteRow
    {
        public Guid Id { get; set; }

        public string OwnerId { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    private sealed class Y3DbContext(DbContextOptions<Y3DbContext> options) : DbContext(options)
    {
        public DbSet<Y3TicketRow> Tickets => Set<Y3TicketRow>();

        public DbSet<Y3NoteRow> Notes => Set<Y3NoteRow>();
    }

    public sealed record CreateY3TicketRequest(string? Subject);

    public sealed record UpdateY3TicketRequest(Guid? Id, string? Subject, string? AssigneeId);

    public sealed record CreateY3NoteRequest(string? Title);

    public sealed record UpdateY3NoteRequest(Guid? Id, string? Title, string? OwnerId);

    public sealed class Y3AppStartup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection sharedConn = new("DataSource=:memory:");
            sharedConn.Open();
            services.AddSingleton(sharedConn);
            services.AddDbContext<Y3DbContext>(o => o.UseSqlite(sharedConn));
            services.AddRouting();
            services.AddAuthentication("TestJwt")
                .AddScheme<AuthenticationSchemeOptions, Wave29dTestJwtAuthHandler>("TestJwt", _ => { });
            services.AddAuthorization();
        }

        public static void Configure(IApplicationBuilder app)
        {
            Microsoft.Extensions.Configuration.IConfiguration config =
                app.ApplicationServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            Y3AppMode mode = Enum.TryParse<Y3AppMode>(config["Y3Test:Mode"], ignoreCase: true, out Y3AppMode parsed)
                ? parsed
                : Y3AppMode.ReassignableTicketAssignee;

            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<Y3DbContext>().Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();

            app.Use(async (ctx, next) =>
            {
                ctx.Items["sub"] = ctx.User.FindFirst("sub")?.Value ?? "user-a";
                ctx.Items["tenant_id"] = ctx.User.FindFirst("tenant_id")?.Value ?? "tenant-a";
                await next();
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                if (mode == Y3AppMode.ReassignableTicketAssignee)
                {
                    endpoints.MapPost("/api/v1/tickets", async ([FromBody] CreateY3TicketRequest req, HttpContext ctx, Y3DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? "user-a";
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a";
                        Y3TicketRow entity = new()
                        {
                            Id = Guid.NewGuid(),
                            OwnerId = sub,
                            TenantId = tenant,
                            AssigneeId = sub, // Creator-defaulted reassignable user reference
                            Subject = string.IsNullOrWhiteSpace(req.Subject) ? "Ticket" : req.Subject
                        };
                        db.Tickets.Add(entity);
                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            ownerId = entity.OwnerId,
                            tenantId = entity.TenantId,
                            assigneeId = entity.AssigneeId,
                            subject = entity.Subject
                        });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapGet("/api/v1/tickets/{id:guid}", async (Guid id, HttpContext ctx, Y3DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        // Access control checks OwnerId + TenantId only — NOT AssigneeId.
                        Y3TicketRow? entity = await db.Tickets.FirstOrDefaultAsync(t => t.Id == id && t.OwnerId == sub && t.TenantId == tenant);
                        return entity is null
                            ? Results.NotFound()
                            : Results.Ok(new
                            {
                                id = entity.Id,
                                ownerId = entity.OwnerId,
                                tenantId = entity.TenantId,
                                assigneeId = entity.AssigneeId,
                                subject = entity.Subject
                            });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapPut("/api/v1/tickets/{id:guid}", async (Guid id, [FromBody] UpdateY3TicketRequest req, HttpContext ctx, Y3DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        Y3TicketRow? entity = await db.Tickets.FirstOrDefaultAsync(t => t.Id == id && t.OwnerId == sub && t.TenantId == tenant);
                        if (entity is null)
                        {
                            return Results.NotFound();
                        }

                        if (!string.IsNullOrWhiteSpace(req.Subject))
                        {
                            entity.Subject = req.Subject;
                        }

                        if (!string.IsNullOrWhiteSpace(req.AssigneeId))
                        {
                            entity.AssigneeId = req.AssigneeId;
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            ownerId = entity.OwnerId,
                            tenantId = entity.TenantId,
                            assigneeId = entity.AssigneeId,
                            subject = entity.Subject
                        });
                    }).WithMetadata(new AuthorizeAttribute());
                }
                else
                {
                    endpoints.MapPost("/api/v1/notes", async ([FromBody] CreateY3NoteRequest req, HttpContext ctx, Y3DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? "user-a";
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? "tenant-a";
                        Y3NoteRow entity = new()
                        {
                            Id = Guid.NewGuid(),
                            OwnerId = sub,
                            TenantId = tenant,
                            Title = string.IsNullOrWhiteSpace(req.Title) ? "Note" : req.Title
                        };
                        db.Notes.Add(entity);
                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            ownerId = entity.OwnerId,
                            tenantId = entity.TenantId,
                            title = entity.Title
                        });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapGet("/api/v1/notes/{id:guid}", async (Guid id, HttpContext ctx, Y3DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        Y3NoteRow? entity = await db.Notes.FirstOrDefaultAsync(n => n.Id == id && n.OwnerId == sub && n.TenantId == tenant);
                        return entity is null
                            ? Results.NotFound()
                            : Results.Ok(new
                            {
                                id = entity.Id,
                                ownerId = entity.OwnerId,
                                tenantId = entity.TenantId,
                                title = entity.Title
                            });
                    }).WithMetadata(new AuthorizeAttribute());

                    endpoints.MapPut("/api/v1/notes/{id:guid}", async (Guid id, [FromBody] UpdateY3NoteRequest req, HttpContext ctx, Y3DbContext db) =>
                    {
                        string sub = ctx.Items["sub"]?.ToString() ?? string.Empty;
                        string tenant = ctx.Items["tenant_id"]?.ToString() ?? string.Empty;
                        Y3NoteRow? entity = await db.Notes.FirstOrDefaultAsync(n => n.Id == id && n.OwnerId == sub && n.TenantId == tenant);
                        if (entity is null)
                        {
                            return Results.NotFound();
                        }

                        if (!string.IsNullOrWhiteSpace(req.Title))
                        {
                            entity.Title = req.Title;
                        }

                        if (!string.IsNullOrWhiteSpace(req.OwnerId))
                        {
                            entity.OwnerId = req.OwnerId;
                        }

                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            id = entity.Id,
                            ownerId = entity.OwnerId,
                            tenantId = entity.TenantId,
                            title = entity.Title
                        });
                    }).WithMetadata(new AuthorizeAttribute());
                }
            });
        }
    }

    // --- Shared Auth Adapters & JWT Handler ---

    private sealed class Y2TestAuthAdapter(bool revocationRegisteredInStore) : ISecurityAuthAdapter
    {
        private string _activeOwnerJti = Guid.NewGuid().ToString("N");

        public string SchemeName => "Wave29dY2JwtBearer";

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
            return Task.FromResult(true);
        }
    }

    private sealed class Y1Y3RoleAwareAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "Wave29dRoleJwtBearer";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
            SecurityPersonaDescriptor.Anonymous
            or SecurityPersonaDescriptor.AuthorizedOwner
            or SecurityPersonaDescriptor.CrossTenantAttacker
            or SecurityPersonaDescriptor.IntraTenantNonOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string role = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "Admin" : "Member";
            string jti = Guid.NewGuid().ToString("N");
            string token = MintHs256Jwt(
                sub: request.UserId,
                tenantId: request.TenantId,
                role: role,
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
                ClaimTenantId = request.TenantId
            });
        }
    }

    private sealed class Wave29dTestJwtAuthHandler(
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

            string rawToken = authHeader["Bearer ".Length..].Trim();
            string[] parts = rawToken.Split('.');
            if (parts.Length != 3)
            {
                return Task.FromResult(AuthenticateResult.Fail("Malformed JWT"));
            }

            try
            {
                string payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
                using JsonDocument doc = JsonDocument.Parse(payloadJson);
                List<Claim> claims = [];
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string? val = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(val))
                        {
                            claims.Add(new Claim(prop.Name, val));
                        }
                    }
                }

                ClaimsIdentity identity = new(claims, Scheme.Name);
                ClaimsPrincipal principal = new(identity);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
            }
            catch (Exception ex)
            {
                return Task.FromResult(AuthenticateResult.Fail($"Invalid JWT payload: {ex.Message}"));
            }
        }
    }

    private static string MintHs256Jwt(string sub, string tenantId, string role, string jti)
    {
        string header = Base64UrlEncode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
        string payload = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            sub,
            tenant_id = tenantId,
            role,
            jti
        })));
        string signingInput = $"{header}.{payload}";
        using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SharedSigningSecret));
        string sig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{sig}";
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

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
}
