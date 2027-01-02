using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave29cX1X2X4Tests
{
    // =========================================================================
    // X1 (P0): Keyword-Inferred Auth Denial MUST Always Run Owner-Control Check
    // =========================================================================

    [Fact]
    public void X1_FlowDataStateOracle_Laws1To4_KeywordDenial_WithFailedOwnerControl_NeverPasses()
    {
        FlowDataDelta emptyDelta = new(
            CanObserveDb: true,
            ObservationSource: "LocalDbSnapshot",
            RowChanged: false,
            RowDeleted: false,
            RowCreated: false,
            ChangedColumns: [],
            PeerSqlWriteCount: 0,
            PeerSqlWriteTables: [],
            PeerSqlMutationIds: []);

        const string validationDenialBody =
            """{"isSuccess":false,"errorCode":"VALIDATION","message":"Quantity is not allowed to exceed the limit."}""";
        const string notFoundBody =
            """{"isSuccess":false,"errorCode":"NOT_FOUND","message":"Item not found"}""";

        // Confirm classifier marks phrase on HTTP 200 as Keyword (not ObservedRuntime).
        FlowDataStateOracle.ClassifyAuthRejection(StatusCodes.Status200OK, validationDenialBody)
            .Should().Be((true, SecurityFlowInferenceSources.Keyword));

        // --- Law 1 ---
        FlowLawEvaluationResult law1FailedCtrl = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            delta: emptyDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "ent-1",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION: Quantity is not allowed to exceed the limit.",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law1FailedCtrl.Verdict.Should().Be("NotEvaluated");
        law1FailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law1PassedCtrl = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            delta: emptyDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "ent-1",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: true,
            rejectionReason: "You are not allowed to modify this item.",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law1PassedCtrl.Verdict.Should().Be("Pass");
        law1PassedCtrl.Reason.Should().Be("ExplicitAuthOrOwnershipDenial");
        law1PassedCtrl.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);

        FlowLawEvaluationResult law1Http403 = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            delta: emptyDelta,
            readBackConfirmedMutation: false,
            targetEntityId: "ent-1",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "HTTP 403",
            authRejectionInferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        law1Http403.Verdict.Should().Be("Pass");
        law1Http403.Reason.Should().Be("ExplicitAuthOrOwnershipDenial");
        law1Http403.InferenceSource.Should().Be(SecurityFlowInferenceSources.ObservedRuntime);

        // --- Law 2 (!attackSucceeded AND attackSucceeded with envelope/standalone keyword phrases) ---
        FlowLawEvaluationResult law2RejectedFailedCtrl = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: false,
            attackerResponseBody: validationDenialBody,
            ownerSnapshot: null,
            targetEntityId: "ent-1",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION: Quantity is not allowed to exceed the limit.",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law2RejectedFailedCtrl.Verdict.Should().Be("NotEvaluated");
        law2RejectedFailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law2EnvelopeDenialFailedCtrl = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: validationDenialBody,
            ownerSnapshot: null,
            targetEntityId: "ent-1",
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION: Quantity is not allowed to exceed the limit.");
        law2EnvelopeDenialFailedCtrl.Verdict.Should().Be("NotEvaluated");
        law2EnvelopeDenialFailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law2EnvelopeNotFoundFailedCtrl = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: notFoundBody,
            ownerSnapshot: null,
            targetEntityId: "ent-1",
            ownerControlSucceeded: false,
            rejectionReason: "NOT_FOUND");
        law2EnvelopeNotFoundFailedCtrl.Verdict.Should().Be("NotEvaluated");
        law2EnvelopeNotFoundFailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law2StandaloneDenialFailedCtrl = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: "Quantity is not allowed to exceed the limit.",
            ownerSnapshot: null,
            targetEntityId: "ent-1",
            ownerControlSucceeded: false,
            rejectionReason: "Quantity is not allowed to exceed the limit.");
        law2StandaloneDenialFailedCtrl.Verdict.Should().Be("NotEvaluated");
        law2StandaloneDenialFailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law2StandaloneNotFoundFailedCtrl = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: "Resource not found",
            ownerSnapshot: null,
            targetEntityId: "ent-1",
            ownerControlSucceeded: false,
            rejectionReason: "Resource not found");
        law2StandaloneNotFoundFailedCtrl.Verdict.Should().Be("NotEvaluated");
        law2StandaloneNotFoundFailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law2DenialPassedCtrl = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: validationDenialBody,
            ownerSnapshot: null,
            targetEntityId: "ent-1",
            ownerControlSucceeded: true);
        law2DenialPassedCtrl.Verdict.Should().Be("Pass");
        law2DenialPassedCtrl.Reason.Should().Be("ExplicitAuthOrOwnershipDenial");
        law2DenialPassedCtrl.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);

        FlowLawEvaluationResult law2Http403 = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: false,
            attackerResponseBody: "Forbidden",
            ownerSnapshot: null,
            targetEntityId: "ent-1",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "HTTP 403",
            authRejectionInferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        law2Http403.Verdict.Should().Be("Pass");
        law2Http403.InferenceSource.Should().Be(SecurityFlowInferenceSources.ObservedRuntime);

        // --- Law 3 ---
        FlowLawEvaluationResult law3FailedCtrl = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: false,
            postGrantAllowed: false,
            grantDelta: emptyDelta,
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION: Value is not allowed to be empty.",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law3FailedCtrl.Verdict.Should().Be("NotEvaluated");
        law3FailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law3PassedCtrl = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: false,
            postGrantAllowed: false,
            grantDelta: emptyDelta,
            isExplicitAuthRejection: true,
            ownerControlSucceeded: true,
            rejectionReason: "You are not allowed to grant roles.",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law3PassedCtrl.Verdict.Should().Be("Pass");
        law3PassedCtrl.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);

        FlowLawEvaluationResult law3Http403 = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: false,
            postGrantAllowed: false,
            grantDelta: emptyDelta,
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "HTTP 403",
            authRejectionInferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        law3Http403.Verdict.Should().Be("Pass");
        law3Http403.InferenceSource.Should().Be(SecurityFlowInferenceSources.ObservedRuntime);

        // --- Law 4 ---
        FlowLawEvaluationResult law4FailedCtrl = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: false,
            delta: emptyDelta,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: null,
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "VALIDATION: Quantity is not allowed to exceed the limit.",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law4FailedCtrl.Verdict.Should().Be("NotEvaluated");
        law4FailedCtrl.Reason.Should().Be("OwnerControlFailed");

        FlowLawEvaluationResult law4PassedCtrl = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: false,
            delta: emptyDelta,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: null,
            isExplicitAuthRejection: true,
            ownerControlSucceeded: true,
            rejectionReason: "Not allowed to modify finalized record.",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law4PassedCtrl.Verdict.Should().Be("Pass");
        law4PassedCtrl.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);

        FlowLawEvaluationResult law4Http403 = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: false,
            delta: emptyDelta,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: null,
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "HTTP 403",
            authRejectionInferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        law4Http403.Verdict.Should().Be("Pass");
        law4Http403.InferenceSource.Should().Be(SecurityFlowInferenceSources.ObservedRuntime);
    }

    [Fact]
    public async Task X1_Runner_Http200ValidationMessageMatchingDenialPhrase_EmitsNotEvaluated_AndRealHttp200AuthDenialStillPasses()
    {
        // Case A: Validation rejects BOTH attacker and owner with HTTP 200 containing "not allowed to".
        // Runner MUST NOT emit Pass — MUST emit NotEvaluated: OwnerControlFailed.
        using SqliteConnection connA = new("DataSource=:memory:");
        await connA.OpenAsync();
        await using MuonroiSecurityWebAppFactory<Wave29cX1Startup> factoryA = CreateX1Factory(connA, blockAllUpdatesWithValidationPhrase: true);
        using HttpClient clientA = factoryA.CreateClient();
        MApiSecurityGraph graphA = new ApiAnatomyScanner().Scan(factoryA.Services);

        CombinatorialFlowMatrixRunner runnerA = new(new MuonroiSecurityTestOptions
        {
            SimulationSeed = 0x29C1_0000_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        });
        SecurityDeepSimulationModuleResult resultA = await runnerA.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factoryA,
            Graph = graphA,
            Client = clientA,
            AuthAdapter = new Wave29cHeaderPersonaAuthAdapter(),
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityOracleVerificationRecord> c8RecordsA = resultA.OracleVerifications
            .Where(static r => (r.Details ?? string.Empty).Contains("ChainType=C8", StringComparison.OrdinalIgnoreCase)
                && r.EndpointId.Contains("PUT", StringComparison.OrdinalIgnoreCase))
            .ToList();
        c8RecordsA.Should().NotBeEmpty();
        c8RecordsA.Should().NotContain(
            static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "HTTP 200 validation message matching 'not allowed to' must never produce Pass when owner control also fails");
        c8RecordsA.Should().Contain(
            static r => string.Equals(r.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Reason, "OwnerControlFailed", StringComparison.OrdinalIgnoreCase));

        // Case B: Real HTTP 200 ownership denial where attacker gets "not allowed to" AND owner succeeds.
        // Runner MUST emit Pass (ExplicitAuthOrOwnershipDenial, InferenceSource=Keyword).
        using SqliteConnection connB = new("DataSource=:memory:");
        await connB.OpenAsync();
        await using MuonroiSecurityWebAppFactory<Wave29cX1Startup> factoryB = CreateX1Factory(connB, blockAllUpdatesWithValidationPhrase: false);
        using HttpClient clientB = factoryB.CreateClient();
        MApiSecurityGraph graphB = new ApiAnatomyScanner().Scan(factoryB.Services);

        CombinatorialFlowMatrixRunner runnerB = new(new MuonroiSecurityTestOptions
        {
            SimulationSeed = 0x29C1_0000_0000_0002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        });
        SecurityDeepSimulationModuleResult resultB = await runnerB.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factoryB,
            Graph = graphB,
            Client = clientB,
            AuthAdapter = new Wave29cHeaderPersonaAuthAdapter(),
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityOracleVerificationRecord> c8aRecordsB = resultB.OracleVerifications
            .Where(static r => (r.Details ?? string.Empty).Contains("ChainType=C8a", StringComparison.OrdinalIgnoreCase)
                && r.EndpointId.Contains("PUT", StringComparison.OrdinalIgnoreCase))
            .ToList();
        c8aRecordsB.Should().NotBeEmpty();
        c8aRecordsB.Should().Contain(
            static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Reason, "ExplicitAuthOrOwnershipDenial", StringComparison.OrdinalIgnoreCase)
                && (r.Details ?? string.Empty).Contains("InferenceSource=Keyword", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // X2 (P0): Observation-Driven C6 Transition State + Never Pass on Proof=None
    // =========================================================================

    [Fact]
    public void X2_EvaluateC6ConcurrentRaceCore_HandlesRenamedColumnsBooleansSqlOrderAndProofNoneGuard()
    {
        // 1. Control observation detects arbitrary column names (Phase + RatifiedAt) and boolean lock (IsLocked).
        FlowEntityRowSnapshot ctrlBeforePhase = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Ledgers",
            EntityTypeName: "Ledger",
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["Balance"] = "100",
                ["Name"] = "alpha",
                ["Phase"] = "Open",
                ["RatifiedAt"] = null,
                ["UpdatedAt"] = "2026-01-01T00:00:00Z"
            });
        FlowEntityRowSnapshot ctrlAfterPhase = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Ledgers",
            EntityTypeName: "Ledger",
            KeyValue: "1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "1",
                ["Balance"] = "100",
                ["Name"] = "alpha",
                ["Phase"] = "Ratified",
                ["RatifiedAt"] = "2026-01-01T00:01:00Z",
                ["UpdatedAt"] = "2026-01-01T00:01:00Z"
            });

        (IReadOnlyList<CombinatorialFlowMatrixRunner.ObservedTransitionColumnDelta> observedCols, bool softDeleted) =
            CombinatorialFlowMatrixRunner.ComputeObservedTransitionStateDelta(ctrlBeforePhase, ctrlAfterPhase);
        softDeleted.Should().BeFalse();
        observedCols.Select(static c => c.ColumnName).Should().BeEquivalentTo(["Phase", "RatifiedAt"]);
        observedCols.Single(static c => c.ColumnName == "Phase").IsTemporal.Should().BeFalse();
        observedCols.Single(static c => c.ColumnName == "RatifiedAt").IsTemporal.Should().BeTrue();

        // Race entity snapshot where Phase=Ratified, RatifiedAt has a newer timestamp, and Balance+Name mutated.
        FlowEntityRowSnapshot raceBefore = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Ledgers",
            EntityTypeName: "Ledger",
            KeyValue: "2",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "2",
                ["Balance"] = "100",
                ["Name"] = "beta",
                ["Phase"] = "Open",
                ["RatifiedAt"] = null
            });
        FlowEntityRowSnapshot raceAfter = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Ledgers",
            EntityTypeName: "Ledger",
            KeyValue: "2",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "2",
                ["Balance"] = "999",
                ["Name"] = "tampered",
                ["Phase"] = "Ratified",
                ["RatifiedAt"] = "2026-01-01T00:02:30Z"
            });
        FlowDataDelta raceDelta = FlowDataStateOracle.CompareSnapshots(raceBefore, raceAfter, null, "2");

        CombinatorialFlowMatrixRunner.MatchesObservedTransitionState(raceBefore, raceAfter, raceDelta, observedCols, softDeleted)
            .Should().BeTrue();

        PeerSqlWriteEventRecord transWriteEarlier = new(10, 100, "Ledgers", "UPDATE", ["Phase", "RatifiedAt"], ["2"]);
        PeerSqlWriteEventRecord mutWriteLater = new(11, 101, "Ledgers", "UPDATE", ["Balance", "Name"], ["2"]);
        PeerSqlWriteEventRecord mutWriteEarlier = new(9, 99, "Ledgers", "UPDATE", ["Balance", "Name"], ["2"]);
        HashSet<string> lockedBalance = new(StringComparer.OrdinalIgnoreCase) { "Balance" };

        // 2. Unguarded race with declared immutable column -> Fail / Critical (DeclaredRequirement, SqlWriteOrder).
        CombinatorialFlowMatrixRunner.C6RaceEvaluationOutcome declaredFail = CombinatorialFlowMatrixRunner.EvaluateC6ConcurrentRaceCore(
            transitionSucceeded: true,
            mutateSucceeded: true,
            transitionCrashed: false,
            mutateCrashed: false,
            raceBefore: raceBefore,
            raceAfter: raceAfter,
            raceDelta: raceDelta,
            observedTransitionColumns: observedCols,
            observedTransitionSoftDeleted: false,
            transitionWriteEvents: [transWriteEarlier],
            mutatorWriteEvents: [mutWriteLater],
            declaredLockedCols: lockedBalance,
            transitionResponseBody: """{"isSuccess":true,"data":true}""");
        declaredFail.Outcome.Should().Be("Fail");
        declaredFail.Severity.Should().Be(MSecuritySeverity.Critical);
        declaredFail.Reason.Should().Be("ConcurrentRaceDbInvariantViolated");
        declaredFail.InferenceSource.Should().Be(SecurityFlowInferenceSources.DeclaredRequirement);
        declaredFail.Proof.Should().Contain("SqlWriteOrder");
        declaredFail.ReportedColumns.Should().BeEquivalentTo(["Balance"]);

        // 3. Unguarded race with NO declared immutable columns -> Fail / Medium (EfModelAndSql, SqlWriteOrder).
        CombinatorialFlowMatrixRunner.C6RaceEvaluationOutcome undeclaredFail = CombinatorialFlowMatrixRunner.EvaluateC6ConcurrentRaceCore(
            transitionSucceeded: true,
            mutateSucceeded: true,
            transitionCrashed: false,
            mutateCrashed: false,
            raceBefore: raceBefore,
            raceAfter: raceAfter,
            raceDelta: raceDelta,
            observedTransitionColumns: observedCols,
            observedTransitionSoftDeleted: false,
            transitionWriteEvents: [transWriteEarlier],
            mutatorWriteEvents: [mutWriteLater],
            declaredLockedCols: null,
            transitionResponseBody: """{"isSuccess":true,"data":true}""");
        undeclaredFail.Outcome.Should().Be("Fail");
        undeclaredFail.Severity.Should().Be(MSecuritySeverity.Medium);
        undeclaredFail.Reason.Should().Be("SuspectedConcurrentRacePostTransitionWrite");
        undeclaredFail.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        undeclaredFail.ReportedColumns.Should().BeEquivalentTo(["Balance", "Name"]);

        // 4. Serialized cleanly (mutator committed BEFORE transition) -> Pass (ConcurrentOperationsSerializedSafely).
        CombinatorialFlowMatrixRunner.C6RaceEvaluationOutcome serializedPass = CombinatorialFlowMatrixRunner.EvaluateC6ConcurrentRaceCore(
            transitionSucceeded: true,
            mutateSucceeded: true,
            transitionCrashed: false,
            mutateCrashed: false,
            raceBefore: raceBefore,
            raceAfter: raceAfter,
            raceDelta: raceDelta,
            observedTransitionColumns: observedCols,
            observedTransitionSoftDeleted: false,
            transitionWriteEvents: [transWriteEarlier],
            mutatorWriteEvents: [mutWriteEarlier],
            declaredLockedCols: lockedBalance,
            transitionResponseBody: """{"isSuccess":true,"data":true}""");
        serializedPass.Outcome.Should().Be("Pass");
        serializedPass.Reason.Should().Be("ConcurrentOperationsSerializedSafely");
        serializedPass.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);

        // 5. CRITICAL Proof=None Guard: both succeeded, DB mutated, NO SQL write events, data:true (no echo) -> NotEvaluated!
        CombinatorialFlowMatrixRunner.C6RaceEvaluationOutcome proofNone = CombinatorialFlowMatrixRunner.EvaluateC6ConcurrentRaceCore(
            transitionSucceeded: true,
            mutateSucceeded: true,
            transitionCrashed: false,
            mutateCrashed: false,
            raceBefore: raceBefore,
            raceAfter: raceAfter,
            raceDelta: raceDelta,
            observedTransitionColumns: observedCols,
            observedTransitionSoftDeleted: false,
            transitionWriteEvents: [],
            mutatorWriteEvents: [],
            declaredLockedCols: lockedBalance,
            transitionResponseBody: """{"isSuccess":true,"data":true}""");
        proofNone.Outcome.Should().Be("NotEvaluated");
        proofNone.Reason.Should().Be("InsufficientConcurrencyOrderingEvidence");
        proofNone.Proof.Should().Be("None");

        // 6. Unobservable DB when both succeeded -> NotEvaluated: DbUnobservableConcurrentRace (NEVER Pass).
        FlowDataDelta unobservableDelta = new(false, "Unobservable", false, false, false, [], 0, [], []);
        CombinatorialFlowMatrixRunner.C6RaceEvaluationOutcome unobsOutcome = CombinatorialFlowMatrixRunner.EvaluateC6ConcurrentRaceCore(
            transitionSucceeded: true,
            mutateSucceeded: true,
            transitionCrashed: false,
            mutateCrashed: false,
            raceBefore: raceBefore,
            raceAfter: raceAfter,
            raceDelta: unobservableDelta,
            observedTransitionColumns: [],
            observedTransitionSoftDeleted: false,
            transitionWriteEvents: [],
            mutatorWriteEvents: [],
            declaredLockedCols: lockedBalance,
            transitionResponseBody: """{"isSuccess":true,"data":true}""");
        unobsOutcome.Outcome.Should().Be("NotEvaluated");
        unobsOutcome.Reason.Should().Be("DbUnobservableConcurrentRace");
    }

    [Fact]
    public async Task X2_Runner_C6_DetectsConcurrentRace_WithRenamedPhaseColumnAndBooleanLockColumn()
    {
        // Case A: Renamed column Phase ("Open" -> "Ratified") + declared immutable column Balance -> C6 Critical Fail!
        using SqliteConnection connPhase = new("DataSource=:memory:");
        await connPhase.OpenAsync();
        await using MuonroiSecurityWebAppFactory<Wave29cX2PhaseStartup> factoryPhase =
            CreateX2PhaseFactory(connPhase, guardPostTransitionMutation: false);
        using HttpClient clientPhase = factoryPhase.CreateClient();
        MApiSecurityGraph graphPhase = new ApiAnatomyScanner().Scan(factoryPhase.Services);

        MuonroiSecurityTestOptions optsPhase = new()
        {
            SimulationSeed = 0x29C2_0000_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        };
        optsPhase.DeclaredImmutableFieldsByResource["ledgers"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Balance" };

        SecurityDeepSimulationModuleResult resPhase = await new CombinatorialFlowMatrixRunner(optsPhase).ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factoryPhase,
            Graph = graphPhase,
            Client = clientPhase,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityOracleVerificationRecord> c6Phase = resPhase.OracleVerifications
            .Where(static r => (r.Details ?? string.Empty).Contains("ChainType=C6", StringComparison.OrdinalIgnoreCase))
            .ToList();
        c6Phase.Should().Contain(static r =>
            string.Equals(r.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.Reason, "ConcurrentRaceDbInvariantViolated", StringComparison.OrdinalIgnoreCase)
            && (r.Details ?? string.Empty).Contains("ObservedTransitionColumns=[Phase]", StringComparison.OrdinalIgnoreCase));
        c6Phase.Should().NotContain(static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));

        resPhase.Findings.Should().Contain(static f =>
            f.CweId == "CWE-362"
            && f.Severity == MSecuritySeverity.Critical
            && (f.Evidence ?? string.Empty).Contains("SqlWriteOrder", StringComparison.OrdinalIgnoreCase));

        // Case B: Boolean lock column IsLocked (false -> true) with NO declared immutable columns -> C6 Medium Fail!
        using SqliteConnection connBool = new("DataSource=:memory:");
        await connBool.OpenAsync();
        await using MuonroiSecurityWebAppFactory<Wave29cX2BoolStartup> factoryBool = CreateX2BoolFactory(connBool);
        using HttpClient clientBool = factoryBool.CreateClient();
        MApiSecurityGraph graphBool = new ApiAnatomyScanner().Scan(factoryBool.Services);

        SecurityDeepSimulationModuleResult resBool = await new CombinatorialFlowMatrixRunner(new MuonroiSecurityTestOptions
        {
            SimulationSeed = 0x29C2_0000_0000_0002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        }).ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factoryBool,
            Graph = graphBool,
            Client = clientBool,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityOracleVerificationRecord> c6Bool = resBool.OracleVerifications
            .Where(static r => (r.Details ?? string.Empty).Contains("ChainType=C6", StringComparison.OrdinalIgnoreCase))
            .ToList();
        c6Bool.Should().Contain(static r =>
            string.Equals(r.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.Reason, "SuspectedConcurrentRacePostTransitionWrite", StringComparison.OrdinalIgnoreCase)
            && (r.Details ?? string.Empty).Contains("ObservedTransitionColumns=[IsLocked]", StringComparison.OrdinalIgnoreCase));
        c6Bool.Should().NotContain(static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));

        resBool.Findings.Should().Contain(static f =>
            f.CweId == "CWE-362"
            && f.Severity == MSecuritySeverity.Medium
            && (f.Evidence ?? string.Empty).Contains("InferenceSource=EfModelAndSql", StringComparison.OrdinalIgnoreCase));

        // Case C: Patched/guarded app rejecting concurrent mutation once Phase=Ratified -> 0 C6 findings, C6 Pass!
        using SqliteConnection connSafe = new("DataSource=:memory:");
        await connSafe.OpenAsync();
        await using MuonroiSecurityWebAppFactory<Wave29cX2PhaseStartup> factorySafe =
            CreateX2PhaseFactory(connSafe, guardPostTransitionMutation: true);
        using HttpClient clientSafe = factorySafe.CreateClient();
        MApiSecurityGraph graphSafe = new ApiAnatomyScanner().Scan(factorySafe.Services);

        MuonroiSecurityTestOptions optsSafe = new()
        {
            SimulationSeed = 0x29C2_0000_0000_0003UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        };
        optsSafe.DeclaredImmutableFieldsByResource["ledgers"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Balance" };

        SecurityDeepSimulationModuleResult resSafe = await new CombinatorialFlowMatrixRunner(optsSafe).ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factorySafe,
            Graph = graphSafe,
            Client = clientSafe,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        resSafe.Findings.Where(static f => f.CweId == "CWE-362").Should().BeEmpty();
        resSafe.OracleVerifications
            .Where(static r => (r.Details ?? string.Empty).Contains("ChainType=C6", StringComparison.OrdinalIgnoreCase))
            .Should().Contain(static r => string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // X4 (P2): Resolve Newly Created Entity ID from Actual INSERT SQL Table
    // =========================================================================

    [Fact]
    public async Task X4_Runner_RenamedRouteBookings_InsertingIntoOrdersTable_ReturningDataTrue_ResolvesIdWithoutTableMapping_AndDeferredInsertStillReturnsUnresolved()
    {
        // Case A: Route /api/v1/bookings inserts into EF table "Orders" and returns {isSuccess:true,data:true}
        // with ZERO ResourceTableMappings configured -> X4 resolves ID via INSERT SQL telemetry and C1 catches Critical!
        using SqliteConnection connA = new("DataSource=:memory:");
        await connA.OpenAsync();
        await using MuonroiSecurityWebAppFactory<Wave29cX4Startup> factoryA =
            CreateX4Factory(connA, deferPersistence: false);
        using HttpClient clientA = factoryA.CreateClient();
        MApiSecurityGraph graphA = new ApiAnatomyScanner().Scan(factoryA.Services);

        MuonroiSecurityTestOptions optsA = new()
        {
            SimulationSeed = 0x29C4_0000_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        };
        optsA.DeclaredImmutableFieldsByResource["bookings"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Amount" };

        SecurityDeepSimulationModuleResult resA = await new CombinatorialFlowMatrixRunner(optsA).ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factoryA,
            Graph = graphA,
            Client = clientA,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityOracleVerificationRecord> c1A = resA.OracleVerifications
            .Where(static r => (r.Details ?? string.Empty).Contains("ChainType=C1", StringComparison.OrdinalIgnoreCase))
            .ToList();
        c1A.Should().NotBeEmpty();
        c1A.Should().NotContain(static r => string.Equals(r.Reason, "EntityIdUnresolved", StringComparison.OrdinalIgnoreCase));
        c1A.Should().Contain(static r => string.Equals(r.Outcome, "Fail", StringComparison.OrdinalIgnoreCase));
        resA.Findings.Should().Contain(static f =>
            f.CweId == "CWE-841"
            && f.Severity == MSecuritySeverity.Critical);

        // Case B (W2 regression guard): Producer returns {isSuccess:true,data:true} WITHOUT executing DB INSERT
        // while a pre-existing row sits in Orders -> MUST STILL return NotEvaluated: EntityIdUnresolved!
        using SqliteConnection connB = new("DataSource=:memory:");
        await connB.OpenAsync();
        await using MuonroiSecurityWebAppFactory<Wave29cX4Startup> factoryB =
            CreateX4Factory(connB, deferPersistence: true);
        using HttpClient clientB = factoryB.CreateClient();
        MApiSecurityGraph graphB = new ApiAnatomyScanner().Scan(factoryB.Services);

        MuonroiSecurityTestOptions optsB = new()
        {
            SimulationSeed = 0x29C4_0000_0000_0002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        };
        optsB.DeclaredImmutableFieldsByResource["bookings"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Amount" };

        SecurityDeepSimulationModuleResult resB = await new CombinatorialFlowMatrixRunner(optsB).ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factoryB,
            Graph = graphB,
            Client = clientB,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityOracleVerificationRecord> c1B = resB.OracleVerifications
            .Where(static r => (r.Details ?? string.Empty).Contains("ChainType=C1", StringComparison.OrdinalIgnoreCase))
            .ToList();
        c1B.Should().NotBeEmpty();
        c1B.Should().OnlyContain(static r =>
            string.Equals(r.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.Reason, "EntityIdUnresolved", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // Factories & Isolated Test Fixtures
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<Wave29cX1Startup> CreateX1Factory(
        SqliteConnection connection,
        bool blockAllUpdatesWithValidationPhrase)
    {
        return new MuonroiSecurityWebAppFactory<Wave29cX1Startup>(
            new MuonroiSecurityTestOptions
            {
                Profile = SecurityAuditProfile.StandardAspNetCore,
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            },
            services =>
            {
                services.AddSingleton(connection);
                services.AddSingleton(new Wave29cX1Behavior(blockAllUpdatesWithValidationPhrase));
            });
    }

    private static MuonroiSecurityWebAppFactory<Wave29cX2PhaseStartup> CreateX2PhaseFactory(
        SqliteConnection connection,
        bool guardPostTransitionMutation)
    {
        return new MuonroiSecurityWebAppFactory<Wave29cX2PhaseStartup>(
            new MuonroiSecurityTestOptions
            {
                Profile = SecurityAuditProfile.StandardAspNetCore,
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            },
            services =>
            {
                services.AddSingleton(connection);
                services.AddSingleton(new Wave29cX2PhaseBehavior(guardPostTransitionMutation));
            });
    }

    private static MuonroiSecurityWebAppFactory<Wave29cX2BoolStartup> CreateX2BoolFactory(SqliteConnection connection)
    {
        return new MuonroiSecurityWebAppFactory<Wave29cX2BoolStartup>(
            new MuonroiSecurityTestOptions
            {
                Profile = SecurityAuditProfile.StandardAspNetCore,
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            },
            services => services.AddSingleton(connection));
    }

    private static MuonroiSecurityWebAppFactory<Wave29cX4Startup> CreateX4Factory(
        SqliteConnection connection,
        bool deferPersistence)
    {
        return new MuonroiSecurityWebAppFactory<Wave29cX4Startup>(
            new MuonroiSecurityTestOptions
            {
                Profile = SecurityAuditProfile.StandardAspNetCore,
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            },
            services =>
            {
                services.AddSingleton(connection);
                services.AddSingleton(new Wave29cX4Behavior(deferPersistence));
            });
    }
}

// -----------------------------------------------------------------------------
// Shared Persona Auth Adapter & Controller Feature Provider
// -----------------------------------------------------------------------------

internal sealed class Wave29cHeaderPersonaAuthAdapter : ISecurityAuthAdapter
{
    public string SchemeName => "Wave29cBearer";

    public bool SupportsPersona(SecurityPersonaDescriptor persona)
        => persona is SecurityPersonaDescriptor.AuthorizedOwner
            or SecurityPersonaDescriptor.IntraTenantNonOwner
            or SecurityPersonaDescriptor.CrossTenantAttacker;

    public Task<SecurityAuthEnvelope> AuthenticateAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        (string userId, string tenantId) = request.Persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => ("owner-a", "tenant-a"),
            SecurityPersonaDescriptor.IntraTenantNonOwner => ("user-b", "tenant-a"),
            SecurityPersonaDescriptor.CrossTenantAttacker => ("attacker-c", "tenant-b"),
            _ => (string.Empty, string.Empty)
        };

        if (string.IsNullOrEmpty(userId))
        {
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = false
            });
        }

        return Task.FromResult(new SecurityAuthEnvelope
        {
            Persona = request.Persona,
            IsSupported = true,
            BearerToken = userId,
            TenantHeaderName = "X-Tenant-Id",
            TenantHeaderValue = tenantId,
            ClaimTenantId = tenantId
        });
    }
}

internal sealed class Wave29cSingleControllerProvider(Type controllerType)
    : Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider
{
    protected override bool IsController(System.Reflection.TypeInfo typeInfo)
        => typeInfo.AsType() == controllerType;
}

// -----------------------------------------------------------------------------
// X1 Fixture: SQLite Notes API with HTTP 200 "not allowed to" validation vs auth denial
// -----------------------------------------------------------------------------

public sealed record Wave29cX1Behavior(bool BlockAllUpdatesWithValidationPhrase);

public sealed class Wave29cX1DbContext(DbContextOptions<Wave29cX1DbContext> options) : DbContext(options)
{
    public DbSet<Wave29cX1Note> Notes => Set<Wave29cX1Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Wave29cX1Note>(e =>
        {
            e.ToTable("Notes");
            e.HasKey(x => x.Id);
        });
    }
}

public sealed class Wave29cX1Note
{
    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string OwnerId { get; set; } = string.Empty;

    public string TenantId { get; set; } = string.Empty;
}

public sealed class Wave29cX1NoteDto
{
    public Guid? Id { get; set; }

    public string Title { get; set; } = "note";

    public string? OwnerId { get; set; }
}

public sealed class Wave29cX1Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddDbContext<Wave29cX1DbContext>((sp, opts) =>
            opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
        services.AddControllers()
            .AddApplicationPart(typeof(Wave29cX1NotesController).Assembly)
            .ConfigureApplicationPartManager(m =>
            {
                m.FeatureProviders.Clear();
                m.FeatureProviders.Add(new Wave29cSingleControllerProvider(typeof(Wave29cX1NotesController)));
            });
    }

    public void Configure(IApplicationBuilder app)
    {
        using IServiceScope scope = app.ApplicationServices.CreateScope();
        scope.ServiceProvider.GetRequiredService<Wave29cX1DbContext>().Database.EnsureCreated();
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}

[ApiController]
[Route("api/v1/notes")]
public sealed class Wave29cX1NotesController(Wave29cX1DbContext db, Wave29cX1Behavior behavior) : ControllerBase
{
    private string CallerUser
    {
        get
        {
            string? auth = Request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return auth["Bearer ".Length..].Trim();
            }

            return "owner-a";
        }
    }

    private string CallerTenant => Request.Headers["X-Tenant-Id"].FirstOrDefault() ?? "tenant-a";

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] Wave29cX1NoteDto dto)
    {
        Wave29cX1Note note = new()
        {
            Id = Guid.NewGuid(),
            Title = dto.Title,
            OwnerId = CallerUser,
            TenantId = CallerTenant
        };
        db.Notes.Add(note);
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = new { id = note.Id, title = note.Title } });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id)
    {
        Wave29cX1Note? note = await db.Notes.FindAsync(id);
        if (note is null)
        {
            return NotFound();
        }

        return Ok(new { isSuccess = true, data = new { id = note.Id, title = note.Title, ownerId = note.OwnerId } });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] Wave29cX1NoteDto dto)
    {
        if (behavior.BlockAllUpdatesWithValidationPhrase)
        {
            return Ok(new
            {
                isSuccess = false,
                errorCode = "VALIDATION",
                message = "Quantity is not allowed to exceed the limit."
            });
        }

        Wave29cX1Note? note = await db.Notes.FindAsync(id);
        if (note is null)
        {
            return NotFound();
        }

        if (!string.Equals(note.OwnerId, CallerUser, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(note.TenantId, CallerTenant, StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new
            {
                isSuccess = false,
                errorCode = "FORBIDDEN",
                message = "You are not allowed to edit this resource."
            });
        }

        note.Title = dto.Title;
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = true });
    }
}

