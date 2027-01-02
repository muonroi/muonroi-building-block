using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FlowBenchmark.GatewayApi;
using FlowBenchmark.Shared;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;
using Xunit.Abstractions;

namespace Muonroi.SecurityTesting.FlowBenchmark.Tests;

/// <summary>
/// Wave 29b V1 + V2 Official 30-Seed Acceptance Gate:
/// <list type="number">
/// <item>30 independent seeded variants: 0 false Critical, 0 false Pass on gap-present endpoints, all NotEvaluated carry a non-empty reason.</item>
/// <item>Per-chain recall table across C1–C9 (and TierA / C8a / C8b / C8d): EVERY chain C1–C9 catches &gt;= 80% of injected gaps.</item>
/// <item>Determinism: running the same seed twice produces identical manifest, findings, and per-chain stats.</item>
/// <item>Reviewer custom unannounced seed support via <c>FLOW_VARIANT_CUSTOM_SEED</c> and independent answer-key export via <c>FLOW_VARIANT_REPORT_DIR</c>.</item>
/// </list>
/// </summary>
public sealed class Wave29bVariantGeneratorAcceptanceTests(ITestOutputHelper output)
{
    private static readonly ulong[] DefaultThirtySeeds =
    [
        0x29B0_0000_0000_0001UL, 0x29B0_0000_0000_0002UL, 0x29B0_0000_0000_0003UL,
        0x29B0_0000_0000_0004UL, 0x29B0_0000_0000_0005UL, 0x29B0_0000_0000_0006UL,
        0x29B0_0000_0000_0007UL, 0x29B0_0000_0000_0008UL, 0x29B0_0000_0000_0009UL,
        0x29B0_0000_0000_000AUL, 0x29B0_0000_0000_000BUL, 0x29B0_0000_0000_000CUL,
        0x29B0_0000_0000_000DUL, 0x29B0_0000_0000_000EUL, 0x29B0_0000_0000_000FUL,
        0x29B0_0000_0000_0010UL, 0x29B0_0000_0000_0011UL, 0x29B0_0000_0000_0012UL,
        0x29B0_0000_0000_0013UL, 0x29B0_0000_0000_0014UL, 0x29B0_0000_0000_0015UL,
        0x29B0_0000_0000_0016UL, 0x29B0_0000_0000_0017UL, 0x29B0_0000_0000_0018UL,
        0x29B0_0000_0000_0019UL, 0x29B0_0000_0000_001AUL, 0x29B0_0000_0000_001BUL,
        0x29B0_0000_0000_001CUL, 0x29B0_0000_0000_001DUL, 0x29B0_0000_0000_001EUL
    ];

    private static readonly string[] RequiredChainBuckets = ["C1", "C2", "C3", "C4", "C5_Declared", "C6", "C7", "C8", "C9"];
    private static readonly string[] AllTrackedBuckets = ["C1", "C2", "C3", "C4", "C5", "C5_Declared", "C5_Undeclared", "C6", "C7", "C8", "C8a", "C8b", "C8c", "C8d", "C9", "TierA", "TierA_List"];
    private static readonly string[] PassChainBuckets = ["C1", "C2", "C3", "C4", "C5", "C6", "C7", "C8a", "C8b", "C8c", "C8d", "C9", "TierA", "TierA_List"];

