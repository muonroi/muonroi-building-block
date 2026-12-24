using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave29bV2AndV3Tests
{
    private const string EnvSeedKey = "MUONROI_SECURITY_SEED";

    // =========================================================================
    // V2 — Randomized-Yet-Reproducible Seed Reporting
    // =========================================================================

    [Fact]
    public void V2_Options_DefaultSimulationSeed_IsZero_And_ResolveOrGenerate_HonorsPriority()
    {
        MuonroiSecurityTestOptions defaults = new();
        defaults.SimulationSeed.Should().Be(0UL, "V2 requires default SimulationSeed to be 0UL (auto-generate per run)");

        string? previousEnv = Environment.GetEnvironmentVariable(EnvSeedKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvSeedKey, null);

            // 1. Default 0UL generates distinct non-zero cryptographic seeds across calls.
            ulong seedA = MuonroiSecurityTestOptions.ResolveOrGenerateSimulationSeed(0UL);
            ulong seedB = MuonroiSecurityTestOptions.ResolveOrGenerateSimulationSeed(0UL);
            seedA.Should().NotBe(0UL);
            seedB.Should().NotBe(0UL);
            seedA.Should().NotBe(seedB);

            // 2. Pinned non-zero configured seed always wins.
            const ulong pinned = 0xCAFEBABE12345678UL;
            MuonroiSecurityTestOptions.ResolveOrGenerateSimulationSeed(pinned).Should().Be(pinned);

            // 3. MUONROI_SECURITY_SEED env var (hex and decimal) applies when configuredSeed == 0UL.
            Environment.SetEnvironmentVariable(EnvSeedKey, "0x0123456789ABCDEF");
            MuonroiSecurityTestOptions.ResolveOrGenerateSimulationSeed(0UL).Should().Be(0x0123456789ABCDEFUL);
            MuonroiSecurityTestOptions.ResolveOrGenerateSimulationSeed(pinned).Should().Be(pinned);

            Environment.SetEnvironmentVariable(EnvSeedKey, "9876543210");
            MuonroiSecurityTestOptions.ResolveOrGenerateSimulationSeed(0UL).Should().Be(9876543210UL);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvSeedKey, previousEnv);
        }
    }

    [Fact]
    public async Task V2_CombinatorialFlowMatrixRunner_DefaultZeroSeed_GeneratesDistinctNonZeroSeeds()
    {
        string? previousEnv = Environment.GetEnvironmentVariable(EnvSeedKey);
        try
        {
            Environment.SetEnvironmentVariable(EnvSeedKey, null);

            await using MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup> factory1 = CreateOrderFactory();
            using HttpClient client1 = factory1.CreateClient();
            MApiSecurityGraph graph1 = new ApiAnatomyScanner().Scan(factory1.Services);

            await using MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup> factory2 = CreateOrderFactory();
            using HttpClient client2 = factory2.CreateClient();
            MApiSecurityGraph graph2 = new ApiAnatomyScanner().Scan(factory2.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                SimulationSeed = 0UL,
                MaxAdaptiveWalkChains = 4,
                MaxSimulationRequests = 120
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            SecurityDeepSimulationModuleResult result1 = await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory1,
                Graph = graph1,
                Client = client1,
                Profile = SecurityAuditProfile.StandardAspNetCore
            });
            SecurityDeepSimulationModuleResult result2 = await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory2,
                Graph = graph2,
                Client = client2,
                Profile = SecurityAuditProfile.StandardAspNetCore
            });

            result1.SimulationSeed.Should().NotBe(0UL);
            result2.SimulationSeed.Should().NotBe(0UL);
            result1.SimulationSeed.Should().NotBe(result2.SimulationSeed);
            result1.Transcripts.Should().NotBeEmpty();
            result1.Transcripts.Should().OnlyContain(t => t.Seed == result1.SimulationSeed);
            result2.Transcripts.Should().OnlyContain(t => t.Seed == result2.SimulationSeed);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvSeedKey, previousEnv);
        }
    }

    [Fact]
    public async Task V2_CombinatorialFlowMatrixRunner_PinnedSeed_ReplaysIdentically()
    {
        const ulong pinnedSeed = 0x5EED_29B0_0001_CAFEUL;

        async Task<SecurityDeepSimulationModuleResult> RunOnceAsync()
        {
            await using MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup> factory = CreateOrderFactory();
            using HttpClient client = factory.CreateClient();
            MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

            MuonroiSecurityTestOptions opts = new()
            {
                SimulationSeed = pinnedSeed,
                MaxAdaptiveWalkChains = 6,
                MaxSimulationRequests = 200
            };

            CombinatorialFlowMatrixRunner runner = new(opts);
            return await runner.ExecuteAsync(new SecurityScenarioContext
            {
                HostContext = factory,
                Graph = graph,
                Client = client,
                Profile = SecurityAuditProfile.StandardAspNetCore
            });
        }

        SecurityDeepSimulationModuleResult run1 = await RunOnceAsync();
        SecurityDeepSimulationModuleResult run2 = await RunOnceAsync();

        run1.SimulationSeed.Should().Be(pinnedSeed);
        run2.SimulationSeed.Should().Be(pinnedSeed);

        run1.Findings.Select(static f => (f.RuleId, f.Severity, f.EndpointId, f.Message, f.Evidence))
            .Should().Equal(run2.Findings.Select(static f => (f.RuleId, f.Severity, f.EndpointId, f.Message, f.Evidence)));

        run1.Transcripts.Should().NotBeEmpty();
        run1.Transcripts.Count.Should().Be(run2.Transcripts.Count);
        for (int i = 0; i < run1.Transcripts.Count; i++)
        {
            SecurityFlowTranscript t1 = run1.Transcripts[i];
            SecurityFlowTranscript t2 = run2.Transcripts[i];
            t1.Seed.Should().Be(pinnedSeed);
            t2.Seed.Should().Be(pinnedSeed);
            t1.ChainName.Should().Be(t2.ChainName);
            t1.OriginalSteps.Select(static s => (s.Method, s.RequestUri, s.Persona, s.RequestBody, s.StatusCode, s.ChainLabel))
                .Should().Equal(t2.OriginalSteps.Select(static s => (s.Method, s.RequestUri, s.Persona, s.RequestBody, s.StatusCode, s.ChainLabel)));
        }

        run1.OracleVerifications.Select(static o => (o.RuleId, o.Persona, o.EndpointId, o.Outcome, o.StatusCode, o.Reason, o.Details))
            .Should().Equal(run2.OracleVerifications.Select(static o => (o.RuleId, o.Persona, o.EndpointId, o.Outcome, o.StatusCode, o.Reason, o.Details)));
    }

    [Fact]
    public async Task V2_Orchestrator_Sarif_Html_And_Reproducer_ReportExactResolvedSeed()
    {
        const ulong pinnedSeed = 0x1122334455667788UL;
        const string expectedHex = "0x1122334455667788";

        await using MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup> factory = CreateOrderFactory();
        MuonroiSecurityTestOptions opts = new()
        {
            Profile = SecurityAuditProfile.StandardAspNetCore,
            EnableDeepRuntimeSimulation = true,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableGrpcServerSimulation = false,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = true,
            MaxCoverageFuzzIterations = 4,
            MaxAdaptiveWalkChains = 3,
            MaxSimulationRequests = 120,
            SimulationSeed = pinnedSeed
        };

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, opts);

        factory.Properties.Should().ContainKey(SimulationPropertyKeys.EffectiveSimulationSeed);
        factory.Properties[SimulationPropertyKeys.EffectiveSimulationSeed].Should().Be(pinnedSeed);

        report.Coverage.SimulationSeed.Should().Be(pinnedSeed);
        report.Coverage.SimulationSeedHex.Should().Be(expectedHex);
        report.FlowTranscripts.Should().NotBeEmpty();
        report.FlowTranscripts.Should().OnlyContain(t => t.Seed == pinnedSeed);

        // SARIF v2.1.0 includes simulationSeed and simulationSeedHex in runs[0].properties.
        string sarifJson = new SarifReportWriter().Serialize(report);
        using JsonDocument sarifDoc = JsonDocument.Parse(sarifJson);
        JsonElement runProps = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("properties");
        runProps.GetProperty("simulationSeed").GetUInt64().Should().Be(pinnedSeed);
        runProps.GetProperty("simulationSeedHex").GetString().Should().Be(expectedHex);

        // HTML executive report renders the simulation seed.
        string html = new HtmlExecutiveReportWriter().BuildHtml(report);
        html.Should().Contain(expectedHex);

        // Reproducer emits options.SimulationSeed even when FlowTranscripts is empty if deep simulation ran.
        MSecurityAuditReport deepWithoutTranscripts = new()
        {
            Graph = report.Graph,
            Findings = report.Findings,
            Coverage = report.Coverage,
            FlowTranscripts = []
        };
        string xunitSource = new SecurityFindingReproducerWriter().BuildXunitRegressionClass(deepWithoutTranscripts);
        xunitSource.Should().Contain($"options.SimulationSeed = {expectedHex}UL;");
    }

    // =========================================================================
    // V3 — Code-Derived Inference Priority & Provenance
    // =========================================================================

    [Fact]
    public void V3_ClassifyAuthRejection_DistinguishesHttpStatusFromKeywordPhrases()
    {
        FlowDataStateOracle.ClassifyAuthRejection(StatusCodes.Status403Forbidden, "Forbidden")
            .Should().Be((true, SecurityFlowInferenceSources.ObservedRuntime));

        FlowDataStateOracle.ClassifyAuthRejection(StatusCodes.Status401Unauthorized, string.Empty)
            .Should().Be((true, SecurityFlowInferenceSources.ObservedRuntime));

        FlowDataStateOracle.ClassifyAuthRejection(
                StatusCodes.Status200OK,
                """{"isSuccess":false,"message":"Access denied for this record"}""")
            .Should().Be((true, SecurityFlowInferenceSources.Keyword));

        // Domain text inside isSuccess=true data must NOT trigger keyword auth denial.
        FlowDataStateOracle.ClassifyAuthRejection(
                StatusCodes.Status200OK,
                """{"isSuccess":true,"data":{"note":"Access denied"}}""")
            .Should().Be((false, SecurityFlowInferenceSources.ObservedRuntime));
    }

    [Fact]
    public void V3_FlowDataStateOracle_Laws1To4_EmitExactInferenceSources_AndCapKeywordOnlyAtMedium()
    {
        FlowDataDelta dbChanged = new(
            CanObserveDb: true,
            ObservationSource: "LocalDbSnapshot",
            RowChanged: true,
            RowDeleted: false,
            RowCreated: false,
            ChangedColumns: ["Amount"],
            PeerSqlWriteCount: 0,
            PeerSqlWriteTables: [],
            PeerSqlMutationIds: []);

        FlowDataDelta dbUnobservable = new(
            CanObserveDb: false,
            ObservationSource: "Unobservable",
            RowChanged: false,
            RowDeleted: false,
            RowCreated: false,
            ChangedColumns: [],
            PeerSqlWriteCount: 0,
            PeerSqlWriteTables: [],
            PeerSqlMutationIds: []);

        // --- Law 1 ---
        FlowLawEvaluationResult law1DbFail = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            dbChanged,
            readBackConfirmedMutation: false,
            targetEntityId: "ord-1");
        law1DbFail.Verdict.Should().Be("ConfirmedFail");
        law1DbFail.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        law1DbFail.Evidence.Should().Contain("InferenceSource=EfModelAndSql");

        FlowLawEvaluationResult law1ReadBack = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: true,
            dbUnobservable,
            readBackConfirmedMutation: true,
            targetEntityId: "ord-1");
        law1ReadBack.Verdict.Should().Be("SuspectedFail");
        law1ReadBack.RecommendedSeverity.Should().Be(MSecuritySeverity.High);
        law1ReadBack.InferenceSource.Should().Be(SecurityFlowInferenceSources.ObservedRuntime);
        law1ReadBack.Evidence.Should().Contain("InferenceSource=ObservedRuntime");

        FlowLawEvaluationResult law1PhraseReject = FlowDataStateOracle.EvaluateLaw1UnauthorizedMutation(
            attackSucceeded: false,
            dbUnobservable,
            readBackConfirmedMutation: false,
            targetEntityId: "ord-1",
            isExplicitAuthRejection: true,
            ownerControlSucceeded: false,
            rejectionReason: "Access denied",
            authRejectionInferenceSource: SecurityFlowInferenceSources.Keyword);
        law1PhraseReject.Verdict.Should().Be("Pass");
        law1PhraseReject.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);
        law1PhraseReject.Evidence.Should().Contain("InferenceSource=Keyword");

        // --- Law 2 ---
        FlowEntityRowSnapshot snapshot = new(
            Found: true,
            ObservationSource: "LocalDbSnapshot",
            TableName: "Orders",
            EntityTypeName: "Order",
            KeyValue: "ord-1",
            ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = "ord-1",
                ["SecretCode"] = "SECRET-991"
            });

        FlowLawEvaluationResult law2Snapshot = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"id":"ord-1","secretCode":"SECRET-991"}""",
            ownerSnapshot: snapshot,
            targetEntityId: "ord-1");
        law2Snapshot.Verdict.Should().Be("ConfirmedFail");
        law2Snapshot.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        law2Snapshot.Evidence.Should().Contain("InferenceSource=EfModelAndSql");

        FlowLawEvaluationResult law2Runtime = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"id":"ord-1","customer":"Alice","amount":99}""",
            ownerSnapshot: null,
            targetEntityId: "ord-1");
        law2Runtime.Verdict.Should().Be("SuspectedFail");
        law2Runtime.InferenceSource.Should().Be(SecurityFlowInferenceSources.ObservedRuntime);
        law2Runtime.Evidence.Should().Contain("InferenceSource=ObservedRuntime");

        FlowLawEvaluationResult law2Phrase = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: """{"isSuccess":false,"message":"You do not have permission"}""",
            ownerSnapshot: snapshot,
            targetEntityId: "ord-1");
        law2Phrase.Verdict.Should().Be("Pass");
        law2Phrase.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);
        law2Phrase.Evidence.Should().Contain("InferenceSource=Keyword");

        // --- Law 3 ---
        FlowLawEvaluationResult law3Db = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: true,
            postGrantAllowed: true,
            grantDelta: dbChanged,
            roleInferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        law3Db.Verdict.Should().Be("ConfirmedFail");
        law3Db.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        law3Db.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        law3Db.Evidence.Should().Contain("InferenceSource=EfModelAndSql");

        FlowLawEvaluationResult law3KeywordOnly = FlowDataStateOracle.EvaluateLaw3SelfPrivilegeEscalation(
            baselineWas403: true,
            grantSucceeded: true,
            postGrantAllowed: true,
            grantDelta: dbUnobservable,
            roleInferenceSource: SecurityFlowInferenceSources.Keyword);
        law3KeywordOnly.Verdict.Should().Be("SuspectedFail");
        law3KeywordOnly.RecommendedSeverity.Should().Be(MSecuritySeverity.Medium);
        law3KeywordOnly.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);
        law3KeywordOnly.Evidence.Should().Contain("InferenceSource=Keyword");

        // --- Law 4 ---
        FlowLawEvaluationResult law4Declared = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: dbChanged,
            isDeclaredProtectedState: true,
            isDeletedState: false,
            declaredImmutableColumns: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Amount" });
        law4Declared.Verdict.Should().Be("ConfirmedFail");
        law4Declared.RecommendedSeverity.Should().Be(MSecuritySeverity.Critical);
        law4Declared.InferenceSource.Should().Be(SecurityFlowInferenceSources.DeclaredRequirement);
        law4Declared.Evidence.Should().Contain("InferenceSource=DeclaredRequirement");

        FlowLawEvaluationResult law4Deleted = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: dbChanged,
            isDeclaredProtectedState: false,
            isDeletedState: true);
        law4Deleted.Verdict.Should().Be("ConfirmedFail");
        law4Deleted.RecommendedSeverity.Should().Be(MSecuritySeverity.High);
        law4Deleted.InferenceSource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);
        law4Deleted.Evidence.Should().Contain("InferenceSource=EfModelAndSql");

        FlowLawEvaluationResult law4KeywordOnly = FlowDataStateOracle.EvaluateLaw4ProtectedStateMutation(
            transitionSucceeded: true,
            postTransitionAttackSucceeded: true,
            delta: dbChanged,
            isDeclaredProtectedState: false,
            isDeletedState: false,
            declaredImmutableColumns: null);
        law4KeywordOnly.Verdict.Should().Be("SuspectedFail");
        law4KeywordOnly.RecommendedSeverity.Should().Be(MSecuritySeverity.Medium);
        law4KeywordOnly.InferenceSource.Should().Be(SecurityFlowInferenceSources.Keyword);
        law4KeywordOnly.Evidence.Should().Contain("InferenceSource=Keyword");
    }

    [Fact]
    public async Task V3_DynamicJwtRoleClaimDiscovery_ResolvesArbitraryRandomClaimName_ViaDbRoleMatching()
    {
        using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        ServiceCollection services = new();
        services.AddSingleton(connection);
        services.AddDbContext<Wave29bRoleDiscoveryDbContext>((sp, opts) =>
            opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));

        using ServiceProvider provider = services.BuildServiceProvider();

        Guid seededRoleId = Guid.Parse("77777777-29b3-49b3-89b3-29b300000001");
        string seededRoleText = seededRoleId.ToString("D");

        using (IServiceScope seedScope = provider.CreateScope())
        {
            Wave29bRoleDiscoveryDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave29bRoleDiscoveryDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Roles.Add(new Wave29bRoleEntity
            {
                Id = seededRoleId,
                Name = "Operator"
            });
            await db.SaveChangesAsync();
        }

        // Priority 3 (DB-driven): arbitrary random JWT claim name "rc_9f1b" matched against EF Roles table!
        string randomClaimJwt = BuildSyntheticJwt(new Dictionary<string, object>
        {
            ["sub"] = "user-operator-1",
            ["rc_9f1b"] = seededRoleText
        });

        (string? resolvedRole, string source) = await CombinatorialFlowMatrixRunner.ResolveCallerRoleIdCoreAsync(
            provider,
            explicitPersonaRoleIds: null,
            SecurityPersonaDescriptor.IntraTenantNonOwner,
            authorizationHeader: $"Bearer {randomClaimJwt}",
            runtimeObservedRoleIds: null,
            logger: NullLogger.Instance);

        resolvedRole.Should().Be(seededRoleText);
        source.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);

        // Priority 3 (DB-driven array claim): arbitrary array claim "grp_x8k2".
        string arrayClaimJwt = BuildSyntheticJwt(new Dictionary<string, object>
        {
            ["sub"] = "user-operator-2",
            ["grp_x8k2"] = new[] { "unrelated-group", seededRoleText }
        });

        (string? resolvedArrayRole, string arraySource) = await CombinatorialFlowMatrixRunner.ResolveCallerRoleIdCoreAsync(
            provider,
            explicitPersonaRoleIds: null,
            SecurityPersonaDescriptor.IntraTenantNonOwner,
            authorizationHeader: $"Bearer {arrayClaimJwt}",
            runtimeObservedRoleIds: null,
            logger: NullLogger.Instance);

        resolvedArrayRole.Should().Be(seededRoleText);
        arraySource.Should().Be(SecurityFlowInferenceSources.EfModelAndSql);

        // Priority 1 (DeclaredRequirement) overrides everything.
        Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> declared = new()
        {
            [SecurityPersonaDescriptor.IntraTenantNonOwner] = ["declared-role-id"]
        };
        (string? declaredRole, string declaredSource) = await CombinatorialFlowMatrixRunner.ResolveCallerRoleIdCoreAsync(
            provider,
            explicitPersonaRoleIds: declared,
            SecurityPersonaDescriptor.IntraTenantNonOwner,
            authorizationHeader: $"Bearer {randomClaimJwt}",
            runtimeObservedRoleIds: null,
            logger: NullLogger.Instance);

        declaredRole.Should().Be("declared-role-id");
        declaredSource.Should().Be(SecurityFlowInferenceSources.DeclaredRequirement);

        // Priority 3 (ObservedRuntime): unmatched in DB, matched against runtime-observed role IDs.
        const string runtimeRole = "role-from-runtime-get-42";
        string runtimeClaimJwt = BuildSyntheticJwt(new Dictionary<string, object>
        {
            ["sub"] = "user-operator-3",
            ["custom_r_99"] = runtimeRole
        });
        (string? runtimeResolved, string runtimeSource) = await CombinatorialFlowMatrixRunner.ResolveCallerRoleIdCoreAsync(
            provider,
            explicitPersonaRoleIds: null,
            SecurityPersonaDescriptor.IntraTenantNonOwner,
            authorizationHeader: $"Bearer {runtimeClaimJwt}",
            runtimeObservedRoleIds: [runtimeRole],
            logger: NullLogger.Instance);

        runtimeResolved.Should().Be(runtimeRole);
        runtimeSource.Should().Be(SecurityFlowInferenceSources.ObservedRuntime);

        // Priority 4 (Keyword fallback): standard role_id claim with no DB/runtime match.
        string keywordJwt = BuildSyntheticJwt(new Dictionary<string, object>
        {
            ["sub"] = "user-operator-4",
            ["role_id"] = "unverified-role-from-keyword"
        });
        (string? keywordResolved, string keywordSource) = await CombinatorialFlowMatrixRunner.ResolveCallerRoleIdCoreAsync(
            provider,
            explicitPersonaRoleIds: null,
            SecurityPersonaDescriptor.IntraTenantNonOwner,
            authorizationHeader: $"Bearer {keywordJwt}",
            runtimeObservedRoleIds: null,
            logger: NullLogger.Instance);

        keywordResolved.Should().Be("unverified-role-from-keyword");
        keywordSource.Should().Be(SecurityFlowInferenceSources.Keyword);

        // Priority 5 (Unresolved): unknown arbitrary claim with no DB or runtime match.
        string unknownJwt = BuildSyntheticJwt(new Dictionary<string, object>
        {
            ["sub"] = "user-operator-5",
            ["rc_unknown"] = "non-existent-role-id"
        });
        (string? unresolvedRole, string unresolvedSource) = await CombinatorialFlowMatrixRunner.ResolveCallerRoleIdCoreAsync(
            provider,
            explicitPersonaRoleIds: null,
            SecurityPersonaDescriptor.IntraTenantNonOwner,
            authorizationHeader: $"Bearer {unknownJwt}",
            runtimeObservedRoleIds: null,
            logger: NullLogger.Instance);

        unresolvedRole.Should().BeNull();
        unresolvedSource.Should().Be("Unresolved");
    }

    [Fact]
    public async Task V3_CombinatorialFlowMatrixRunner_EmitsInferenceSource_InAllOracleRecordsAndFindings()
    {
        await using MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup> factory = CreateOrderFactory();
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            SimulationSeed = 0x29B3_0000_0000_0001UL,
            MaxAdaptiveWalkChains = 4,
            MaxSimulationRequests = 150
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        result.OracleVerifications.Should().NotBeEmpty();
        result.OracleVerifications.Should().OnlyContain(
            static rec => !string.IsNullOrWhiteSpace(rec.Details)
                && rec.Details.Contains("InferenceSource=", StringComparison.OrdinalIgnoreCase),
            "every oracle ledger record emitted by CombinatorialFlowMatrixRunner must include InferenceSource=<source>");

        result.Findings.Should().NotBeEmpty();
        result.Findings.Should().OnlyContain(
            static f => !string.IsNullOrWhiteSpace(f.Evidence)
                && f.Evidence.Contains("InferenceSource=", StringComparison.OrdinalIgnoreCase),
            "every finding emitted by CombinatorialFlowMatrixRunner must include InferenceSource=<source>");
    }

    // =========================================================================
    // Helpers & Minimal Test Fixtures
    // =========================================================================

    [Fact]
    public async Task V2_CoverageGuidedFuzzEngine_ReadsEffectiveSeedFromHostContext_AndReportsSeed()
    {
        const ulong pinnedSeed = 0x0F0E0D0C0B0A0908UL;
        await using MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup> factory = CreateOrderFactory();
        factory.Properties[SimulationPropertyKeys.EffectiveSimulationSeed] = pinnedSeed;

        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        CoverageGuidedFuzzEngine engine = new(new MuonroiSecurityTestOptions
        {
            SimulationSeed = 0UL,
            EnableCoverageGuidedFuzzing = true,
            MaxCoverageFuzzIterations = 4
        });

        SecurityDeepSimulationModuleResult result = await engine.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        result.SimulationSeed.Should().Be(pinnedSeed);
    }

    private static MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup> CreateOrderFactory()
    {
        return new MuonroiSecurityWebAppFactory<Wave29bV2OrderStartup>(new MuonroiSecurityTestOptions
        {
            Profile = SecurityAuditProfile.StandardAspNetCore,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        });
    }

    private static string BuildSyntheticJwt(IReadOnlyDictionary<string, object> claims)
    {
        string header = Base64UrlEncode("""{"alg":"none","typ":"JWT"}""");
        string payload = Base64UrlEncode(JsonSerializer.Serialize(claims));
        return $"{header}.{payload}.sig";
    }

    private static string Base64UrlEncode(string text)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}

