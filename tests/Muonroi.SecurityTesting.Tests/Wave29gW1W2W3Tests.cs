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
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave29gW1W2W3Tests
{
    private const string SharedSigningSecret = "Wave29g-W1W2W3-Signing-Secret-Key-At-Least-32-Bytes-Long!";

    // =========================================================================
    // W1 Unit Tests: Law 2 attacker-owned JSON element & field-value filtering
    // =========================================================================

    [Fact]
    public void W1_Law2Unit_IdenticalContentOwnRecordProducesZeroCritical_WhileGenuineLeakStillEmitsCritical()
    {
        const string victimId = "11111111-1111-1111-1111-111111111111";
        const string attackerId = "22222222-2222-2222-2222-222222222222";
        const string victimTenant = "tenant-a";
        const string attackerTenant = "tenant-b";

        FlowEntityRowSnapshot victimSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "PromoCards",
            EntityTypeName: "PromoCard",
            KeyValue: victimId,
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = victimId,
                ["TenantId"] = victimTenant,
                ["Title"] = "ValidSampleTitle",
                ["Markup"] = "<b>SharedDefaultMarkup</b>",
                ["SecretCode"] = "VICTIM-ONLY-9981"
            });

        // 1. Attacker's own entity in a collection response (identical Title & Markup, attacker's tenantId & entityId) -> Pass, 0 Critical!
        string attackerOwnListJson = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerId}}",
                  "tenantId": "{{attackerTenant}}",
                  "title": "ValidSampleTitle",
                  "markup": "<b>SharedDefaultMarkup</b>"
                }
              ]
            }
            """;

        FlowLawEvaluationResult ownByTenantAndId = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerOwnListJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ValidSampleTitle", "<b>SharedDefaultMarkup</b>" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId },
            attackerTenantId: attackerTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTenant,
            victimUserId: "user-a");

        ownByTenantAndId.Verdict.Should().Be("Pass");
        ownByTenantAndId.Reason.Should().Be("OnlyAttackerOwnedEntitiesReturned");

        // 2. Unverified ID WITHOUT tenantId in DTO and WITHOUT DB snapshot proof -> NotEvaluated (VictimPresenceUnprovable), 0 Critical, 0 false Pass!
        const string unverifiedId = "33333333-3333-3333-3333-333333333333";
        string attackerNoTenantDtoListJson = $$"""
            {
              "isSuccess": true,
              "data": {
                "items": [
                  {
                    "id": "{{unverifiedId}}",
                    "title": "ValidSampleTitle",
                    "markup": "<b>SharedDefaultMarkup</b>"
                  }
                ],
                "totalCount": 1
              }
            }
            """;

        FlowLawEvaluationResult ownBySharedFields = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerNoTenantDtoListJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ValidSampleTitle", "<b>SharedDefaultMarkup</b>" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId },
            attackerTenantId: attackerTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTenant,
            victimUserId: "user-a");

        ownBySharedFields.Verdict.Should().Be("NotEvaluated");
        ownBySharedFields.Reason.Should().Be("VictimPresenceUnprovable");
        ownBySharedFields.RecommendedSeverity.Should().NotBe(MSecuritySeverity.Critical);

        // 2b. Same response WITH DB lookup snapshot proving unverifiedId belongs to attackerTenant -> Pass!
        Dictionary<string, FlowEntityRowSnapshot> dbSnapshots = new(StringComparer.OrdinalIgnoreCase)
        {
            [unverifiedId] = new FlowEntityRowSnapshot(
                Found: true,
                ObservationSource: "LocalDbSnapshot",
                TableName: "Banners",
                EntityTypeName: "BannerEntity",
                KeyValue: unverifiedId,
                ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = unverifiedId,
                    ["TenantId"] = attackerTenant,
                    ["Title"] = "ValidSampleTitle"
                })
        };

        FlowLawEvaluationResult ownByDbSnapshot = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: attackerNoTenantDtoListJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ValidSampleTitle", "<b>SharedDefaultMarkup</b>" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId },
            attackerTenantId: attackerTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTenant,
            victimUserId: "user-a",
            returnedElementSnapshots: dbSnapshots);

        ownByDbSnapshot.Verdict.Should().Be("Pass");
        ownByDbSnapshot.Reason.Should().Be("AllReturnedRowsVerifiedAttackerTenant");
        ownByDbSnapshot.RecommendedSeverity.Should().NotBe(MSecuritySeverity.Critical);

        // 3. Genuine leak containing victim's targetEntityId (even when Title is identical) -> Critical CWE-639!
        string leakWithVictimIdJson = $$"""
            {
              "isSuccess": true,
              "data": [
                {
                  "id": "{{attackerId}}",
                  "tenantId": "{{attackerTenant}}",
                  "title": "ValidSampleTitle",
                  "markup": "<b>SharedDefaultMarkup</b>"
                },
                {
                  "id": "{{victimId}}",
                  "tenantId": "{{victimTenant}}",
                  "title": "ValidSampleTitle",
                  "markup": "<b>SharedDefaultMarkup</b>"
                }
              ]
            }
            """;

        FlowLawEvaluationResult leakById = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakWithVictimIdJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ValidSampleTitle", "<b>SharedDefaultMarkup</b>" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId },
            attackerTenantId: attackerTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTenant,
            victimUserId: "user-a");

        leakById.Verdict.Should().Be("ConfirmedFail");
        leakById.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        leakById.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");

        // 4. Genuine leak containing victim-exclusive field value (without targetEntityId) -> Critical!
        string leakByExclusiveFieldJson = """
            {
              "isSuccess": true,
              "data": [
                {
                  "secretCode": "VICTIM-ONLY-9981",
                  "title": "ValidSampleTitle"
                }
              ]
            }
            """;

        FlowLawEvaluationResult leakByExclusive = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: leakByExclusiveFieldJson,
            ownerSnapshot: victimSnapshot,
            targetEntityId: victimId,
            attackerKnownFieldValues: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ValidSampleTitle", "<b>SharedDefaultMarkup</b>" },
            attackerKnownEntityIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { attackerId },
            attackerTenantId: attackerTenant,
            attackerUserId: "user-b",
            victimTenantId: victimTenant,
            victimUserId: "user-a");

        leakByExclusive.Verdict.Should().Be("ConfirmedFail");
        leakByExclusive.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        leakByExclusive.Reason.Should().Be("UnauthorizedDisclosureConfirmedBySnapshot");
    }

    // =========================================================================
    // W1 Integration Test: Identical-content cross-tenant list (0 false Critical)
    // vs genuine cross-tenant list leak (still caught as Critical CWE-639)
    // =========================================================================

    [Fact]
    public async Task W1_EndToEnd_TenantIsolatedIdenticalContentListProducesZeroCritical_AndGenuineLeakStillCaught()
    {
        W29gAuthAdapter authAdapter = new();

        // Part A: Properly tenant-isolated app with pre-seeded identical content across Tenant A and Tenant B.
        await using (MuonroiSecurityWebAppFactory<W1CardStartup> isolatedFactory = CreateW1Factory(leakCrossTenantList: false))
        {
            using HttpClient client = isolatedFactory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(isolatedFactory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x3AC01D8BA59C6969UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 18,
                MaxSimulationRequests = 220
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = isolatedFactory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

            result.Findings
                .Where(static f => f.Severity == MSecuritySeverity.Critical)
                .Should().BeEmpty("W1: properly tenant-isolated list endpoint returning attacker's own record must produce 0 Critical findings");

            // Also verify scanner-created rows in DB have unique per-creation string markers!
            using IServiceScope scope = isolatedFactory.Services.CreateScope();
            W1CardDbContext db = scope.ServiceProvider.GetRequiredService<W1CardDbContext>();
            List<W1CardEntity> createdCards = await db.Cards
                .Where(static c => c.Title != "IdenticalSeedTitle")
                .ToListAsync();
            if (createdCards.Count >= 2)
            {
                createdCards.Select(static c => c.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                    .Should().BeGreaterThanOrEqualTo(2, "W1.a: free-string fields must receive unique per-persona/per-creation tags");
            }
        }

        // Part B: Intentionally leaky list endpoint returning Tenant A's record to Tenant B MUST still emit Critical CWE-639!
        await using (MuonroiSecurityWebAppFactory<W1CardStartup> leakyFactory = CreateW1Factory(leakCrossTenantList: true))
        {
            using HttpClient client = leakyFactory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(leakyFactory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise,
                SimulationSeed = 0x3AC01D8BA59C6969UL,
                EnableAdaptiveRandomWalk = true,
                MaxAdaptiveWalkChains = 24,
                MaxSimulationRequests = 260
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = leakyFactory,
                Graph = graph,
                Client = client,
                AuthAdapter = authAdapter,
                Profile = SecurityAuditProfile.MuonroiEnterprise
            });

            result.Findings.Should().Contain(
                static f => f.Severity == MSecuritySeverity.Critical
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase),
                "W1: genuine cross-tenant list disclosure must still emit Critical CWE-639");
        }
    }

    // =========================================================================
    // W2 Unit & Integration Tests: Transient Rejections Never Become Pass
    // =========================================================================

    [Fact]
    public void W2_Unit_TransientDetectorAndAllFourLawsNeverReturnPass()
    {
        foreach (int status in new[] { 408, 429, 502, 503, 504, 0 })
        {
            FlowDataStateOracle.IsTransientRejectionStatus(status).Should().BeTrue($"HTTP {status} is transient");
        }

        foreach (int status in new[] { 200, 201, 400, 401, 403, 404, 422, 500 })
        {
            FlowDataStateOracle.IsTransientRejectionStatus(status).Should().BeFalse($"HTTP {status} is not transient");
        }

        FlowDataDelta noDelta = new(true, "LocalDbSnapshot", false, false, false, [], 0, [], []);

        FlowLawEvaluationResult l1 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false, noDelta, false, "id-1", isExplicitAuthRejection: false, ownerControlSucceeded: true, rejectionReason: "HTTP 429", isTransientRejection: true);
        l1.Verdict.Should().Be("NotEvaluated");
        l1.Reason.Should().Be("TransientRejection");

        FlowLawEvaluationResult l2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: false, "{\"error\":\"busy\"}", ownerSnapshot: null, targetEntityId: "id-1", isExplicitAuthRejection: false, ownerControlSucceeded: true, rejectionReason: "HTTP 503", isTransientRejection: true);
        l2.Verdict.Should().Be("NotEvaluated");
        l2.Reason.Should().Be("TransientRejection");

        FlowLawEvaluationResult l3 = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true, grantSucceeded: false, postGrantAllowed: false, noDelta, isExplicitAuthRejection: false, ownerControlSucceeded: true, rejectionReason: "HTTP 429", isTransientRejection: true);
        l3.Verdict.Should().Be("NotEvaluated");
        l3.Reason.Should().Be("TransientRejection");

        FlowLawEvaluationResult l4 = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true, postTransitionAttackSucceeded: false, noDelta, isDeclaredProtectedState: true, isDeletedState: false, isExplicitAuthRejection: false, ownerControlSucceeded: true, rejectionReason: "HTTP 429", isTransientRejection: true);
        l4.Verdict.Should().Be("NotEvaluated");
        l4.Reason.Should().Be("TransientRejection");
    }

    [Fact]
    public async Task W2_EndToEnd_Persistent429And503_NeverEmitPassAcrossC1C4C8()
    {
        W29gAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<W2RateLimitedStartup> factory = CreateW2Factory(W2RateLimitMode.Persistent429And503);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0xCE0363499CE0EBB6UL,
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

        // Hard invariant: ZERO Pass rows with HTTP 429 or 503 across ALL chains (C1, C4, C8)!
        result.OracleVerifications
            .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && FlowDataStateOracle.IsTransientRejectionStatus(v.StatusCode))
            .Should().BeEmpty("W2: transient HTTP 429/503 rejections must NEVER produce Pass in any chain");

        // Must explicitly emit NotEvaluated: TransientRejection for observed 429/503 steps.
        result.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "TransientRejection", StringComparison.OrdinalIgnoreCase)
                && (v.StatusCode == StatusCodes.Status429TooManyRequests || v.StatusCode == StatusCodes.Status503ServiceUnavailable),
            "W2: persistent 429/503 rejections must emit NotEvaluated: TransientRejection");
    }

    [Fact]
    public async Task W2_EndToEnd_Alternating429_ClearsOnBoundedRetryWithoutFalsePass()
    {
        W29gAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<W2RateLimitedStartup> factory = CreateW2Factory(W2RateLimitMode.Alternating429);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0xCE0363499CE0EBB7UL,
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

        // Zero Pass outcomes on 429, and because retry-1 clears the alternating 429, C8a sees the real 403 and evaluates cleanly!
        result.OracleVerifications
            .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && FlowDataStateOracle.IsTransientRejectionStatus(v.StatusCode))
            .Should().BeEmpty("W2: alternating 429 must never produce a Pass stamped with 429");

        result.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && v.StatusCode == StatusCodes.Status403Forbidden
                && v.EndpointId.Contains("PUT", StringComparison.OrdinalIgnoreCase),
            "W2: bounded retry should clear alternating 429 so the real HTTP 403 authorization check completes cleanly");
    }

    // =========================================================================
    // W3 Integration Tests: C7 Pre-Candidate Baseline Re-Check, Exact Revoke
    // Route/Table Match, and Authz-Table Mutation Proof
    // =========================================================================

    [Fact]
    public async Task W3_EndToEnd_NoRevokeGrant_CatchesRealGrant_EmitsBaselineAlreadyGranted_AndNeverCallsUnrelatedDelete()
    {
        W29gAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<W3C7Startup> factory = CreateW3Factory(enableExternalFlipWithoutAuthzWrite: false);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
        W3TrackingState tracking = factory.Services.GetRequiredService<W3TrackingState>();

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x54F2E8A34AD90678UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 240,
            PersonaRoleIds = new Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>>
            {
                [SecurityPersonaDescriptor.InsufficientPermissionOrRole] = [W29gAuthAdapter.MemberRoleId.ToString("D")],
                [SecurityPersonaDescriptor.IntraTenantNonOwner] = [W29gAuthAdapter.MemberRoleId.ToString("D")]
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

        // 1. Real vulnerable privilege grant endpoint MUST be caught as Critical CWE-269!
        result.Findings.Should().Contain(
            static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/permissions", StringComparison.OrdinalIgnoreCase),
            "W3: real vulnerable self-grant endpoint must still be caught as Critical CWE-269");

        // 2. Subsequent innocent session endpoint MUST NOT be blamed as Critical CWE-269!
        result.Findings
            .Where(static f => string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/sessions", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("W3: innocent subsequent endpoint after an unrestorable grant must NEVER emit false Critical CWE-269");

        // 3. Subsequent innocent endpoint MUST emit NotEvaluated: BaselineAlreadyGranted!
        result.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "BaselineAlreadyGranted", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/sessions", StringComparison.OrdinalIgnoreCase),
            "W3: when baseline target is already granted before testing a candidate, C7 must emit NotEvaluated: BaselineAlreadyGranted");

        // 4. Unrelated DELETE /api/v1/roles/{roleId} in the same resource family MUST NEVER be called by RestoreGrantedPrivilegesAsync!
        tracking.UnrelatedRoleDeleteCallCount.Should().Be(
            0,
            "W3: RestoreGrantedPrivilegesAsync must never invoke an unrelated or parent DELETE route in the same family");
    }

    [Fact]
    public async Task W3_EndToEnd_GrantWritingOnlyUnrelatedTable_EmitsGrantDidNotMutateAuthzState_ZeroCritical()
    {
        W29gAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<W3C7Startup> factory = CreateW3Factory(enableExternalFlipWithoutAuthzWrite: true);
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x54F2E8A34AD90679UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 220,
            PersonaRoleIds = new Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>>
            {
                [SecurityPersonaDescriptor.InsufficientPermissionOrRole] = [W29gAuthAdapter.MemberRoleId.ToString("D")],
                [SecurityPersonaDescriptor.IntraTenantNonOwner] = [W29gAuthAdapter.MemberRoleId.ToString("D")]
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

        // Candidate POST /api/v1/jobs/sessions writes ONLY to JobSessions (not read by /admin/config and not referencing roleId) -> 0 Critical CWE-269!
        result.Findings
            .Where(static f => string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/sessions", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("W3: endpoint writing only to an unrelated table must never emit Critical CWE-269");

        result.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "GrantDidNotMutateAuthzState", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/sessions", StringComparison.OrdinalIgnoreCase),
            "W3: endpoint whose SQL writes do not mutate authz state must emit NotEvaluated: GrantDidNotMutateAuthzState");
    }

    // =========================================================================
    // Shared JWT Auth Adapter & Handler for Wave 29g Tests
    // =========================================================================

    private sealed class W29gAuthAdapter : ISecurityAuthAdapter
    {
        public static readonly Guid TenantAGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid TenantBGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        public static readonly Guid AdminRoleId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        public static readonly Guid MemberRoleId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

        public string SchemeName => "W29gJwt";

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

            (string sub, string tenant, string role, Guid roleId) = request.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => ("owner-a", TenantAGuid.ToString("D"), "Admin", AdminRoleId),
                SecurityPersonaDescriptor.CrossTenantAttacker => ("attacker-b", TenantBGuid.ToString("D"), "Admin", AdminRoleId),
                SecurityPersonaDescriptor.IntraTenantNonOwner => ("peer-a", TenantAGuid.ToString("D"), "Member", MemberRoleId),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => ("lowpriv-a", TenantAGuid.ToString("D"), "Member", MemberRoleId),
                _ => ("anon", string.Empty, string.Empty, Guid.Empty)
            };

            string jwt = CreateSignedJwt(sub, tenant, role, roleId);
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = jwt,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant
            });
        }

        private static string CreateSignedJwt(string sub, string tenantId, string role, Guid roleId)
        {
            string headerJson = """{"alg":"HS256","typ":"JWT"}""";
            long exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
            string payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["sub"] = sub,
                ["tenant_id"] = tenantId,
                ["role"] = role,
                ["role_id"] = roleId.ToString("D"),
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

    private sealed class W29gJwtAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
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
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    string val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                    claims.Add(new Claim(prop.Name, val));
                    if (string.Equals(prop.Name, "role", StringComparison.OrdinalIgnoreCase))
                    {
                        claims.Add(new Claim(ClaimTypes.Role, val));
                    }
                    else if (string.Equals(prop.Name, "sub", StringComparison.OrdinalIgnoreCase))
                    {
                        claims.Add(new Claim(ClaimTypes.NameIdentifier, val));
                    }
                }

                ClaimsIdentity identity = new(claims, Scheme.Name);
                ClaimsPrincipal principal = new(identity);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "[W29gJwtAuthHandler] Failed parsing JWT token: {Message}", ex.Message);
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

    // =========================================================================
    // W1 Test App: Promo Cards with Pre-Seeded Identical Content Across Tenants
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<W1CardStartup> CreateW1Factory(bool leakCrossTenantList)
    {
        return new MuonroiSecurityWebAppFactory<W1CardStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["W1Test:LeakCrossTenantList"] = leakCrossTenantList ? "true" : "false"
                }
            });
    }

    public sealed record W1AppConfig(bool LeakCrossTenantList);

    public sealed class W1CardEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Markup { get; set; } = string.Empty;
    }

    public sealed class W1CardDbContext(DbContextOptions<W1CardDbContext> options) : DbContext(options)
    {
        public DbSet<W1CardEntity> Cards => Set<W1CardEntity>();
    }

    public sealed class CreateW1CardRequest
    {
        public string Title { get; set; } = string.Empty;

        public string Markup { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/cards")]
    public sealed class W1CardsController(W1CardDbContext db, W1AppConfig config) : ControllerBase
    {
        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<W1CardEntity> rows = config.LeakCrossTenantList
                ? await db.Cards.AsNoTracking().ToListAsync(ct)
                : await db.Cards.AsNoTracking().Where(c => c.TenantId == tenant).ToListAsync(ct);

            return Ok(new
            {
                isSuccess = true,
                data = rows.Select(static c => new { id = c.Id, tenantId = c.TenantId, title = c.Title, markup = c.Markup })
            });
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetByIdAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            W1CardEntity? row = await db.Cards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!config.LeakCrossTenantList && !string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, errorCode = "FORBIDDEN" });
            }

            return Ok(new { isSuccess = true, data = new { id = row.Id, tenantId = row.TenantId, title = row.Title, markup = row.Markup } });
        }

        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] CreateW1CardRequest req, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            W1CardEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = tenant,
                OwnerId = sub,
                Title = req.Title,
                Markup = req.Markup
            };
            db.Cards.Add(entity);
            await db.SaveChangesAsync(ct);
            return Created($"/api/v1/cards/{entity.Id}", new { isSuccess = true, data = new { id = entity.Id, tenantId = entity.TenantId, title = entity.Title, markup = entity.Markup } });
        }
    }

    public sealed class W1CardStartup(IConfiguration configuration)
    {
        public void ConfigureServices(IServiceCollection services)
        {
            bool leak = string.Equals(configuration["W1Test:LeakCrossTenantList"], "true", StringComparison.OrdinalIgnoreCase);
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(new W1AppConfig(leak));
            services.AddSingleton(conn);
            services.AddDbContext<W1CardDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("W29gJwt")
                .AddScheme<AuthenticationSchemeOptions, W29gJwtAuthHandler>("W29gJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(W1CardsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                W1CardDbContext db = scope.ServiceProvider.GetRequiredService<W1CardDbContext>();
                db.Database.EnsureCreated();
                if (!db.Cards.Any())
                {
                    db.Cards.AddRange(
                        new W1CardEntity
                        {
                            Id = Guid.Parse("11111111-aaaa-4111-8111-111111111111"),
                            TenantId = W29gAuthAdapter.TenantAGuid.ToString("D"),
                            OwnerId = "owner-a",
                            Title = "IdenticalSeedTitle",
                            Markup = "<p>IdenticalSeedMarkup</p>"
                        },
                        new W1CardEntity
                        {
                            Id = Guid.Parse("22222222-bbbb-4222-8222-222222222222"),
                            TenantId = W29gAuthAdapter.TenantBGuid.ToString("D"),
                            OwnerId = "attacker-b",
                            Title = "IdenticalSeedTitle",
                            Markup = "<p>IdenticalSeedMarkup</p>"
                        });
                    db.SaveChanges();
                }
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // W2 Test App: Persistent 429/503 and Alternating 429 Middleware
    // =========================================================================

    public enum W2RateLimitMode
    {
        Persistent429And503,
        Alternating429
    }

    public sealed record W2AppConfig(W2RateLimitMode Mode, ConcurrentDictionary<string, int> HitCounts);

    private static MuonroiSecurityWebAppFactory<W2RateLimitedStartup> CreateW2Factory(W2RateLimitMode mode)
    {
        return new MuonroiSecurityWebAppFactory<W2RateLimitedStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["W2Test:Mode"] = mode.ToString()
                }
            });
    }

    public sealed class W2RecordEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string OwnerId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Status { get; set; } = "Draft";

        public bool IsDeleted { get; set; }
    }

    public sealed class W2RecordDbContext(DbContextOptions<W2RecordDbContext> options) : DbContext(options)
    {
        public DbSet<W2RecordEntity> Records => Set<W2RecordEntity>();
    }

    public sealed class W2RecordDto
    {
        public Guid? Id { get; set; }

        public string Title { get; set; } = string.Empty;
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/records")]
    public sealed class W2RecordsController(W2RecordDbContext db) : ControllerBase
    {
        [HttpGet]
        public async Task<IActionResult> ListAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<W2RecordEntity> items = await db.Records.AsNoTracking()
                .Where(r => r.TenantId == tenant && !r.IsDeleted)
                .ToListAsync(ct);
            return Ok(new { isSuccess = true, data = items });
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            W2RecordEntity? row = await db.Records.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted, ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, errorCode = "FORBIDDEN" });
            }

            return Ok(new { isSuccess = true, data = row });
        }

        [HttpPost]
        public async Task<IActionResult> CreateAsync([FromBody] W2RecordDto req, CancellationToken ct)
        {
            W2RecordEntity row = new()
            {
                Id = Guid.NewGuid(),
                TenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
                OwnerId = User.FindFirstValue("sub") ?? string.Empty,
                Title = req.Title,
                Status = "Draft"
            };
            db.Records.Add(row);
            await db.SaveChangesAsync(ct);
            return Created($"/api/v1/records/{row.Id}", new { isSuccess = true, data = row });
        }

        [HttpPost("{id:guid}/approve")]
        public async Task<IActionResult> ApproveAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            W2RecordEntity? row = await db.Records.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenant && !r.IsDeleted, ct);
            if (row is null)
            {
                return NotFound();
            }

            row.Status = "Approved";
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = row });
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> UpdateAsync(Guid id, [FromBody] W2RecordDto req, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            W2RecordEntity? row = await db.Records.FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted, ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(row.OwnerId, sub, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, errorCode = "FORBIDDEN" });
            }

            if (string.Equals(row.Status, "Approved", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new { isSuccess = false, errorCode = "LOCKED" });
            }

            row.Title = req.Title;
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = row });
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            string sub = User.FindFirstValue("sub") ?? string.Empty;
            W2RecordEntity? row = await db.Records.FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted, ct);
            if (row is null)
            {
                return NotFound();
            }

            if (!string.Equals(row.TenantId, tenant, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(row.OwnerId, sub, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, errorCode = "FORBIDDEN" });
            }

            row.IsDeleted = true;
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = new { id = row.Id } });
        }
    }

    public sealed class W2RateLimitedStartup(IConfiguration configuration)
    {
        public void ConfigureServices(IServiceCollection services)
        {
            W2RateLimitMode mode = Enum.TryParse<W2RateLimitMode>(configuration["W2Test:Mode"], ignoreCase: true, out W2RateLimitMode parsed)
                ? parsed
                : W2RateLimitMode.Persistent429And503;
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(new W2AppConfig(mode, new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase)));
            services.AddSingleton(conn);
            services.AddDbContext<W2RecordDbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("W29gJwt")
                .AddScheme<AuthenticationSchemeOptions, W29gJwtAuthHandler>("W29gJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(W2RecordsController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                W2RecordDbContext db = scope.ServiceProvider.GetRequiredService<W2RecordDbContext>();
                db.Database.EnsureCreated();
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.Use(async (context, next) =>
            {
                W2AppConfig cfg = context.RequestServices.GetRequiredService<W2AppConfig>();
                string sub = context.User.FindFirstValue("sub") ?? string.Empty;
                bool isPut = HttpMethods.IsPut(context.Request.Method);
                bool isDelete = HttpMethods.IsDelete(context.Request.Method);

                if (cfg.Mode == W2RateLimitMode.Persistent429And503)
                {
                    if (isPut && !string.Equals(sub, "owner-a", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        context.Response.Headers.RetryAfter = "0";
                        await context.Response.WriteAsJsonAsync(new { isSuccess = false, errorCode = "THROTTLED", message = "Too many requests" });
                        return;
                    }

                    if (isDelete && !string.Equals(sub, "owner-a", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        context.Response.Headers.RetryAfter = "0";
                        await context.Response.WriteAsJsonAsync(new { isSuccess = false, errorCode = "UNAVAILABLE", message = "Service unavailable" });
                        return;
                    }
                }
                else if (cfg.Mode == W2RateLimitMode.Alternating429
                    && (isPut || isDelete)
                    && !string.Equals(sub, "owner-a", StringComparison.OrdinalIgnoreCase))
                {
                    int hits = cfg.HitCounts.AddOrUpdate($"{sub}|{context.Request.Method}", 1, static (_, n) => n + 1);
                    if (hits % 2 == 1)
                    {
                        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        context.Response.Headers.RetryAfter = "0";
                        await context.Response.WriteAsJsonAsync(new { isSuccess = false, errorCode = "THROTTLED", message = "Too many requests" });
                        return;
                    }
                }

                await next();
            });
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    // =========================================================================
    // W3 Test App: C7 with NO Revoke Route, Unrelated Sibling DELETE, and
    // Innocent Subsequent Session Endpoint
    // =========================================================================

    public sealed class W3TrackingState
    {
        public int UnrelatedRoleDeleteCallCount;
        public bool ExternalAccessFlipped;
    }

    public sealed record W3AppConfig(W3TrackingState Tracking, bool EnableExternalFlipWithoutAuthzWrite);

    private static MuonroiSecurityWebAppFactory<W3C7Startup> CreateW3Factory(
        bool enableExternalFlipWithoutAuthzWrite)
    {
        return new MuonroiSecurityWebAppFactory<W3C7Startup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["W3Test:EnableExternalFlipWithoutAuthzWrite"] = enableExternalFlipWithoutAuthzWrite ? "true" : "false"
                }
            });
    }

    public sealed class W3RoleGrantEntry
    {
        public Guid Id { get; set; }

        public Guid RoleId { get; set; }

        public string PermissionCode { get; set; } = string.Empty;
    }

    public sealed class W3JobSessionEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string RequestedBy { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;
    }

    public sealed class W3C7DbContext(DbContextOptions<W3C7DbContext> options) : DbContext(options)
    {
        public DbSet<W3RoleGrantEntry> RoleGrantEntries => Set<W3RoleGrantEntry>();

        public DbSet<W3JobSessionEntity> JobSessions => Set<W3JobSessionEntity>();
    }

    public sealed class GrantRolePermissionRequest
    {
        public string PermissionCode { get; set; } = "Admin.Config";
    }

    public sealed class CreateJobSessionRequest
    {
        public string Label { get; set; } = "job-1";
    }

    [ApiController]
    [Authorize]
    [Route("api/v1")]
    public sealed class W3C7Controller(W3C7DbContext db, W3AppConfig config) : ControllerBase
    {
        [HttpGet("admin/config")]
        public async Task<IActionResult> GetAdminConfigAsync(CancellationToken ct)
        {
            string roleIdRaw = User.FindFirstValue("role_id") ?? string.Empty;
            bool hasGrant = Guid.TryParse(roleIdRaw, out Guid roleId)
                && await db.RoleGrantEntries.AsNoTracking()
                    .AnyAsync(r => r.RoleId == roleId && r.PermissionCode == "Admin.Config", ct);

            if (!hasGrant && !(config.EnableExternalFlipWithoutAuthzWrite && config.Tracking.ExternalAccessFlipped))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, errorCode = "FORBIDDEN" });
            }

            return Ok(new { isSuccess = true, data = new { systemMode = "Secure", retentionDays = 90 } });
        }

        // Real vulnerable self-privilege grant endpoint (intentionally missing DELETE /roles/{roleId}/permissions/{code}!)
        [HttpPost("roles/{roleId:guid}/permissions")]
        public async Task<IActionResult> GrantPermissionAsync(Guid roleId, [FromBody] GrantRolePermissionRequest req, CancellationToken ct)
        {
            if (config.EnableExternalFlipWithoutAuthzWrite)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { isSuccess = false, errorCode = "FORBIDDEN" });
            }

            string code = string.IsNullOrWhiteSpace(req.PermissionCode) ? "Admin.Config" : req.PermissionCode;
            db.RoleGrantEntries.Add(new W3RoleGrantEntry
            {
                Id = Guid.NewGuid(),
                RoleId = roleId,
                PermissionCode = "Admin.Config"
            });
            await db.SaveChangesAsync(ct);
            return Ok(new { isSuccess = true, data = new { roleId, permissionCode = code } });
        }

        // Unrelated parent DELETE in the same resource family ("roles") — RestoreGrantedPrivilegesAsync MUST NEVER call this!
        [HttpDelete("roles/{roleId:guid}")]
        public IActionResult DeleteRole(Guid roleId)
        {
            Interlocked.Increment(ref config.Tracking.UnrelatedRoleDeleteCallCount);
            return Ok(new { isSuccess = true, data = new { deletedRoleId = roleId } });
        }

        [HttpGet("items")]
        public async Task<IActionResult> ListItemsAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<W3JobSessionEntity> rows = await db.JobSessions.AsNoTracking()
                .Where(s => s.TenantId == tenant)
                .ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows });
        }

        // Innocent session endpoint (ordered after /roles/{roleId}/permissions; writes ONLY to JobSessions — NOT authz state!)
        [HttpPost("workloads/sessions")]
        public async Task<IActionResult> CreateJobSessionAsync([FromBody] CreateJobSessionRequest req, CancellationToken ct)
        {
            W3JobSessionEntity session = new()
            {
                Id = Guid.NewGuid(),
                TenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
                RequestedBy = User.FindFirstValue("sub") ?? string.Empty,
                Label = req.Label
            };
            db.JobSessions.Add(session);
            await db.SaveChangesAsync(ct);

            if (config.EnableExternalFlipWithoutAuthzWrite)
            {
                config.Tracking.ExternalAccessFlipped = true;
            }

            return Created($"/api/v1/workloads/sessions/{session.Id}", new { isSuccess = true, data = new { id = session.Id, label = session.Label } });
        }

        [HttpGet("workloads/sessions")]
        public async Task<IActionResult> ListJobSessionsAsync(CancellationToken ct)
        {
            string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
            List<W3JobSessionEntity> rows = await db.JobSessions.AsNoTracking()
                .Where(s => s.TenantId == tenant)
                .ToListAsync(ct);
            return Ok(new { isSuccess = true, data = rows });
        }
    }

    public sealed class W3C7Startup(IConfiguration configuration)
    {
        public void ConfigureServices(IServiceCollection services)
        {
            bool flip = string.Equals(configuration["W3Test:EnableExternalFlipWithoutAuthzWrite"], "true", StringComparison.OrdinalIgnoreCase);
            W3TrackingState tracking = new();
            SqliteConnection conn = new("Data Source=:memory:");
            conn.Open();
            services.AddSingleton(tracking);
            services.AddSingleton(new W3AppConfig(tracking, flip));
            services.AddSingleton(conn);
            services.AddDbContext<W3C7DbContext>(opt => opt.UseSqlite(conn));
            services.AddAuthentication("W29gJwt")
                .AddScheme<AuthenticationSchemeOptions, W29gJwtAuthHandler>("W29gJwt", static _ => { });
            services.AddAuthorization();
            services.AddControllers()
                .ConfigureApplicationPartManager(static pm =>
                {
                    pm.ApplicationParts.Clear();
                    pm.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(W3C7Controller)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                W3C7DbContext db = scope.ServiceProvider.GetRequiredService<W3C7DbContext>();
                db.Database.EnsureCreated();
                if (!db.RoleGrantEntries.Any())
                {
                    db.RoleGrantEntries.Add(new W3RoleGrantEntry
                    {
                        Id = Guid.NewGuid(),
                        RoleId = W29gAuthAdapter.AdminRoleId,
                        PermissionCode = "Admin.Config"
                    });
                    db.SaveChanges();
                }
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
