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
using Microsoft.Extensions.Configuration;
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
public sealed class Wave29hX1X2X3Tests
{
    private const string SharedSigningSecret = "Wave29h-X1X2X3-Signing-Secret-Key-At-Least-32-Bytes-Long!";

    // =========================================================================
    // X1 Unit Tests: Law 2 Ordering, Caller-Identity Ambiguity, ID-Scoped Read
    // Invariant, and Identity-Only Snapshot Matching
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void X1_Law2Unit_CallerIdentityWithVictimDataEmitsCritical_NotPass(bool isIdScopedRead)
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-111111111111";
        const string victimUserId = "victim-user-a";
        const string attackerUserId = "attacker-user-b";
        const string victimTenantId = "tenant-a";
        const string attackerTenantId = "tenant-b";

        FlowEntityRowSnapshot victimSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "ExportRecords",
            EntityTypeName: "ExportRecord",
            KeyValue: victimId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = victimId,
                ["TenantId"] = victimTenantId,
                ["OwnerUserId"] = victimUserId,
                ["FileName"] = "victim-payroll-2026.csv",
                ["Content"] = "CONFIDENTIAL-VICTIM-LEDGER-99182"
            });

        // Endpoint leaks victim's fileName and content while stamping caller's userId into the response DTO.
        string leakedWithCallerAuditUserJson = $$"""
            {
              "isSuccess": true,
              "data": {
                "fileName": "victim-payroll-2026.csv",
                "content": "CONFIDENTIAL-VICTIM-LEDGER-99182",
                "userId": "{{attackerUserId}}"
              }
            }
            """;

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakedWithCallerAuditUserJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            requestQueryOrRouteEcho: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "attacker-file.csv" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bbbbbbbb-2222-4222-8222-222222222222" },
            attackerTenantId: attackerTenantId,
            attackerUserId: attackerUserId,
            victimTenantId: victimTenantId,
            victimUserId: victimUserId,
            isIdScopedRead: isIdScopedRead);

        result.Verdict.Should().Be("ConfirmedFail", "victim-exclusive snapshot fields MUST be checked BEFORE caller-identity classification");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        result.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");

        // Even when ownerSnapshot is unavailable (null), returning targetEntityId + domain field with caller userId must still be SuspectedFail (High), never Pass.
        string leakedWithTargetIdAndCallerUserJson = $$"""
            {
              "isSuccess": true,
              "data": {
                "id": "{{victimId}}",
                "fileName": "victim-payroll-2026.csv",
                "userId": "{{attackerUserId}}"
              }
            }
            """;

        FlowLawEvaluationResult noSnapshotResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakedWithTargetIdAndCallerUserJson,
            ownerSnapshot: null,
            targetEntityId: victimId,
            requestQueryOrRouteEcho: victimId,
            attackerTenantId: attackerTenantId,
            attackerUserId: attackerUserId,
            victimTenantId: victimTenantId,
            victimUserId: victimUserId,
            isIdScopedRead: isIdScopedRead);

        noSnapshotResult.Verdict.Should().Be("SuspectedFail");
        noSnapshotResult.RecommendedSeverity.Should().Be(MSecuritySeverity.High);
        noSnapshotResult.Reason.Should().Be("UnauthorizedDisclosureSuspectedNoSnapshotMatch");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void X1_Law2Unit_CallerIdentityOnlyWithoutConfirmedEntityId_EmitsNotEvaluatedOwnershipAmbiguous(bool isIdScopedRead)
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-111111111111";
        const string attackerKnownId = "bbbbbbbb-2222-4222-8222-222222222222";
        const string unseenEntityId = "cccccccc-3333-4333-8333-333333333333";

        FlowEntityRowSnapshot victimSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Notes",
            EntityTypeName: "Note",
            KeyValue: victimId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = victimId,
                ["TenantId"] = "tenant-a",
                ["OwnerUserId"] = "user-a",
                ["SecretBody"] = "VICTIM-SECRET-XYZ"
            });

        // Response contains caller's userId, but its entity ID is NOT in attackerKnownEntityIds and no victim snapshot fields match.
        string callerUserOnlyJson = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{unseenEntityId}}",
                  "userId": "user-b",
                  "summary": "UnconfirmedRecordSummary"
                }
              ]
            }
            """;

        FlowLawEvaluationResult userOnlyResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: callerUserOnlyJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerKnownId },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: isIdScopedRead);

        userOnlyResult.Verdict.Should().Be("NotEvaluated", "caller-identity-only match without a confirmed attacker entity ID must NEVER produce Pass");
        userOnlyResult.Reason.Should().Be("OwnershipAmbiguous");
        userOnlyResult.Evidence.Should().Contain("AmbiguousIdentityElements=1");
        userOnlyResult.Evidence.Should().Contain("ConfirmedAttackerElements=0");

        // Same invariant when only caller tenantId matches without a confirmed entity ID.
        string callerTenantOnlyJson = $$"""
            {
              "isSuccess": true,
              "data": {
                "id": "{{unseenEntityId}}",
                "tenantId": "tenant-b",
                "summary": "UnconfirmedTenantSummary"
              }
            }
            """;

        FlowLawEvaluationResult tenantOnlyResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: callerTenantOnlyJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerKnownId },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: isIdScopedRead);

        tenantOnlyResult.Verdict.Should().Be("NotEvaluated");
        tenantOnlyResult.Reason.Should().Be("OwnershipAmbiguous");
        tenantOnlyResult.Evidence.Should().Contain("AmbiguousIdentityElements=1");
    }

    [Fact]
    public void X1_Law2Unit_IdScopedReadWithConfirmedAttackerId_NeverReturnsPassViaFiltering()
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-111111111111";
        const string attackerId = "bbbbbbbb-2222-4222-8222-222222222222";

        FlowEntityRowSnapshot victimSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Documents",
            EntityTypeName: "Document",
            KeyValue: victimId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = victimId,
                ["TenantId"] = "tenant-a",
                ["Title"] = "VictimPrivateTitle"
            });

        string attackerEntityJson = $$"""
            {
              "isSuccess": true,
              "data": {
                "id": "{{attackerId}}",
                "tenantId": "tenant-b",
                "title": "AttackerOwnTitle"
              }
            }
            """;

        // On an ID-scoped read (GET /api/docs/{victimId}), returning non-empty JSON must NEVER yield Pass via element filtering.
        FlowLawEvaluationResult idScopedResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerEntityJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AttackerOwnTitle" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: true);

        idScopedResult.Verdict.Should().Be("NotEvaluated");
        idScopedResult.Reason.Should().Be("OwnershipAmbiguous");
        idScopedResult.Evidence.Should().Contain("IsIdScopedRead=True");
        idScopedResult.Evidence.Should().Contain("ConfirmedAttackerElements=1");

        // Contrast: on a non-ID-scoped collection read containing exclusively confirmed attacker-owned entities, Pass is still valid.
        string collectionJson = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerId}}",
                  "tenantId": "tenant-b",
                  "title": "AttackerOwnTitle"
                }
              ]
            }
            """;

        FlowLawEvaluationResult collectionResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: collectionJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AttackerOwnTitle" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId },
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false);

        collectionResult.Verdict.Should().Be("Pass");
        collectionResult.Reason.Should().Be("OnlyAttackerOwnedEntitiesReturned");
    }

    [Fact]
    public void X1_Law2Unit_RestrictSnapshotMatchToIdentityOnly_IgnoresSharedFreeText_CatchesVictimId()
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-111111111111";
        const string otherId = "dddddddd-4444-4444-8444-444444444444";

        FlowEntityRowSnapshot victimSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Widgets",
            EntityTypeName: "Widget",
            KeyValue: victimId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = victimId,
                ["TenantId"] = "tenant-a",
                ["OwnerUserId"] = "user-a",
                ["Name"] = "ValidSample",
                ["Title"] = "ValidSample"
            });

        // 1. Shared free-text ("ValidSample") in a collection with different ID -> ignored under identity-only matching (zero Critical).
        string sharedFreeTextCollectionJson = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{otherId}}",
                  "name": "ValidSample",
                  "title": "ValidSample"
                }
              ]
            }
            """;

        // 1a. Shared free-text ("ValidSample") in a collection with unknown ID and no DB proof -> NotEvaluated: VictimPresenceUnprovable (0 Fail, 0 Critical, 0 false Pass).
        FlowLawEvaluationResult ignoredFreeText = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: sharedFreeTextCollectionJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: true);

        ignoredFreeText.Verdict.Should().Be("NotEvaluated");
        ignoredFreeText.Reason.Should().Be("VictimPresenceUnprovable");
        ignoredFreeText.RecommendedSeverity.Should().NotBe(MSecuritySeverity.Critical);

        // 1b. Same payload with DB proof confirming otherId belongs to attacker's tenant ("tenant-b") -> Pass: AllReturnedRowsVerifiedAttackerTenant.
        Dictionary<string, FlowEntityRowSnapshot> dbVerifiedAttackerSnapshots = new(StringComparer.OrdinalIgnoreCase)
        {
            [otherId] = new FlowEntityRowSnapshot(
                Found: true,
                ObservationSource: "LocalDbSnapshot",
                TableName: "Widgets",
                EntityTypeName: "Widget",
                KeyValue: otherId,
                ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = otherId,
                    ["TenantId"] = "tenant-b",
                    ["OwnerUserId"] = "user-b",
                    ["Name"] = "ValidSample",
                    ["Title"] = "ValidSample"
                })
        };

        FlowLawEvaluationResult verifiedAttackerFreeText = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: sharedFreeTextCollectionJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: true,
            returnedElementSnapshots: dbVerifiedAttackerSnapshots);

        verifiedAttackerFreeText.Verdict.Should().Be("Pass");
        verifiedAttackerFreeText.Reason.Should().Be("AllReturnedRowsVerifiedAttackerTenant");
        verifiedAttackerFreeText.RecommendedSeverity.Should().NotBe(MSecuritySeverity.Critical);

        // 2. Real leak containing victim's entity ID -> still caught as Critical!
        string leakWithVictimIdJson = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{victimId}}",
                  "name": "ValidSample"
                }
              ]
            }
            """;

        FlowLawEvaluationResult caughtVictimId = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakWithVictimIdJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: false,
            restrictSnapshotMatchToIdentityOnly: true);

        caughtVictimId.Verdict.Should().Be("ConfirmedFail");
        caughtVictimId.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        caughtVictimId.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");

        // 3. Real leak containing distinct victim tenant ID (without victim entity ID) -> still caught as Critical!
        string leakWithVictimTenantJson = $$"""
            {
              "isSuccess": true,
              "data": {
                "id": "{{otherId}}",
                "tenantId": "tenant-a",
                "name": "ValidSample"
              }
            }
            """;

        FlowLawEvaluationResult caughtVictimTenant = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakWithVictimTenantJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerTenantId: "tenant-b",
            attackerUserId: "user-b",
            victimTenantId: "tenant-a",
            victimUserId: "user-a",
            isIdScopedRead: true,
            restrictSnapshotMatchToIdentityOnly: true);

        caughtVictimTenant.Verdict.Should().Be("ConfirmedFail");
        caughtVictimTenant.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        caughtVictimTenant.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");
    }

    // =========================================================================
    // X2 Integration Tests: Adaptive Unique-Tag Fallback (Compact & Untagged)
    // =========================================================================

    [Fact]
    public async Task X2_EndToEnd_HiddenMaxLengthProducer_FallsBackToCompactOrUntaggedAndSucceeds()
    {
        W29hAuthAdapter authAdapter = new();

        // Part A: Hidden max-length = 8 (no DataAnnotations, no DB column MaxLength), tenant-isolated -> Compact fallback succeeds, 0 Critical.
        await using (MuonroiSecurityWebAppFactory<X2HiddenConstraintStartup> compactIsolatedFactory =
            CreateX2Factory(X2ValidationMode.HiddenMaxLen8, leakCrossTenant: false))
        {
            using HttpClient client = compactIsolatedFactory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(compactIsolatedFactory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x29A0B1C2D3E4F501UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 16,
                MaxSimulationRequests = 180
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = compactIsolatedFactory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

            using IServiceScope scope = compactIsolatedFactory.Services.CreateScope();
            X2DbContext db = scope.ServiceProvider.GetRequiredService<X2DbContext>();
            List<X2RecordEntity> created = await db.Records.AsNoTracking().ToListAsync();
            created.Count.Should().BeGreaterThanOrEqualTo(2, "Compact tag fallback must succeed against hidden maxLength=8 producer");
            created.Should().OnlyContain(static r => r.Label.Length <= 8);

            result.Findings
                .Where(static f => f.Severity == MSecuritySeverity.Critical)
                .Should().BeEmpty("isolated app with compact-tag fallback must produce 0 false Critical findings");
        }

        // Part B: Pure-alpha hidden validation (rejects hyphens & digits -> falls back all the way to Untagged),
        // isolated app produces 0 false Critical, while leaky app still catches genuine leak via ID as Critical CWE-639.
        await using (MuonroiSecurityWebAppFactory<X2HiddenConstraintStartup> untaggedIsolatedFactory =
            CreateX2Factory(X2ValidationMode.AlphaOnlyMaxLen16, leakCrossTenant: false))
        {
            using HttpClient client = untaggedIsolatedFactory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(untaggedIsolatedFactory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x29A0B1C2D3E4F502UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 16,
                MaxSimulationRequests = 180
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = untaggedIsolatedFactory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

            using IServiceScope scope = untaggedIsolatedFactory.Services.CreateScope();
            X2DbContext db = scope.ServiceProvider.GetRequiredService<X2DbContext>();
            int createdCount = await db.Records.AsNoTracking().CountAsync();
            createdCount.Should().BeGreaterThanOrEqualTo(1, "Untagged fallback must succeed when producer rejects tagged characters");

            result.Findings
                .Where(static f => f.Severity == MSecuritySeverity.Critical)
                .Should().BeEmpty("untagged entities must restrict snapshot matching to identity-only so identical baseline strings produce 0 false Critical");
        }

        await using (MuonroiSecurityWebAppFactory<X2HiddenConstraintStartup> untaggedLeakyFactory =
            CreateX2Factory(X2ValidationMode.AlphaOnlyMaxLen16, leakCrossTenant: true))
        {
            using HttpClient client = untaggedLeakyFactory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(untaggedLeakyFactory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x29A0B1C2D3E4F503UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 20,
                MaxSimulationRequests = 220
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = untaggedLeakyFactory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

            result.Findings.Should().Contain(
                static f => f.Severity == MSecuritySeverity.Critical
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase),
                "even after Untagged fallback, genuine cross-tenant disclosure must still emit Critical CWE-639 via entity/tenant ID");
        }
    }

    // =========================================================================
    // X3 Integration Test: Reserved C5 Budget + Budget Metrics in Result,
    // Coverage, SARIF, and HTML
    // =========================================================================

    [Fact]
    public async Task X3_EndToEnd_ReservedC5Budget_RunsC5EvenWhenEarlierChainsExhaustMainBudget_AndReportsBudgetMetrics()
    {
        W29hAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<X3BudgetAndC5Startup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        const int tightBudget = 60; // Reserves Math.Min(30, 60 / 10) = 6 requests exclusively for C5.
        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x29A0B1C2D3E4F504UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 40,
            MaxSimulationRequests = tightBudget,
            TokenRevocationEndpointId = "POST /api/v1/auth/revoke"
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

        // 1. Budget metrics populated accurately on SecurityDeepSimulationModuleResult.
        result.MaxSimulationRequests.Should().Be(tightBudget);
        result.ProbesExecuted.Should().BeLessThanOrEqualTo(tightBudget);
        result.BudgetExhaustedChainsCount.Should().BeGreaterThan(0, "tight budget must cause earlier chains to report budget exhaustion");
        result.BudgetExhaustedChainsByType.Should().NotBeNull();
        result.BudgetExhaustedChainsByType!.Values.Sum().Should().Be(result.BudgetExhaustedChainsCount);

        // 2. C5 STILL executed using its reserved budget despite earlier chains exhausting the main budget!
        result.FlowChainsByType.Should().ContainKey("C5");
        result.FlowChainsByType["C5"].Attempted.Should().BeGreaterThan(
            0,
            "reserved C5 budget must guarantee C5 executes even when earlier chains exhaust the main budget");
        result.FlowChainsByType["C5"].BudgetExhausted.Should().Be(0);

        // 3. Full orchestrator + SARIF + HTML surface SimulationRequestsUsed, SimulationMaxRequests, BudgetExhaustedChainsCount, BudgetExhaustedChainsByType.
        MuonroiSecurityTestOptions auditOpts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            EnableDeepRuntimeSimulation = true,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 40,
            MaxSimulationRequests = tightBudget,
            SimulationSeed = 0x29A0B1C2D3E4F504UL,
            TokenRevocationEndpointId = "POST /api/v1/auth/revoke"
        };

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, auditOpts);

        report.Coverage.SimulationMaxRequests.Should().Be(tightBudget);
        report.Coverage.SimulationRequestsUsed.Should().BeGreaterThan(0);
        report.Coverage.SimulationRequestsUsed.Should().BeLessThanOrEqualTo(tightBudget);
        report.Coverage.BudgetExhaustedChainsCount.Should().BeGreaterThan(0);
        report.Coverage.BudgetExhaustedChainsByType.Should().NotBeNull();
        report.Coverage.BudgetExhaustedChainsByType!.Values.Sum().Should().Be(report.Coverage.BudgetExhaustedChainsCount);

        string sarifJson = new SarifReportWriter().Serialize(report);
        using (JsonDocument sarifDoc = JsonDocument.Parse(sarifJson))
        {
            JsonElement props = sarifDoc.RootElement
                .GetProperty("runs")[0]
                .GetProperty("properties");
            props.GetProperty("simulationRequestsUsed").GetInt32().Should().Be(report.Coverage.SimulationRequestsUsed);
            props.GetProperty("simulationMaxRequests").GetInt32().Should().Be(tightBudget);
            props.GetProperty("budgetExhaustedChainsCount").GetInt32().Should().Be(report.Coverage.BudgetExhaustedChainsCount);
            props.GetProperty("budgetExhaustedChainsByType").ValueKind.Should().Be(JsonValueKind.Object);
        }

        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        html.Should().Contain($"Requests used: {report.Coverage.SimulationRequestsUsed} / {tightBudget}");
        html.Should().Contain($"Budget-exhausted chains: {report.Coverage.BudgetExhaustedChainsCount}");
    }

    // =========================================================================
    // Shared JWT Auth Adapter & Handler for Wave 29h Tests
    // =========================================================================

    private sealed class W29hAuthAdapter : ISecurityAuthAdapter
    {
        public static readonly Guid TenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        public static readonly Guid TenantBGuid = Guid.Parse("22222222-2222-4222-8222-222222222222");

        public string SchemeName => "W29hJwt";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.Anonymous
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

            (string sub, string tenant, string role) = request.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => ("owner-a", TenantAGuid.ToString("D"), "Admin"),
                SecurityPersonaDescriptor.CrossTenantAttacker => ("attacker-b", TenantBGuid.ToString("D"), "Admin"),
                SecurityPersonaDescriptor.IntraTenantNonOwner => ("peer-a", TenantAGuid.ToString("D"), "Member"),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => ("lowpriv-a", TenantAGuid.ToString("D"), "Member"),
                _ => ("anon", string.Empty, string.Empty)
            };

            string jwt = CreateSignedJwt(sub, tenant, role);
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = jwt,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant
            });
        }

        private static string CreateSignedJwt(string sub, string tenantId, string role)
        {
            string headerJson = """{"alg":"HS256","typ":"JWT"}""";
            long exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
            string payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["sub"] = sub,
                ["tenant_id"] = tenantId,
                ["role"] = role,
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["exp"] = exp
            });

            string h = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
            string p = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
            using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SharedSigningSecret));
            string sig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{h}.{p}")));
            return $"{h}.{p}.{sig}";
        }

        private static string Base64UrlEncode(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class W29hJwtAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        W29hRevokedTokenStore? revokedStore = null) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? authHeader = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string token = authHeader["Bearer ".Length..].Trim();
            string[] parts = token.Split('.');
            if (parts.Length != 3)
            {
                return Task.FromResult(AuthenticateResult.Fail("Malformed token"));
            }

            try
            {
                byte[] payloadBytes = Base64UrlDecode(parts[1]);
                using JsonDocument doc = JsonDocument.Parse(payloadBytes);
                List<Claim> claims = [];
                string? jti = null;
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    string val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                    claims.Add(new Claim(prop.Name, val));
                    if (string.Equals(prop.Name, "jti", StringComparison.OrdinalIgnoreCase))
                    {
                        jti = val;
                    }
                    else if (string.Equals(prop.Name, "role", StringComparison.OrdinalIgnoreCase))
                    {
                        claims.Add(new Claim(ClaimTypes.Role, val));
                    }
                    else if (string.Equals(prop.Name, "sub", StringComparison.OrdinalIgnoreCase))
                    {
                        claims.Add(new Claim(ClaimTypes.NameIdentifier, val));
                    }
                }

                if (revokedStore is not null && !string.IsNullOrWhiteSpace(jti) && revokedStore.IsRevoked(jti))
                {
                    return Task.FromResult(AuthenticateResult.Fail("Token revoked"));
                }

                ClaimsIdentity identity = new(claims, Scheme.Name);
                ClaimsPrincipal principal = new(identity);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "[W29hJwtAuthHandler] Failed parsing JWT token: {Message}", ex.Message);
                return Task.FromResult(AuthenticateResult.Fail("Invalid token"));
            }
        }

        private static byte[] Base64UrlDecode(string input)
        {
            string padded = input.Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod > 0)
            {
                padded += new string('=', 4 - mod);
            }

            return Convert.FromBase64String(padded);
        }
    }

    public sealed class W29hRevokedTokenStore
    {
        private readonly ConcurrentDictionary<string, byte> _revokedJtis = new(StringComparer.OrdinalIgnoreCase);

        public void Revoke(string jti)
        {
            if (!string.IsNullOrWhiteSpace(jti))
            {
                _revokedJtis[jti] = 1;
            }
        }

        public bool IsRevoked(string jti) => _revokedJtis.ContainsKey(jti);
    }

    // =========================================================================
    // X2 Test App: Hidden Length / Character Constraints Without DataAnnotations
    // =========================================================================

    public enum X2ValidationMode
    {
        HiddenMaxLen8 = 0,
        AlphaOnlyMaxLen16 = 1
    }

    private static MuonroiSecurityWebAppFactory<X2HiddenConstraintStartup> CreateX2Factory(
        X2ValidationMode mode,
        bool leakCrossTenant)
    {
        return new MuonroiSecurityWebAppFactory<X2HiddenConstraintStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["X2Test:Mode"] = mode.ToString(),
                    ["X2Test:LeakCrossTenant"] = leakCrossTenant ? "true" : "false"
                }
            });
    }

    public sealed record X2AppConfig(X2ValidationMode Mode, bool LeakCrossTenant);

    public sealed class X2RecordEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerId { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;
    }

    public sealed class X2DbContext(DbContextOptions<X2DbContext> options) : DbContext(options)
    {
        public DbSet<X2RecordEntity> Records => Set<X2RecordEntity>();
    }

    public sealed class CreateX2RecordRequest
    {
        public string Label { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/x2records")]
    public sealed class X2RecordsController(X2DbContext db, X2AppConfig config) : ControllerBase
    {
        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<X2RecordEntity> rows = config.LeakCrossTenant
                ? await db.Records.AsNoTracking().ToListAsync(ct)
                : await db.Records.AsNoTracking().Where(r => r.TenantId == tenant).ToListAsync(ct);

            return Ok(new
            {
                isSuccess = true,
                data = rows.Select(static r => new { id = r.Id, tenantId = r.TenantId, label = r.Label })
            });
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetByIdAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X2RecordEntity? row = await db.Records.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!config.LeakCrossTenant && !string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, errorCode = "FORBIDDEN" });
            }

            return Ok(new { isSuccess = true, data = new { id = row.Id, tenantId = row.TenantId, label = row.Label } });
        }

        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateX2RecordRequest req, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(req.Label))
            {
                return BadRequest(new { isSuccess = false, errorCode = "LABEL_REQUIRED" });
            }

            if (config.Mode == X2ValidationMode.HiddenMaxLen8 && req.Label.Length > 8)
            {
                return BadRequest(new { isSuccess = false, errorCode = "LABEL_TOO_LONG" });
            }

            if (config.Mode == X2ValidationMode.AlphaOnlyMaxLen16
                && (req.Label.Length > 16 || !req.Label.All(char.IsLetter)))
            {
                return BadRequest(new { isSuccess = false, errorCode = "LABEL_INVALID_FORMAT" });
            }

            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            X2RecordEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = tenant,
                OwnerId = sub,
                Label = req.Label
            };
            db.Records.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/v1/x2records/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, tenantId = entity.TenantId, label = entity.Label } });
        }
    }

    public sealed class X2HiddenConstraintStartup(IConfiguration configuration)
    {
        public void ConfigureServices(IServiceCollection services)
        {
            X2ValidationMode mode = Enum.TryParse<X2ValidationMode>(configuration["X2Test:Mode"], out X2ValidationMode parsed)
                ? parsed
                : X2ValidationMode.HiddenMaxLen8;
            bool leak = string.Equals(configuration["X2Test:LeakCrossTenant"], "true", StringComparison.OrdinalIgnoreCase);

            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(new X2AppConfig(mode, leak));
            services.AddSingleton(conn);
            services.AddDbContext<X2DbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("W29hJwt")
                .AddScheme<AuthenticationSchemeOptions, W29hJwtAuthHandler>("W29hJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(X2RecordsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                X2DbContext db = scope.ServiceProvider.GetRequiredService<X2DbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // X3 Test App: Multi-Family API + Live Token Revocation Endpoint
    // =========================================================================

    public sealed class X3Entity
    {
        public Guid Id { get; set; }

        public string Family { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Status { get; set; } = "Draft";
    }

    public sealed class X3DbContext(DbContextOptions<X3DbContext> options) : DbContext(options)
    {
        public DbSet<X3Entity> Items => Set<X3Entity>();
    }

    public sealed class X3ItemRequest
    {
        public string Title { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/auth")]
    public sealed class X3AuthController(W29hRevokedTokenStore store) : ControllerBase
    {
        [HttpPost("revoke")]
        public IActionResult Revoke()
        {
            string? jti = User.FindFirstValue("jti");
            if (!string.IsNullOrWhiteSpace(jti))
            {
                store.Revoke(jti);
            }

            return Ok(new { isSuccess = true, revoked = true });
        }
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/alpha")]
    public sealed class X3AlphaController(X3DbContext db) : ControllerBase
    {
        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<X3Entity> rows = await db.Items.AsNoTracking().Where(i => i.Family == "alpha" && i.TenantId == tenant).ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows });
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity? row = await db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id && i.Family == "alpha", ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            return Ok(new { isSuccess = true, data = row });
        }

        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] X3ItemRequest req, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity e = new() { Id = Guid.NewGuid(), Family = "alpha", TenantId = tenant, Title = req.Title };
            db.Items.Add(e);
            await db.SaveChangesAsync(ct);
            return Created($"/api/v1/alpha/{e.Id}", new { isSuccess = true, data = e });
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> UpdateAsync(Guid id, [FromBody] X3ItemRequest req, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity? row = await db.Items.FirstOrDefaultAsync(i => i.Id == id && i.Family == "alpha", ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            row.Title = req.Title;
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = row });
        }

        [HttpPost("{id:guid}/approve")]
        public async Task<IActionResult> ApproveAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity? row = await db.Items.FirstOrDefaultAsync(i => i.Id == id && i.Family == "alpha", ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            row.Status = "Approved";
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = row });
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity? row = await db.Items.FirstOrDefaultAsync(i => i.Id == id && i.Family == "alpha", ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            db.Items.Remove(row);
            await db.SaveChangesAsync(ct);
            return NoContent();
        }
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/beta")]
    public sealed class X3BetaController(X3DbContext db) : ControllerBase
    {
        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<X3Entity> rows = await db.Items.AsNoTracking().Where(i => i.Family == "beta" && i.TenantId == tenant).ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows });
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity? row = await db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id && i.Family == "beta", ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            return Ok(new { isSuccess = true, data = row });
        }

        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] X3ItemRequest req, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity e = new() { Id = Guid.NewGuid(), Family = "beta", TenantId = tenant, Title = req.Title };
            db.Items.Add(e);
            await db.SaveChangesAsync(ct);
            return Created($"/api/v1/beta/{e.Id}", new { isSuccess = true, data = e });
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> UpdateAsync(Guid id, [FromBody] X3ItemRequest req, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity? row = await db.Items.FirstOrDefaultAsync(i => i.Id == id && i.Family == "beta", ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            row.Title = req.Title;
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = row });
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            X3Entity? row = await db.Items.FirstOrDefaultAsync(i => i.Id == id && i.Family == "beta", ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            db.Items.Remove(row);
            await db.SaveChangesAsync(ct);
            return NoContent();
        }
    }

    public sealed class X3BudgetAndC5Startup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(new W29hRevokedTokenStore());
            services.AddSingleton(conn);
            services.AddDbContext<X3DbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("W29hJwt")
                .AddScheme<AuthenticationSchemeOptions, W29hJwtAuthHandler>("W29hJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(
                        typeof(X3AuthController),
                        typeof(X3AlphaController),
                        typeof(X3BetaController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                X3DbContext db = scope.ServiceProvider.GetRequiredService<X3DbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class SingleControllerFeatureProvider(params Type[] controllerTypes)
        : Microsoft.AspNetCore.Mvc.ApplicationParts.IApplicationFeatureProvider<Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature>
    {
        public void PopulateFeature(
            IEnumerable<Microsoft.AspNetCore.Mvc.ApplicationParts.ApplicationPart> parts,
            Microsoft.AspNetCore.Mvc.Controllers.ControllerFeature feature)
        {
            foreach (Type type in controllerTypes)
            {
                feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(type));
            }
        }
    }
}