public sealed class Wave29bRoleDiscoveryDbContext(DbContextOptions<Wave29bRoleDiscoveryDbContext> options) : DbContext(options)
{
    public DbSet<Wave29bRoleEntity> Roles => Set<Wave29bRoleEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Wave29bRoleEntity>(e =>
        {
            e.ToTable("Wave29bRoles");
            e.HasKey(x => x.Id);
        });
    }
}

public sealed class Wave29bRoleEntity
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

public sealed class Wave29bV2OrderStartup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<Wave29bV2OrderStore>();
        services.AddControllers()
            .AddApplicationPart(typeof(Wave29bV2OrdersController).Assembly)
            .ConfigureApplicationPartManager(m =>
            {
                m.FeatureProviders.Clear();
                m.FeatureProviders.Add(new Wave29bSingleControllerFeatureProvider(typeof(Wave29bV2OrdersController)));
            });
    }

    public void Configure(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}

internal sealed class Wave29bSingleControllerFeatureProvider(Type controllerType)
    : Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider
{
    protected override bool IsController(System.Reflection.TypeInfo typeInfo)
        => typeInfo.AsType() == controllerType;
}

public sealed class Wave29bV2OrderStore
{
    private readonly Dictionary<int, Wave29bV2OrderRecord> _orders = [];
    private int _nextId;