// -----------------------------------------------------------------------------
// X2 Fixture A: Renamed column Phase ("Open" -> "Ratified")
// -----------------------------------------------------------------------------

public sealed record Wave29cX2PhaseBehavior(bool GuardPostTransitionMutation);

public sealed class Wave29cX2PhaseDbContext(DbContextOptions<Wave29cX2PhaseDbContext> options) : DbContext(options)
{
    public DbSet<Wave29cX2PhaseLedger> Ledgers => Set<Wave29cX2PhaseLedger>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Wave29cX2PhaseLedger>(e =>
        {
            e.ToTable("Ledgers");
            e.HasKey(x => x.Id);
        });
    }
}

public sealed class Wave29cX2PhaseLedger
{
    public Guid Id { get; set; }

    public decimal Balance { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Phase { get; set; } = "Open";
}

public sealed class Wave29cX2PhaseDto
{
    public decimal Balance { get; set; } = 100m;

    public string Name { get; set; } = "ledger";
}

public sealed class Wave29cX2PhaseStartup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddDbContext<Wave29cX2PhaseDbContext>((sp, opts) =>
            opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
        services.AddControllers()
            .AddApplicationPart(typeof(Wave29cX2PhaseController).Assembly)
            .ConfigureApplicationPartManager(m =>
            {
                m.FeatureProviders.Clear();
                m.FeatureProviders.Add(new Wave29cSingleControllerProvider(typeof(Wave29cX2PhaseController)));
            });
    }

