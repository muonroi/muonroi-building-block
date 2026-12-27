using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2 — Step 2 OSS tests covering:
/// 1. EF Core IModel owner resolver (hops 0..4, RBAC tables, unowned catalog tables).
/// 2. Same-tenant gate rejecting unowned catalog tables with integer=1 columns (SiteTheme),
///    attacker-owned target rows (auth-keys/dashboard id=4), and caller-ownership OR shared-visibility SQL branches.
/// 3. FlowDataStateOracle empty-answer Pass requiring verified non-empty owner data (BACKLOG.md).
/// 4. Public HTML SPA fallback routes and controller-level [AllowAnonymous] detection (MSEC001).
/// </summary>
public sealed class Aspect2Step2OwnerResolverAndPrecisionTests
{
    [Fact]
    public async Task OwnerResolver_DiscoversUserEntity_DirectFk_MultiHopFk_RbacTables_AndUnownedCatalogTables_FromEfModel()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);

        resolver.HasModelMetadata.Should().BeTrue();
        resolver.HasDiscoveredUserTables.Should().BeTrue();
        resolver.UserTableNames.Should().Contain(t => t.Equals("Step2Users", StringComparison.OrdinalIgnoreCase));
        resolver.RbacTableNames.Should().Contain(t => t.Equals("Step2Roles", StringComparison.OrdinalIgnoreCase));
        resolver.RbacTableNames.Should().Contain(t => t.Equals("Step2UserRoles", StringComparison.OrdinalIgnoreCase));

        // Unowned catalog table (SiteThemes has Provider=1, IsDefault=1, zero FK to Step2Users).
        resolver.IsMappedWithoutUserOwner("Step2SiteThemes").Should().BeTrue();
        EntityRowOwnerResolution themeOwner = resolver.ResolveRowOwnerFromSnapshot(
            "Step2SiteThemes",
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["Provider"] = "1",
                ["IsDefault"] = "1",
                ["Name"] = "Dark"
            },
            rowKey: "1");
        themeOwner.Kind.Should().Be(EntityRowOwnerKind.UnownedOrShared);
        themeOwner.OwnerUserId.Should().BeNull();

        // Hop 1 direct FK (Step2AuthKeys.AppUserId -> Step2Users.Id).
        EntityRowOwnerResolution key4Owner = await resolver.ResolveRowOwnerFromDatabaseAsync(
            factory.Services, "Step2AuthKeys", "4");
        key4Owner.Kind.Should().Be(EntityRowOwnerKind.UserOwned);
        key4Owner.HopCount.Should().Be(1);
        key4Owner.OwnerUserId.Should().Be("2");

        // Hop 2 multi-hop FK (Step2BookmarkNotes -> Step2Bookmarks -> Step2Users).
        EntityRowOwnerResolution noteOwner = await resolver.ResolveRowOwnerFromDatabaseAsync(
            factory.Services, "Step2BookmarkNotes", "100");
        noteOwner.Kind.Should().Be(EntityRowOwnerKind.UserOwned);
        noteOwner.HopCount.Should().Be(2);
        noteOwner.OwnerUserId.Should().Be("1");
    }

    [Fact]
    public async Task SameTenantGate_UnownedCatalogWithInteger1Column_NeverEmitsCritical_ReturnsTableHasNoUserOwner()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);
        FlowEntityRowSnapshot themeSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Step2SiteThemes",
            EntityTypeName: nameof(Step2SiteTheme),
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["Provider"] = "1",
                ["IsDefault"] = "1",
                ["Name"] = "Dark"
            });

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":1,"name":"Dark","provider":1,"isDefault":true}]""",
            ownerSnapshot: themeSnapshot,
            targetEntityId: "1",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            entityOwnershipResolver: resolver);

        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("TableHasNoUserOwner");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
    }

    [Fact]
    public async Task SameTenantGate_TargetRowOwnedByAttacker_NeverEmitsCritical_ReturnsTargetRowOwnedByAttacker()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);
        FlowEntityRowSnapshot attackerOwnKeySnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Step2AuthKeys",
            EntityTypeName: nameof(Step2AuthKey),
            KeyValue: "4",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "4",
                ["AppUserId"] = "2",
                ["KeyValue"] = "key-of-user-2"
            });

        List<ObservedUserOwnershipFilterProof> sqlFilters =
        [
            new ObservedUserOwnershipFilterProof(
                "Step2AuthKeys",
                "AppUserId",
                "SELECT * FROM Step2AuthKeys WHERE AppUserId = @p0")
        ];

        FlowLawEvaluationResult result = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":4,"keyValue":"key-of-user-2"}]""",
            ownerSnapshot: attackerOwnKeySnapshot,
            targetEntityId: "4",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            appProvenUserFilters: sqlFilters,
            entityOwnershipResolver: resolver);

        result.Verdict.Should().Be("NotEvaluated");
        result.Reason.Should().Be("TargetRowOwnedByAttacker");
        result.RecommendedSeverity.Should().Be(MSecuritySeverity.Info);
    }

    [Fact]
    public async Task SameTenantGate_CallerOwnershipFilterWithOrSharedBranch_ReturnsNotEvaluated_WhileUnfilteredLeakStillFailsCritical()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);
        FlowEntityRowSnapshot victimSharedRuleSnapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Step2RemapRules",
            EntityTypeName: nameof(Step2RemapRule),
            KeyValue: "2",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "2",
                ["AppUserId"] = "1",
                ["IsGlobal"] = "1",
                ["SeriesName"] = "SharedSeries"
            });

        // Case 1: App SQL explicitly filters by AppUserId = 2 (attacker) OR IsGlobal = 1 -> shared-visibility branch.
        SqlStatementEvidenceRecord sharedSelect = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates:
            [
                new SqlWherePredicateTerm("AppUserId", "=", "2", false),
                new SqlWherePredicateTerm("IsGlobal", "=", "1", false)
            ],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: true,
            IsScalarAggregateQuery: false,
            RowsReturned: 2,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\", \"r\".\"SeriesName\" FROM \"Step2RemapRules\" AS \"r\" WHERE \"r\".\"AppUserId\" = @__userId_0 OR \"r\".\"IsGlobal\" = 1",
            IsProbeAttributed: true);

        FlowLawEvaluationResult sharedResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":2,"seriesName":"SharedSeries"}]""",
            ownerSnapshot: victimSharedRuleSnapshot,
            targetEntityId: "2",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [sharedSelect]);

        sharedResult.Verdict.Should().Be("NotEvaluated");
        sharedResult.Reason.Should().Be("CallerOwnershipFilterWithSharedVisibilityBranch");

        // Case 2: True IDOR — unfiltered SELECT returning user 1's private row to user 2 -> STILL Critical!
        SqlStatementEvidenceRecord leakySelect = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates: [],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: false,
            IsScalarAggregateQuery: false,
            RowsReturned: 2,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\", \"r\".\"SeriesName\" FROM \"Step2RemapRules\" AS \"r\"",
            IsProbeAttributed: true);

        FlowLawEvaluationResult leakyResult = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":2,"seriesName":"SharedSeries"}]""",
            ownerSnapshot: victimSharedRuleSnapshot,
            targetEntityId: "2",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            endpointDeclaresAuthOrOwnershipScope: false,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [leakySelect]);

        leakyResult.Verdict.Should().Be("ConfirmedFail");
        leakyResult.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
    }

    [Fact]
    public void FlowDataStateOracle_EmptyAnswer_ReturnsPassOnlyWhenOwnerHasData_OtherwiseNotEvaluated()
    {
        FlowEntityRowSnapshot ownerSnap = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Workspaces",
            EntityTypeName: "Workspace",
            KeyValue: "ws-001",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "ws-001",
                ["TenantId"] = "tenant-a",
                ["Name"] = "Port A"
            });

        // 1. Owner response empty (false) -> NotEvaluated (never false Pass!).
        FlowLawEvaluationResult ownerEmpty = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"items":[],"totalCount":0}}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ws-001",
            isIdScopedRead: true,
            ownerResponseHadData: false,
            requireOwnerNonEmptyForEmptyPass: true);

        ownerEmpty.Verdict.Should().Be("NotEvaluated");
        ownerEmpty.Reason.Should().Be("OwnerResponseEmptyOrUnverified");

        // 2. Owner response unverified (null) with requireOwnerNonEmptyForEmptyPass=true -> NotEvaluated.
        FlowLawEvaluationResult ownerUnverified = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":null}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ws-001",
            isIdScopedRead: true,
            ownerResponseHadData: null,
            requireOwnerNonEmptyForEmptyPass: true);

        ownerUnverified.Verdict.Should().Be("NotEvaluated");
        ownerUnverified.Reason.Should().Be("OwnerResponseEmptyOrUnverified");

        // 3. Owner response verified non-empty (true) -> Pass!
        FlowLawEvaluationResult ownerHasData = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":true,"data":{"items":[],"totalCount":0}}""",
            ownerSnapshot: ownerSnap,
            targetEntityId: "ws-001",
            isIdScopedRead: true,
            ownerResponseHadData: true,
            requireOwnerNonEmptyForEmptyPass: true);

        ownerHasData.Verdict.Should().Be("Pass");
        ownerHasData.Reason.Should().Be("EmptyPaginatedOrTrivialPayload");
    }

    [Fact]
    public async Task PublicHtmlSpaFallback_AndLogoutRedirect_ProduceZeroMsec001Critical()
    {
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            EnableBehavioralAuthVerification = true,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2SpaFallbackAppStartup> factory = new(options);
        SecurityAuditOrchestrator orchestrator = new();

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        report.Findings.Should().NotContain(
            f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
                 && f.Severity == MSecuritySeverity.Critical
                 && (f.EndpointId.Contains("nonfile", StringComparison.OrdinalIgnoreCase)
                     || f.EndpointId.Contains("/Oidc/logout", StringComparison.OrdinalIgnoreCase)),
            "SPA fallback and redirect-to-start-page HTML endpoints matching anonymous GET / must never emit MSEC001 Critical");

        // RO46 + Precision Class 1 + Aspect 2 Step 2b: Open HTML page containing sensitive data + `id="app"` marker
        // that does NOT match anonymous GET / or nonexistent fallback path has runtime proof of anonymous data exposure
        // and MUST be promoted to MSEC001 High (not downgraded to Info, and never capped at Medium once runtime-proven).
        report.Findings.Should().Contain(
            f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC001, StringComparison.OrdinalIgnoreCase)
                 && f.Severity >= MSecuritySeverity.High
                 && f.IsRuntimeFinding
                 && f.EndpointId.Contains("/reports/salaries", StringComparison.OrdinalIgnoreCase),
            "HTML page with real data that differs from anonymous GET / has runtime proof and must be at least MSEC001 High");
    }

    [Fact]
    public async Task SharedVisibilityOrRule_NeverHidesRealLeaks_CoversAllFourReviewerOwner46CasesAndIsGlobalZero()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableBoundaryValidationRunner = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory = new(options);
        await SeedStep2DbAsync(factory);

        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(factory.Services);

        // Victim row with IsGlobal = 0 (PRIVATE row owned by user 1!).
        FlowEntityRowSnapshot privateVictimRow = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Step2RemapRules",
            EntityTypeName: nameof(Step2RemapRule),
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["AppUserId"] = "1",
                ["IsGlobal"] = "0",
                ["SeriesName"] = "PrivateSeries"
            });

        // Case 1: OR_ON_REQUEST_VALUE — `AppUserId = @u OR Id = @id` (the OR is the hole!)
        SqlStatementEvidenceRecord orOnRequestVal = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates:
            [
                new SqlWherePredicateTerm("AppUserId", "=", "2", false),
                new SqlWherePredicateTerm("Id", "=", "1", false)
            ],
            ReferencedIds: ["1"],
            HasTenantPredicate: false,
            HasOwnerPredicate: true,
            IsScalarAggregateQuery: false,
            RowsReturned: 1,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\", \"r\".\"SeriesName\" FROM \"Step2RemapRules\" AS \"r\" WHERE \"r\".\"AppUserId\" = @__userId_0 OR \"r\".\"Id\" = @__id_1",
            IsProbeAttributed: true);

        FlowLawEvaluationResult res1 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":1,"seriesName":"PrivateSeries"}]""",
            ownerSnapshot: privateVictimRow,
            targetEntityId: "1",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [orOnRequestVal]);
        res1.Verdict.Should().Be("ConfirmedFail", "OR_ON_REQUEST_VALUE must never be hidden as shared visibility");

        // Case 2: OR_INSIDE_AND — `AppUserId = @u AND (a OR b)`, then a second statement without a filter
        SqlStatementEvidenceRecord orInsideAnd = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates: [new SqlWherePredicateTerm("AppUserId", "=", "2", false)],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: true,
            IsScalarAggregateQuery: false,
            RowsReturned: 1,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\" FROM \"Step2RemapRules\" AS \"r\" WHERE \"r\".\"AppUserId\" = @__userId_0 AND (\"r\".\"IsGlobal\" = 1 OR \"r\".\"IsGlobal\" = 0)",
            IsProbeAttributed: true);
        SqlStatementEvidenceRecord secondUnfiltered = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates: [],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: false,
            IsScalarAggregateQuery: false,
            RowsReturned: 2,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\", \"r\".\"SeriesName\" FROM \"Step2RemapRules\" AS \"r\"",
            IsProbeAttributed: true);

        FlowLawEvaluationResult res2 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":1,"seriesName":"PrivateSeries"}]""",
            ownerSnapshot: privateVictimRow,
            targetEntityId: "1",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [orInsideAnd, secondUnfiltered]);
        res2.Verdict.Should().Be("ConfirmedFail", "OR_INSIDE_AND must never be hidden as shared visibility");

        // Case 3: OR_IN_TEXT_LITERAL — `... AND SeriesName = 'this or that'`, then unfiltered SELECT
        SqlStatementEvidenceRecord orInTextLiteral = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates: [new SqlWherePredicateTerm("AppUserId", "=", "2", false)],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: true,
            IsScalarAggregateQuery: false,
            RowsReturned: 1,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\" FROM \"Step2RemapRules\" AS \"r\" WHERE \"r\".\"AppUserId\" = @__userId_0 AND \"r\".\"SeriesName\" = 'this or that'",
            IsProbeAttributed: true);

        FlowLawEvaluationResult res3 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":1,"seriesName":"PrivateSeries"}]""",
            ownerSnapshot: privateVictimRow,
            targetEntityId: "1",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [orInTextLiteral, secondUnfiltered]);
        res3.Verdict.Should().Be("ConfirmedFail", "OR_IN_TEXT_LITERAL must never be hidden as shared visibility");

        // Case 4: OWN_LIST_THEN_BY_ID — `AppUserId = @u OR IsGlobal = 1`, then `WHERE Id = @id`
        SqlStatementEvidenceRecord ownList = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates:
            [
                new SqlWherePredicateTerm("AppUserId", "=", "2", false),
                new SqlWherePredicateTerm("IsGlobal", "=", "1", false)
            ],
            ReferencedIds: [],
            HasTenantPredicate: false,
            HasOwnerPredicate: true,
            IsScalarAggregateQuery: false,
            RowsReturned: 1,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\" FROM \"Step2RemapRules\" AS \"r\" WHERE \"r\".\"AppUserId\" = @__userId_0 OR \"r\".\"IsGlobal\" = 1",
            IsProbeAttributed: true);
        SqlStatementEvidenceRecord byId = new(
            Operation: "SELECT",
            TableName: "Step2RemapRules",
            TablesReferenced: ["Step2RemapRules"],
            WherePredicates: [new SqlWherePredicateTerm("Id", "=", "1", false)],
            ReferencedIds: ["1"],
            HasTenantPredicate: false,
            HasOwnerPredicate: false,
            IsScalarAggregateQuery: false,
            RowsReturned: 1,
            RowsAffected: null,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CommandText: "SELECT \"r\".\"Id\", \"r\".\"SeriesName\" FROM \"Step2RemapRules\" AS \"r\" WHERE \"r\".\"Id\" = @__id_0",
            IsProbeAttributed: true);

        FlowLawEvaluationResult res4 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":1,"seriesName":"PrivateSeries"}]""",
            ownerSnapshot: privateVictimRow,
            targetEntityId: "1",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [ownList, byId]);
        res4.Verdict.Should().Be("ConfirmedFail", "OWN_LIST_THEN_BY_ID must never be hidden as shared visibility");

        // Case 5: Even with single `WHERE AppUserId = @u OR IsGlobal = 1`, if leaked row has IsGlobal = 0 -> MUST FAIL!
        FlowLawEvaluationResult res5 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """[{"id":1,"seriesName":"PrivateSeries"}]""",
            ownerSnapshot: privateVictimRow,
            targetEntityId: "1",
            victimUserId: "1",
            attackerUserId: "2",
            isSameTenantCheck: true,
            entityOwnershipResolver: resolver,
            attackerSqlStatements: [ownList]);
        res5.Verdict.Should().Be("ConfirmedFail", "leaked row with IsGlobal = 0 does not satisfy the shared branch and must be reported");
    }

    [Fact]
    public async Task StaticMsec202ReadVerification_PromotesOnlyProvenForeignOrRbacReadsToHigh_AndKeepsOwnBooleanOrAuthorRolesAtMedium()
    {
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new Step2StaticReadAuthAdapter(),
            EnableBehavioralAuthVerification = true,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step2StaticReadVerificationStartup> factory = new(options);
        using (IServiceScope seedScope = factory.Services.CreateScope())
        {
            Step2OwnerDbContext db = seedScope.ServiceProvider.GetRequiredService<Step2OwnerDbContext>();
            await db.Database.EnsureCreatedAsync();
            if (!await db.Users.AnyAsync())
            {
                db.Users.AddRange(
                    new Step2AppUser { Id = 1, UserName = "victim-owner", NormalizedUserName = "VICTIM-OWNER", Email = "victim@local" },
                    new Step2AppUser { Id = 2, UserName = "lowpriv-caller", NormalizedUserName = "LOWPRIV-CALLER", Email = "caller@local" });
                db.Roles.Add(new Step2AppRole { Id = 10, Name = "SuperAdmin", NormalizedName = "SUPERADMIN" });
                db.SiteThemes.Add(new Step2SiteTheme { Id = 1, Name = "Writer", Provider = 1, IsDefault = true });
                await db.SaveChangesAsync();
            }
        }

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        // 1. Proven foreign account leak on GET /api/v1/auth/users -> PROMOTED to High!
        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC202
                 && f.EndpointId == "GET /api/v1/auth/users"
                 && f.Severity == MSecuritySeverity.High,
            "returning another user's account to an unprivileged caller must be promoted to MSEC202 High");

        // 2. Proven RBAC directory leak on GET /api/v1/auth/roles -> PROMOTED to High!
        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC202
                 && f.EndpointId == "GET /api/v1/auth/roles"
                 && f.Severity == MSecuritySeverity.High,
            "returning RBAC roles table rows to an unprivileged caller must be promoted to MSEC202 High");

        // 3. Own caller data, boolean flag, book-author Person/roles, custom 403 filter, and non-privileged register -> ZERO High!
        string[] mustNotBeHigh =
        [
            "GET /api/Users/get-preferences",
            "GET /api/Users/has-profile-shared",
            "GET /api/Person/roles",
            "GET /api/Users/profile-info",
            "POST /api/Account/register"
        ];
        report.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC202
                 && f.Severity >= MSecuritySeverity.High
                 && mustNotBeHigh.Contains(f.EndpointId),
            "own-row reads, boolean flags, non-RBAC domain roles, 403-protected endpoints, and non-privileged register must never emit MSEC202 High");
    }

    [Fact]
    public async Task StaticMsec202ReadVerification_WithoutOptionsAuthAdapter_ResolvesDiAuthAdapter_AndRecordsNotEvaluatedWhenNoAdapterAvailable()
    {
        // Case A: options.AuthAdapter is null, ISecurityAuthAdapter is registered ONLY in DI (matching zero-setup / Enterprise PersonaTokenMinter).
        MuonroiSecurityTestOptions diOnlyOptions = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = null,
            EnableBehavioralAuthVerification = true,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = false
        };

        await using (MuonroiSecurityWebAppFactory<Step2StaticReadVerificationStartup> diFactory = new(
            diOnlyOptions,
            configureAdditionalTestServices: services =>
            {
                services.AddSingleton<ISecurityAuthAdapter, Step2StaticReadAuthAdapter>();
            }))
        {
            using (IServiceScope seedScope = diFactory.Services.CreateScope())
            {
                Step2OwnerDbContext db = seedScope.ServiceProvider.GetRequiredService<Step2OwnerDbContext>();
                await db.Database.EnsureCreatedAsync();
                if (!await db.Users.AnyAsync())
                {
                    db.Users.AddRange(
                        new Step2AppUser { Id = 1, UserName = "victim-owner", NormalizedUserName = "VICTIM-OWNER", Email = "victim@local" },
                        new Step2AppUser { Id = 2, UserName = "lowpriv-caller", NormalizedUserName = "LOWPRIV-CALLER", Email = "caller@local" });
                    db.Roles.Add(new Step2AppRole { Id = 10, Name = "SuperAdmin", NormalizedName = "SUPERADMIN" });
                    await db.SaveChangesAsync();
                }
            }

            SecurityAuditOrchestrator orchestrator = new();
            MSecurityAuditReport diReport = await orchestrator.RunAuditAsync(diFactory, diOnlyOptions);

            diReport.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC202
                     && f.EndpointId == "GET /api/v1/auth/users"
                     && f.Severity == MSecuritySeverity.High
                     && f.Evidence != null
                     && f.Evidence.Contains("BehavioralVerification=RuntimeProvenPrivilegeRead", StringComparison.Ordinal),
                "DI-registered ISecurityAuthAdapter must be resolved even when options.AuthAdapter is null");

            diReport.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC202
                     && f.EndpointId == "GET /api/v1/auth/roles"
                     && f.Severity == MSecuritySeverity.High,
                "RBAC roles read must be promoted to High using DI-registered auth adapter");
        }

        // Case B: options.AuthAdapter is null AND no ISecurityAuthAdapter is registered anywhere ->
        // must NOT return silently: records NotEvaluated (NoActiveAuthAdapter) and marks finding "not verified at runtime".
        MuonroiSecurityTestOptions noAdapterOptions = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = null,
            EnableBehavioralAuthVerification = true,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = false
        };

        await using (MuonroiSecurityWebAppFactory<Step2StaticReadVerificationStartup> noAdapterFactory = new(noAdapterOptions))
        {
            SecurityAuditOrchestrator orchestrator = new();
            MSecurityAuditReport noAdapterReport = await orchestrator.RunAuditAsync(noAdapterFactory, noAdapterOptions);

            MSecurityFinding unverifiedUsers = noAdapterReport.Findings.Single(
                f => f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "GET /api/v1/auth/users");
            unverifiedUsers.Severity.Should().Be(MSecuritySeverity.Medium);
            unverifiedUsers.Message.Should().Contain("not verified at runtime");
            unverifiedUsers.Evidence.Should().Contain("BehavioralVerification=NotVerifiedAtRuntime(NoActiveAuthAdapter)");

            noAdapterReport.OracleVerifications.Should().Contain(
                v => v.RuleId == MSecurityRuleIds.MSEC202
                     && v.EndpointId == "GET /api/v1/auth/users"
                     && v.Outcome == "NotEvaluated"
                     && v.Reason == "NoActiveAuthAdapter");
        }
    }

    [Fact]
    public async Task StaticMsec202ReadVerification_HarvestsCollectionIdsAndRetriesMultipleRolesAndUsers_PromotesAllFiveEndpointsToHigh()
    {
        // Reproduces Chatbot's exact 5 static-read endpoints when the auth adapter uses synthetic GUIDs (1111.../2222...)
        // not present in the DB, auth/users returns 3 real users, and auth/roles returns 3 roles where only the 3rd role
        // has assigned permissions and users.
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AuthAdapter = new Step4SyntheticGuidAuthAdapter(),
            EnableBehavioralAuthVerification = true,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableDeepRuntimeSimulation = false
        };

        await using MuonroiSecurityWebAppFactory<Step4ChatbotFiveReadsStartup> factory = new(options);
        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        string[] expectedHighEndpoints =
        [
            "GET /api/v1/auth/users",
            "GET /api/v1/auth/users/{userId:guid}",
            "GET /api/v1/auth/user-permissions/{userId:guid}",
            "GET /api/v1/auth/role-permissions/{roleId:guid}",
            "GET /api/v1/auth/role-users/{roleId:guid}",
            "GET /api/v1/auth/roles"
        ];

        foreach (string ep in expectedHighEndpoints)
        {
            report.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC202
                     && f.EndpointId == ep
                     && f.Severity == MSecuritySeverity.High
                     && f.Evidence != null
                     && f.Evidence.Contains("BehavioralVerification=RuntimeProvenPrivilegeRead", StringComparison.Ordinal)
                     && f.Evidence.Contains("CandidateSources=[", StringComparison.Ordinal),
                $"Step 4 collection-first harvesting and multi-ID probing must promote '{ep}' to High with runtime proof and candidate provenance");
        }
    }

    private static async Task SeedStep2DbAsync(MuonroiSecurityWebAppFactory<Step2OwnerModelAppStartup> factory)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        Step2OwnerDbContext db = scope.ServiceProvider.GetRequiredService<Step2OwnerDbContext>();
        await db.Database.EnsureCreatedAsync();
        if (!await db.Users.AnyAsync())
        {
            db.Users.AddRange(
                new Step2AppUser { Id = 1, UserName = "user-a", NormalizedUserName = "USER-A", Email = "a@local" },
                new Step2AppUser { Id = 2, UserName = "user-b", NormalizedUserName = "USER-B", Email = "b@local" });
            db.Roles.Add(new Step2AppRole { Id = 10, Name = "Admin", NormalizedName = "ADMIN" });
            db.UserRoles.Add(new IdentityUserRole<int> { UserId = 1, RoleId = 10 });
            db.SiteThemes.Add(new Step2SiteTheme { Id = 1, Name = "Dark", Provider = 1, IsDefault = true });
            db.AuthKeys.AddRange(
                new Step2AuthKey { Id = 1, AppUserId = 1, KeyValue = "key-a" },
                new Step2AuthKey { Id = 4, AppUserId = 2, KeyValue = "key-b" });
            db.Bookmarks.Add(new Step2Bookmark { Id = 10, AppUserId = 1, Title = "Ch1" });
            db.BookmarkNotes.Add(new Step2BookmarkNote { Id = 100, BookmarkId = 10, Text = "Private Note" });
            db.RemapRules.Add(new Step2RemapRule { Id = 2, AppUserId = 1, IsGlobal = true, SeriesName = "SharedSeries" });
            await db.SaveChangesAsync();
        }
    }

    public sealed class Step2AppUser : IdentityUser<int> { }
    public sealed class Step2AppRole : IdentityRole<int> { }

    public sealed class Step2SiteTheme
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Provider { get; set; }
        public bool IsDefault { get; set; }
    }

    public sealed class Step2AuthKey
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public string KeyValue { get; set; } = string.Empty;
        public Step2AppUser? AppUser { get; set; }
    }

    public sealed class Step2Bookmark
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public string Title { get; set; } = string.Empty;
        public Step2AppUser? AppUser { get; set; }
    }

    public sealed class Step2BookmarkNote
    {
        public int Id { get; set; }
        public int BookmarkId { get; set; }
        public string Text { get; set; } = string.Empty;
        public Step2Bookmark? Bookmark { get; set; }
    }

    public sealed class Step2RemapRule
    {
        public int Id { get; set; }
        public int AppUserId { get; set; }
        public bool IsGlobal { get; set; }
        public string SeriesName { get; set; } = string.Empty;
        public Step2AppUser? AppUser { get; set; }
    }

    public sealed class Step2OwnerDbContext(DbContextOptions<Step2OwnerDbContext> options) : DbContext(options)
    {
        public DbSet<Step2AppUser> Users => Set<Step2AppUser>();
        public DbSet<Step2AppRole> Roles => Set<Step2AppRole>();
        public DbSet<IdentityUserRole<int>> UserRoles => Set<IdentityUserRole<int>>();
        public DbSet<Step2SiteTheme> SiteThemes => Set<Step2SiteTheme>();
        public DbSet<Step2AuthKey> AuthKeys => Set<Step2AuthKey>();
        public DbSet<Step2Bookmark> Bookmarks => Set<Step2Bookmark>();
        public DbSet<Step2BookmarkNote> BookmarkNotes => Set<Step2BookmarkNote>();
        public DbSet<Step2RemapRule> RemapRules => Set<Step2RemapRule>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Step2AppUser>().ToTable("Step2Users").HasKey(x => x.Id);
            modelBuilder.Entity<Step2AppRole>().ToTable("Step2Roles").HasKey(x => x.Id);
            modelBuilder.Entity<IdentityUserRole<int>>().ToTable("Step2UserRoles").HasKey(x => new { x.UserId, x.RoleId });
            modelBuilder.Entity<Step2SiteTheme>().ToTable("Step2SiteThemes").HasKey(x => x.Id);
            modelBuilder.Entity<Step2AuthKey>(b =>
            {
                b.ToTable("Step2AuthKeys").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
            modelBuilder.Entity<Step2Bookmark>(b =>
            {
                b.ToTable("Step2Bookmarks").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
            modelBuilder.Entity<Step2BookmarkNote>(b =>
            {
                b.ToTable("Step2BookmarkNotes").HasKey(x => x.Id);
                b.HasOne(x => x.Bookmark).WithMany().HasForeignKey(x => x.BookmarkId);
            });
            modelBuilder.Entity<Step2RemapRule>(b =>
            {
                b.ToTable("Step2RemapRules").HasKey(x => x.Id);
                b.HasOne(x => x.AppUser).WithMany().HasForeignKey(x => x.AppUserId);
            });
        }
    }

    public sealed class Step2OwnerModelAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
            services.AddDbContext<Step2OwnerDbContext>(opts => opts.UseSqlite("DataSource=:memory:"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/health", () => Results.Ok(new { ok = true }));
            });
        }
    }

    public sealed class Step2SpaFallbackAppStartup
    {
        private const string SpaHtml = "<!doctype html><html><head><base href=\"/\"></head><body></body></html>";

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/", () => Results.Content(SpaHtml, "text/html"));
                endpoints.MapGet("/Oidc/logout", () => Results.Content(SpaHtml, "text/html"));
                endpoints.MapGet("/{*path:nonfile}", () => Results.Content(SpaHtml, "text/html"));
                endpoints.MapGet("/reports/salaries", () => Results.Content(
                    "<!doctype html><html><body><div id=\"app\"><h1>Executive Salaries</h1><p>CEO: $450,000</p></div></body></html>",
                    "text/html"));
            });
        }
    }

    public sealed class Step2StaticReadVerificationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddEndpointsApiExplorer();
            services.AddAuthentication("Step2Header")
                .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Step2StaticReadHeaderAuthHandler>("Step2Header", _ => { });
            services.AddAuthorization();
            services.AddDbContext<Step2OwnerDbContext>(opts => opts.UseSqlite("DataSource=:memory:"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                // Real RBAC/user directory leaks (bare [Authorize], no role check) -> MUST promote to High!
                endpoints.MapGet("/api/v1/auth/users", async (Step2OwnerDbContext db) =>
                    Results.Ok(await db.Users.Select(u => new { u.Id, u.UserName, u.Email }).ToListAsync()))
                    .RequireAuthorization();

                endpoints.MapGet("/api/v1/auth/roles", async (Step2OwnerDbContext db) =>
                    Results.Ok(await db.Roles.Select(r => new { r.Id, r.Name }).ToListAsync()))
                    .RequireAuthorization();

                // False-positive candidates (Kavita patterns) -> MUST NOT be High!
                endpoints.MapGet("/api/Users/get-preferences", (HttpContext http) =>
                    Results.Ok(new { userId = http.Request.Headers["X-User-Id"].FirstOrDefault(), theme = "dark" }))
                    .RequireAuthorization();

                endpoints.MapGet("/api/Users/has-profile-shared", () => Results.Ok(true))
                    .RequireAuthorization();

                endpoints.MapGet("/api/Person/roles", async (Step2OwnerDbContext db) =>
                    Results.Ok(await db.SiteThemes.Select(t => new { t.Id, t.Name }).ToListAsync()))
                    .RequireAuthorization();

                endpoints.MapGet("/api/Users/profile-info", () => Results.StatusCode(StatusCodes.Status403Forbidden))
                    .RequireAuthorization();

                endpoints.MapPost("/api/Account/register", () => Results.BadRequest(new { error = "Admin already exists" }))
                    .AllowAnonymous();
            });
        }
    }

    private sealed class Step2StaticReadHeaderAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
        {
            string? userId = Request.Headers["X-User-Id"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
            }

            System.Security.Claims.Claim[] claims = [new(System.Security.Claims.ClaimTypes.NameIdentifier, userId)];
            System.Security.Claims.ClaimsIdentity identity = new(claims, Scheme.Name);
            System.Security.Claims.ClaimsPrincipal principal = new(identity);
            return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                new Microsoft.AspNetCore.Authentication.AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class Step2StaticReadAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "Step2StaticReadHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            bool isOwner = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner;
            string userId = isOwner ? "1" : "2";
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = userId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-User-Id"] = userId
                }
            });
        }
    }

    public sealed class Step4ChatbotFiveReadsStartup
    {
        private static readonly Guid RealUser1 = Guid.Parse("aaaaaaaa-0001-4001-8001-000000000001");
        private static readonly Guid RealUser2 = Guid.Parse("aaaaaaaa-0002-4002-8002-000000000002");
        private static readonly Guid RealUser3 = Guid.Parse("aaaaaaaa-0003-4003-8003-000000000003");
        private static readonly Guid EmptyRole1 = Guid.Parse("bbbbbbbb-0001-4001-8001-000000000001");
        private static readonly Guid EmptyRole2 = Guid.Parse("bbbbbbbb-0002-4002-8002-000000000002");
        private static readonly Guid PopulatedRole3 = Guid.Parse("bbbbbbbb-0003-4003-8003-000000000003");

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddAuthentication("Step2StaticReadHeader")
                .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Step2StaticReadHeaderAuthHandler>(
                    "Step2StaticReadHeader",
                    _ => { });
            services.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/v1/auth/users", () => Results.Ok(new
                {
                    isOk = true,
                    result = new object[]
                    {
                        new { entityId = RealUser1, userName = "admin-real", emailAddress = "admin@real.local" },
                        new { entityId = RealUser2, userName = "ops-real", emailAddress = "ops@real.local" },
                        new { entityId = RealUser3, userName = "viewer-real", emailAddress = "viewer@real.local" }
                    }
                })).RequireAuthorization();

                endpoints.MapGet("/api/v1/auth/users/{userId:guid}", (Guid userId) =>
                {
                    if (userId == RealUser1 || userId == RealUser2 || userId == RealUser3)
                    {
                        return Results.Ok(new
                        {
                            isOk = true,
                            result = new { entityId = userId, userName = "admin-real", emailAddress = "admin@real.local" }
                        });
                    }

                    return Results.Ok(new { isOk = false, errorMessages = new[] { "User not found" } });
                }).RequireAuthorization();

                endpoints.MapGet("/api/v1/auth/user-permissions/{userId:guid}", (Guid userId) =>
                {
                    // Simulate Muonroi.Auth GetUserPermissionsAsync returning HTTP 400 BadRequest (UserHasNoPermissions)
                    // for candidate #0 (RealUser1) and HTTP 200 string-array permissions for candidate #1 (RealUser2).
                    if (userId == RealUser1)
                    {
                        return Results.BadRequest(new { isOk = false, errorMessages = new[] { "UserHasNoPermissions" } });
                    }

                    if (userId == RealUser2)
                    {
                        return Results.Ok(new
                        {
                            isOk = true,
                            result = new[] { "Users.Manage", "Roles.Write" }
                        });
                    }

                    return Results.Ok(new { isOk = false, errorMessages = new[] { "User not found" } });
                }).RequireAuthorization();

                endpoints.MapGet("/api/v1/auth/roles", () => Results.Ok(new
                {
                    isOk = true,
                    result = new object[]
                    {
                        new { entityId = EmptyRole1, name = "EmptyRoleOne" },
                        new { entityId = EmptyRole2, name = "EmptyRoleTwo" },
                        new { entityId = PopulatedRole3, name = "SuperAdminRole" }
                    }
                })).RequireAuthorization();

                endpoints.MapGet("/api/v1/auth/role-permissions/{roleId:guid}", (Guid roleId) =>
                {
                    if (roleId == PopulatedRole3)
                    {
                        // Return 25 distinct permission GUIDs (matching real Chatbot) to prove permission IDs
                        // never pollute roleId candidates before GET /api/v1/auth/role-users/{roleId:guid} runs.
                        object[] perms = Enumerable.Range(1, 25)
                            .Select(i => (object)new { entityId = Guid.Parse($"99999999-0000-0000-0000-{i:D12}"), permissionName = $"Perm.{i}" })
                            .ToArray();
                        return Results.Ok(new
                        {
                            isOk = true,
                            result = perms
                        });
                    }

                    return Results.Ok(new { isOk = true, result = Array.Empty<object>() });
                }).RequireAuthorization();

                endpoints.MapGet("/api/v1/auth/role-users/{roleId:guid}", (Guid roleId) =>
                {
                    if (roleId == PopulatedRole3)
                    {
                        return Results.Ok(new
                        {
                            isOk = true,
                            result = new object[]
                            {
                                new { entityId = RealUser1, userName = "admin-real", emailAddress = "admin@real.local" }
                            }
                        });
                    }

                    return Results.Ok(new { isOk = true, result = Array.Empty<object>() });
                }).RequireAuthorization();
            });
        }
    }

    private sealed class Step4SyntheticGuidAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "Step4SyntheticGuidHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            string userId = request.Persona == SecurityPersonaDescriptor.AuthorizedOwner
                ? "11111111-1111-1111-1111-111111111111"
                : "22222222-2222-2222-2222-222222222222";
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = userId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-User-Id"] = userId
                }
            });
        }
    }
}