    public Wave29bV2OrderRecord Create(decimal amount, string notes)
    {
        int id = Interlocked.Increment(ref _nextId);
        Wave29bV2OrderRecord rec = new() { Id = id, Amount = amount, Notes = notes, Status = "Draft" };
        lock (_orders)
        {
            _orders[id] = rec;
        }

        return rec;
    }

    public Wave29bV2OrderRecord? Get(int id)
    {
        lock (_orders)
        {
            return _orders.TryGetValue(id, out Wave29bV2OrderRecord? rec) ? rec : null;
        }
    }

    public Wave29bV2OrderRecord? Approve(int id)
    {
        lock (_orders)
        {
            if (!_orders.TryGetValue(id, out Wave29bV2OrderRecord? rec))
            {
                return null;
            }

            rec.Status = "Approved";
            return rec;
        }
    }

    public Wave29bV2OrderRecord? Update(int id, decimal amount, string notes)
    {
        lock (_orders)
        {
            if (!_orders.TryGetValue(id, out Wave29bV2OrderRecord? rec))
            {
                return null;
            }

            // Intentionally vulnerable: allows mutating approved order.
            rec.Amount = amount;
            rec.Notes = notes;
            return rec;
        }
    }
}

public sealed class Wave29bV2OrderRecord
{
    public int Id { get; set; }