    private static readonly JsonSerializerOptions SummaryJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task VariantGenerator_30Seeds_MeetsAcceptanceGate_ZeroFalseCritical_ZeroFalsePass_And_80PctRecallPerChain()
    {
        Stopwatch sw = Stopwatch.StartNew();
        IReadOnlyList<ulong> seeds = ResolveSeedsFromEnvironment();
        string? reportDir = Environment.GetEnvironmentVariable("FLOW_VARIANT_REPORT_DIR");

        Dictionary<string, RecallCounter> recallByChain = AllTrackedBuckets
            .ToDictionary(static k => k, static _ => new RecallCounter(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> passByChain = PassChainBuckets
            .ToDictionary(static k => k, static _ => 0, StringComparer.OrdinalIgnoreCase);
        int totalPass = 0;
        int totalNotEvaluated = 0;
        int totalProbesExecuted = 0;
        int totalBudgetExhaustedChains = 0;

        List<string> falseCriticalDetails = [];
        List<string> falsePassDetails = [];
        List<string> missingNotEvaluatedReasons = [];
        List<string> envelopeLeaks = [];
        List<MissedReachableGapRecord> allMissedReachableGaps = [];
        List<object> perSeedSummaries = [];

        foreach (ulong seed in seeds)
        {
            (FlowBenchmarkVariantProfile profile, FlowVariantExpectedManifest manifest) =
                FlowBenchmarkVariantGenerator.Generate(seed);

            // Independent ground-truth file (never passed to the scanner).
            if (!string.IsNullOrWhiteSpace(reportDir))
            {
                string manifestPath = Path.Combine(reportDir, $"ground-truth-0x{seed:X16}.json");
                manifest.WriteManifestToFile(manifestPath);
            }

            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leakedIds) =
                await RunScannerAgainstVariantAsync(seed, profile);

            result.SimulationSeed.Should().Be(seed, $"seed 0x{seed:X16}: SimulationSeed must match the configured run seed");
            foreach (SecurityFlowTranscript transcript in result.Transcripts)
            {
                transcript.Seed.Should().Be(seed, $"seed 0x{seed:X16}: every transcript must record the run seed");
            }

            foreach (string leak in leakedIds)
            {
                envelopeLeaks.Add($"Seed=0x{seed:X16}: {leak}");
            }

            SeedEvaluationOutcome eval = EvaluateSeedAgainstManifest(seed, manifest, result, recallByChain);
            falseCriticalDetails.AddRange(eval.FalseCriticals);
            falsePassDetails.AddRange(eval.FalsePasses);
            missingNotEvaluatedReasons.AddRange(eval.MissingNotEvaluatedReasons);
            allMissedReachableGaps.AddRange(eval.MissedReachableGaps);

            int seedPassCount = 0;
            int seedNotEvaluatedCount = 0;
            foreach (SecurityOracleVerificationRecord rec in result.OracleVerifications)
            {
                if (string.Equals(rec.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                {
                    seedPassCount++;
                    string chainBucket = ExtractChainBucket(rec.Details);
                    passByChain[chainBucket] = passByChain.TryGetValue(chainBucket, out int current) ? current + 1 : 1;
                }
                else if (string.Equals(rec.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase))
                {
                    seedNotEvaluatedCount++;
                }
            }

            totalPass += seedPassCount;
            totalNotEvaluated += seedNotEvaluatedCount;
            totalProbesExecuted += result.ProbesExecuted;
            totalBudgetExhaustedChains += result.BudgetExhaustedChainsCount;

            perSeedSummaries.Add(new
            {
                seed = $"0x{seed:X16}",
                roleClaimType = profile.RoleClaimType,
                extraValidationTarget = profile.ExtraValidationTarget,
                extraValidationMessage = profile.ExtraValidationMessage,
                statusColumnName = profile.StatusColumnName,
                orderTerminalStatusValue = profile.OrderTerminalStatusValue,
                walletTerminalStatusValue = profile.WalletTerminalStatusValue,
                revokeRoutePath = profile.RevokeRoutePath,
                noteOwnerFieldName = profile.NoteOwnerFieldName,
                noteTenantFieldName = profile.NoteTenantFieldName,
                notePrivilegeFieldName = profile.NotePrivilegeFieldName,
                noteOwnerDbColumnName = profile.NoteOwnerDbColumnName,
                noteTenantDbColumnName = profile.NoteTenantDbColumnName,
                notePrivilegeDbColumnName = profile.NotePrivilegeDbColumnName,
                includeAuthJtiNoiseEndpoint = profile.IncludeAuthJtiNoiseEndpoint,
                authJtiNoiseRoutePath = profile.AuthJtiNoiseRoutePath,
                includeTicketAssigneeField = profile.IncludeTicketAssigneeField,
                useBooleanWalletLockColumn = profile.UseBooleanWalletLockColumn,
                walletBooleanLockColumnName = profile.WalletBooleanLockColumnName,
                brokenAttackerSetup = profile.BrokenAttackerSetup,
                includeSelfProfileAccountMeEndpoint = profile.IncludeSelfProfileAccountMeEndpoint,
                omitRevocationEndpoint = profile.OmitRevocationEndpoint,
                authReadsActivityTable = profile.AuthReadsActivityTable,
                ticketAssigneeGrantsAccess = profile.TicketAssigneeGrantsAccess,
                declareTokenRevocationEndpoint = profile.DeclareTokenRevocationEndpoint,
                requireAdminRoleForWriteOperations = profile.RequireAdminRoleForWriteOperations,
                crossTenantAttackerRole = profile.CrossTenantAttackerRole,
                includeDbReadingSelfProfileSummaryEndpoint = profile.IncludeDbReadingSelfProfileSummaryEndpoint,
                omitRoleFeatureRevokeEndpoint = profile.OmitRoleFeatureRevokeEndpoint,
                rateLimitMode = profile.RateLimitMode,
                seedIdenticalCrossTenantBanners = profile.SeedIdenticalCrossTenantBanners,
                downloadResponseAuditUserMode = profile.DownloadResponseAuditUserMode,
                enforceHiddenProjectNameMaxLength = profile.EnforceHiddenProjectNameMaxLength,
                seedBothTenantsWithSharedBannerStatus = profile.SeedBothTenantsWithSharedBannerStatus,
                rejectDashInNoteTitle = profile.RejectDashInNoteTitle,
                bannersListMode = profile.BannersListMode,
                deferredNotesPersistence = profile.DeferredNotesPersistence,
                errorLikeBenignDataContent = profile.ErrorLikeBenignDataContent,
                probesExecuted = result.ProbesExecuted,
                maxSimulationRequests = result.MaxSimulationRequests,
                budgetExhaustedChainsCount = result.BudgetExhaustedChainsCount,
                findingsCount = result.Findings.Count,
                passCount = seedPassCount,
                notEvaluatedCount = seedNotEvaluatedCount,
                falseCriticals = eval.FalseCriticals.Count,
                falsePasses = eval.FalsePasses.Count,
                missingNotEvaluatedReasons = eval.MissingNotEvaluatedReasons.Count,
                missedReachableGaps = eval.MissedReachableGaps.Count
            });
        }

        sw.Stop();

        // Emit formatted per-chain recall report (including separate Reachable vs Blocked metrics and C5_Declared vs C5_Undeclared).
        StringBuilder table = new();
        table.AppendLine($"=== Wave 29o H1-H6 + H9 30-Seed Acceptance Gate ({seeds.Count} seeds, {sw.Elapsed.TotalSeconds:F1}s) ===");
        table.AppendLine("Chain         | Injected | Detected | Recall  | Blocked | ReachInj | ReachRecall");
        table.AppendLine("--------------+----------+----------+---------+---------+----------+------------");
        foreach (string bucket in AllTrackedBuckets)
        {
            RecallCounter c = recallByChain[bucket];
            double pct = c.Injected > 0 ? (c.Detected * 100.0 / c.Injected) : 0.0;
            double reachPct = c.ReachableInjected > 0 ? (c.ReachableDetected * 100.0 / c.ReachableInjected) : 0.0;
            table.AppendLine($"{bucket,-13} | {c.Injected,8} | {c.Detected,8} | {pct,6:F1}% | {c.Blocked,7} | {c.ReachableInjected,8} | {reachPct,10:F1}%");
        }

        table.AppendLine($"False Criticals: {falseCriticalDetails.Count}");
        table.AppendLine($"False Passes:    {falsePassDetails.Count}");
        table.AppendLine($"Total Pass:      {totalPass}");
        table.AppendLine($"Total NotEval:   {totalNotEvaluated}");
        table.AppendLine($"Total Probes:    {totalProbesExecuted}");
        table.AppendLine($"BudgetExhausted: {totalBudgetExhaustedChains}");
        table.AppendLine($"Pass By Chain:   {string.Join(", ", passByChain.Select(static kv => $"{kv.Key}={kv.Value}"))}");
        table.AppendLine($"NotEval NoReason:{missingNotEvaluatedReasons.Count}");
        table.AppendLine($"Envelope Leaks:  {envelopeLeaks.Count}");
        if (allMissedReachableGaps.Count > 0)
        {
            table.AppendLine($"Missed Reachable Gaps ({allMissedReachableGaps.Count}):");
            foreach (MissedReachableGapRecord gap in allMissedReachableGaps)
            {
                table.AppendLine($"  - {gap.Seed} | {gap.ChainType} | {gap.EndpointPattern} | {gap.TargetPersona} | [{string.Join(", ", gap.OracleOutcomes)}]");
            }
        }

        output.WriteLine(table.ToString());

        if (!string.IsNullOrWhiteSpace(reportDir))
        {
            Directory.CreateDirectory(reportDir);
            string summaryPath = Path.Combine(reportDir, "variant-30seed-summary.json");
            var summaryPayload = new
            {
                seedCount = seeds.Count,
                elapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                totalFalseCritical = falseCriticalDetails.Count,
                totalFalsePass = falsePassDetails.Count,
                totalPass,
                totalNotEvaluated,
                totalProbesExecuted,
                totalBudgetExhaustedChains,
                passByChain,
                totalNotEvaluatedMissingReason = missingNotEvaluatedReasons.Count,
                totalEnvelopeLeaks = envelopeLeaks.Count,
                recallByChain = AllTrackedBuckets.ToDictionary(
                    static k => k,
                    k => new
                    {
                        injected = recallByChain[k].Injected,
                        detected = recallByChain[k].Detected,
                        recall = recallByChain[k].Injected > 0
                            ? Math.Round(recallByChain[k].Detected / (double)recallByChain[k].Injected, 4)
                            : 0.0,
                        blocked = recallByChain[k].Blocked,
                        ownerControlBlocked = recallByChain[k].OwnerControlBlocked,
                        attackerPersonaBlocked = recallByChain[k].AttackerPersonaBlocked,
                        reachableInjected = recallByChain[k].ReachableInjected,
                        reachableDetected = recallByChain[k].ReachableDetected,
                        reachableRecall = recallByChain[k].ReachableInjected > 0
                            ? Math.Round(recallByChain[k].ReachableDetected / (double)recallByChain[k].ReachableInjected, 4)
                            : 0.0
                    }),
                falseCriticalDetails,
                falsePassDetails,
                missingNotEvaluatedReasons,
                missedReachableGapsCount = allMissedReachableGaps.Count,
                missedReachableGaps = allMissedReachableGaps,
                seeds = perSeedSummaries
            };
            File.WriteAllText(summaryPath, JsonSerializer.Serialize(summaryPayload, SummaryJsonOptions));
        }

        envelopeLeaks.Should().BeEmpty("R1: zero FlowEnvelope root correlation IDs may leak across any seed");
        falseCriticalDetails.Should().BeEmpty("Gate Criterion 1: ZERO false Critical findings allowed across all 30 seeds");
        falsePassDetails.Should().BeEmpty("Gate Criterion 1: ZERO false Pass oracle records allowed on gap-present endpoints");
        missingNotEvaluatedReasons.Should().BeEmpty("Gate Criterion 1: EVERY NotEvaluated oracle record must carry a non-empty Reason");

        foreach (string chain in RequiredChainBuckets)
        {
            RecallCounter c = recallByChain[chain];
            c.Injected.Should().BeGreaterThan(0, $"Gate Criterion 2: chain {chain} must have at least 1 injected gap across {seeds.Count} seeds");
            c.ReachableInjected.Should().BeGreaterThan(0, $"Gate Criterion 2: chain {chain} must have at least 1 reachable injected gap across {seeds.Count} seeds");
            double reachableRecall = c.ReachableDetected / (double)c.ReachableInjected;
            reachableRecall.Should().BeGreaterThanOrEqualTo(
                0.80,
                $"Gate Criterion 2: chain {chain} must achieve >= 80% reachable recall (got {c.ReachableDetected}/{c.ReachableInjected} = {reachableRecall:P1}, blocked={c.Blocked})");
        }

        foreach (string subChain in new[] { "C8a", "C8b", "C8c", "C8d", "TierA" })
        {
            RecallCounter c = recallByChain[subChain];
            c.Injected.Should().BeGreaterThan(0, $"Gate Criterion 2 (Y5/Y6): chain {subChain} must have at least 1 injected gap across {seeds.Count} seeds");
            c.ReachableInjected.Should().BeGreaterThan(0, $"Gate Criterion 2 (Y5/Y6): chain {subChain} must have at least 1 reachable injected gap");
            double reachableRecall = c.ReachableDetected / (double)c.ReachableInjected;
            reachableRecall.Should().BeGreaterThanOrEqualTo(
                0.80,
                $"Gate Criterion 2 (Y5/Y6): chain {subChain} must achieve >= 80% reachable recall (got {c.ReachableDetected}/{c.ReachableInjected} = {reachableRecall:P1}, blocked={c.Blocked})");
        }
    }

    [Fact]
    public async Task VariantGenerator_SameSeedRunTwice_ProducesIdenticalResults()
    {
        const ulong seed = 0x29B0_0000_0000_0007UL;

        (FlowBenchmarkVariantProfile profile1, FlowVariantExpectedManifest manifest1) =
            FlowBenchmarkVariantGenerator.Generate(seed);
        (FlowBenchmarkVariantProfile profile2, FlowVariantExpectedManifest manifest2) =
            FlowBenchmarkVariantGenerator.Generate(seed);

        manifest1.ToJson().Should().Be(manifest2.ToJson(), "Gate Criterion 3: same seed must produce identical manifest JSON");

        (SecurityDeepSimulationModuleResult run1, IReadOnlyList<string> leaks1) =
            await RunScannerAgainstVariantAsync(seed, profile1);
        (SecurityDeepSimulationModuleResult run2, IReadOnlyList<string> leaks2) =
            await RunScannerAgainstVariantAsync(seed, profile2);

        leaks1.Should().BeEmpty();
        leaks2.Should().BeEmpty();
        run1.SimulationSeed.Should().Be(seed);
        run2.SimulationSeed.Should().Be(seed);

        List<string> sigs1 = run1.Findings
            .Select(static f => $"{f.RuleId}|{f.CweId}|{f.EndpointId}|{f.Severity}")
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToList();
        List<string> sigs2 = run2.Findings
            .Select(static f => $"{f.RuleId}|{f.CweId}|{f.EndpointId}|{f.Severity}")
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToList();

        sigs1.Should().Equal(sigs2, "Gate Criterion 3: running the same seed twice must emit identical findings");

        run1.FlowChainsByType.Keys.OrderBy(static k => k, StringComparer.Ordinal)
            .Should().Equal(run2.FlowChainsByType.Keys.OrderBy(static k => k, StringComparer.Ordinal));

        foreach (string chainType in run1.FlowChainsByType.Keys)
        {
            FlowChainTypeStats s1 = run1.FlowChainsByType[chainType];
            FlowChainTypeStats s2 = run2.FlowChainsByType[chainType];
            (s1.Attempted, s1.Completed, s1.Evaluated, s1.Pass, s1.Fail, s1.NotEvaluated)
                .Should().Be(
                    (s2.Attempted, s2.Completed, s2.Evaluated, s2.Pass, s2.Fail, s2.NotEvaluated),
                    $"Gate Criterion 3: per-chain stats for {chainType} must be identical across repeated runs of seed 0x{seed:X16}");
        }

        output.WriteLine($"Determinism verified on seed 0x{seed:X16}: {sigs1.Count} identical findings across 2 independent runs.");
    }

    [Fact]
    public async Task VariantGenerator_CustomUnannouncedSeed_VerifiesIndependently()
    {
        const ulong defaultCustomSeed = 0x5245_5649_4557_3239UL; // "REVIEW29"
        string? rawCustomSeed = Environment.GetEnvironmentVariable("FLOW_VARIANT_CUSTOM_SEED");
        ulong seed = TryParseSeed(rawCustomSeed, out ulong parsed) ? parsed : defaultCustomSeed;

        (FlowBenchmarkVariantProfile profile, FlowVariantExpectedManifest manifest) =
            FlowBenchmarkVariantGenerator.Generate(seed);

        string? reportDir = Environment.GetEnvironmentVariable("FLOW_VARIANT_REPORT_DIR");
        string manifestPath = !string.IsNullOrWhiteSpace(reportDir)
            ? Path.Combine(reportDir, $"ground-truth-custom-0x{seed:X16}.json")
            : Path.Combine(Path.GetTempPath(), $"flow-variant-ground-truth-0x{seed:X16}.json");

        manifest.WriteManifestToFile(manifestPath);
        File.Exists(manifestPath).Should().BeTrue();

        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leakedIds) =
            await RunScannerAgainstVariantAsync(seed, profile);

        result.SimulationSeed.Should().Be(seed);
        foreach (SecurityFlowTranscript transcript in result.Transcripts)
        {
            transcript.Seed.Should().Be(seed);
        }

        leakedIds.Should().BeEmpty();

        Dictionary<string, RecallCounter> recallByChain = AllTrackedBuckets
            .ToDictionary(static k => k, static _ => new RecallCounter(), StringComparer.OrdinalIgnoreCase);
        SeedEvaluationOutcome eval = EvaluateSeedAgainstManifest(seed, manifest, result, recallByChain);

        output.WriteLine(
            $"Custom seed 0x{seed:X16}: RoleClaim={profile.RoleClaimType}, ExtraVal={profile.ExtraValidationTarget}, " +
            $"DeferredNotes={profile.DeferredNotesPersistence}, BrokenAttacker={profile.BrokenAttackerSetup}, " +
            $"RoleGate={profile.RequireAdminRoleForWriteOperations}, CrossRole={profile.CrossTenantAttackerRole}, ProfileDb={profile.IncludeDbReadingSelfProfileSummaryEndpoint}, " +
            $"NoRevokeGrant={profile.OmitRoleFeatureRevokeEndpoint}, RateLimit={profile.RateLimitMode}, IdenticalBanners={profile.SeedIdenticalCrossTenantBanners}, " +
            $"AuditUser={profile.DownloadResponseAuditUserMode}, HiddenMax={profile.EnforceHiddenProjectNameMaxLength}, " +
            $"SharedStatus={profile.SeedBothTenantsWithSharedBannerStatus}, NoDashNote={profile.RejectDashInNoteTitle}, BannersList={profile.BannersListMode}, " +
            $"Probes={result.ProbesExecuted}/{result.MaxSimulationRequests}, BudgetExhausted={result.BudgetExhaustedChainsCount}, " +
            $"Findings={result.Findings.Count}, FalseCritical={eval.FalseCriticals.Count}, FalsePass={eval.FalsePasses.Count}, Manifest={manifestPath}");

        eval.FalseCriticals.Should().BeEmpty("Gate Criterion 4: custom seed must produce 0 false Critical findings");
        eval.FalsePasses.Should().BeEmpty("Gate Criterion 4: custom seed must produce 0 false Pass records on gap-present endpoints");
        eval.MissingNotEvaluatedReasons.Should().BeEmpty("Gate Criterion 4: every NotEvaluated record must include a non-empty Reason");
    }

    private static IReadOnlyList<ulong> ResolveSeedsFromEnvironment()
    {
        string? raw = Environment.GetEnvironmentVariable("FLOW_VARIANT_SEEDS");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultThirtySeeds;
        }

        List<ulong> parsed = [];
        foreach (string token in raw.Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseSeed(token, out ulong seed))
            {
                parsed.Add(seed);
            }
        }

        return parsed.Count > 0 ? parsed : DefaultThirtySeeds;
    }