    public void Configure(IApplicationBuilder app)
    {
        using IServiceScope scope = app.ApplicationServices.CreateScope();
        scope.ServiceProvider.GetRequiredService<Wave29cX2PhaseDbContext>().Database.EnsureCreated();
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}

[ApiController]
[Route("api/v1/ledgers")]
public sealed class Wave29cX2PhaseController(Wave29cX2PhaseDbContext db, Wave29cX2PhaseBehavior behavior) : ControllerBase
{
    [HttpPost]
    [MPublicEndpoint("X2 Phase producer")]
    public async Task<IActionResult> Create([FromBody] Wave29cX2PhaseDto dto)
    {
        Wave29cX2PhaseLedger row = new() { Id = Guid.NewGuid(), Balance = dto.Balance, Name = dto.Name, Phase = "Open" };
        db.Ledgers.Add(row);
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = new { id = row.Id } });
    }

    [HttpPost("{id:guid}/ratify")]
    [MPublicEndpoint("X2 Phase transition")]
    public async Task<IActionResult> Ratify(Guid id)
    {
        Wave29cX2PhaseLedger? row = await db.Ledgers.FindAsync(id);
        if (row is null)
        {
            return NotFound();
        }

        row.Phase = "Ratified";
        await db.SaveChangesAsync();
        RatifiedSignals.GetOrAdd(id, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        return Ok(new { isSuccess = true, data = true });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> RatifiedSignals = new();

    [HttpPut("{id:guid}")]
    [MPublicEndpoint("X2 Phase mutator")]
    public async Task<IActionResult> Update(Guid id, [FromBody] Wave29cX2PhaseDto dto)
    {
        // Deterministic ordering so a concurrent Ratify write always commits before Update runs.
        TaskCompletionSource signal = RatifiedSignals.GetOrAdd(id, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
        Wave29cX2PhaseLedger? row = await db.Ledgers.FindAsync(id);
        if (row is null)
        {
            return NotFound();
        }

        if (behavior.GuardPostTransitionMutation && !string.Equals(row.Phase, "Open", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { isSuccess = false, message = "Ledger is already ratified." });
        }

        row.Balance = dto.Balance;
        row.Name = dto.Name;
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = true });
    }
}

