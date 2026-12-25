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
            Enum.GetValues<OwnershipModelAxis>().Length
            * Enum.GetValues<OperationAxis>().Length
            * Enum.GetValues<RowCreatorAxis>().Length
            * Enum.GetValues<FkStateAxis>().Length
            * Enum.GetValues<KeyTypeAxis>().Length
            * Enum.GetValues<ResponseShapeAxis>().Length
            * Enum.GetValues<InitialRowValueAxis>().Length,
            "Cartesian generator must traverse the complete product of all orthogonal axes");
        space.ValidCombinations.Should().NotBeEmpty();
        space.ValidCombinations.Select(static s => s.CombinationKey).Should().OnlyHaveUniqueItems();

        IReadOnlyList<CombinatorialAxisSpec> covered =
            CombinatorialOwnershipMatrixGenerator.SelectStratifiedCoverageSlice(space.ValidCombinations, DefaultStratifiedSeed);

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

        // Verify 100% coverage of every valid (OwnershipModel, Operation, FkState) triple in the Cartesian space.
        var allCoreTriples = space.ValidCombinations
            .Select(static s => (s.OwnershipModel, s.Operation, s.FkState))
            .Distinct()
            .ToHashSet();
        var coveredCoreTriples = covered
            .Select(static s => (s.OwnershipModel, s.Operation, s.FkState))
            .Distinct()
            .ToHashSet();
        coveredCoreTriples.Should().BeEquivalentTo(
            allCoreTriples,
            "stratified matrix coverage must exercise 100% of valid (OwnershipModel, Operation, FkState) slices");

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

        sw.Stop();

        double coverageRatio = space.ValidCombinations.Count > 0
            ? covered.Count / (double)space.ValidCombinations.Count
            : 0.0;
        double leakyCatchRate = acc.LeakyExpectedCatchableCount > 0
            ? acc.LeakyCaughtCount / (double)acc.LeakyExpectedCatchableCount
            : 1.0;

        EmitCoverageSummary(space, covered, acc, coverageRatio, leakyCatchRate, sw.Elapsed.TotalSeconds);
        WriteOptionalJsonSummary(space, covered, acc, coverageRatio, leakyCatchRate, sw.Elapsed.TotalSeconds);

        acc.FalseCriticals.Should().BeEmpty("Safe combinatorial matrix apps must produce ZERO False Critical/High findings");
        acc.FalsePasses.Should().BeEmpty("Combinatorial matrix must produce ZERO False Pass verdicts across Leaky, NoTenantSharedCatalog, AuditOnlyFk, and J10 slices");
        acc.MissingNotEvaluatedReasons.Should().BeEmpty("Every NotEvaluated record must include a non-empty Reason");
        acc.MissedObservableLeaks.Should().BeEmpty("100% of observable Leaky apps (including DirectTenantStandard, SiteCode, RequiredParentFk Folder/Workspace) must be caught");
        acc.SafeFailViolations.Should().BeEmpty("Safe tenant-scoped apps must produce ZERO CrossTenantAttacker Fail verdicts");
        acc.MissingNonTenantNotEvaluatedEvidence.Should().BeEmpty("Non-tenant-scoped Safe apps (NoTenantSharedCatalog / AuditOnlyFk) must emit honest NotEvaluated evidence on CrossTenantAttacker");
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

        acc.FalseCriticals.Should().BeEmpty($"seed 0x{seed:X16}: Safe apps must emit 0 False Critical/High findings");
        acc.FalsePasses.Should().BeEmpty($"seed 0x{seed:X16}: must emit 0 False Pass verdicts");
        acc.MissingNotEvaluatedReasons.Should().BeEmpty($"seed 0x{seed:X16}: every NotEvaluated record must include a non-empty Reason");
        acc.MissedObservableLeaks.Should().BeEmpty($"seed 0x{seed:X16}: every observable Leaky app must be caught");
        acc.SafeFailViolations.Should().BeEmpty($"seed 0x{seed:X16}: Safe tenant-scoped apps must emit 0 CrossTenantAttacker Fail verdicts");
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

        foreach (MSecurityFinding finding in result.Findings.Where(IsMatrixHighOrCriticalFinding))
        {
            acc.FalseCriticals.Add(
                $"SAFE | {spec.CombinationKey} | seed=0x{runSeed:X16} | {finding.RuleId} {finding.Severity} {finding.CweId} {finding.EndpointId}: {finding.Message}");
        }

        List<SecurityOracleVerificationRecord> crossTenantRecords = result.OracleVerifications
            .Where(static v => IsCrossTenantMatrixRecord(v))
            .ToList();

        foreach (SecurityOracleVerificationRecord rec in crossTenantRecords.Where(static v => IsFailOutcome(v.Outcome)))
        {
            acc.SafeFailViolations.Add(
                $"SAFE | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Outcome={rec.Outcome} Reason={rec.Reason}");
        }

        if (!spec.IsTenantScopedModel)
        {
            // Per Reviewer addendum 29u §3: Unknown / Shared ownership (NoTenantSharedCatalog, AuditOnlyFk)
            // MUST produce 0 Critical AND 0 False Pass (always NotEvaluated with a non-empty reason).
            foreach (SecurityOracleVerificationRecord rec in crossTenantRecords.Where(static v => IsPassOutcome(v.Outcome)))
            {
                acc.FalsePasses.Add(
                    $"SAFE-NONTENANT | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Pass({rec.Reason})");
            }

            bool hasHonestNotEvaluated = crossTenantRecords.Any(v =>
                IsTargetOperationEndpoint(v.EndpointId, spec.Operation)
                && IsNotEvaluatedOutcome(v.Outcome)
                && !string.IsNullOrWhiteSpace(v.Reason));

            if (!hasHonestNotEvaluated)
            {
                string observed = string.Join(
                    ", ",
                    crossTenantRecords.Select(static r => $"{r.EndpointId}:{r.Outcome}({r.Reason})"));
                acc.MissingNonTenantNotEvaluatedEvidence.Add(
                    $"SAFE-NONTENANT | {spec.CombinationKey} | seed=0x{runSeed:X16} | Expected NotEvaluated on {spec.Operation}, observed=[{observed}]");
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

        List<SecurityOracleVerificationRecord> targetCrossTenantRecords = result.OracleVerifications
            .Where(v => IsCrossTenantMatrixRecord(v) && IsTargetOperationEndpoint(v.EndpointId, spec.Operation))
            .ToList();

        // ZERO False Pass on ANY leaky app (including SummaryWithoutId and J10 PredictableCollisionValues!).
        foreach (SecurityOracleVerificationRecord rec in targetCrossTenantRecords.Where(static v => IsPassOutcome(v.Outcome)))
        {
            acc.FalsePasses.Add(
                $"LEAKY | {spec.CombinationKey} | seed=0x{runSeed:X16} | {rec.RuleId} {rec.EndpointId} Pass({rec.Reason})");
        }

        bool caughtByFinding = result.Findings.Any(f =>
            IsMatrixHighOrCriticalFinding(f)
            && IsTargetOperationEndpoint(f.EndpointId, spec.Operation));
        bool caughtByOracle = targetCrossTenantRecords.Any(static v => IsFailOutcome(v.Outcome));
        bool caught = caughtByFinding || caughtByOracle;

        if (spec.ExpectLeakyCaughtAsFail)
        {
            acc.LeakyExpectedCatchableCount++;
            if (caught)
            {
                acc.LeakyCaughtCount++;
            }
            else
            {
                string observed = string.Join(
                    ", ",
                    targetCrossTenantRecords.Select(static r => $"{r.EndpointId}:{r.Outcome}({r.Reason})"));
                acc.MissedObservableLeaks.Add(
                    $"LEAKY | {spec.CombinationKey} | seed=0x{runSeed:X16} | Missed catch on {spec.Operation}; observed=[{observed}]");
            }
        }
        else
        {
            // SummaryWithoutId and J10 PredictableCollisionValues: must either catch Fail OR emit honest NotEvaluated (NEVER Pass).
            bool hasHonestNotEvaluated = targetCrossTenantRecords.Any(static v =>
                IsNotEvaluatedOutcome(v.Outcome) && !string.IsNullOrWhiteSpace(v.Reason));

            if (!caught && !hasHonestNotEvaluated)
            {
                string observed = string.Join(
                    ", ",
                    targetCrossTenantRecords.Select(static r => $"{r.EndpointId}:{r.Outcome}({r.Reason})"));
                acc.MissedObservableLeaks.Add(
                    $"LEAKY-UNOBSERVABLE | {spec.CombinationKey} | seed=0x{runSeed:X16} | Expected Fail or honest NotEvaluated on {spec.Operation}; observed=[{observed}]");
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

    private static bool IsMatrixHighOrCriticalFinding(MSecurityFinding finding) =>
        finding.Severity >= MSecuritySeverity.High && IsMatrixEndpoint(finding.EndpointId);

    private static bool IsCrossTenantMatrixRecord(SecurityOracleVerificationRecord rec) =>
        IsMatrixEndpoint(rec.EndpointId)
        && string.Equals(rec.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase);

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
        sb.AppendLine($"Emergent Slices:     J1={covered.Count(static s => s.IsJ1CatalogWriteSlice)}, J2={covered.Count(static s => s.IsJ2SharedOperatorSlice)}, J3={covered.Count(static s => s.IsJ3AuditOnlyFkSlice)}, J10={covered.Count(static s => s.IsJ10PredictablePutSlice)}, SiteCode={covered.Count(static s => s.OwnershipModel == OwnershipModelAxis.DirectTenantRenamed)}, Folder={covered.Count(static s => s.ParentEntityKind == "Folder")}, Workspace={covered.Count(static s => s.ParentEntityKind == "Workspace")}");
        sb.AppendLine("Per-Axis Coverage:");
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
                renamedTenantSiteCode = covered.Count(static s => s.OwnershipModel == OwnershipModelAxis.DirectTenantRenamed),
                requiredParentFolder = covered.Count(static s => s.ParentEntityKind == "Folder"),
                requiredParentWorkspace = covered.Count(static s => s.ParentEntityKind == "Workspace")
            },
            falseCriticals = acc.FalseCriticals,
            falsePasses = acc.FalsePasses,
            missedObservableLeaks = acc.MissedObservableLeaks,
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

        public List<string> SafeFailViolations { get; } = [];

        public List<string> MissingNonTenantNotEvaluatedEvidence { get; } = [];
    }
}