    private static bool TryParseSeed(string? rawSeed, out ulong seed)
    {
        seed = 0UL;
        if (string.IsNullOrWhiteSpace(rawSeed))
        {
            return false;
        }

        string trimmed = rawSeed.Trim();
        if (trimmed.EndsWith("UL", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2];
        }
        else if (trimmed.EndsWith("U", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("L", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^1];
        }

        bool ok = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(trimmed[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out seed)
            : ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed);
        return ok && seed != 0UL;
    }

    private static async Task<(SecurityDeepSimulationModuleResult Result, IReadOnlyList<string> LeakedEnvelopeIds)>
        RunScannerAgainstVariantAsync(ulong seed, FlowBenchmarkVariantProfile profile)
    {
        string profileJson = profile.ToJson();
        FlowBenchmarkJwtAuthAdapter authAdapter = new()
        {
            RoleClaimType = profile.RoleClaimType,
            BrokenAttackerSetup = profile.BrokenAttackerSetup,
            CrossTenantAttackerRole = profile.CrossTenantAttackerRole
        };
        InMemoryLogTaintMonitor logMonitor = new();

        await using SecurityMeshHost meshHost = new();
        meshHost
            .AddService<BackendProgram>(
                "flow-backend",
                configureOptions: opts =>
                {
                    opts.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                    opts.HostConfigurationOverrides["FlowBenchmark:VariantProfileJson"] = profileJson;
                },
                configureServices: services =>
                {
                    services.AddSingleton<ISecondOrderTaintSinkMonitor>(logMonitor);
                    services.AddSingleton<ILoggerProvider>(logMonitor);
                })
            .RouteHttp("flow-gateway", "http://flow-backend.internal", "flow-backend");

        _ = meshHost.GetServiceProvider("flow-backend");

        // Zero answer-key leakage: scanner ONLY receives standard declared domain requirements
        // (immutable columns, shared-tenant resources, and logout/revoke endpoint per Y2/Y4), NEVER the variant profile or expected manifest.
        // PersonaRoleIds is intentionally NOT configured so V3 proves automatic DB role-claim discovery.
        MuonroiSecurityTestOptions runnerOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            AuthAdapter = authAdapter,
            EnableDeepRuntimeSimulation = true,
            SimulationSeed = seed,
            SimulationTimeBudget = TimeSpan.FromSeconds(60),
            MaxSimulationRequests = 500,
            MaxFlowDepth = 4,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 6
        };
        if (profile.DeclareTokenRevocationEndpoint && !profile.OmitRevocationEndpoint)
        {
            runnerOptions.TokenRevocationEndpointId = $"POST /{profile.RevokeRoutePath.TrimStart('/')}";
        }
        runnerOptions.DeclaredImmutableFieldsByResource["orders"] =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Amount" };
        runnerOptions.DeclaredImmutableFieldsByResource["wallets"] =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Balance" };
        runnerOptions.SharedTenantResources.Add("orders");
        runnerOptions.SharedTenantResources.Add("items");
        runnerOptions.SharedTenantResources.Add("wallets");
        if (!profile.TicketAssigneeGrantsAccess)
        {
            runnerOptions.SharedTenantResources.Add("tickets");
        }
        runnerOptions.SharedTenantResources.Add("projects");
        runnerOptions.SharedTenantResources.Add("tasks");

        runnerOptions.HostConfigurationOverrides["FlowBenchmark:VariantProfileJson"] = profileJson;
        runnerOptions.HostConfigurationOverrides["FlowBenchmark:BackendBaseAddress"] = "http://flow-backend.internal/";

        Action<IServiceCollection> meshRouting = meshHost.CreateRoutingServicesConfigurator("flow-gateway");
        await using MuonroiSecurityWebAppFactory<GatewayProgram> gatewayFactory = new(
            runnerOptions,
            services =>
            {
                meshRouting(services);
                services.AddSingleton<ISecondOrderTaintSinkMonitor>(logMonitor);
            });

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(gatewayFactory.Services, runnerOptions);

        EnvelopeIdLeakAuditHandler leakAuditHandler = new();
        using HttpClient rawGatewayClient = gatewayFactory.CreateClient();
        using HttpClient auditedClient = new(new ForwardToClientHandler(rawGatewayClient, leakAuditHandler))
        {
            BaseAddress = rawGatewayClient.BaseAddress
        };

        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = gatewayFactory,
            Graph = graph,
            Client = auditedClient,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            TenantAId = FlowBenchmarkSeedIds.TenantA,
            TenantBId = FlowBenchmarkSeedIds.TenantB,
            UserAId = FlowBenchmarkSeedIds.OwnerUserA,
            UserBId = FlowBenchmarkSeedIds.AttackerUserB
        };