// -----------------------------------------------------------------------------
// X2 Fixture B: Boolean lock column IsLocked (false -> true)
// -----------------------------------------------------------------------------

public sealed class Wave29cX2BoolDbContext(DbContextOptions<Wave29cX2BoolDbContext> options) : DbContext(options)
{
    public DbSet<Wave29cX2Vault> Vaults => Set<Wave29cX2Vault>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Wave29cX2Vault>(e =>
        {
            e.ToTable("Vaults");
            e.HasKey(x => x.Id);
        });
    }
}

public sealed class Wave29cX2Vault
{
    public Guid Id { get; set; }

    public decimal Balance { get; set; }

    public bool IsLocked { get; set; }
}

public sealed class Wave29cX2VaultDto
{
    public decimal Balance { get; set; } = 50m;
}

public sealed class Wave29cX2BoolStartup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddDbContext<Wave29cX2BoolDbContext>((sp, opts) =>
            opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
        services.AddControllers()
            .AddApplicationPart(typeof(Wave29cX2VaultsController).Assembly)
            .ConfigureApplicationPartManager(m =>
            {
                m.FeatureProviders.Clear();
                m.FeatureProviders.Add(new Wave29cSingleControllerProvider(typeof(Wave29cX2VaultsController)));
            });
    }

    public void Configure(IApplicationBuilder app)
    {
        using IServiceScope scope = app.ApplicationServices.CreateScope();
        scope.ServiceProvider.GetRequiredService<Wave29cX2BoolDbContext>().Database.EnsureCreated();
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}