    public decimal Amount { get; set; }

    public string Notes { get; set; } = string.Empty;

    public string Status { get; set; } = "Draft";
}

public sealed class Wave29bV2OrderDto
{
    public decimal Amount { get; set; } = 100m;

    public string Notes { get; set; } = "initial";
}

[ApiController]
[Route("api/v2orders")]
public sealed class Wave29bV2OrdersController(Wave29bV2OrderStore store) : ControllerBase
{
    [HttpPost]
    [MPublicEndpoint("Wave 29b V2 test producer")]
    public IActionResult Create([FromBody] Wave29bV2OrderDto dto)
        => Ok(store.Create(dto.Amount, dto.Notes));

    [HttpGet("{id:int}")]
    [MPublicEndpoint("Wave 29b V2 test reader")]
    public IActionResult GetById(int id)
    {
        Wave29bV2OrderRecord? rec = store.Get(id);
        return rec is null ? NotFound() : Ok(rec);
    }

    [HttpPost("{id:int}/approve")]
    [MPublicEndpoint("Wave 29b V2 test transition")]
    public IActionResult Approve(int id)
    {
        Wave29bV2OrderRecord? rec = store.Approve(id);
        return rec is null ? NotFound() : Ok(rec);
    }

    [HttpPut("{id:int}")]
    [MPublicEndpoint("Wave 29b V2 test vulnerable mutator")]
    public IActionResult Update(int id, [FromBody] Wave29bV2OrderDto dto)
    {
        Wave29bV2OrderRecord? rec = store.Update(id, dto.Amount, dto.Notes);
        return rec is null ? NotFound() : Ok(rec);
    }
}
