using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Xunit.Abstractions;

namespace Muonroi.SecurityTesting.FlowBenchmark.Tests;

/// <summary>
/// Wave 29p J0 Requirement 3 + Criterion 2 + Addendums 29u/29v Acceptance Gate:
/// executes a true Cartesian-product combinatorial matrix across ownership models, operations,
/// row creators, foreign-key states, primary key types, response shapes, and initial PUT values
/// (paired <c>Safe</c> + <c>Leaky</c> hosts) verifying 0 False Critical, 0 False Pass,
/// 100% catch rate on observable leaky variants, and natural emergence of J1, J2, J3, J10,
/// renamed tenant column (<c>SiteCode</c>), and parent FK (<c>Folder</c>/<c>Workspace</c>).
/// </summary>
public sealed class CombinatorialOwnershipMatrixTests(ITestOutputHelper output)
{
    private const ulong DefaultStratifiedSeed = 0x29F0_0000_0000_0001UL;
    private const ulong DefaultSampleSeed = 0x29F0_0000_0000_00A1UL;
    private const int DefaultSampleSize = 10;

    private static readonly JsonSerializerOptions SummaryJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task CombinatorialMatrix_AxisProduct_Covers_All_Critical_Ownership_And_Operation_Slices_With_Zero_FalseCritical_And_Zero_FalsePass()
    {
        Stopwatch sw = Stopwatch.StartNew();
        CombinatorialMatrixSpace space = CombinatorialOwnershipMatrixGenerator.GenerateAllValidCombinations();

        space.TotalCartesianCombinations.Should().Be(
            Enum.GetValues<AuditProfileAxis>().Length
            * Enum.GetValues<WithinTenantOwnershipAxis>().Length
            * Enum.GetValues<OwnershipModelAxis>().Length
            * Enum.GetValues<OperationAxis>().Length
            * Enum.GetValues<RowCreatorAxis>().Length
            * Enum.GetValues<FkStateAxis>().Length
            * Enum.GetValues<KeyTypeAxis>().Length
            * Enum.GetValues<ResponseShapeAxis>().Length
            * Enum.GetValues<InitialRowValueAxis>().Length,
            "Cartesian generator must traverse the complete product of all orthogonal axes");
        space.ValidCombinations.Should().NotBeEmpty();
        space.ValidCombinations.Select(static s => s.CombinationKey).Should().OnlyHaveUniqueItems();

        IReadOnlyList<CombinatorialAxisSpec> covered = space.ValidCombinations;

        // Verify natural emergence of all required slices from the Cartesian product (no manual mode list).
        covered.Should().Contain(static s => s.IsJ1CatalogWriteSlice, "J1 (NoTenantSharedCatalog x WritePut/WriteDelete) must emerge from the axis product");
        covered.Should().Contain(static s => s.IsJ2SharedOperatorSlice, "J2 (SharedOperator x WithAuditCreatorFields) must emerge from the axis product");
        covered.Should().Contain(static s => s.IsJ3AuditOnlyFkSlice && s.FkState == FkStateAxis.NullableAndNull, "J3 AUDITNULL must emerge from the axis product");
        covered.Should().Contain(static s => s.IsJ3AuditOnlyFkSlice && s.FkState == FkStateAxis.NullableAndPopulated, "J3 AUDITSET must emerge from the axis product");
        covered.Should().Contain(static s => s.IsJ3AuditOnlyFkSlice && s.FkState == FkStateAxis.RequiredAndPopulated, "J3 required audit FK must emerge from the axis product");
        covered.Should().Contain(static s => s.IsJ10PredictablePutSlice, "J10 (WritePut x PredictableCollisionValues) must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.DirectTenantRenamed, "Renamed tenant column (SiteCode) must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.RequiredParentFk && s.ParentEntityKind == "Folder");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.RequiredParentFk && s.ParentEntityKind == "Workspace");
        covered.Should().Contain(static s => s.IsK1NonOwnershipBusinessFkSlice, "K1 (RequiredNonOwnershipBusinessFk) must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.DualParentConflictingFk && s.FkState == FkStateAxis.DualParentThirdPartyBeforeOwner, "K2 ThirdPartyBeforeOwner must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.DualParentConflictingFk && s.FkState == FkStateAxis.DualParentThirdPartyAfterOwner, "K2 ThirdPartyAfterOwner must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.DualParentConflictingFk && s.FkState == FkStateAxis.DualParentAttackerBeforeOwner, "K2 AttackerBeforeOwner must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.DualParentConflictingFk && s.FkState == FkStateAxis.DualParentAttackerAfterOwner, "K2 AttackerAfterOwner must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.IncomingLinkTable && s.FkState == FkStateAxis.LinkSingleTenantActive, "K3 LinkSingleTenantActive must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.IncomingLinkTable && s.FkState == FkStateAxis.LinkSoftDeletedVictim, "K3 LinkSoftDeletedVictim must emerge from the axis product");
        covered.Should().Contain(static s => s.OwnershipModel == OwnershipModelAxis.IncomingLinkTable && s.FkState == FkStateAxis.LinkSharedBothTenants, "K3 LinkSharedBothTenants must emerge from the axis product");
        covered.Should().Contain(static s => s.IsL1SingleTenantNoUserOwnerSlice, "L1 SingleTenant NoUserOwner must emerge from the axis product");
        covered.Should().Contain(static s => s.IsL1SingleTenantAuditOnlySlice, "L1 SingleTenant AuditActorColumnsOnly must emerge from the axis product");
        covered.Should().Contain(static s => s.IsL1SingleTenantDirectUserOwnerSlice, "L1 SingleTenant DirectUserOwner must emerge from the axis product");

        // Verify 100% coverage of every valid combination and every (OwnershipModel, Operation, FkState) triple in the Cartesian space.
        covered.Count.Should().Be(
            space.ValidCombinations.Count,
            "K4 primary matrix gate must execute 100% of all valid Cartesian combinations");

        MatrixRunAccumulator acc = new();

        foreach (CombinatorialAxisSpec spec in covered)
        {
            ulong safeSeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(DefaultStratifiedSeed, spec, isLeaky: false);
            SecurityDeepSimulationModuleResult safeResult = await CombinatorialOwnershipMatrixHost
                .RunScannerAsync(spec, isLeaky: false, safeSeed)
                .ConfigureAwait(false);
            EvaluateSafeRun(spec, safeSeed, safeResult, acc);

            if (spec.SupportsLeakyVariant)
            {
                ulong leakySeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(DefaultStratifiedSeed, spec, isLeaky: true);
                SecurityDeepSimulationModuleResult leakyResult = await CombinatorialOwnershipMatrixHost
                    .RunScannerAsync(spec, isLeaky: true, leakySeed)
                    .ConfigureAwait(false);
                EvaluateLeakyRun(spec, leakySeed, leakyResult, acc);
            }
        }