[ApiController]
[Route("api/v1/vaults")]
public sealed class Wave29cX2VaultsController(Wave29cX2BoolDbContext db) : ControllerBase
{
    [HttpPost]
    [MPublicEndpoint("X2 Bool producer")]
    public async Task<IActionResult> Create([FromBody] Wave29cX2VaultDto dto)
    {
        Wave29cX2Vault row = new() { Id = Guid.NewGuid(), Balance = dto.Balance, IsLocked = false };
        db.Vaults.Add(row);
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = new { id = row.Id } });
    }

    [HttpPost("{id:guid}/seal")]
    [MPublicEndpoint("X2 Bool transition")]
    public async Task<IActionResult> Seal(Guid id)
    {
        Wave29cX2Vault? row = await db.Vaults.FindAsync(id);
        if (row is null)
        {
            return NotFound();
        }

        row.IsLocked = true;
        await db.SaveChangesAsync();
        SealedSignals.GetOrAdd(id, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        return Ok(new { isSuccess = true, data = true });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> SealedSignals = new();

    [HttpPut("{id:guid}")]
    [MPublicEndpoint("X2 Bool unguarded mutator")]
    public async Task<IActionResult> Update(Guid id, [FromBody] Wave29cX2VaultDto dto)
    {
        TaskCompletionSource signal = SealedSignals.GetOrAdd(id, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
        Wave29cX2Vault? row = await db.Vaults.FindAsync(id);
        if (row is null)
        {
            return NotFound();
        }

        row.Balance = dto.Balance;
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = true });
    }
}