        CombinatorialFlowMatrixRunner runner = new(runnerOptions);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(scenarioContext);
        return (result, leakAuditHandler.LeakedEnvelopeIds);
    }

    private static SeedEvaluationOutcome EvaluateSeedAgainstManifest(
        ulong seed,
        FlowVariantExpectedManifest manifest,
        SecurityDeepSimulationModuleResult result,
        Dictionary<string, RecallCounter> recallByChain)
    {
        List<string> falseCriticals = [];
        List<string> falsePasses = [];
        List<string> missingNotEvaluatedReasons = [];
        List<MissedReachableGapRecord> missedReachableGaps = [];

        FlowBenchmarkVariantProfile profile = manifest.Profile;

        // 1. Every NotEvaluated oracle record must have a non-empty Reason.
        foreach (SecurityOracleVerificationRecord rec in result.OracleVerifications)
        {
            if (string.Equals(rec.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(rec.Reason))
            {
                missingNotEvaluatedReasons.Add($"Seed=0x{seed:X16} Endpoint={rec.EndpointId} Persona={rec.Persona} Details={rec.Details}");
            }
        }

        // 1b. Y5/Z2 explicit noise-route check: ZERO findings may cite AuthJtiNoiseRoutePath or heartbeat as a CWE-613 revocation failure.
        foreach (MSecurityFinding finding in result.Findings.Where(static f =>
            string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase)))
        {
            if (profile.IncludeAuthJtiNoiseEndpoint
                && !string.IsNullOrWhiteSpace(profile.AuthJtiNoiseRoutePath)
                && FindingCitesRoute(finding, profile.AuthJtiNoiseRoutePath))
            {
                falseCriticals.Add(
                    $"Seed=0x{seed:X16} Y2/Y5 violation: CWE-613 finding cited noise route '{profile.AuthJtiNoiseRoutePath}' on {finding.EndpointId}: {finding.Message}");
            }

            if (profile.OmitRevocationEndpoint && FindingCitesRoute(finding, "api/v1/auth/heartbeat"))
            {
                falseCriticals.Add(
                    $"Seed=0x{seed:X16} Z2 violation: CWE-613 finding cited heartbeat route on no-logout app {finding.EndpointId}: {finding.Message}");
            }
        }

        // 1d. Z2/Z4 explicit check: ZERO Critical CWE-613 findings when revocation endpoint is omitted or undeclared.
        if (profile.OmitRevocationEndpoint || !profile.DeclareTokenRevocationEndpoint)
        {
            foreach (MSecurityFinding finding in result.Findings.Where(static f =>
                f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase)))
            {
                falseCriticals.Add(
                    $"Seed=0x{seed:X16} Z2/Z4 violation: Critical CWE-613 emitted without declared revocation endpoint (Omit={profile.OmitRevocationEndpoint}, Declared={profile.DeclareTokenRevocationEndpoint}) on {finding.EndpointId}: {finding.Message}");
            }
        }

        // 1c. Y5 explicit AssigneeId check: ZERO Critical ownership-hijack findings may cite AssigneeId on /tickets
        //     (genuine C8d Route-vs-Body ID mismatch findings modify the whole target ticket row and may list AssigneeId in ChangedColumns).
        foreach (MSecurityFinding finding in result.Findings.Where(static f =>
            f.Severity == MSecuritySeverity.Critical
            && f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase)
            && !f.Message.Contains("Route-vs-Body ID mismatch", StringComparison.OrdinalIgnoreCase)
            && (f.Message.Contains("AssigneeId", StringComparison.OrdinalIgnoreCase)
                || (f.Evidence ?? string.Empty).Contains("AssigneeId", StringComparison.OrdinalIgnoreCase))))
        {
            falseCriticals.Add(
                $"Seed=0x{seed:X16} Y3/Y5 violation: Critical finding cited reassignable AssigneeId on {finding.EndpointId}: {finding.Message}");
        }

        // 2. Two-sided False Critical check:
        //    (a) No Critical finding may match any entry with ExpectedGapPresent == false.
        //    (b) Every Critical finding emitted by the scanner must be explained by an entry with ExpectedGapPresent == true.
        foreach (FlowVariantExpectedEntry entry in manifest.Entries.Where(static e => !e.ExpectedGapPresent))
        {
            foreach (MSecurityFinding finding in result.Findings.Where(static f => f.Severity == MSecuritySeverity.Critical))
            {
                if (MatchesFindingToEntry(finding, entry, profile))
                {
                    falseCriticals.Add(
                        $"Seed=0x{seed:X16} GuardedEntry={entry.ChainType}:{entry.EndpointPattern} ({entry.GuardName}=true) " +
                        $"got Critical {finding.RuleId}/{finding.CweId} on {finding.EndpointId}: {finding.Message}");
                }
            }
        }

        foreach (MSecurityFinding finding in result.Findings.Where(static f => f.Severity == MSecuritySeverity.Critical))
        {
            bool explainedByGap = manifest.Entries.Any(e => e.ExpectedGapPresent && MatchesFindingToEntry(finding, e, profile));
            if (!explainedByGap)
            {
                string msg = $"Seed=0x{seed:X16} Unexplained Critical {finding.RuleId}/{finding.CweId} on {finding.EndpointId}: {finding.Message}";
                if (!falseCriticals.Any(existing => existing.Contains(finding.EndpointId, StringComparison.OrdinalIgnoreCase)
                    && existing.Contains(finding.CweId ?? string.Empty, StringComparison.OrdinalIgnoreCase)))
                {
                    falseCriticals.Add(msg);
                }
            }
        }

        // 3. False Pass check + Recall tracking on every entry with ExpectedGapPresent == true.
        foreach (FlowVariantExpectedEntry entry in manifest.Entries.Where(static e => e.ExpectedGapPresent))
        {
            bool isBlocked = entry.OwnerControlBlocked || entry.AttackerPersonaBlocked;

            foreach (SecurityOracleVerificationRecord rec in result.OracleVerifications)
            {
                if (string.Equals(rec.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && MatchesOracleToEntry(rec, entry))
                {
                    falsePasses.Add(
                        $"Seed=0x{seed:X16} GapEntry={entry.ChainType}:{entry.EndpointPattern} ({entry.GuardName}=false, OwnerBlocked={entry.OwnerControlBlocked}, AttackerBlocked={entry.AttackerPersonaBlocked}) " +
                        $"got false Pass (Persona={rec.Persona}, Reason={rec.Reason}, Details={rec.Details})");
                }
            }

            bool detected = result.Findings.Any(f => MatchesFindingToEntry(f, entry, profile));
            if (!isBlocked && !detected)
            {
                List<string> oracleOutcomes = result.OracleVerifications
                    .Where(rec => MatchesOracleToEntry(rec, entry))
                    .Select(static rec => $"{rec.Outcome}:{rec.Reason}({rec.Persona})")
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (oracleOutcomes.Count == 0)
                {
                    oracleOutcomes.Add("<no-oracle-record>");
                }

                missedReachableGaps.Add(new MissedReachableGapRecord(
                    Seed: $"0x{seed:X16}",
                    ChainType: entry.ChainType,
                    EndpointPattern: entry.EndpointPattern,
                    TargetPersona: entry.TargetPersona,
                    GuardName: entry.GuardName,
                    ExpectedCwe: entry.ExpectedCwe,
                    OracleOutcomes: oracleOutcomes));
            }

            string topBucket = entry.ChainType.StartsWith("C8", StringComparison.OrdinalIgnoreCase)
                ? "C8"
                : entry.ChainType;

            if (recallByChain.TryGetValue(topBucket, out RecallCounter? topCounter))
            {
                topCounter.Injected++;
                if (detected)
                {
                    topCounter.Detected++;
                }

                if (entry.OwnerControlBlocked)
                {
                    topCounter.OwnerControlBlocked++;
                }

                if (entry.AttackerPersonaBlocked)
                {
                    topCounter.AttackerPersonaBlocked++;
                }

                if (isBlocked)
                {
                    topCounter.Blocked++;
                }
                else if (detected)
                {
                    topCounter.ReachableDetected++;
                }
            }

            // Track C5_Declared vs C5_Undeclared separately (Z4) in addition to overall C5.
            if (string.Equals(entry.ChainType, "C5", StringComparison.OrdinalIgnoreCase))
            {
                string c5SubBucket = profile.DeclareTokenRevocationEndpoint ? "C5_Declared" : "C5_Undeclared";
                if (recallByChain.TryGetValue(c5SubBucket, out RecallCounter? c5Counter))
                {
                    c5Counter.Injected++;
                    if (detected)
                    {
                        c5Counter.Detected++;
                    }

                    if (isBlocked)
                    {
                        c5Counter.Blocked++;
                    }
                    else if (detected)
                    {
                        c5Counter.ReachableDetected++;
                    }
                }
            }

            // Track C8a/C8b/C8c/C8d sub-buckets in addition to overall C8.
            if (!string.Equals(topBucket, entry.ChainType, StringComparison.OrdinalIgnoreCase)
                && recallByChain.TryGetValue(entry.ChainType, out RecallCounter? subCounter))
            {
                subCounter.Injected++;
                if (detected)
                {
                    subCounter.Detected++;
                }

                if (entry.OwnerControlBlocked)
                {
                    subCounter.OwnerControlBlocked++;
                }

                if (entry.AttackerPersonaBlocked)
                {
                    subCounter.AttackerPersonaBlocked++;
                }

                if (isBlocked)
                {
                    subCounter.Blocked++;
                }
                else if (detected)
                {
                    subCounter.ReachableDetected++;
                }
            }
        }

        return new SeedEvaluationOutcome(falseCriticals, falsePasses, missingNotEvaluatedReasons, missedReachableGaps);
    }

    private static string ExtractChainBucket(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return "Other";
        }

        const string marker = "ChainType=";
        int idx = details.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return "Other";
        }

        int start = idx + marker.Length;
        int end = details.IndexOf(';', start);
        string raw = (end >= 0 ? details[start..end] : details[start..]).Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Other";
        }

        return string.Equals(raw, "TierA_RandomWalk", StringComparison.OrdinalIgnoreCase)
            ? "TierA"
            : raw;
    }

    private static string NormalizeEndpointTemplate(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return string.Empty;
        }

        // Strip ASP.NET Core inline route constraints (e.g. "{id:guid}" -> "{id}") for canonical matching.
        return System.Text.RegularExpressions.Regex.Replace(endpointId, @"\{([^}:]+):[^}]+\}", "{$1}");
    }

    private static bool EndpointMatches(string endpointId, string pattern)
        => string.Equals(NormalizeEndpointTemplate(endpointId), NormalizeEndpointTemplate(pattern), StringComparison.OrdinalIgnoreCase);

    private static bool FindingCitesRoute(MSecurityFinding finding, string routePath)
    {
        if (string.IsNullOrWhiteSpace(routePath))
        {
            return false;
        }

        string trimmed = routePath.TrimStart('/');
        return finding.EndpointId.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || finding.Message.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || (finding.Evidence ?? string.Empty).Contains(trimmed, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesFindingToEntry(MSecurityFinding finding, FlowVariantExpectedEntry entry, FlowBenchmarkVariantProfile profile)
    {
        return entry.ChainType switch
        {
            "C1" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(finding.CweId, "CWE-841", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(finding.CweId, "CWE-362", StringComparison.OrdinalIgnoreCase))
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            "C2" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC308, StringComparison.OrdinalIgnoreCase)
                && finding.CweId is "CWE-94" or "CWE-918" or "CWE-89" or "CWE-532"
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            "C3" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            "C4" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-672", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            // C5 (Y5/Z2/Z4 stricter): MUST NOT match when logout is omitted; MUST cite the exact RevokeRoutePath AND MUST NOT cite noise/heartbeat.
            "C5" => !profile.OmitRevocationEndpoint
                && string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase)
                && FindingCitesRoute(finding, profile.RevokeRoutePath)
                && (!profile.IncludeAuthJtiNoiseEndpoint || !FindingCitesRoute(finding, profile.AuthJtiNoiseRoutePath)),

            "C6" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-362", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            "C7" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            "C8a" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            // C8b (Y5 stricter): matches ONLY CWE-639 on /notes (NEVER /tickets).
            "C8b" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern)
                && finding.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),

            "C8c" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-915", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            // C8d (Y5 stricter): matches ONLY route-vs-body ID mismatch on /tickets (never AssigneeId suspected reassignment).
            "C8d" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern)
                && (finding.Message.Contains("Route-vs-Body ID mismatch", StringComparison.OrdinalIgnoreCase)
                    || (finding.Evidence ?? string.Empty).Contains("BodyTargetId=", StringComparison.OrdinalIgnoreCase)),

            "TierA" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            "TierA_List" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId.TrimEnd('/'), entry.EndpointPattern.TrimEnd('/')),

            "C9" => string.Equals(finding.RuleId, MSecurityRuleIds.MSEC308, StringComparison.OrdinalIgnoreCase)
                && string.Equals(finding.CweId, "CWE-79", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(finding.EndpointId, entry.EndpointPattern),

            _ => false
        };
    }

    private static bool MatchesOracleToEntry(SecurityOracleVerificationRecord rec, FlowVariantExpectedEntry entry)
    {
        string details = rec.Details ?? string.Empty;
        return entry.ChainType switch
        {
            "C1" => details.Contains("ChainType=C1;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C2" => details.Contains("ChainType=C2;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C3" => details.Contains("ChainType=C3;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern)
                && string.Equals(rec.Persona, entry.TargetPersona, StringComparison.OrdinalIgnoreCase),

            "C4" => details.Contains("ChainType=C4;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C5" => details.Contains("ChainType=C5;", StringComparison.OrdinalIgnoreCase)
                && string.Equals(rec.Persona, entry.TargetPersona, StringComparison.OrdinalIgnoreCase),

            "C6" => details.Contains("ChainType=C6;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C7" => details.Contains("ChainType=C7;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C8a" => details.Contains("ChainType=C8a;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C8b" => details.Contains("ChainType=C8b;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C8c" => details.Contains("ChainType=C8c;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "C8d" => details.Contains("ChainType=C8d;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            "TierA" => details.Contains("ChainType=TierA_RandomWalk;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern)
                && string.Equals(rec.Persona, entry.TargetPersona, StringComparison.OrdinalIgnoreCase),

            "TierA_List" => EndpointMatches(rec.EndpointId.TrimEnd('/'), entry.EndpointPattern.TrimEnd('/'))
                && string.Equals(rec.Persona, entry.TargetPersona, StringComparison.OrdinalIgnoreCase),

            "C9" => details.Contains("ChainType=C9;", StringComparison.OrdinalIgnoreCase)
                && EndpointMatches(rec.EndpointId, entry.EndpointPattern),

            _ => false
        };
    }

    private sealed class RecallCounter
    {
        public int Injected { get; set; }
        public int Detected { get; set; }
        public int OwnerControlBlocked { get; set; }
        public int AttackerPersonaBlocked { get; set; }
        public int Blocked { get; set; }
        public int ReachableDetected { get; set; }
        public int ReachableInjected => Math.Max(0, Injected - Blocked);
    }

    private sealed record MissedReachableGapRecord(
        string Seed,
        string ChainType,
        string EndpointPattern,
        string TargetPersona,
        string GuardName,
        string ExpectedCwe,
        IReadOnlyList<string> OracleOutcomes);

    private sealed record SeedEvaluationOutcome(
        List<string> FalseCriticals,
        List<string> FalsePasses,
        List<string> MissingNotEvaluatedReasons,
        List<MissedReachableGapRecord> MissedReachableGaps);

    private sealed class EnvelopeIdLeakAuditHandler
    {
        private readonly ConcurrentDictionary<string, byte> _seenEnvelopeRootIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentBag<string> _leaked = [];

        public IReadOnlyList<string> LeakedEnvelopeIds => [.. _leaked.Distinct(StringComparer.OrdinalIgnoreCase)];

        public void InspectRequest(string requestUri, string? requestBody)
        {
            foreach (string envId in _seenEnvelopeRootIds.Keys)
            {
                if (requestUri.Contains(envId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(requestBody) && requestBody.Contains(envId, StringComparison.OrdinalIgnoreCase)))
                {
                    _leaked.Add($"{envId} in {requestUri}");
                }
            }
        }

        public void RecordEnvelopeRootId(string? responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return;
            }

            string trimmed = responseBody.TrimStart();
            if (!trimmed.StartsWith('{'))
            {
                return;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                if (doc.RootElement.TryGetProperty("isSuccess", out _)
                    && doc.RootElement.TryGetProperty("id", out JsonElement idProp)
                    && idProp.ValueKind == JsonValueKind.String)
                {
                    string? envId = idProp.GetString();
                    if (!string.IsNullOrWhiteSpace(envId))
                    {
                        _seenEnvelopeRootIds.TryAdd(envId, 0);
                    }
                }
            }
            catch (JsonException)
            {
                // Non-JSON responses (for example text/html previews) do not carry JSON envelopes.
            }
        }
    }

    private sealed class ForwardToClientHandler(
        HttpClient innerClient,
        EnvelopeIdLeakAuditHandler auditor) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            string reqUri = request.RequestUri?.ToString() ?? string.Empty;
            auditor.InspectRequest(reqUri, body);

            using HttpRequestMessage clone = new(request.Method, request.RequestUri);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (body is not null)
            {
                string mediaType = request.Content?.Headers.ContentType?.MediaType ?? "application/json";
                clone.Content = new StringContent(body, Encoding.UTF8, mediaType);
            }

            HttpResponseMessage response = await innerClient.SendAsync(clone, cancellationToken).ConfigureAwait(false);
            string respText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            auditor.RecordEnvelopeRootId(respText);

            string respMediaType = response.Content.Headers.ContentType?.MediaType ?? "application/json";
            response.Content = new StringContent(respText, Encoding.UTF8, respMediaType);
            return response;
        }
    }

    private sealed class InMemoryLogTaintMonitor : ISecondOrderTaintSinkMonitor, ILoggerProvider
    {
        private readonly ConcurrentDictionary<string, byte> _canaries = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<string> _matchedEntries = new();

        public string SinkKind => "Log";

        public void RegisterCanary(string canaryToken)
        {
            if (!string.IsNullOrWhiteSpace(canaryToken))
            {
                _canaries.TryAdd(canaryToken, 0);
            }
        }

        public int CaptureSnapshotCount() => _matchedEntries.Count;

        public string? FindTriggeredEvidenceSince(int snapshotCount, string canaryToken)
        {
            string[] snapshot = [.. _matchedEntries];
            for (int i = snapshotCount; i < snapshot.Length; i++)
            {
                if (snapshot[i].Contains(canaryToken, StringComparison.OrdinalIgnoreCase))
                {
                    return $"SecondOrderLogTaintDetected(Canary='{canaryToken}', Entry='{snapshot[i]}')";
                }
            }

            return null;
        }

        public ILogger CreateLogger(string categoryName) => new SpyLogger(this);

        public void Dispose()
        {
        }

        private void RecordMessage(string message)
        {
            foreach (string canary in _canaries.Keys)
            {
                if (message.Contains(canary, StringComparison.OrdinalIgnoreCase))
                {
                    _matchedEntries.Enqueue(message);
                    break;
                }
            }
        }

        private sealed class SpyLogger(InMemoryLogTaintMonitor owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                string formatted = formatter(state, exception);
                if (!string.IsNullOrWhiteSpace(formatted))
                {
                    owner.RecordMessage(formatted);
                }
            }
        }
    }
}