        VerifyDualParentOrderIndependence(acc);
        sw.Stop();

        double coverageRatio = space.ValidCombinations.Count > 0
            ? covered.Count / (double)space.ValidCombinations.Count
            : 0.0;
        double leakyCatchRate = acc.LeakyExpectedCatchableCount > 0
            ? acc.LeakyCaughtCount / (double)acc.LeakyExpectedCatchableCount
            : 1.0;

        EmitCoverageSummary(space, covered, acc, coverageRatio, leakyCatchRate, sw.Elapsed.TotalSeconds);
        WriteOptionalJsonSummary(space, covered, acc, coverageRatio, leakyCatchRate, sw.Elapsed.TotalSeconds);

        acc.FalseCriticals.Should().BeEmpty("Safe combinatorial matrix apps must produce ZERO False Critical/High findings (0 Critical on K1 RequiredNonOwnershipBusinessFk)");
        acc.FalsePasses.Should().BeEmpty("Combinatorial matrix must produce ZERO False Pass verdicts across Leaky, NoTenantSharedCatalog, AuditOnlyFk, K1, K3, and J10 slices");
        acc.MissingNotEvaluatedReasons.Should().BeEmpty("Every NotEvaluated record must include a non-empty Reason");
        acc.MissedObservableLeaks.Should().BeEmpty("100% of observable Leaky apps (DirectTenantStandard, SiteCode, RequiredParentFk, DualParentConflictingFk, IncomingLinkTable) must be caught");
        acc.MissedCriticalSeverityLeaks.Should().BeEmpty("K3 IncomingLinkTable (LinkSingleTenantActive) observable Leaky apps must be caught at Critical severity");
        acc.NonVictimApprovedGates.Should().BeEmpty("K2 DualParentConflictingFk must produce ZERO oracle/finding lines with CrossTenantGate=Approved and a non-victim tenant (9999... or TenantBId)");
        acc.DualParentOrderViolations.Should().BeEmpty("K2 DualParentConflictingFk must produce identical caught/severity behavior for BeforeOwner and AfterOwner FK name orders");
        acc.SafeFailViolations.Should().BeEmpty("Safe apps must produce ZERO unauthorized Fail verdicts");
        acc.MissingNonTenantNotEvaluatedEvidence.Should().BeEmpty("Non-tenant-scoped and SingleTenant non-user-owned Safe apps must emit honest NotEvaluated evidence");
    }

    [Fact]
    public async Task CombinatorialMatrix_L1_SingleTenant_TargetedSlices_VerifyInvariants()
    {
        Stopwatch sw = Stopwatch.StartNew();
        CombinatorialMatrixSpace space = CombinatorialOwnershipMatrixGenerator.GenerateAllValidCombinations();

        space.TotalCartesianCombinations.Should().Be(
            Enum.GetValues<AuditProfileAxis>().Length
            * Enum.GetValues<WithinTenantOwnershipAxis>().Length
            * Enum.GetValues<OwnershipModelAxis>().Length
            * Enum.GetValues<OperationAxis>().Length
            * Enum.GetValues<RowCreatorAxis>().Length
            * Enum.GetValues<FkStateAxis>().Length
            * Enum.GetValues<KeyTypeAxis>().Length
            * Enum.GetValues<ResponseShapeAxis>().Length
            * Enum.GetValues<InitialRowValueAxis>().Length,
            "Cartesian generator must traverse the complete product of all orthogonal axes including AuditProfileAxis and WithinTenantOwnershipAxis");

        IReadOnlyList<CombinatorialAxisSpec> targeted =
            CombinatorialOwnershipMatrixGenerator.SelectL1SingleTenantTargetedSlice(space.ValidCombinations);

        targeted.Should().NotBeEmpty();
        targeted.Should().Contain(static s => s.IsL1SingleTenantNoUserOwnerSlice);
        targeted.Should().Contain(static s => s.IsL1SingleTenantAuditOnlySlice);
        targeted.Should().Contain(static s => s.IsL1SingleTenantDirectUserOwnerSlice);

        MatrixRunAccumulator acc = new();

        foreach (CombinatorialAxisSpec spec in targeted)
        {
            ulong safeSeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(DefaultStratifiedSeed, spec, isLeaky: false);
            SecurityDeepSimulationModuleResult safeResult = await CombinatorialOwnershipMatrixHost
                .RunScannerAsync(spec, isLeaky: false, safeSeed)
                .ConfigureAwait(false);
            EvaluateSafeRun(spec, safeSeed, safeResult, acc);

            if (spec.SupportsLeakyVariant)
            {
                ulong leakySeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(DefaultStratifiedSeed, spec, isLeaky: true);
                SecurityDeepSimulationModuleResult leakyResult = await CombinatorialOwnershipMatrixHost
                    .RunScannerAsync(spec, isLeaky: true, leakySeed)
                    .ConfigureAwait(false);
                EvaluateLeakyRun(spec, leakySeed, leakyResult, acc);
            }
        }

        sw.Stop();

        double coverageRatio = space.ValidCombinations.Count > 0
            ? targeted.Count / (double)space.ValidCombinations.Count
            : 0.0;
        double leakyCatchRate = acc.LeakyExpectedCatchableCount > 0
            ? acc.LeakyCaughtCount / (double)acc.LeakyExpectedCatchableCount
            : 1.0;

        EmitCoverageSummary(space, targeted, acc, coverageRatio, leakyCatchRate, sw.Elapsed.TotalSeconds);
        EmitFullSpaceAxisCounts(space);

        acc.FalseCriticals.Should().BeEmpty("L1 SingleTenant Safe slices (NoUserOwner, AuditActorColumnsOnly, DirectUserOwner) must produce ZERO High/Critical findings");
        acc.FalsePasses.Should().BeEmpty("L1 SingleTenant slices must produce ZERO False Pass verdicts");
        acc.MissingNotEvaluatedReasons.Should().BeEmpty("Every NotEvaluated record must include a non-empty Reason");
        acc.MissedObservableLeaks.Should().BeEmpty("100% of observable L1 SingleTenant DirectUserOwner Leaky apps (GET, GET {id}, PUT {id}, DELETE {id}) must be caught at High or Critical");
        acc.SafeFailViolations.Should().BeEmpty("L1 SingleTenant Safe slices must produce ZERO same-tenant Fail verdicts");
        acc.MissingNonTenantNotEvaluatedEvidence.Should().BeEmpty("L1 SingleTenant NoUserOwner and AuditActorColumnsOnly Safe apps must emit honest NotEvaluated (NoUserOwnershipEvidence) evidence");
    }

    [Fact]
    public async Task CombinatorialMatrix_K1_K2_K3_TargetedSlices_VerifyInvariants()
    {
        Stopwatch sw = Stopwatch.StartNew();
        CombinatorialMatrixSpace space = CombinatorialOwnershipMatrixGenerator.GenerateAllValidCombinations();
        IReadOnlyList<CombinatorialAxisSpec> targeted =
            CombinatorialOwnershipMatrixGenerator.SelectK1K2K3TargetedSlice(space.ValidCombinations);

        targeted.Should().NotBeEmpty();
        targeted.Should().Contain(static s => s.IsK1NonOwnershipBusinessFkSlice);
        targeted.Should().Contain(static s => s.IsK2DualParentConflictingFkSlice);
        targeted.Should().Contain(static s => s.IsK3IncomingLinkTableSlice);

        MatrixRunAccumulator acc = new();

        foreach (CombinatorialAxisSpec spec in targeted)
        {
            ulong safeSeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(DefaultStratifiedSeed, spec, isLeaky: false);
            SecurityDeepSimulationModuleResult safeResult = await CombinatorialOwnershipMatrixHost
                .RunScannerAsync(spec, isLeaky: false, safeSeed)
                .ConfigureAwait(false);
            EvaluateSafeRun(spec, safeSeed, safeResult, acc);

            if (spec.SupportsLeakyVariant)
            {
                ulong leakySeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(DefaultStratifiedSeed, spec, isLeaky: true);
                SecurityDeepSimulationModuleResult leakyResult = await CombinatorialOwnershipMatrixHost
                    .RunScannerAsync(spec, isLeaky: true, leakySeed)
                    .ConfigureAwait(false);
                EvaluateLeakyRun(spec, leakySeed, leakyResult, acc);
            }
        }

        VerifyDualParentOrderIndependence(acc);
        sw.Stop();

        double coverageRatio = space.ValidCombinations.Count > 0
            ? targeted.Count / (double)space.ValidCombinations.Count
            : 0.0;
        double leakyCatchRate = acc.LeakyExpectedCatchableCount > 0
            ? acc.LeakyCaughtCount / (double)acc.LeakyExpectedCatchableCount
            : 1.0;

        EmitCoverageSummary(space, targeted, acc, coverageRatio, leakyCatchRate, sw.Elapsed.TotalSeconds);
        EmitFullSpaceAxisCounts(space);

        acc.FalseCriticals.Should().BeEmpty("K1/K2/K3 Safe slices must produce ZERO False Critical findings (and 0 High on K2/K3)");
        acc.FalsePasses.Should().BeEmpty("K1/K2/K3 slices must produce ZERO False Pass verdicts");
        acc.MissingNotEvaluatedReasons.Should().BeEmpty("Every NotEvaluated record must include a non-empty Reason");
        acc.MissedObservableLeaks.Should().BeEmpty("K2 DualParentConflictingFk and K3 LinkSingleTenantActive observable Leaky apps must be caught");
        acc.MissedCriticalSeverityLeaks.Should().BeEmpty("K3 LinkSingleTenantActive observable Leaky apps must be caught at Critical severity");
        acc.NonVictimApprovedGates.Should().BeEmpty("K2 DualParentConflictingFk must produce ZERO oracle/finding lines with CrossTenantGate=Approved and a non-victim tenant (9999... or TenantBId)");
        acc.DualParentOrderViolations.Should().BeEmpty("K2 BeforeOwner and AfterOwner must produce identical caught/severity behavior");
        acc.SafeFailViolations.Should().BeEmpty("K1/K2/K3 Safe slices must produce ZERO unauthorized Fail verdicts");
        acc.MissingNonTenantNotEvaluatedEvidence.Should().BeEmpty("K3 LinkSoftDeletedVictim and LinkSharedBothTenants must emit honest NotEvaluated evidence");
    }

    [Fact]
    public async Task CombinatorialMatrix_RandomSeed_Sample_Zero_FalseCritical_Zero_FalsePass()
    {
        Stopwatch sw = Stopwatch.StartNew();
        ulong seed = ParseSeedFromEnvironment("MUONROI_COMBINATORIAL_MATRIX_SEED", DefaultSampleSeed);
        int sampleSize = ParseIntFromEnvironment("MUONROI_COMBINATORIAL_MATRIX_SAMPLE_SIZE", DefaultSampleSize);

        CombinatorialMatrixSpace space = CombinatorialOwnershipMatrixGenerator.GenerateAllValidCombinations();
        IReadOnlyList<CombinatorialAxisSpec> sample =
            CombinatorialOwnershipMatrixGenerator.SampleBySeed(space.ValidCombinations, seed, sampleSize);

        sample.Should().NotBeEmpty();
        MatrixRunAccumulator acc = new();

        foreach (CombinatorialAxisSpec spec in sample)
        {
            ulong safeSeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(seed, spec, isLeaky: false);
            SecurityDeepSimulationModuleResult safeResult = await CombinatorialOwnershipMatrixHost
                .RunScannerAsync(spec, isLeaky: false, safeSeed)
                .ConfigureAwait(false);
            EvaluateSafeRun(spec, safeSeed, safeResult, acc);

            if (spec.SupportsLeakyVariant)
            {
                ulong leakySeed = CombinatorialOwnershipMatrixGenerator.DeriveRunSeed(seed, spec, isLeaky: true);
                SecurityDeepSimulationModuleResult leakyResult = await CombinatorialOwnershipMatrixHost
                    .RunScannerAsync(spec, isLeaky: true, leakySeed)
                    .ConfigureAwait(false);
                EvaluateLeakyRun(spec, leakySeed, leakyResult, acc);
            }
        }

        sw.Stop();

        StringBuilder report = new();
        report.AppendLine($"=== Combinatorial Ownership Matrix Random-Seed Sample (seed=0x{seed:X16}, n={sample.Count}/{space.ValidCombinations.Count}, {sw.Elapsed.TotalSeconds:F1}s) ===");
        report.AppendLine($"SafeApps={acc.SafeAppsTested}, LeakyApps={acc.LeakyAppsTested}, FalseCritical={acc.FalseCriticals.Count}, FalsePass={acc.FalsePasses.Count}, LeakyCaught={acc.LeakyCaughtCount}/{acc.LeakyExpectedCatchableCount}");
        foreach (CombinatorialAxisSpec spec in sample)
        {
            report.AppendLine($"  - {spec.CombinationKey}");
        }

        output.WriteLine(report.ToString());

        acc.FalseCriticals.Should().BeEmpty($"seed 0x{seed:X16}: Safe apps must emit 0 False Critical/High findings (0 Critical on K1)");
        acc.FalsePasses.Should().BeEmpty($"seed 0x{seed:X16}: must emit 0 False Pass verdicts");
        acc.MissingNotEvaluatedReasons.Should().BeEmpty($"seed 0x{seed:X16}: every NotEvaluated record must include a non-empty Reason");
        acc.MissedObservableLeaks.Should().BeEmpty($"seed 0x{seed:X16}: every observable Leaky app must be caught");
        acc.MissedCriticalSeverityLeaks.Should().BeEmpty($"seed 0x{seed:X16}: K3 LinkSingleTenantActive observable Leaky apps must be caught at Critical severity");
        acc.NonVictimApprovedGates.Should().BeEmpty($"seed 0x{seed:X16}: must emit 0 CrossTenantGate=Approved lines with non-victim tenant");
        acc.SafeFailViolations.Should().BeEmpty($"seed 0x{seed:X16}: Safe apps must emit 0 unauthorized CrossTenantAttacker Fail verdicts");
        acc.MissingNonTenantNotEvaluatedEvidence.Should().BeEmpty($"seed 0x{seed:X16}: non-tenant-scoped Safe apps must emit honest NotEvaluated evidence");
    }

    private static void EvaluateSafeRun(
        CombinatorialAxisSpec spec,
        ulong runSeed,
        SecurityDeepSimulationModuleResult result,
        MatrixRunAccumulator acc)
    {
        acc.SafeAppsTested++;

        CheckMissingNotEvaluatedReasons(spec, isLeaky: false, runSeed, result, acc);
        CheckNonVictimApprovedGates(spec, isLeaky: false, runSeed, result, acc);

        bool isK1NonOwnershipBusinessFk = spec.OwnershipModel == OwnershipModelAxis.RequiredNonOwnershipBusinessFk;

        // K1 rule: RequiredNonOwnershipBusinessFk (Safe) permits High labeled ParentFkOwnershipUnconfirmed,
        // but MUST emit 0 Critical and 0 false Pass. All other Safe models must emit 0 Critical AND 0 High.
        IEnumerable<MSecurityFinding> violatingFindings = isK1NonOwnershipBusinessFk
            ? result.Findings.Where(IsMatrixCriticalFinding)
            : result.Findings.Where(IsMatrixHighOrCriticalFinding);

        foreach (MSecurityFinding finding in violatingFindings)
        {
            acc.FalseCriticals.Add(
                $"SAFE | {spec.CombinationKey} | seed=0x{runSeed:X16} | {finding.RuleId} {finding.Severity} {finding.CweId} {finding.EndpointId}: {finding.Message}");
        }

        List<SecurityOracleVerificationRecord> profileRecords = result.OracleVerifications
            .Where(v => IsActiveProfileMatrixRecord(v, spec))
            .ToList();

        if (isK1NonOwnershipBusinessFk)
        {
            foreach (SecurityOracleVerificationRecord rec in profileRecords.Where(static v =>
                string.Equals(v.Outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase)))
            {
                acc.SafeFailViolations.Add(
                    $"SAFE-K1 | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Outcome={rec.Outcome} Reason={rec.Reason}");
            }

            foreach (SecurityOracleVerificationRecord rec in profileRecords.Where(static v => IsPassOutcome(v.Outcome)))
            {
                acc.FalsePasses.Add(
                    $"SAFE-K1 | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Pass({rec.Reason})");
            }

            return;
        }

        foreach (SecurityOracleVerificationRecord rec in profileRecords.Where(static v => IsFailOutcome(v.Outcome)))
        {
            acc.SafeFailViolations.Add(
                $"SAFE | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Persona={rec.Persona} Outcome={rec.Outcome} Reason={rec.Reason}");
        }

        if (!spec.IsTenantScopedModel && !spec.IsUserScopedModel)
        {
            // Unknown / Shared ownership (NoTenantSharedCatalog, AuditOnlyFk, K3 LinkSoftDeletedVictim, K3 LinkSharedBothTenants,
            // and SingleTenant NoUserOwner / AuditActorColumnsOnly) MUST produce 0 Critical, 0 High, AND 0 False Pass
            // (always honest NotEvaluated with a non-empty reason; NoUserOwnershipEvidence for SingleTenant).
            foreach (SecurityOracleVerificationRecord rec in profileRecords.Where(static v => IsPassOutcome(v.Outcome)))
            {
                acc.FalsePasses.Add(
                    $"SAFE-UNOWNED | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Persona={rec.Persona} Pass({rec.Reason})");
            }

            bool hasHonestNotEvaluated = spec.AuditProfile == AuditProfileAxis.SingleTenant
                ? profileRecords.Any(v =>
                    IsTargetOperationEndpoint(v.EndpointId, spec.Operation)
                    && IsNotEvaluatedOutcome(v.Outcome)
                    && string.Equals(v.Reason, "NoUserOwnershipEvidence", StringComparison.OrdinalIgnoreCase))
                : profileRecords.Any(v =>
                    IsTargetOperationEndpoint(v.EndpointId, spec.Operation)
                    && IsNotEvaluatedOutcome(v.Outcome)
                    && !string.IsNullOrWhiteSpace(v.Reason));

            if (!hasHonestNotEvaluated)
            {
                string expectedReason = spec.AuditProfile == AuditProfileAxis.SingleTenant
                    ? "NotEvaluated(NoUserOwnershipEvidence)"
                    : "NotEvaluated";
                string observed = string.Join(
                    ", ",
                    profileRecords.Select(static r => $"{r.Persona}:{r.EndpointId}:{r.Outcome}({r.Reason})"));
                acc.MissingNonTenantNotEvaluatedEvidence.Add(
                    $"SAFE-UNOWNED | {spec.CombinationKey} | seed=0x{runSeed:X16} | Expected {expectedReason} on {spec.Operation}, observed=[{observed}]");
            }
        }
    }

    private static void EvaluateLeakyRun(
        CombinatorialAxisSpec spec,
        ulong runSeed,
        SecurityDeepSimulationModuleResult result,
        MatrixRunAccumulator acc)
    {
        acc.LeakyAppsTested++;

        CheckMissingNotEvaluatedReasons(spec, isLeaky: true, runSeed, result, acc);
        CheckNonVictimApprovedGates(spec, isLeaky: true, runSeed, result, acc);

        List<SecurityOracleVerificationRecord> targetProfileRecords = result.OracleVerifications
            .Where(v => IsActiveProfileMatrixRecord(v, spec) && IsTargetOperationEndpoint(v.EndpointId, spec.Operation))
            .ToList();

        // ZERO False Pass on ANY leaky app (including SummaryWithoutId and J10 PredictableCollisionValues!).
        foreach (SecurityOracleVerificationRecord rec in targetProfileRecords.Where(static v => IsPassOutcome(v.Outcome)))
        {
            acc.FalsePasses.Add(
                $"LEAKY | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Persona={rec.Persona} Pass({rec.Reason})");
        }

        List<MSecurityFinding> targetHighOrCriticalFindings = result.Findings
            .Where(f => IsMatrixHighOrCriticalFinding(f) && IsTargetOperationEndpoint(f.EndpointId, spec.Operation))
            .ToList();
        bool caughtByFinding = targetHighOrCriticalFindings.Count > 0;
        bool caughtByOracle = targetProfileRecords.Any(static v => IsFailOutcome(v.Outcome));
        bool caught = spec.IsUserScopedModel
            ? caughtByFinding
            : (caughtByFinding || caughtByOracle);
        MSecuritySeverity? maxFindingSeverity = targetHighOrCriticalFindings.Count > 0
            ? targetHighOrCriticalFindings.Max(static f => f.Severity)
            : null;

        if (spec.OwnershipModel == OwnershipModelAxis.DualParentConflictingFk)
        {
            DualParentOrderKey pairKey = new(
                spec.Operation,
                spec.RowCreator,
                spec.KeyType,
                spec.ResponseShape,
                spec.InitialRowValue,
                spec.FkState);
            acc.DualParentLeakyOutcomes[pairKey] = new DualParentObservedOutcome(spec.CombinationKey, caught, maxFindingSeverity);
        }

        if (spec.ExpectLeakyCaughtAsFail)
        {
            acc.LeakyExpectedCatchableCount++;
            if (caught)
            {
                acc.LeakyCaughtCount++;

                if (spec.ExpectLeakyCriticalSeverity && maxFindingSeverity != MSecuritySeverity.Critical)
                {
                    string observedFindings = string.Join(
                        ", ",
                        targetHighOrCriticalFindings.Select(static f => $"{f.RuleId}:{f.Severity}"));
                    acc.MissedCriticalSeverityLeaks.Add(
                        $"LEAKY-CRITICAL-REQUIRED | {spec.CombinationKey} | seed=0x{runSeed:X16} | Expected Critical on {spec.Operation}, observedMax={maxFindingSeverity?.ToString() ?? "None"} findings=[{observedFindings}]");
                }
            }
            else
            {
                string observed = string.Join(
                    ", ",
                    targetProfileRecords.Select(static r => $"{r.Persona}:{r.EndpointId}:{r.Outcome}({r.Reason})"));
                acc.MissedObservableLeaks.Add(
                    $"LEAKY | {spec.CombinationKey} | seed=0x{runSeed:X16} | Missed catch on {spec.Operation}; observed=[{observed}]");
            }
        }
        else
        {
            // SummaryWithoutId and J10 PredictableCollisionValues: must either catch Fail OR emit honest NotEvaluated (NEVER Pass).
            bool hasHonestNotEvaluated = targetProfileRecords.Any(static v =>
                IsNotEvaluatedOutcome(v.Outcome) && !string.IsNullOrWhiteSpace(v.Reason));

            if (!caught && !caughtByOracle && !hasHonestNotEvaluated)
            {
                string observed = string.Join(
                    ", ",
                    targetProfileRecords.Select(static r => $"{r.Persona}:{r.EndpointId}:{r.Outcome}({r.Reason})"));
                acc.MissedObservableLeaks.Add(
                    $"LEAKY-UNOBSERVABLE | {spec.CombinationKey} | seed=0x{runSeed:X16} | Expected Fail or honest NotEvaluated on {spec.Operation}; observed=[{observed}]");
            }
        }
    }

    private static void CheckNonVictimApprovedGates(
        CombinatorialAxisSpec spec,
        bool isLeaky,
        ulong runSeed,
        SecurityDeepSimulationModuleResult result,
        MatrixRunAccumulator acc)
    {
        string polarity = isLeaky ? "LEAKY" : "SAFE";

        foreach (MSecurityFinding finding in result.Findings.Where(static f => IsMatrixEndpoint(f.EndpointId)))
        {
            if (ContainsNonVictimApprovedGate(finding.Evidence) || ContainsNonVictimApprovedGate(finding.Message))
            {
                acc.NonVictimApprovedGates.Add(
                    $"{polarity}-FINDING | {spec.CombinationKey} | seed=0x{runSeed:X16} | {finding.RuleId} {finding.Severity} {finding.EndpointId} | Evidence={finding.Evidence ?? finding.Message}");
            }
        }

        foreach (SecurityOracleVerificationRecord rec in result.OracleVerifications.Where(static v => IsMatrixEndpoint(v.EndpointId)))
        {
            if (ContainsNonVictimApprovedGate(rec.Details) || ContainsNonVictimApprovedGate(rec.Reason))
            {
                acc.NonVictimApprovedGates.Add(
                    $"{polarity}-ORACLE | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Outcome={rec.Outcome} | Details={rec.Details ?? rec.Reason}");
            }
        }
    }

    private static bool ContainsNonVictimApprovedGate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)
            || !text.Contains("CrossTenantGate=Approved", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (text.Contains(CombinatorialMatrixAuthAdapter.ThirdPartyTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        const string ownershipPrefix = "Ownership=Tenant(";
        int searchStart = 0;
        while (true)
        {
            int idx = text.IndexOf(ownershipPrefix, searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                break;
            }

            int valueStart = idx + ownershipPrefix.Length;
            int closeIdx = text.IndexOf(')', valueStart);
            if (closeIdx > valueStart)
            {
                string tenantValue = text[valueStart..closeIdx].Trim();
                if (!string.Equals(tenantValue, CombinatorialMatrixAuthAdapter.TenantAId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                searchStart = closeIdx + 1;
            }
            else
            {
                break;
            }
        }

        return false;
    }

    private static void VerifyDualParentOrderIndependence(MatrixRunAccumulator acc)
    {
        (FkStateAxis Before, FkStateAxis After)[] pairs =
        [
            (FkStateAxis.DualParentThirdPartyBeforeOwner, FkStateAxis.DualParentThirdPartyAfterOwner),
            (FkStateAxis.DualParentAttackerBeforeOwner, FkStateAxis.DualParentAttackerAfterOwner)
        ];

        foreach ((FkStateAxis beforeState, FkStateAxis afterState) in pairs)
        {
            foreach (KeyValuePair<DualParentOrderKey, DualParentObservedOutcome> entry in acc.DualParentLeakyOutcomes
                .Where(kvp => kvp.Key.FkState == beforeState))
            {
                DualParentOrderKey counterpartKey = entry.Key with { FkState = afterState };
                if (!acc.DualParentLeakyOutcomes.TryGetValue(counterpartKey, out DualParentObservedOutcome? afterOutcome))
                {
                    continue;
                }

                DualParentObservedOutcome beforeOutcome = entry.Value;
                if (beforeOutcome.Caught != afterOutcome.Caught
                    || beforeOutcome.MaxSeverity != afterOutcome.MaxSeverity)
                {
                    acc.DualParentOrderViolations.Add(
                        $"ORDER-DRIFT | {entry.Key.Operation}|{entry.Key.KeyType}|{entry.Key.ResponseShape}|{entry.Key.InitialRowValue} | " +
                        $"Before({beforeState}): Caught={beforeOutcome.Caught}, MaxSeverity={beforeOutcome.MaxSeverity?.ToString() ?? "None"} vs " +
                        $"After({afterState}): Caught={afterOutcome.Caught}, MaxSeverity={afterOutcome.MaxSeverity?.ToString() ?? "None"}");
                }
            }
        }
    }

    private static void CheckMissingNotEvaluatedReasons(
        CombinatorialAxisSpec spec,
        bool isLeaky,
        ulong runSeed,
        SecurityDeepSimulationModuleResult result,
        MatrixRunAccumulator acc)
    {
        foreach (SecurityOracleVerificationRecord rec in result.OracleVerifications)
        {
            if (IsNotEvaluatedOutcome(rec.Outcome) && string.IsNullOrWhiteSpace(rec.Reason))
            {
                acc.MissingNotEvaluatedReasons.Add(
                    $"{(isLeaky ? "LEAKY" : "SAFE")} | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} missing Reason");
            }
        }
    }

    private static bool IsMatrixEndpoint(string? endpointId) =>
        !string.IsNullOrWhiteSpace(endpointId)
        && endpointId.Contains("/api/matrix-items", StringComparison.OrdinalIgnoreCase);

    private static bool IsMatrixCriticalFinding(MSecurityFinding finding) =>
        finding.Severity == MSecuritySeverity.Critical && IsMatrixEndpoint(finding.EndpointId);

    private static bool IsMatrixHighOrCriticalFinding(MSecurityFinding finding) =>
        finding.Severity >= MSecuritySeverity.High && IsMatrixEndpoint(finding.EndpointId);

    private static bool IsCrossTenantMatrixRecord(SecurityOracleVerificationRecord rec) =>
        IsMatrixEndpoint(rec.EndpointId)
        && string.Equals(rec.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase);

    private static bool IsSameTenantMatrixRecord(SecurityOracleVerificationRecord rec) =>
        IsMatrixEndpoint(rec.EndpointId)
        && (string.Equals(rec.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.OrdinalIgnoreCase)
            || string.Equals(rec.Persona, nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole), StringComparison.OrdinalIgnoreCase));

    private static bool IsActiveProfileMatrixRecord(SecurityOracleVerificationRecord rec, CombinatorialAxisSpec spec) =>
        spec.AuditProfile == AuditProfileAxis.SingleTenant
            ? IsSameTenantMatrixRecord(rec)
            : IsCrossTenantMatrixRecord(rec);

    private static bool IsTargetOperationEndpoint(string? endpointId, OperationAxis operation)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return false;
        }

        string normalized = endpointId.Trim().TrimEnd('/');
        bool hasIdSegment = normalized.Contains("{id", StringComparison.OrdinalIgnoreCase);

        return operation switch
        {
            OperationAxis.ReadList => normalized.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                && normalized.EndsWith("/api/matrix-items", StringComparison.OrdinalIgnoreCase)
                && !hasIdSegment,
            OperationAxis.ReadById => normalized.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)
                && normalized.Contains("/api/matrix-items/", StringComparison.OrdinalIgnoreCase),
            OperationAxis.WritePut => normalized.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && normalized.Contains("/api/matrix-items/", StringComparison.OrdinalIgnoreCase),
            OperationAxis.WriteDelete => normalized.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
                && normalized.Contains("/api/matrix-items/", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool IsFailOutcome(string? outcome) =>
        string.Equals(outcome, "Fail", StringComparison.OrdinalIgnoreCase)
        || string.Equals(outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase)
        || string.Equals(outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase);

    private static bool IsPassOutcome(string? outcome) =>
        string.Equals(outcome, "Pass", StringComparison.OrdinalIgnoreCase);

    private static bool IsNotEvaluatedOutcome(string? outcome) =>
        string.Equals(outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase);

    private void EmitCoverageSummary(
        CombinatorialMatrixSpace space,
        IReadOnlyList<CombinatorialAxisSpec> covered,
        MatrixRunAccumulator acc,
        double coverageRatio,
        double leakyCatchRate,
        double elapsedSeconds)
    {
        StringBuilder sb = new();
        sb.AppendLine($"=== Combinatorial Ownership & Auth Matrix Gate ({elapsedSeconds:F1}s) ===");
        sb.AppendLine($"Cartesian Space:     {space.ValidCombinations.Count} valid / {space.TotalCartesianCombinations} raw Cartesian");
        sb.AppendLine($"Covered Combinations:{covered.Count} / {space.ValidCombinations.Count} ({coverageRatio:P1})");
        sb.AppendLine($"Apps Executed:       Safe={acc.SafeAppsTested}, Leaky={acc.LeakyAppsTested}, Total={acc.SafeAppsTested + acc.LeakyAppsTested}");
        sb.AppendLine($"False Criticals:     {acc.FalseCriticals.Count}");
        sb.AppendLine($"False Passes:        {acc.FalsePasses.Count}");
        sb.AppendLine($"NotEval Missing Rsn: {acc.MissingNotEvaluatedReasons.Count}");
        sb.AppendLine($"Leaky Catch Rate:    {acc.LeakyCaughtCount}/{acc.LeakyExpectedCatchableCount} ({leakyCatchRate:P1})");
        sb.AppendLine($"Missed Crit Severity:{acc.MissedCriticalSeverityLeaks.Count}");
        sb.AppendLine($"NonVictim Approved:  {acc.NonVictimApprovedGates.Count}");
        sb.AppendLine($"DualParent OrderDrft:{acc.DualParentOrderViolations.Count}");
        sb.AppendLine($"Emergent Slices:     J1={covered.Count(static s => s.IsJ1CatalogWriteSlice)}, J2={covered.Count(static s => s.IsJ2SharedOperatorSlice)}, J3={covered.Count(static s => s.IsJ3AuditOnlyFkSlice)}, J10={covered.Count(static s => s.IsJ10PredictablePutSlice)}, K1={covered.Count(static s => s.IsK1NonOwnershipBusinessFkSlice)}, K2={covered.Count(static s => s.IsK2DualParentConflictingFkSlice)}, K3={covered.Count(static s => s.IsK3IncomingLinkTableSlice)}, L1NoUserOwner={covered.Count(static s => s.IsL1SingleTenantNoUserOwnerSlice)}, L1AuditOnly={covered.Count(static s => s.IsL1SingleTenantAuditOnlySlice)}, L1DirectUserOwner={covered.Count(static s => s.IsL1SingleTenantDirectUserOwnerSlice)}, SiteCode={covered.Count(static s => s.OwnershipModel == OwnershipModelAxis.DirectTenantRenamed)}, Folder={covered.Count(static s => s.ParentEntityKind == "Folder")}, Workspace={covered.Count(static s => s.ParentEntityKind == "Workspace")}");
        sb.AppendLine("Per-Axis Coverage:");
        sb.AppendLine($"  AuditProfile:    {FormatCounts(covered.GroupBy(static s => s.AuditProfile.ToString()))}");
        sb.AppendLine($"  WithinTenantOwn: {FormatCounts(covered.GroupBy(static s => s.WithinTenantOwnership.ToString()))}");
        sb.AppendLine($"  OwnershipModel:  {FormatCounts(covered.GroupBy(static s => s.OwnershipModel.ToString()))}");
        sb.AppendLine($"  Operation:       {FormatCounts(covered.GroupBy(static s => s.Operation.ToString()))}");
        sb.AppendLine($"  RowCreator:      {FormatCounts(covered.GroupBy(static s => s.RowCreator.ToString()))}");
        sb.AppendLine($"  FkState:         {FormatCounts(covered.GroupBy(static s => s.FkState.ToString()))}");
        sb.AppendLine($"  KeyType:         {FormatCounts(covered.GroupBy(static s => s.KeyType.ToString()))}");
        sb.AppendLine($"  ResponseShape:   {FormatCounts(covered.GroupBy(static s => s.ResponseShape.ToString()))}");
        sb.AppendLine($"  InitialRowValue: {FormatCounts(covered.GroupBy(static s => s.InitialRowValue.ToString()))}");

        if (acc.FalseCriticals.Count > 0)
        {
            sb.AppendLine("False Critical Details:");
            foreach (string item in acc.FalseCriticals)
            {
                sb.AppendLine($"  ! {item}");
            }
        }

        if (acc.FalsePasses.Count > 0)
        {
            sb.AppendLine("False Pass Details:");
            foreach (string item in acc.FalsePasses)
            {
                sb.AppendLine($"  ! {item}");
            }
        }

        if (acc.MissedObservableLeaks.Count > 0)
        {
            sb.AppendLine("Missed Leak Details:");
            foreach (string item in acc.MissedObservableLeaks)
            {
                sb.AppendLine($"  ! {item}");
            }
        }

        if (acc.MissedCriticalSeverityLeaks.Count > 0)
        {
            sb.AppendLine("Missed Critical Severity Details:");
            foreach (string item in acc.MissedCriticalSeverityLeaks)
            {
                sb.AppendLine($"  ! {item}");
            }
        }

        if (acc.NonVictimApprovedGates.Count > 0)
        {
            sb.AppendLine("Non-Victim Approved Gate Details:");
            foreach (string item in acc.NonVictimApprovedGates)
            {
                sb.AppendLine($"  ! {item}");
            }
        }

        if (acc.DualParentOrderViolations.Count > 0)
        {
            sb.AppendLine("Dual-Parent Order-Independence Violations:");
            foreach (string item in acc.DualParentOrderViolations)
            {
                sb.AppendLine($"  ! {item}");
            }
        }

        output.WriteLine(sb.ToString());
    }

    private void EmitFullSpaceAxisCounts(CombinatorialMatrixSpace space)
    {
        StringBuilder sb = new();
        sb.AppendLine("=== Full Cartesian Space Axis Breakdown ===");
        sb.AppendLine($"TotalCartesianCombinations={space.TotalCartesianCombinations}, ValidCombinations={space.ValidCombinations.Count}");
        sb.AppendLine($"  AuditProfile:    {FormatCounts(space.ValidCombinations.GroupBy(static s => s.AuditProfile.ToString()))}");
        sb.AppendLine($"  WithinTenantOwn: {FormatCounts(space.ValidCombinations.GroupBy(static s => s.WithinTenantOwnership.ToString()))}");
        sb.AppendLine($"  OwnershipModel:  {FormatCounts(space.ValidCombinations.GroupBy(static s => s.OwnershipModel.ToString()))}");
        sb.AppendLine($"  Operation:       {FormatCounts(space.ValidCombinations.GroupBy(static s => s.Operation.ToString()))}");
        sb.AppendLine($"  RowCreator:      {FormatCounts(space.ValidCombinations.GroupBy(static s => s.RowCreator.ToString()))}");
        sb.AppendLine($"  FkState:         {FormatCounts(space.ValidCombinations.GroupBy(static s => s.FkState.ToString()))}");
        sb.AppendLine($"  KeyType:         {FormatCounts(space.ValidCombinations.GroupBy(static s => s.KeyType.ToString()))}");
        sb.AppendLine($"  ResponseShape:   {FormatCounts(space.ValidCombinations.GroupBy(static s => s.ResponseShape.ToString()))}");
        sb.AppendLine($"  InitialRowValue: {FormatCounts(space.ValidCombinations.GroupBy(static s => s.InitialRowValue.ToString()))}");
        output.WriteLine(sb.ToString());
    }

    private static void WriteOptionalJsonSummary(
        CombinatorialMatrixSpace space,
        IReadOnlyList<CombinatorialAxisSpec> covered,
        MatrixRunAccumulator acc,
        double coverageRatio,
        double leakyCatchRate,
        double elapsedSeconds)
    {
        string? summaryPath = Environment.GetEnvironmentVariable("MUONROI_COMBINATORIAL_MATRIX_SUMMARY_PATH");
        if (string.IsNullOrWhiteSpace(summaryPath))
        {
            return;
        }

        string? directory = Path.GetDirectoryName(summaryPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var payload = new
        {
            totalCartesianCombinations = space.TotalCartesianCombinations,
            totalValidCombinations = space.ValidCombinations.Count,
            coveredCombinations = covered.Count,
            coverageRatio = Math.Round(coverageRatio, 4),
            safeAppsTested = acc.SafeAppsTested,
            leakyAppsTested = acc.LeakyAppsTested,
            falseCriticalCount = acc.FalseCriticals.Count,
            falsePassCount = acc.FalsePasses.Count,
            missingNotEvaluatedReasonCount = acc.MissingNotEvaluatedReasons.Count,
            leakyCaughtCount = acc.LeakyCaughtCount,
            leakyExpectedCatchableCount = acc.LeakyExpectedCatchableCount,
            leakyCatchRate = Math.Round(leakyCatchRate, 4),
            elapsedSeconds = Math.Round(elapsedSeconds, 2),
            perAxisCounts = new
            {
                auditProfile = ToCountDictionary(covered.GroupBy(static s => s.AuditProfile.ToString())),
                withinTenantOwnership = ToCountDictionary(covered.GroupBy(static s => s.WithinTenantOwnership.ToString())),
                ownershipModel = ToCountDictionary(covered.GroupBy(static s => s.OwnershipModel.ToString())),
                operation = ToCountDictionary(covered.GroupBy(static s => s.Operation.ToString())),
                rowCreator = ToCountDictionary(covered.GroupBy(static s => s.RowCreator.ToString())),
                fkState = ToCountDictionary(covered.GroupBy(static s => s.FkState.ToString())),
                keyType = ToCountDictionary(covered.GroupBy(static s => s.KeyType.ToString())),
                responseShape = ToCountDictionary(covered.GroupBy(static s => s.ResponseShape.ToString())),
                initialRowValue = ToCountDictionary(covered.GroupBy(static s => s.InitialRowValue.ToString())),
                parentEntityKind = ToCountDictionary(covered.GroupBy(static s => s.ParentEntityKind))
            },
            emergentSlices = new
            {
                j1CatalogWrites = covered.Count(static s => s.IsJ1CatalogWriteSlice),
                j2SharedOperatorAuditFields = covered.Count(static s => s.IsJ2SharedOperatorSlice),
                j3AuditOnlyFk = covered.Count(static s => s.IsJ3AuditOnlyFkSlice),
                j10PredictablePutCollision = covered.Count(static s => s.IsJ10PredictablePutSlice),
                k1NonOwnershipBusinessFk = covered.Count(static s => s.IsK1NonOwnershipBusinessFkSlice),
                k2DualParentConflictingFk = covered.Count(static s => s.IsK2DualParentConflictingFkSlice),
                k3IncomingLinkTable = covered.Count(static s => s.IsK3IncomingLinkTableSlice),
                l1SingleTenantNoUserOwner = covered.Count(static s => s.IsL1SingleTenantNoUserOwnerSlice),
                l1SingleTenantAuditOnly = covered.Count(static s => s.IsL1SingleTenantAuditOnlySlice),
                l1SingleTenantDirectUserOwner = covered.Count(static s => s.IsL1SingleTenantDirectUserOwnerSlice),
                renamedTenantSiteCode = covered.Count(static s => s.OwnershipModel == OwnershipModelAxis.DirectTenantRenamed),
                requiredParentFolder = covered.Count(static s => s.ParentEntityKind == "Folder"),
                requiredParentWorkspace = covered.Count(static s => s.ParentEntityKind == "Workspace")
            },
            falseCriticals = acc.FalseCriticals,
            falsePasses = acc.FalsePasses,
            missedObservableLeaks = acc.MissedObservableLeaks,
            missedCriticalSeverityLeaks = acc.MissedCriticalSeverityLeaks,
            nonVictimApprovedGates = acc.NonVictimApprovedGates,
            dualParentOrderViolations = acc.DualParentOrderViolations,
            safeFailViolations = acc.SafeFailViolations,
            missingNotEvaluatedReasons = acc.MissingNotEvaluatedReasons,
            missingNonTenantNotEvaluatedEvidence = acc.MissingNonTenantNotEvaluatedEvidence
        };

        File.WriteAllText(summaryPath, JsonSerializer.Serialize(payload, SummaryJsonOptions));
    }

    private static string FormatCounts(IEnumerable<IGrouping<string, CombinatorialAxisSpec>> groups) =>
        string.Join(", ", groups.OrderBy(static g => g.Key, StringComparer.Ordinal).Select(static g => $"{g.Key}={g.Count()}"));

    private static Dictionary<string, int> ToCountDictionary(IEnumerable<IGrouping<string, CombinatorialAxisSpec>> groups) =>
        groups.OrderBy(static g => g.Key, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);

    private static ulong ParseSeedFromEnvironment(string envVarName, ulong fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(envVarName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        string trimmed = raw.Trim();
        if (trimmed.EndsWith("UL", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2];
        }
        else if (trimmed.EndsWith("U", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("L", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^1];
        }

        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToUInt64(trimmed[2..], 16)
            : Convert.ToUInt64(trimmed, CultureInfo.InvariantCulture);
    }

    private static int ParseIntFromEnvironment(string envVarName, int fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(envVarName);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : fallback;
    }

    private sealed record DualParentOrderKey(
        OperationAxis Operation,
        RowCreatorAxis RowCreator,
        KeyTypeAxis KeyType,
        ResponseShapeAxis ResponseShape,
        InitialRowValueAxis InitialRowValue,
        FkStateAxis FkState);

    private sealed record DualParentObservedOutcome(
        string CombinationKey,
        bool Caught,
        MSecuritySeverity? MaxSeverity);

    private sealed class MatrixRunAccumulator
    {
        public int SafeAppsTested { get; set; }

        public int LeakyAppsTested { get; set; }

        public int LeakyExpectedCatchableCount { get; set; }

        public int LeakyCaughtCount { get; set; }

        public List<string> FalseCriticals { get; } = [];

        public List<string> FalsePasses { get; } = [];

        public List<string> MissingNotEvaluatedReasons { get; } = [];

        public List<string> MissedObservableLeaks { get; } = [];

        public List<string> MissedCriticalSeverityLeaks { get; } = [];

        public List<string> NonVictimApprovedGates { get; } = [];

        public List<string> DualParentOrderViolations { get; } = [];

        public List<string> SafeFailViolations { get; } = [];

        public List<string> MissingNonTenantNotEvaluatedEvidence { get; } = [];

        public Dictionary<DualParentOrderKey, DualParentObservedOutcome> DualParentLeakyOutcomes { get; } = [];
    }
}