// -----------------------------------------------------------------------------
// X4 Fixture: Renamed route /api/v1/bookings inserting into EF table "Orders"
// -----------------------------------------------------------------------------

public sealed record Wave29cX4Behavior(bool DeferPersistence);

public sealed class Wave29cX4DbContext(DbContextOptions<Wave29cX4DbContext> options) : DbContext(options)
{
    public DbSet<Wave29cX4Order> Orders => Set<Wave29cX4Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Wave29cX4Order>(e =>
        {
            e.ToTable("Orders");
            e.HasKey(x => x.Id);
        });
    }
}

public sealed class Wave29cX4Order
{
    public Guid Id { get; set; }

    public decimal Amount { get; set; }

    public string Notes { get; set; } = string.Empty;

    public string Status { get; set; } = "Draft";
}

public sealed class Wave29cX4BookingDto
{
    public decimal Amount { get; set; } = 250m;

    public string Notes { get; set; } = "booking";
}

public sealed class Wave29cX4Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddDbContext<Wave29cX4DbContext>((sp, opts) =>
            opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
        services.AddControllers()
            .AddApplicationPart(typeof(Wave29cX4BookingsController).Assembly)
            .ConfigureApplicationPartManager(m =>
            {
                m.FeatureProviders.Clear();
                m.FeatureProviders.Add(new Wave29cSingleControllerProvider(typeof(Wave29cX4BookingsController)));
            });
    }

    public void Configure(IApplicationBuilder app)
    {
        using IServiceScope scope = app.ApplicationServices.CreateScope();
        Wave29cX4DbContext db = scope.ServiceProvider.GetRequiredService<Wave29cX4DbContext>();
        db.Database.EnsureCreated();
        if (!db.Orders.Any())
        {
            db.Orders.Add(new Wave29cX4Order
            {
                Id = Guid.Parse("99999999-29c4-49c4-89c4-29c400000001"),
                Amount = 10m,
                Notes = "pre-existing",
                Status = "Draft"
            });
            db.SaveChanges();
        }

        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}

[ApiController]
[Route("api/v1/bookings")]
public sealed class Wave29cX4BookingsController(Wave29cX4DbContext db, Wave29cX4Behavior behavior) : ControllerBase
{
    [HttpPost]
    [MPublicEndpoint("X4 renamed route producer returning data:true")]
    public async Task<IActionResult> Create([FromBody] Wave29cX4BookingDto dto)
    {
        if (behavior.DeferPersistence)
        {
            // Intentionally does NOT execute any DB INSERT (W2 guard).
            return Ok(new { isSuccess = true, data = true });
        }

        Wave29cX4Order order = new()
        {
            Id = Guid.NewGuid(),
            Amount = dto.Amount,
            Notes = dto.Notes,
            Status = "Draft"
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = true });
    }

    [HttpPost("{id:guid}/approve")]
    [MPublicEndpoint("X4 renamed route transition")]
    public async Task<IActionResult> Approve(Guid id)
    {
        Wave29cX4Order? order = await db.Orders.FindAsync(id);
        if (order is null)
        {
            return NotFound();
        }

        order.Status = "Approved";
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = true });
    }

    [HttpPut("{id:guid}")]
    [MPublicEndpoint("X4 renamed route vulnerable mutator")]
    public async Task<IActionResult> Update(Guid id, [FromBody] Wave29cX4BookingDto dto)
    {
        Wave29cX4Order? order = await db.Orders.FindAsync(id);
        if (order is null)
        {
            return NotFound();
        }

        order.Amount = dto.Amount;
        order.Notes = dto.Notes;
        await db.SaveChangesAsync();
        return Ok(new { isSuccess = true, data = true });
    }
}
