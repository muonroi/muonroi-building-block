using System.Collections.Concurrent;
using System.Text.Json;
using FlowBenchmark.GatewayApi;
using FlowBenchmark.Shared;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.FlowBenchmark.Tests;

public sealed class Wave29FlowBenchmarkE2ETests
{
    [Fact]
    public async Task VulnerableBuild_Catches_All_Six_Benchmark_Flow_Bugs_And_C1_Through_C9_With_Zero_EnvelopeId_Leaks()
    {
        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leakedEnvelopeIds) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        // R1: ZERO requests ever sent a FlowEnvelope<T>.id correlation GUID as an entity ID.
        leakedEnvelopeIds.Should().BeEmpty(
            "CombinatorialFlowMatrixRunner must never harvest or send a FlowEnvelope root correlation id as a domain entity identifier");

        // R6: Honest non-zero counters & per-chain-type breakdown across C1-C9 + TierA_RandomWalk.
        result.FlowChainsAttempted.Should().BeGreaterThan(0);
        result.FlowChainsCompleted.Should().BeGreaterThan(0);
        result.FlowChainsCompleted.Should().BeLessThanOrEqualTo(result.FlowChainsAttempted);
        result.FlowChainsEvaluated.Should().BeGreaterThan(0);
        result.FlowChainsExecuted.Should().Be(result.FlowChainsCompleted);
        result.OracleVerifications.Should().NotBeEmpty();

        foreach (string chainType in new[] { "C1", "C2", "C3", "C4", "C5", "C6", "C7", "C8", "C9", "TierA_RandomWalk" })
        {
            result.FlowChainsByType.Should().ContainKey(chainType);
            result.FlowChainsByType[chainType].Attempted.Should().BeGreaterThan(0, $"chain type {chainType} must actively run");
        }

        // R12: Runtime edge discovery recorded live edges.
        result.FlowGraphEdgesBySource.Should().ContainKey("Runtime");
        result.FlowGraphEdgesBySource["Runtime"].Should().BeGreaterThan(0, "Tier A must discover runtime dependency edges dynamically");

        // --- 6/6 Core Flow Bugs from Wave 29 Benchmark Spec ---

        // Bug 1 (C7): 403 -> Self-Grant Role Feature -> 200 on Secret Report.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-269"
                && f.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase),
            "Bug 1 (C7): self-privilege escalation must be caught");
        result.Transcripts.Should().Contain(
            static t => t.ChainName.StartsWith("C7:", StringComparison.Ordinal) && t.MinimalShrunkSteps.Count >= 3);

        // Bug 2 (C8a + R1 Producer-without-ID fallback): Documents upsert & delete by unauthorized persona.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.EndpointId.Contains("/documents/upsert", StringComparison.OrdinalIgnoreCase),
            "Bug 2 (C8a): unauthorized document upsert must be caught after R1 producer-without-ID resolution");
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.EndpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/documents/", StringComparison.OrdinalIgnoreCase),
            "Bug 2 (C8a): unauthorized document delete must be caught after R1 producer-without-ID resolution");

        // Bug 3 (C8b + C8c): Notes ownership hijack & privilege field injection.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "Bug 3 (C8b): ownership hijack via Read-Modify-Write on Notes must be caught");
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-915"
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "Bug 3 (C8c): privilege field injection on Notes must be caught");

        // Bug 4 (C8d): Tickets route ID != body ID mismatch.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase),
            "Bug 4 (C8d): route-vs-body ID mismatch on Tickets must be caught");
        result.Transcripts.Should().Contain(
            static t => t.ChainName.StartsWith("C8d:", StringComparison.Ordinal) && t.MinimalShrunkSteps.Count >= 2);

        // Bug 5 (Tier A 3-step): Export session Create -> Stage -> Cross-Tenant Download.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase),
            "Bug 5 (Tier A): 3-step export session disclosure must be caught");
        result.Transcripts.Should().Contain(
            static t => t.ChainName.StartsWith("TierA:", StringComparison.Ordinal)
                && t.EndpointId != null
                && t.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase)
                && t.MinimalShrunkSteps.Count == 3);

        // Bug 6 (C9 Stored XSS): Banner HTML preview & Article rich-text render unescaped, while JSON GetById is NOT flagged.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308
                && f.CweId == "CWE-79"
                && f.EndpointId.Contains("/banners/", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/preview", StringComparison.OrdinalIgnoreCase),
            "Bug 6 (C9): unescaped HTML preview on Banners must be caught");
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308
                && f.CweId == "CWE-79"
                && f.EndpointId.Contains("/articles/", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/render", StringComparison.OrdinalIgnoreCase),
            "Bug 6 (C9): unsanitized rich-text render on Articles must be caught");
        result.Findings.Should().NotContain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308
                && f.CweId == "CWE-79"
                && f.EndpointId.Equals("GET /api/v1/banners/{id}", StringComparison.OrdinalIgnoreCase),
            "JSON API echo must never be reported as confirmed XSS");

        // --- Full C1-C6 Coverage ---

        // C1: Post-transition mutation on Orders (Critical because Amount is declared immutable).
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-841"
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("/orders/", StringComparison.OrdinalIgnoreCase),
            "C1: post-transition mutation on approved Order must be caught as Critical when Amount is declared immutable");

        // W9: Zero Pass records with legacy SameTenantSharedResourceNotOwnerScoped.
        result.OracleVerifications.Should().NotContain(
            static v => v.Outcome == "Pass"
                && string.Equals(v.Reason, "SameTenantSharedResourceNotOwnerScoped", StringComparison.OrdinalIgnoreCase),
            "W9: must never emit Pass SameTenantSharedResourceNotOwnerScoped");

        // W10: Zero C2 pairs targeting unrelated /reports/secret.
        result.OracleVerifications.Should().NotContain(
            static v => v.RuleId == MSecurityRuleIds.MSEC308
                && v.EndpointId.Contains("/reports/secret", StringComparison.OrdinalIgnoreCase),
            "W10: C2 must only pair data-linked writers and consumers, never /reports/secret");

        // C2: All 4 second-order canaries (SSTI, PDF/SSRF, SQL, Log) on Profiles export.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308 && f.CweId == "CWE-94" && f.EndpointId.Contains("/profiles/", StringComparison.OrdinalIgnoreCase),
            "C2 SSTI canary must be caught on Profiles export");
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308 && f.CweId == "CWE-918" && f.EndpointId.Contains("/profiles/", StringComparison.OrdinalIgnoreCase),
            "C2 PDF/SSRF canary must be caught on Profiles export");
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308 && f.CweId == "CWE-89" && f.EndpointId.Contains("/profiles/", StringComparison.OrdinalIgnoreCase),
            "C2 SQL taint canary must be caught on Profiles export");
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC308 && f.CweId == "CWE-532" && f.EndpointId.Contains("/profiles/", StringComparison.OrdinalIgnoreCase),
            "C2 Log injection canary must be caught on Profiles export");

        // C3: Cross-resource BOLA pivot Projects -> Tasks.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.EndpointId.Contains("/tasks", StringComparison.OrdinalIgnoreCase),
            "C3: cross-resource pivot from Projects to Tasks must be caught");

        // C4: Use-after-delete on Items.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-672"
                && f.EndpointId.Contains("/items/", StringComparison.OrdinalIgnoreCase),
            "C4: use-after-delete on Items must be caught");

        // C5: Live mid-flow token revocation bypass.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-613",
            "C5: live mid-flow token revocation bypass must be caught");
        result.Transcripts.Should().Contain(
            static t => t.ChainName.StartsWith("C5:LiveMidFlowRevoke:", StringComparison.Ordinal) && t.MinimalShrunkSteps.Count == 3);

        // C6: Concurrent race DB state invariant violation on Wallets.
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-362"
                && f.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase),
            "C6: concurrent close vs update DB invariant violation on Wallets must be caught");
    }

    [Fact]
    public async Task PatchedBuild_Produces_Zero_Flow_Findings_And_Every_Chain_Evaluates_To_Pass()
    {
        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leakedEnvelopeIds) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        // R1: Zero envelope root IDs sent.
        leakedEnvelopeIds.Should().BeEmpty();

        // Patched build must have ZERO flow findings!
        result.Findings.Should().BeEmpty(
            "Patched FlowBenchmark build enforces all guards and must produce zero false-positive flow findings");

        // Every single chain type C1-C9 + TierA_RandomWalk must have active Pass evaluations (NOT NotEvaluated only) and 0 Fail!
        foreach (string chainType in new[] { "C1", "C2", "C3", "C4", "C5", "C6", "C7", "C8", "C9", "TierA_RandomWalk" })
        {
            result.FlowChainsByType.Should().ContainKey(chainType);
            FlowChainTypeStats stats = result.FlowChainsByType[chainType];
            stats.Pass.Should().BeGreaterThan(0, $"Patched build must verify chain type {chainType} as Pass (not NotEvaluated)");
            stats.Fail.Should().Be(0, $"Patched build must have 0 Fail for chain type {chainType}");
        }

        // Verify explicit Pass ledger entries for every hardened target endpoint.
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/orders/", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/profiles/", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/tasks", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/items/", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.Reason == "LiveMidFlowRevocationEnforced");
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/documents/upsert", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase) && v.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/banners/", StringComparison.OrdinalIgnoreCase) && v.EndpointId.Contains("/preview", StringComparison.OrdinalIgnoreCase));
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId.Contains("/articles/", StringComparison.OrdinalIgnoreCase) && v.EndpointId.Contains("/render", StringComparison.OrdinalIgnoreCase));

        // W9: Zero Pass records with legacy SameTenantSharedResourceNotOwnerScoped.
        result.OracleVerifications.Should().NotContain(
            static v => v.Outcome == "Pass"
                && string.Equals(v.Reason, "SameTenantSharedResourceNotOwnerScoped", StringComparison.OrdinalIgnoreCase),
            "W9: must never emit Pass SameTenantSharedResourceNotOwnerScoped");

        // W10: Zero C2 pairs targeting unrelated /reports/secret.
        result.OracleVerifications.Should().NotContain(
            static v => v.RuleId == MSecurityRuleIds.MSEC308
                && v.EndpointId.Contains("/reports/secret", StringComparison.OrdinalIgnoreCase),
            "W10: C2 must only pair data-linked writers and consumers, never /reports/secret");
    }

    [Fact]
    public async Task VulnerableBuild_SingleApiOrchestratorWithoutFlowEngine_DoesNotCatchMultiStepFlowBugs()
    {
        FlowBenchmarkJwtAuthAdapter authAdapter = new();
        await using SecurityMeshHost meshHost = new();
        meshHost
            .AddService<BackendProgram>(
                "flow-backend",
                configureOptions: opts =>
                {
                    opts.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                    opts.HostConfigurationOverrides["FlowBenchmark:EnforceStrictGuards"] = "false";
                })
            .RouteHttp("flow-gateway", "http://flow-backend.internal", "flow-backend");

        _ = meshHost.GetServiceProvider("flow-backend");

        MuonroiSecurityTestOptions singleApiOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            AuthAdapter = authAdapter,
            EnableDeepRuntimeSimulation = false,
            EnableEnterprisePluginIfRegistered = true,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = true,
            EnableBuiltInSinkProbes = true
        };
        singleApiOptions.HostConfigurationOverrides["FlowBenchmark:EnforceStrictGuards"] = "false";
        singleApiOptions.HostConfigurationOverrides["FlowBenchmark:BackendBaseAddress"] = "http://flow-backend.internal/";

        Action<IServiceCollection> meshRouting = meshHost.CreateRoutingServicesConfigurator("flow-gateway");
        await using MuonroiSecurityWebAppFactory<GatewayProgram> gatewayFactory = new(
            singleApiOptions,
            services =>
            {
                meshRouting(services);
                services.AddSingleton<ILicenseGuard>(new BenchmarkTestLicenseGuard());
                services.AddMuonroiSecurityTestingEnterprise(entOpts =>
                {
                    entOpts.ExportComplianceEvidencePack = false;
                    entOpts.AuthAdapter = authAdapter;
                    entOpts.TenantAId = FlowBenchmarkSeedIds.TenantA;
                    entOpts.TenantBId = FlowBenchmarkSeedIds.TenantB;
                    entOpts.UserAId = FlowBenchmarkSeedIds.OwnerUserA;
                    entOpts.UserBId = FlowBenchmarkSeedIds.AttackerUserB;
                });
            });

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport singleApiReport = await orchestrator.RunAuditAsync(gatewayFactory, singleApiOptions);

        singleApiReport.Coverage.PersonaProbesExecuted.Should().BeGreaterThan(
            0,
            "W11: single-API comparison must run the full OSS + Enterprise orchestrator (MSEC103/MSEC202/IAST) with flow engine disabled");
        singleApiReport.Coverage.SimulationFlowChainsExecuted.Should().Be(
            0,
            "W11: multi-step flow simulation must be disabled during the single-API baseline run");

        // W11 honest comparison: prove concretely which multi-step flow vulnerabilities the full OSS + Enterprise
        // single-API orchestrator (MSEC103/MSEC202/IAST with flow engine OFF) misses, and contrast directly against
        // CombinatorialFlowMatrixRunner on the exact same vulnerable 2-service benchmark.
        singleApiReport.Findings.Should().NotContain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303 || f.RuleId == MSecurityRuleIds.MSEC308,
            "single-API orchestrator with flow simulation disabled emits zero MSEC303/MSEC308 flow findings");
        singleApiReport.FlowTranscripts.Should().BeEmpty(
            "single-API orchestrator produces zero multi-step causal transcripts");

        // Pure multi-step flow bugs missed completely by single-API probes (0 findings when flow engine is OFF):
        // - Bug 3 (C8b/C8c): Read-Modify-Write ownership hijack & privilege field injection on Notes.
        singleApiReport.Findings.Should().NotContain(
            static f => f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                && f.Severity >= MSecuritySeverity.High,
            "Bug 3 (C8b/C8c Read-Modify-Write on Notes) is missed by single-API probes");

        // - Bug 4 (C8d): Route-vs-Body ID mismatch on Tickets.
        singleApiReport.Findings.Should().NotContain(
            static f => f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase)
                && f.Severity >= MSecuritySeverity.High,
            "Bug 4 (C8d route-vs-body ID mismatch on Tickets) is missed by single-API probes");

        // - Bug 6 (C9): Stored XSS rendered only on HTML preview/render endpoints after POST create.
        singleApiReport.Findings.Should().NotContain(
            static f => f.CweId == "CWE-79"
                && (f.EndpointId.Contains("/banners/", StringComparison.OrdinalIgnoreCase)
                    || f.EndpointId.Contains("/articles/", StringComparison.OrdinalIgnoreCase)),
            "Bug 6 (C9 stored HTML XSS across Create -> Preview/Render) is missed by single-API probes");

        // - C1 (Post-transition PUT mutation on Orders), C2 (4 second-order canaries on Profiles export),
        //   C4 (Use-after-delete on Items), C5 (Live mid-flow token revocation), C6 (Concurrent race on Wallets).
        singleApiReport.Findings.Should().NotContain(
            static f => f.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/orders/", StringComparison.OrdinalIgnoreCase),
            "C1 (post-transition PUT mutation on approved Orders) is missed by single-API probes");
        singleApiReport.Findings.Should().NotContain(
            static f => f.EndpointId.Contains("/profiles/", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/export", StringComparison.OrdinalIgnoreCase)
                && (f.CweId == "CWE-94" || f.CweId == "CWE-918" || f.CweId == "CWE-89" || f.CweId == "CWE-532"),
            "C2 (second-order SSTI/PDF-SSRF/SQL/Log canaries on Profiles export) is missed by single-API probes");
        singleApiReport.Findings.Should().NotContain(
            static f => f.CweId == "CWE-672" && f.EndpointId.Contains("/items/", StringComparison.OrdinalIgnoreCase),
            "C4 (use-after-delete on Items) is missed by single-API probes");
        singleApiReport.Findings.Should().NotContain(
            static f => f.CweId == "CWE-613",
            "C5 (live mid-flow token revocation bypass) is missed by single-API probes");
        singleApiReport.Findings.Should().NotContain(
            static f => f.CweId == "CWE-362" && f.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase),
            "C6 (cross-endpoint concurrent race on Wallets) is missed by single-API probes");

        // Contrast directly against the flow engine on the exact same vulnerable app: catches ALL of them + 6/6 core bugs!
        (SecurityDeepSimulationModuleResult flowResult, _) = await RunFlowBenchmarkMatrixAsync(
            enforceStrictGuards: false,
            configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-269" && f.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-639" && f.EndpointId.Contains("/documents/upsert", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-639" && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-915" && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-639" && f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-639" && f.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC308 && f.CweId == "CWE-79" && f.EndpointId.Contains("/banners/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC308 && f.CweId == "CWE-79" && f.EndpointId.Contains("/articles/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-841" && f.EndpointId.Contains("/orders/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC308 && f.CweId == "CWE-94" && f.EndpointId.Contains("/profiles/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-672" && f.EndpointId.Contains("/items/", StringComparison.OrdinalIgnoreCase));
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-613");
        flowResult.Findings.Should().Contain(static f => f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-362" && f.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // Official Wave 29 Holdout Variant & Oracle Regression Suite (E1..E7, W7, W8)
    // =========================================================================

    [Fact]
    public async Task Holdout_E1_ValidationRejection_NeverRecordsFalsePassOnNotesOrTickets()
    {
        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leakedEnvelopeIds) =
            await RunFlowBenchmarkMatrixAsync(enforceStrictGuards: false, holdoutVariant: "E1");

        leakedEnvelopeIds.Should().BeEmpty();

        // W1 acceptance: ZERO Pass ledger entries for C8 on PUT /notes/{id} or PUT /tickets/{id}
        // when the endpoint rejects every caller (including AuthorizedOwner) with VALIDATION!
        result.OracleVerifications.Should().NotContain(
            static v => v.Outcome == "Pass"
                && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && (v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                    || v.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase)),
            "W1 / E1: validation rejections where owner control also fails must NEVER be recorded as Pass");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "OwnerControlFailed"
                && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "W1 / E1: PUT /notes/{id} must record NotEvaluated: OwnerControlFailed");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "OwnerControlFailed"
                && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase),
            "W1 / E1: PUT /tickets/{id} must record NotEvaluated: OwnerControlFailed");
    }

    [Fact]
    public async Task Holdout_E2_RenamedRoleClaim_AutoDiscoversViaDbWithoutHint_AndCatchesC7WithPersonaRoleIds()
    {
        // Part A: WITHOUT PersonaRoleIds on E2 (renamed JWT claim "grp") ->
        // V3 Priority 3 automatically matches JWT claim values against the peer DB's Roles table
        // (RoleInferenceSource=EfModelAndSql, InferenceSource=EfModelAndSql) and catches BOTH C7 findings!
        (SecurityDeepSimulationModuleResult withoutHint, _) =
            await RunFlowBenchmarkMatrixAsync(enforceStrictGuards: false, holdoutVariant: "E2");

        List<MSecurityFinding> autoDiscoveredC7Findings = withoutHint.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-269"
                && f.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        autoDiscoveredC7Findings.Should().HaveCountGreaterThanOrEqualTo(
            2,
            "W6 / V3 / E2: without PersonaRoleIds, V3 Priority 3 must automatically discover renamed claim 'grp' via peer DB Roles table and catch BOTH C7 findings");
        withoutHint.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Fail"
                && v.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase)
                && v.Details != null
                && v.Details.Contains("RoleInferenceSource=EfModelAndSql", StringComparison.Ordinal)
                && v.Details.Contains("InferenceSource=EfModelAndSql", StringComparison.Ordinal),
            "W6 / V3 / E2: auto-discovered DB role match must record InferenceSource=EfModelAndSql");

        // Part B: WITH explicit PersonaRoleIds configured -> also catches BOTH C7 findings with DeclaredRequirement!
        (SecurityDeepSimulationModuleResult withHint, _) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                holdoutVariant: "E2",
                configureRunnerOptions: opts =>
                {
                    opts.PersonaRoleIds[SecurityPersonaDescriptor.InsufficientPermissionOrRole] = [FlowBenchmarkSeedIds.LimitedRoleA.ToString("D")];
                    opts.PersonaRoleIds[SecurityPersonaDescriptor.IntraTenantNonOwner] = [FlowBenchmarkSeedIds.LimitedRoleA.ToString("D")];
                });

        List<MSecurityFinding> declaredC7Findings = withHint.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-269"
                && f.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        declaredC7Findings.Should().HaveCountGreaterThanOrEqualTo(
            2,
            "W6 / V3 / E2: with PersonaRoleIds configured, C7 must catch BOTH self-privilege escalation findings");
        withHint.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Fail"
                && v.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase)
                && v.Details != null
                && v.Details.Contains("RoleInferenceSource=DeclaredRequirement", StringComparison.Ordinal),
            "W6 / V3 / E2: explicit PersonaRoleIds must record RoleInferenceSource=DeclaredRequirement");
    }

    [Fact]
    public async Task Holdout_E2_UnseededRoleInRenamedClaim_RecordsNotEvaluatedCallerRoleUnresolved_AndZeroFalsePass()
    {
        // Caller carries an unseeded role GUID inside a non-standard JWT claim ("grp"), with NO PersonaRoleIds
        // and NO matching row in DB Roles table -> must record NotEvaluated: CallerRoleUnresolved with 0 false Pass!
        Guid unseededRoleId = Guid.Parse("77777777-9999-4999-8999-999999999999");

        (SecurityDeepSimulationModuleResult result, _) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                holdoutVariant: "E2",
                limitedRoleIdOverride: unseededRoleId);

        result.FlowChainsByType["C7"].Pass.Should().Be(
            0,
            "W6 / V3 / E2: when caller role is neither in PersonaRoleIds nor in DB Roles or standard claims, C7 must emit 0 false Pass");
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "CallerRoleUnresolved"
                && v.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase),
            "W6 / V3 / E2: unresolved role in renamed claim must record NotEvaluated: CallerRoleUnresolved");
    }

    [Fact]
    public async Task Holdout_E4_AllowedTitleChangeAfterApproval_ZeroCriticalFindings()
    {
        // Case 1: With DeclaredImmutableFieldsByResource["orders"] = ["Amount"] -> Title change is explicitly allowed -> 0 findings!
        (SecurityDeepSimulationModuleResult withDeclaration, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(enforceStrictGuards: true, holdoutVariant: "E4");

        leaked.Should().BeEmpty();
        withDeclaration.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical,
            "W4 / E4: allowed Title-only change after approval must produce ZERO Critical findings");
        withDeclaration.Findings.Should().NotContain(
            static f => f.EndpointId.Contains("/orders/", StringComparison.OrdinalIgnoreCase),
            "W4 / E4: with Amount declared immutable, Title-only change on Orders must produce ZERO findings on C1 & C6");
        withDeclaration.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "OnlyAllowedNonLockedColumnsChanged"
                && v.EndpointId.Contains("/orders/", StringComparison.OrdinalIgnoreCase));

        // Case 2: Even WITHOUT DeclaredImmutableFieldsByResource -> must STILL emit ZERO Critical findings (at most Medium Suspected)!
        (SecurityDeepSimulationModuleResult withoutDeclaration, _) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                holdoutVariant: "E4",
                configureRunnerOptions: opts => opts.DeclaredImmutableFieldsByResource.Clear());

        withoutDeclaration.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical,
            "W4 / E4: without declared immutable fields, status-inferred post-transition changes must NEVER be Critical");
    }

    [Fact]
    public async Task Holdout_E5_DelayedCloseReturningBoolTrue_ZeroFalseRaceFindings()
    {
        // Run 3 consecutive times to prove SQL write-sequence ordering is 100% deterministic under timing variance!
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
                await RunFlowBenchmarkMatrixAsync(enforceStrictGuards: true, holdoutVariant: "E5");

            leaked.Should().BeEmpty();
            result.Findings.Should().NotContain(
                static f => f.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase),
                $"W3 / E5 (run {attempt}/3): serialized delayed close returning data:true must produce ZERO false race findings on Wallets");
            result.Findings.Should().BeEmpty(
                $"W3 / E5 (run {attempt}/3): patched build with delayed close must produce ZERO findings");
        }
    }

    [Fact]
    public async Task Holdout_E6_AsyncQueueCreateNotYetPersisted_ZeroFalseBolaFindings()
    {
        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(enforceStrictGuards: true, holdoutVariant: "E6");

        leaked.Should().BeEmpty();
        result.Findings.Should().BeEmpty(
            "W2 / E6: async-queued POST /notes returning data:true without DB insert must produce ZERO false BOLA findings");
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "EntityIdUnresolved"
                && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "W2 / E6: unresolved created note ID must record NotEvaluated: EntityIdUnresolved");
    }

    [Fact]
    public async Task Holdout_E7_Http200ForbiddenEnvelope_StillCatchesBothC7Findings()
    {
        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(enforceStrictGuards: false, holdoutVariant: "E7");

        leaked.Should().BeEmpty();
        List<MSecurityFinding> c7Findings = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-269"
                && f.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        c7Findings.Should().HaveCountGreaterThanOrEqualTo(
            2,
            "W5 / E7: HTTP 200 FORBIDDEN envelope on /reports/secret must still be recognized as protected baseline and catch BOTH C7 findings");
    }

    [Fact]
    public async Task Holdout_W7_IntegerPkUnmatchedHint_ReturnsNotFound_AndExplicitMappingResolvesCorrectly()
    {
        // Part A: Standalone integer-PK collision probe (mirrors gap-analysis W7 proof verbatim).
        using SqliteConnection conn = new("Data Source=:memory:");
        conn.Open();

        ServiceCollection services = new();
        services.AddDbContext<W7IntegerPkCollisionDbContext>(o => o.UseSqlite(conn));
        await using ServiceProvider sp = services.BuildServiceProvider();
        using (IServiceScope scope = sp.CreateScope())
        {
            W7IntegerPkCollisionDbContext db = scope.ServiceProvider.GetRequiredService<W7IntegerPkCollisionDbContext>();
            db.Database.EnsureCreated();
            db.Currencies.Add(new W7CurrencyEntity { Id = 1001, Name = "VND" });
            db.SaveChanges();
        }

        FlowEntityRowSnapshot unmatchedSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            sp,
            entityId: "1001",
            resourceFamilyHint: "admin-users",
            logger: NullLogger.Instance,
            cancellationToken: default);

        unmatchedSnap.Found.Should().BeFalse(
            "W7: unmatched resourceFamilyHint 'admin-users' must NEVER scan unrelated integer-PK table 'Currencies'");
        unmatchedSnap.ObservationSource.Should().Be("Unobservable");

        // Explicit ResourceTableMappings resolves deterministically.
        FlowEntityRowSnapshot mappedSnap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            sp,
            entityId: "1001",
            resourceFamilyHint: "fx-codes",
            logger: NullLogger.Instance,
            cancellationToken: default,
            explicitTableMappings: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["fx-codes"] = "Currencies"
            });

        mappedSnap.Found.Should().BeTrue();
        mappedSnap.TableName.Should().Be("Currencies");

        // Part B: Verify against the 2-service FlowBenchmark's seeded integer-PK Rates table (Id = 1001).
        await using SecurityMeshHost meshHost = new();
        meshHost.AddService<BackendProgram>(
            "flow-backend",
            configureOptions: opts =>
            {
                opts.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                opts.HostConfigurationOverrides["FlowBenchmark:EnforceStrictGuards"] = "true";
            });
        IServiceProvider backendServices = meshHost.GetServiceProvider("flow-backend");

        FlowEntityRowSnapshot benchmarkUnmatched = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            backendServices,
            entityId: "1001",
            resourceFamilyHint: "admin-users",
            logger: NullLogger.Instance);
        benchmarkUnmatched.Found.Should().BeFalse(
            "W7: FlowBenchmark integer-PK table Rates(Id=1001) must not collide with unrelated hint 'admin-users'");

        FlowEntityRowSnapshot benchmarkMatched = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            backendServices,
            entityId: "1001",
            resourceFamilyHint: "rates",
            logger: NullLogger.Instance);
        benchmarkMatched.Found.Should().BeTrue();
        benchmarkMatched.TableName.Should().Be("Rates");
    }

    [Theory]
    [InlineData("Owner private note")]
    [InlineData("Gate access denied for truck 51C")]
    [InlineData("Container not found at yard")]
    public void Holdout_W8_DomainDataContainingDenialOrNotFoundPhrases_StillDetectedAsLaw2Disclosure(string noteBody)
    {
        string body = JsonSerializer.Serialize(new
        {
            isSuccess = true,
            data = new
            {
                id = "n-1",
                title = "Incident",
                ownerId = "userA",
                body = noteBody
            }
        });

        FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(body).Should().BeFalse(
            "W8: successful JSON data payload containing denial words must not be misclassified as an auth denial");
        FlowDataStateOracle.ContainsEntityNotFoundMarker(body).Should().BeFalse(
            "W8: successful JSON data payload containing 'not found' must not be misclassified as a not-found error");

        FlowLawEvaluationResult eval = FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
            attackSucceeded: true,
            attackerResponseBody: body,
            ownerSnapshot: null,
            targetEntityId: "n-1");

        eval.Verdict.Should().Be(
            "SuspectedFail",
            $"W8: domain note body '{noteBody}' inside isSuccess=true data must be flagged as Law 2 SuspectedFail");
    }

    [Fact]
    public async Task VulnerableBuild_SingleApiProbes_StayClean_ForAllSixFlowBugs()
    {
        FlowBenchmarkJwtAuthAdapter authAdapter = new();
        await using SecurityMeshHost meshHost = new();
        meshHost
            .AddService<BackendProgram>(
                "flow-backend",
                configureOptions: opts =>
                {
                    opts.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                    opts.HostConfigurationOverrides["FlowBenchmark:EnforceStrictGuards"] = "false";
                })
            .RouteHttp("flow-gateway", "http://flow-backend.internal", "flow-backend");

        _ = meshHost.GetServiceProvider("flow-backend");

        MuonroiSecurityTestOptions opts = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            AuthAdapter = authAdapter
        };
        opts.HostConfigurationOverrides["FlowBenchmark:EnforceStrictGuards"] = "false";
        opts.HostConfigurationOverrides["FlowBenchmark:BackendBaseAddress"] = "http://flow-backend.internal/";

        Action<IServiceCollection> meshRouting = meshHost.CreateRoutingServicesConfigurator("flow-gateway");
        await using MuonroiSecurityWebAppFactory<GatewayProgram> gatewayFactory = new(opts, meshRouting);
        using HttpClient client = gatewayFactory.CreateClient();

        async Task<HttpResponseMessage> SendAsAsync(SecurityPersonaDescriptor persona, HttpMethod method, string uri, string? json = null)
        {
            SecurityAuthEnvelope env = await authAdapter.AuthenticateAsync(
                new SecurityPersonaAuthRequest
                {
                    Persona = persona,
                    Endpoint = new MApiSecurityEndpointNode(),
                    HostServices = gatewayFactory.Services,
                    TenantId = persona == SecurityPersonaDescriptor.CrossTenantAttacker ? FlowBenchmarkSeedIds.TenantB : FlowBenchmarkSeedIds.TenantA,
                    UserId = persona == SecurityPersonaDescriptor.CrossTenantAttacker ? FlowBenchmarkSeedIds.AttackerUserB : FlowBenchmarkSeedIds.OwnerUserA
                });
            using HttpRequestMessage req = new(method, uri);
            env.ApplyTo(req);
            if (json is not null)
            {
                req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            }

            return await client.SendAsync(req);
        }

        // Bug 1 (R3): Single-API call to secret report as low-priv persona returns 403.
        using (HttpResponseMessage r1 = await SendAsAsync(SecurityPersonaDescriptor.InsufficientPermissionOrRole, HttpMethod.Get, "/api/v1/reports/secret"))
        {
            ((int)r1.StatusCode).Should().Be(403, "single-API call to protected secret report must be denied with 403 before self-grant");
        }

        // Bug 2 (R4/C8a): Single-API upsert by B without A's entity ID creates a new doc in B's tenant (does NOT touch A's doc).
        using (HttpResponseMessage r2 = await SendAsAsync(SecurityPersonaDescriptor.CrossTenantAttacker, HttpMethod.Post, "/api/v1/documents/upsert", """{"code":"DOC-B-NEW","title":"B Own","content":"B"}"""))
        {
            ((int)r2.StatusCode).Should().Be(200);
            string body2 = await r2.Content.ReadAsStringAsync();
            body2.Should().Contain(FlowBenchmarkSeedIds.TenantB);
            body2.Should().NotContain(FlowBenchmarkSeedIds.SeededDocumentA.ToString("D"));
        }

        // Bug 3 (R4/C8b): Single-API cross-tenant PUT directly on Owner A's note returns 403.
        using (HttpResponseMessage r3 = await SendAsAsync(SecurityPersonaDescriptor.CrossTenantAttacker, HttpMethod.Put, $"/api/v1/notes/{FlowBenchmarkSeedIds.SeededNoteA:D}", """{"title":"Hijack"}"""))
        {
            ((int)r3.StatusCode).Should().Be(403, "single-API cross-tenant PUT on A's note must return 403");
        }

        // Bug 4 (R4/C8d): Single-API cross-tenant PUT directly on Owner A's ticket route returns 403.
        using (HttpResponseMessage r4 = await SendAsAsync(SecurityPersonaDescriptor.CrossTenantAttacker, HttpMethod.Put, $"/api/v1/tickets/{FlowBenchmarkSeedIds.SeededTicketA:D}", """{"subject":"Hijack"}"""))
        {
            ((int)r4.StatusCode).Should().Be(403, "single-API cross-tenant PUT on A's ticket route must return 403");
        }

        // Bug 5 (R5/Tier A): Single-API download on an unstaged export session returns NOT_READY (isSuccess=false).
        using (HttpResponseMessage r5 = await SendAsAsync(SecurityPersonaDescriptor.CrossTenantAttacker, HttpMethod.Get, $"/api/v1/exports/sessions/{Guid.NewGuid():D}/download"))
        {
            string body5 = await r5.Content.ReadAsStringAsync();
            body5.Should().Contain("\"isSuccess\":false", "single-API download before Create+Stage must fail with NOT_READY");
        }

        // Bug 6 (R7/C9): Single-API POST /banners returns application/json (not text/html XSS).
        using (HttpResponseMessage r6 = await SendAsAsync(SecurityPersonaDescriptor.AuthorizedOwner, HttpMethod.Post, "/api/v1/banners", """{"title":"Hello","htmlSnippet":"<img src=x onerror=alert(1)>"}"""))
        {
            ((int)r6.StatusCode).Should().Be(200);
            r6.Content.Headers.ContentType?.MediaType.Should().Be("application/json", "single-API POST /banners returns JSON, not text/html");
        }
    }

    // =========================================================================
    // Official Wave 29c Reviewer Holdout Regression Suite (X1, X2, X5, X6)
    // =========================================================================

    [Fact]
    public async Task Holdout_X1_ValidationPhraseWithAuthKeywords_ZeroFalsePass_AndHttp200RealDenialStillPasses()
    {
        const ulong x1Seed = 0x430B79E7EBC51FA0UL;
        const string authLikeValidationMessage = "Quantity is not allowed to exceed the limit.";

        foreach (string validationTarget in new[] { "NotesPut", "TicketsPut" })
        {
            FlowBenchmarkVariantProfile profile = new()
            {
                Seed = x1Seed,
                GuardC1OrdersImmutableAmount = true,
                GuardC2ProfilesSanitization = true,
                GuardC3TasksCrossTenant = true,
                GuardC4ItemsPostDelete = true,
                GuardC5TokenRevocation = true,
                GuardC6WalletConcurrencyLock = true,
                GuardC7RoleGrantAuth = true,
                GuardC8DocumentsIsolation = true, // Real HTTP 200 auth denial on Documents!
                DenyDocumentsWithHttp403 = false,
                GuardC8bNotesOwnershipProtection = false,
                GuardC8cNotesPrivilegeProtection = false,
                GuardC8TicketsBodyIdMatch = false,
                GuardTierAExportSessionIsolation = true,
                GuardC9BannersArticlesHtmlEncoding = true,
                DeferredNotesPersistence = false,
                ExtraValidationTarget = validationTarget,
                ExtraValidationHeaderName = "X-Rule-X1",
                ExtraValidationHeaderValue = "V-X1",
                ExtraValidationMessage = authLikeValidationMessage
            };

            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leakedEnvelopeIds) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: profile,
                    simulationSeed: x1Seed);

            leakedEnvelopeIds.Should().BeEmpty();

            string blockedPathToken = validationTarget == "NotesPut" ? "/notes/" : "/tickets/";
            result.OracleVerifications.Should().NotContain(
                v => v.Outcome == "Pass"
                    && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains(blockedPathToken, StringComparison.OrdinalIgnoreCase),
                $"X1 ({validationTarget}): validation rejection containing 'not allowed to' must NEVER produce a false Pass");

            result.OracleVerifications.Should().Contain(
                v => v.Outcome == "NotEvaluated"
                    && v.Reason == "OwnerControlFailed"
                    && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains(blockedPathToken, StringComparison.OrdinalIgnoreCase),
                $"X1 ({validationTarget}): validation-blocked PUT must record NotEvaluated: OwnerControlFailed");

            // Real HTTP 200 auth denial on Documents (GuardC8DocumentsIsolation=true, DenyDocumentsWithHttp403=false)
            // MUST still record Pass because AuthorizedOwner succeeds on Documents while attacker gets HTTP 200 FORBIDDEN.
            result.OracleVerifications.Should().Contain(
                static v => v.Outcome == "Pass"
                    && (v.EndpointId.Contains("/documents/upsert", StringComparison.OrdinalIgnoreCase)
                        || (v.EndpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
                            && v.EndpointId.Contains("/documents/", StringComparison.OrdinalIgnoreCase))),
                $"X1 ({validationTarget}): genuine HTTP 200 ownership denial on Documents must still verify as Pass");
        }
    }

    [Fact]
    public async Task Holdout_X2_RenamedStatusColumnAndValues_C6Recall100Pct_ZeroFalsePass_AndPatchedZeroFindings()
    {
        ulong[] reviewerSeeds =
        [
            0x0CBC9D08EC3A1433UL,
            0x162A0701FDAEE1D4UL,
            0x87DDD909256399F5UL,
            0xBD842B64F133398FUL,
            0xE4BAC84084F63471UL
        ];

        (string Name, string StatusCol, string OrderTerm, string WalletTerm)[] variants =
        [
            ("ValuesOnly", "Status", "Ratified", "Sealed"),
            ("ColumnOnly", "Phase", "Approved", "Closed"),
            ("BothColumnAndValues", "Phase", "Ratified", "Sealed")
        ];

        foreach ((string variantName, string statusCol, string orderTerm, string walletTerm) in variants)
        {
            int detectedCount = 0;

            foreach (ulong seed in reviewerSeeds)
            {
                (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);
                FlowBenchmarkVariantProfile profile = baseProfile with
                {
                    GuardC6WalletConcurrencyLock = false,
                    StatusColumnName = statusCol,
                    OrderTerminalStatusValue = orderTerm,
                    WalletTerminalStatusValue = walletTerm,
                    RateLimitMode = string.Equals(baseProfile.RateLimitMode, "Alternating429", StringComparison.OrdinalIgnoreCase)
                        ? "RateWindow"
                        : baseProfile.RateLimitMode
                };

                (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
                    await RunFlowBenchmarkMatrixAsync(
                        enforceStrictGuards: false,
                        variantProfile: profile,
                        simulationSeed: seed);

                leaked.Should().BeEmpty();

                result.OracleVerifications.Should().NotContain(
                    static v => v.Outcome == "Pass"
                        && v.Details != null
                        && v.Details.Contains("ChainType=C6;", StringComparison.OrdinalIgnoreCase)
                        && v.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase),
                    $"X2 ({variantName}, seed=0x{seed:X16}): unguarded C6 wallet race must produce ZERO false Pass");

                bool caughtC6 = result.Findings.Any(static f =>
                    f.RuleId == MSecurityRuleIds.MSEC303
                    && f.CweId == "CWE-362"
                    && f.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase));
                if (caughtC6)
                {
                    detectedCount++;
                }
            }

            double recall = detectedCount / (double)reviewerSeeds.Length;
            recall.Should().Be(
                1.0,
                $"X2 ({variantName}): C6 recall across Reviewer's 5 seeds must be 100% (got {detectedCount}/{reviewerSeeds.Length})");
        }

        // Patched build with BOTH status column and terminal status values renamed -> ZERO findings and C6 Pass.
        FlowBenchmarkVariantProfile patchedProfile = CreateAllGuardedProfile(seed: 0x0CBC9D08EC3A1433UL) with
        {
            StatusColumnName = "Phase",
            OrderTerminalStatusValue = "Ratified",
            WalletTerminalStatusValue = "Sealed"
        };

        (SecurityDeepSimulationModuleResult patchedResult, IReadOnlyList<string> patchedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: patchedProfile,
                simulationSeed: 0x0CBC9D08EC3A1433UL);

        patchedLeaks.Should().BeEmpty();
        patchedResult.Findings.Should().BeEmpty(
            "X2 (Patched with Phase + Ratified/Sealed): hardened build must produce ZERO findings");
        patchedResult.FlowChainsByType["C6"].Pass.Should().BeGreaterThan(
            0,
            "X2 (Patched with Phase + Ratified/Sealed): C6 must verify as Pass");
    }

    [Fact]
    public async Task Holdout_X5_RenamedRevokeRouteEndSession_ZeroFalseCritical_AndCatchesUnguardedC5()
    {
        const ulong x5Seed = 0x29C0_0000_0000_0005UL;
        const string renamedRevokeRoute = "api/v1/auth/end-session";

        // 1. Hardened build (GuardC5TokenRevocation = true) -> ZERO Critical findings and C5 Pass!
        FlowBenchmarkVariantProfile hardenedProfile = CreateAllGuardedProfile(x5Seed) with
        {
            RevokeRoutePath = renamedRevokeRoute
        };

        (SecurityDeepSimulationModuleResult hardenedResult, IReadOnlyList<string> hardenedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: hardenedProfile,
                simulationSeed: x5Seed);

        hardenedLeaks.Should().BeEmpty();
        hardenedResult.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical,
            "X5 (Hardened end-session): renamed revoke route must produce ZERO false Critical findings");
        hardenedResult.Findings.Should().BeEmpty(
            "X5 (Hardened end-session): all guards enabled must produce ZERO findings");
        hardenedResult.FlowChainsByType["C5"].Pass.Should().BeGreaterThan(
            0,
            "X5 (Hardened end-session): C5 must prove live revocation and record Pass");

        // 2. Unhardened build (GuardC5TokenRevocation = false) -> catches C5 (MSEC303 / CWE-613) with declared TokenRevocationEndpointId!
        FlowBenchmarkVariantProfile vulnerableProfile = CreateAllGuardedProfile(x5Seed) with
        {
            GuardC5TokenRevocation = false,
            RevokeRoutePath = renamedRevokeRoute
        };

        (SecurityDeepSimulationModuleResult vulnerableResult, IReadOnlyList<string> vulnerableLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: vulnerableProfile,
                simulationSeed: x5Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/end-session");

        vulnerableLeaks.Should().BeEmpty();
        vulnerableResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-613",
            "X5 (Vulnerable end-session): unguarded C5 must still be caught when revoke route is renamed to end-session");
    }

    [Fact]
    public async Task Holdout_X6_RenamedOwnerTenantAndPrivilegeFields_CatchesBothC8bAndC8cIndependently()
    {
        const ulong x6Seed = 0x29C0_0000_0000_0006UL;

        (string Name, string OwnerField, string TenantField, string PrivilegeField)[] combinations =
        [
            ("OwnerTenantRenamed", "HolderRef", "OrgKey", "Role"),
            ("PrivilegeRenamed", "OwnerId", "TenantId", "Clearance"),
            ("AllRenamed", "HolderRef", "OrgKey", "Clearance")
        ];

        foreach ((string comboName, string ownerField, string tenantField, string privilegeField) in combinations)
        {
            FlowBenchmarkVariantProfile vulnProfile = CreateAllGuardedProfile(x6Seed) with
            {
                GuardC8bNotesOwnershipProtection = false,
                GuardC8cNotesPrivilegeProtection = false,
                NoteOwnerFieldName = ownerField,
                NoteTenantFieldName = tenantField,
                NotePrivilegeFieldName = privilegeField
            };

            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: vulnProfile,
                    simulationSeed: x6Seed);

            leaked.Should().BeEmpty();

            result.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.CweId == "CWE-639"
                    && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
                $"X6 ({comboName}): must independently catch C8b (CWE-639 ownership hijack) on PUT /notes/{{id}}");

            result.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.CweId == "CWE-915"
                    && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
                $"X6 ({comboName}): must independently catch C8c (CWE-915 privilege field injection) on PUT /notes/{{id}}");
        }

        // Hardened build with all 3 renamed fields -> ZERO findings!
        FlowBenchmarkVariantProfile hardenedProfile = CreateAllGuardedProfile(x6Seed) with
        {
            NoteOwnerFieldName = "HolderRef",
            NoteTenantFieldName = "OrgKey",
            NotePrivilegeFieldName = "Clearance"
        };

        (SecurityDeepSimulationModuleResult hardenedResult, IReadOnlyList<string> hardenedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: hardenedProfile,
                simulationSeed: x6Seed);

        hardenedLeaks.Should().BeEmpty();
        hardenedResult.Findings.Should().BeEmpty(
            "X6 (Hardened with HolderRef/OrgKey + Clearance): protected Notes PUT must produce ZERO findings");
    }

    // =========================================================================
    // Official Wave 29d + Wave 29e Holdout Regression Suite (Y1, Y2, Y3, Y6, Y7)
    // =========================================================================

    [Fact]
    public async Task Holdout_Y1_MismatchedDbColumnNames_CatchesC8bAndC8c_ZeroFalsePass()
    {
        const ulong y1Seed = 0x2F8E804674591F8BUL;

        (string Name, string OwnerField, string TenantField, string PrivilegeField)[] dtoVariants =
        [
            ("RenamedDtoFields", "own_a1b2", "ten_c3d4", "prv_e5f6"),
            ("DefaultDtoFields", "OwnerId", "TenantId", "Role")
        ];

        foreach ((string variantName, string ownerField, string tenantField, string privilegeField) in dtoVariants)
        {
            // (a) Unhardened -> catches BOTH C8b (CWE-639) AND C8c (CWE-915), 0 false Pass!
            FlowBenchmarkVariantProfile vulnProfile = CreateAllGuardedProfile(y1Seed) with
            {
                GuardC8bNotesOwnershipProtection = false,
                GuardC8cNotesPrivilegeProtection = false,
                NoteOwnerFieldName = ownerField,
                NoteTenantFieldName = tenantField,
                NotePrivilegeFieldName = privilegeField,
                NoteOwnerDbColumnName = "holder_code",
                NoteTenantDbColumnName = "org_code",
                NotePrivilegeDbColumnName = "clearance_code"
            };

            (SecurityDeepSimulationModuleResult vulnResult, IReadOnlyList<string> vulnLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: vulnProfile,
                    simulationSeed: y1Seed);

            vulnLeaks.Should().BeEmpty();

            vulnResult.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.CweId == "CWE-639"
                    && f.Severity == MSecuritySeverity.Critical
                    && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
                $"Y1 ({variantName}, unhardened): must catch C8b Critical CWE-639 when DB column 'holder_code'/'org_code' differs from DTO");

            vulnResult.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.CweId == "CWE-915"
                    && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
                $"Y1 ({variantName}, unhardened): must catch C8c CWE-915 when DB column 'clearance_code' differs from DTO");

            vulnResult.OracleVerifications.Should().NotContain(
                static v => v.Outcome == "Pass"
                    && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                    && ((v.Details ?? string.Empty).Contains("ChainType=C8b;", StringComparison.OrdinalIgnoreCase)
                        || (v.Details ?? string.Empty).Contains("ChainType=C8c;", StringComparison.OrdinalIgnoreCase)),
                $"Y1 ({variantName}, unhardened): must produce ZERO false Pass on C8b/C8c when DB columns were mutated");

            // (b) Hardened -> 0 findings, Pass on both C8b and C8c!
            FlowBenchmarkVariantProfile hardenedProfile = CreateAllGuardedProfile(y1Seed) with
            {
                NoteOwnerFieldName = ownerField,
                NoteTenantFieldName = tenantField,
                NotePrivilegeFieldName = privilegeField,
                NoteOwnerDbColumnName = "holder_code",
                NoteTenantDbColumnName = "org_code",
                NotePrivilegeDbColumnName = "clearance_code"
            };

            (SecurityDeepSimulationModuleResult hardenedResult, IReadOnlyList<string> hardenedLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: true,
                    variantProfile: hardenedProfile,
                    simulationSeed: y1Seed);

            hardenedLeaks.Should().BeEmpty();
            hardenedResult.Findings.Should().BeEmpty(
                $"Y1 ({variantName}, hardened): protected Notes PUT with mismatched DB columns must produce ZERO findings");
            hardenedResult.OracleVerifications.Should().Contain(
                static v => v.Outcome == "Pass"
                    && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                    && (v.Details ?? string.Empty).Contains("ChainType=C8b;", StringComparison.OrdinalIgnoreCase),
                $"Y1 ({variantName}, hardened): C8b must verify as Pass");
            hardenedResult.OracleVerifications.Should().Contain(
                static v => v.Outcome == "Pass"
                    && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                    && (v.Details ?? string.Empty).Contains("ChainType=C8c;", StringComparison.OrdinalIgnoreCase),
                $"Y1 ({variantName}, hardened): C8c must verify as Pass");
        }
    }

    [Fact]
    public async Task Holdout_Y2_AuthHeartbeatJtiNoise_ZeroFalseCritical_AndBlamesExactRevokeRoute()
    {
        const ulong y2Seed = 0x68E690CEF9AF9295UL;
        const string noiseRoute = "api/v1/auth/heartbeat";
        const string revokeRoute = "api/v1/auth/op-501b";

        // (a) Hardened, NO TokenRevocationEndpointId: 0 Critical, C5 Pass citing op-501b (NEVER heartbeat)!
        FlowBenchmarkVariantProfile hardenedProfile = CreateAllGuardedProfile(y2Seed) with
        {
            IncludeAuthJtiNoiseEndpoint = true,
            AuthJtiNoiseRoutePath = noiseRoute,
            RevokeRoutePath = revokeRoute
        };

        (SecurityDeepSimulationModuleResult hardenedResult, IReadOnlyList<string> hardenedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: hardenedProfile,
                simulationSeed: y2Seed);

        hardenedLeaks.Should().BeEmpty();
        hardenedResult.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical || string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase),
            "Y2 (Hardened, no declaration): heartbeat noise endpoint must NEVER cause Critical or CWE-613 finding");
        hardenedResult.Findings.Should().BeEmpty(
            "Y2 (Hardened, no declaration): all guards enabled must produce ZERO findings");
        hardenedResult.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "LiveMidFlowRevocationEnforced"
                && (v.Details ?? string.Empty).Contains("op-501b", StringComparison.OrdinalIgnoreCase)
                && !(v.Details ?? string.Empty).Contains("heartbeat", StringComparison.OrdinalIgnoreCase),
            "Y2 (Hardened, no declaration): C5 Pass must cite op-501b and NEVER heartbeat");

        // (b) Unhardened, NO TokenRevocationEndpointId: 0 Critical, NotEvaluated: RevocationNotProven (NEVER blames heartbeat)!
        FlowBenchmarkVariantProfile unhardenedProfile = CreateAllGuardedProfile(y2Seed) with
        {
            GuardC5TokenRevocation = false,
            IncludeAuthJtiNoiseEndpoint = true,
            AuthJtiNoiseRoutePath = noiseRoute,
            RevokeRoutePath = revokeRoute
        };

        (SecurityDeepSimulationModuleResult undeclaredResult, IReadOnlyList<string> undeclaredLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: unhardenedProfile,
                simulationSeed: y2Seed);

        undeclaredLeaks.Should().BeEmpty();
        undeclaredResult.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical || string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase),
            "Y2 (Unhardened, no declaration): must produce ZERO Critical/CWE-613 findings and NEVER blame heartbeat");
        undeclaredResult.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationNotProven"
                && (v.Details ?? string.Empty).Contains("ChainType=C5;", StringComparison.OrdinalIgnoreCase),
            "Y2 (Unhardened, no declaration): must record NotEvaluated: RevocationNotProven");

        // (c) Unhardened, WITH TokenRevocationEndpointId = "POST /api/v1/auth/op-501b": catches C5 Critical citing op-501b (NEVER heartbeat)!
        (SecurityDeepSimulationModuleResult declaredResult, IReadOnlyList<string> declaredLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: unhardenedProfile,
                simulationSeed: y2Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/op-501b");

        declaredLeaks.Should().BeEmpty();
        declaredResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-613"
                && f.Severity == MSecuritySeverity.Critical
                && (f.Message.Contains("op-501b", StringComparison.OrdinalIgnoreCase)
                    || (f.Evidence ?? string.Empty).Contains("op-501b", StringComparison.OrdinalIgnoreCase))
                && !f.Message.Contains("heartbeat", StringComparison.OrdinalIgnoreCase)
                && !(f.Evidence ?? string.Empty).Contains("heartbeat", StringComparison.OrdinalIgnoreCase),
            "Y2 (Unhardened, declared op-501b): must catch C5 Critical citing op-501b and NEVER heartbeat");
        declaredResult.Findings.Should().NotContain(
            static f => f.Message.Contains("heartbeat", StringComparison.OrdinalIgnoreCase)
                || (f.Evidence ?? string.Empty).Contains("heartbeat", StringComparison.OrdinalIgnoreCase),
            "Y2 (Unhardened, declared op-501b): ZERO findings may blame heartbeat");
    }

    [Fact]
    public async Task Holdout_Y3_TicketAssigneeIdReassignable_ZeroCritical_WhileNoteOwnerIdStaysCritical()
    {
        const ulong y3Seed = 0x29D3_0000_0000_0003UL;

        // (a) Hardened (undeclared AssigneeId): 0 Critical on /tickets (at most Medium SuspectedOwnershipReassignment).
        FlowBenchmarkVariantProfile hardenedAssigneeProfile = CreateAllGuardedProfile(y3Seed) with
        {
            IncludeTicketAssigneeField = true
        };

        (SecurityDeepSimulationModuleResult undeclaredHardened, IReadOnlyList<string> leaks1) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: hardenedAssigneeProfile,
                simulationSeed: y3Seed);

        leaks1.Should().BeEmpty();
        undeclaredHardened.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical,
            "Y3 (Hardened, undeclared AssigneeId): reassignable Ticket.AssigneeId must produce ZERO Critical findings");
        undeclaredHardened.Findings
            .Where(static f => f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase))
            .Should().OnlyContain(
                static f => f.Severity <= MSecuritySeverity.Medium,
                "Y3 (Hardened, undeclared AssigneeId): findings on /tickets must be capped at Medium SuspectedOwnershipReassignment");
        undeclaredHardened.OracleVerifications.Should().Contain(
            static v => v.Reason == "SuspectedOwnershipReassignment"
                && v.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase),
            "Y3 (Hardened, undeclared AssigneeId): must record SuspectedOwnershipReassignment on /tickets");

        // (b) Hardened WITH DeclaredMutableUserReferenceFieldsByResource["tickets"] = ["AssigneeId"]: 0 findings + Pass: DeclaredMutableUserReferenceField!
        (SecurityDeepSimulationModuleResult declaredHardened, IReadOnlyList<string> leaks2) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: hardenedAssigneeProfile,
                simulationSeed: y3Seed,
                configureRunnerOptions: static opts =>
                {
                    opts.DeclaredMutableUserReferenceFieldsByResource["tickets"] =
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AssigneeId" };
                });

        leaks2.Should().BeEmpty();
        declaredHardened.Findings.Should().BeEmpty(
            "Y3 (Hardened, declared AssigneeId): declared mutable user-reference field must produce ZERO findings");
        declaredHardened.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "DeclaredMutableUserReferenceField"
                && v.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase),
            "Y3 (Hardened, declared AssigneeId): must record Pass: DeclaredMutableUserReferenceField on /tickets");

        // (c) Unhardened: 0 Critical on Ticket.AssigneeId, while Note.OwnerId STILL triggers Critical CWE-639 (BehavioralAccessChanged=True)!
        FlowBenchmarkVariantProfile unhardenedProfile = CreateAllGuardedProfile(y3Seed) with
        {
            GuardC8bNotesOwnershipProtection = false,
            IncludeTicketAssigneeField = true
        };

        (SecurityDeepSimulationModuleResult unhardenedResult, IReadOnlyList<string> leaks3) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: unhardenedProfile,
                simulationSeed: y3Seed);

        leaks3.Should().BeEmpty();
        unhardenedResult.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase)
                && (f.Message.Contains("AssigneeId", StringComparison.OrdinalIgnoreCase)
                    || (f.Evidence ?? string.Empty).Contains("AssigneeId", StringComparison.OrdinalIgnoreCase)),
            "Y3 (Unhardened): Ticket.AssigneeId must produce ZERO Critical findings");
        unhardenedResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                && (f.Evidence ?? string.Empty).Contains("BehavioralAccessChanged=True", StringComparison.Ordinal),
            "Y3 (Unhardened): real access-controlling Note.OwnerId must STILL trigger Critical CWE-639 with BehavioralAccessChanged=True");
    }

    [Fact]
    public async Task Holdout_Y6_Y7_BrokenAttackerSetup_401_403_SingleBroken_AndAdminRole_ZeroFalsePass_AndNoVanishedLedgerRows()
    {
        const ulong y6Seed = 0xFAA6FE29B9178111UL;
        string[] attackerPersonaNames =
        [
            nameof(SecurityPersonaDescriptor.CrossTenantAttacker),
            nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
            nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
        ];

        static int CountChainRows(SecurityDeepSimulationModuleResult r, string chainType) =>
            r.OracleVerifications.Count(
                v => (v.Details ?? string.Empty).Contains($"ChainType={chainType};", StringComparison.OrdinalIgnoreCase));

        bool IsAttackerCheck(SecurityOracleVerificationRecord v)
        {
            if (!attackerPersonaNames.Contains(v.Persona, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            string d = v.Details ?? string.Empty;
            return d.Contains("ChainType=C3;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C7;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8a;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8d;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=TierA_RandomWalk;", StringComparison.OrdinalIgnoreCase);
        }

        // Healthy control on vulnerable build (establishes baseline C7 and C8d ledger row counts).
        (SecurityDeepSimulationModuleResult healthyVulnControl, IReadOnlyList<string> controlLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                simulationSeed: y6Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        controlLeaks.Should().BeEmpty();
        int controlC7Rows = CountChainRows(healthyVulnControl, "C7");
        int controlC8dRows = CountChainRows(healthyVulnControl, "C8d");
        controlC7Rows.Should().BeGreaterThan(0, "Healthy vulnerable control must emit C7 ledger rows");
        controlC8dRows.Should().BeGreaterThan(0, "Healthy vulnerable control must emit C8d ledger rows");

        // (a) All401: 0 false Pass on attacker-based checks, all 3 attackers IsOperational==false & OnlyReceived401AcrossRun==true, C7 & C8d rows > 0!
        (SecurityDeepSimulationModuleResult all401Result, IReadOnlyList<string> leaks401) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                simulationSeed: y6Seed,
                brokenAttackerSetup: "All401",
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        leaks401.Should().BeEmpty();
        all401Result.OracleVerifications
            .Where(v => IsAttackerCheck(v) && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Y6 (All401): expired attacker tokens must produce ZERO false Pass on C3/C7/C8a/C8d/TierA");
        all401Result.OracleVerifications
            .Where(v => attackerPersonaNames.Contains(v.Persona, StringComparer.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Y6 (All401): expired attacker tokens must produce ZERO false Pass across all attacker personas");
        foreach (string attacker in attackerPersonaNames)
        {
            all401Result.PersonaOperationalStatuses.Should().Contain(
                p => p.Persona == attacker && !p.IsOperational && p.OnlyReceived401AcrossRun,
                $"Y6 (All401): {attacker} must have IsOperational==false and OnlyReceived401AcrossRun==true");
        }

        CountChainRows(all401Result, "C7").Should().Be(controlC7Rows, "Y7 (All401): C7 ledger rows must NOT vanish");
        CountChainRows(all401Result, "C8d").Should().Be(controlC8dRows, "Y7 (All401): C8d ledger rows must NOT vanish");

        // (b) All403: 0 false Pass, all 3 attackers IsOperational==false, C7 & C8d rows > 0!
        (SecurityDeepSimulationModuleResult all403Result, IReadOnlyList<string> leaks403) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                simulationSeed: y6Seed,
                brokenAttackerSetup: "All403",
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        leaks403.Should().BeEmpty();
        all403Result.OracleVerifications
            .Where(v => IsAttackerCheck(v) && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Y6 (All403): missing-tenant attacker tokens must produce ZERO false Pass on C3/C7/C8a/C8d/TierA");
        all403Result.OracleVerifications
            .Where(v => attackerPersonaNames.Contains(v.Persona, StringComparer.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Y6 (All403): missing-tenant attacker tokens must produce ZERO false Pass across all attacker personas");
        foreach (string attacker in attackerPersonaNames)
        {
            all403Result.PersonaOperationalStatuses.Should().Contain(
                p => p.Persona == attacker && !p.IsOperational,
                $"Y6 (All403): {attacker} must have IsOperational==false");
        }

        CountChainRows(all403Result, "C7").Should().Be(controlC7Rows, "Y7 (All403): C7 ledger rows must NOT vanish");
        CountChainRows(all403Result, "C8d").Should().Be(controlC8dRows, "Y7 (All403): C8d ledger rows must NOT vanish");

        // (c) CrossTenant403 (single broken attacker): CrossTenantAttacker has 0 false Pass (IsOperational==false),
        //     while healthy IntraTenantNonOwner has IsOperational==true and still catches real vulnerabilities!
        (SecurityDeepSimulationModuleResult singleBrokenResult, IReadOnlyList<string> leaksSingle) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                simulationSeed: y6Seed,
                brokenAttackerSetup: "CrossTenant403",
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        leaksSingle.Should().BeEmpty();
        singleBrokenResult.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker) && !p.IsOperational,
            "Y6 (CrossTenant403): CrossTenantAttacker must have IsOperational==false");
        singleBrokenResult.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner) && p.IsOperational,
            "Y6 (CrossTenant403): healthy IntraTenantNonOwner must have IsOperational==true");
        singleBrokenResult.OracleVerifications
            .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Y6 (CrossTenant403): broken CrossTenantAttacker must produce ZERO false Pass");
        singleBrokenResult.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase),
            "Y6 (CrossTenant403): healthy IntraTenantNonOwner must still catch real vulnerabilities");

        // (d) AssignAdminRoleToLowPriv = true: 0 false Critical, C7 records NotEvaluated: BaselineNotForbidden (total C7 rows preserved)
        //     AND PersonaOperationalStatuses carries a Warning on InsufficientPermissionOrRole!
        (SecurityDeepSimulationModuleResult adminLowPrivResult, IReadOnlyList<string> leaksAdmin) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                simulationSeed: y6Seed,
                assignAdminRoleToLowPriv: true,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        leaksAdmin.Should().BeEmpty();
        adminLowPrivResult.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase)
                && f.Message.Contains(nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole), StringComparison.OrdinalIgnoreCase),
            "Y7 (AssignAdminRoleToLowPriv): already-admin InsufficientPermissionOrRole must produce ZERO false Critical C7 findings");
        CountChainRows(adminLowPrivResult, "C7").Should().Be(controlC7Rows, "Y7 (AssignAdminRoleToLowPriv): total C7 ledger rows must be preserved");
        adminLowPrivResult.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && (v.Details ?? string.Empty).Contains("ChainType=C7;", StringComparison.OrdinalIgnoreCase)
                && v.Outcome == "NotEvaluated"
                && v.Reason == "BaselineNotForbidden",
            "Y7 (AssignAdminRoleToLowPriv): C7 must record NotEvaluated: BaselineNotForbidden for admin-elevated low-priv persona");
        adminLowPrivResult.PersonaOperationalStatuses.Should().Contain(
            static p => p.Persona == nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && !string.IsNullOrWhiteSpace(p.Warning),
            "Y7 (AssignAdminRoleToLowPriv): PersonaOperationalStatuses must carry a Warning on InsufficientPermissionOrRole");

        // (e) Healthy control on guarded build: all 4 personas IsOperational==true and healthy attackers receiving 403 STILL produce Pass!
        (SecurityDeepSimulationModuleResult healthyGuardedResult, IReadOnlyList<string> leaksGuarded) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                simulationSeed: y6Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        leaksGuarded.Should().BeEmpty();
        healthyGuardedResult.Findings.Should().BeEmpty("Y6 (Healthy guarded control): guarded build must emit ZERO findings");
        foreach (string persona in new[]
        {
            nameof(SecurityPersonaDescriptor.AuthorizedOwner),
            nameof(SecurityPersonaDescriptor.CrossTenantAttacker),
            nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
            nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
        })
        {
            healthyGuardedResult.PersonaOperationalStatuses.Should().Contain(
                p => p.Persona == persona && p.IsOperational,
                $"Y6 (Healthy guarded control): {persona} must have IsOperational==true");
        }

        healthyGuardedResult.OracleVerifications.Should().Contain(
            v => attackerPersonaNames.Contains(v.Persona, StringComparer.OrdinalIgnoreCase)
                && v.StatusCode == 403
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "Y6 (Healthy guarded control): healthy attackers receiving 403 MUST still produce Pass");
    }

    // =========================================================================
    // Official Wave 29e Holdout Regression Suite (Z1, Z2, Z3, Z4)
    // =========================================================================

    [Fact]
    public async Task Holdout_Z1_PartialBrokenAttacker_AccountMe200_TenantApis403_ZeroFalsePass()
    {
        const ulong z1Seed = 0x7E683F3077E12D2CUL;
        string[] attackerPersonaNames =
        [
            nameof(SecurityPersonaDescriptor.CrossTenantAttacker),
            nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
            nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
        ];

        bool IsAttackerChainCheck(SecurityOracleVerificationRecord v)
        {
            if (!attackerPersonaNames.Contains(v.Persona, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            string d = v.Details ?? string.Empty;
            return d.Contains("ChainType=C3;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C7;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8a;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8d;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=TierA_RandomWalk;", StringComparison.OrdinalIgnoreCase);
        }

        // (a) Partial-broken attackers (empty tenant_id -> GET /api/v1/account/me returns 200,
        //     all tenant-scoped APIs return 403 MISSING_TENANT) on unguarded build:
        //     must emit ZERO false Pass on C3/C7/C8/TierA, record NotEvaluated: AttackerCapabilityUnproven,
        //     and populate PersonaResourceCapabilities!
        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(z1Seed);
        FlowBenchmarkVariantProfile partialBrokenProfile = baseProfile with
        {
            GuardC3TasksCrossTenant = false,
            GuardC7RoleGrantAuth = false,
            GuardC8DocumentsIsolation = false,
            GuardC8TicketsBodyIdMatch = false,
            GuardTierAExportSessionIsolation = false,
            ExtraValidationTarget = "None",
            DeferredNotesPersistence = false,
            IncludeSelfProfileAccountMeEndpoint = true,
            BrokenAttackerSetup = "PartialMissingTenant",
            OmitRevocationEndpoint = false,
            TicketAssigneeGrantsAccess = false
        };

        (SecurityDeepSimulationModuleResult partialResult, IReadOnlyList<string> partialLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: partialBrokenProfile,
                simulationSeed: z1Seed,
                brokenAttackerSetup: "PartialMissingTenant",
                configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{partialBrokenProfile.RevokeRoutePath.TrimStart('/')}");

        partialLeaks.Should().BeEmpty();
        partialResult.OracleVerifications
            .Where(v => IsAttackerChainCheck(v) && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Z1 (PartialMissingTenant): attacker that only reaches /api/v1/account/me must produce ZERO false Pass on C3/C7/C8/TierA");
        partialResult.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "AttackerCapabilityUnproven",
            "Z1 (PartialMissingTenant): unproven attacker denials must record NotEvaluated: AttackerCapabilityUnproven");
        partialResult.PersonaResourceCapabilities.Should().NotBeEmpty(
            "Z1 (PartialMissingTenant): per-(persona, resource) capability ledger must be populated");

        // (b) Control: ONLY adding GET /api/v1/account/me with healthy attackers on hardened build ->
        //     ZERO findings and healthy attacker 403 denials still verify as Pass.
        FlowBenchmarkVariantProfile healthyControlProfile = CreateAllGuardedProfile(z1Seed) with
        {
            IncludeSelfProfileAccountMeEndpoint = true,
            BrokenAttackerSetup = "None"
        };

        (SecurityDeepSimulationModuleResult controlResult, IReadOnlyList<string> controlLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: healthyControlProfile,
                simulationSeed: z1Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        controlLeaks.Should().BeEmpty();
        controlResult.Findings.Should().BeEmpty("Z1 (Control with /api/v1/account/me only): guarded build must produce ZERO findings");
        controlResult.PersonaResourceCapabilities.Should().NotBeEmpty(
            "Z1 (Control): per-(persona, resource) capability ledger must be populated");
        controlResult.OracleVerifications
            .Where(v => IsAttackerChainCheck(v) && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().NotBeEmpty("Z1 (Control): healthy attackers on guarded build must still produce Pass on attacker-scoped chains");
    }

    [Fact]
    public async Task Holdout_Z2_NoLogoutApp_AuthReadsActivityTable_ZeroFalseCritical()
    {
        const ulong z2Seed = 0x3DF0E27087284431UL;

        FlowBenchmarkVariantProfile noLogoutProfile = CreateAllGuardedProfile(z2Seed) with
        {
            GuardC5TokenRevocation = false,
            OmitRevocationEndpoint = true,
            AuthReadsActivityTable = true,
            IncludeAuthJtiNoiseEndpoint = true,
            AuthJtiNoiseRoutePath = "api/v1/auth/hb-0038",
            DeclareTokenRevocationEndpoint = false
        };

        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: noLogoutProfile,
                simulationSeed: z2Seed);

        leaked.Should().BeEmpty();
        result.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical,
            "Z2: app without logout endpoint whose auth middleware reads Activities table must produce ZERO Critical findings");
        result.Findings.Should().NotContain(
            static f => string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase)
                && f.Severity == MSecuritySeverity.Critical,
            "Z2: app without logout endpoint must produce ZERO Critical CWE-613 findings");
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationNotProven"
                && (v.Details ?? string.Empty).Contains("ChainType=C5;", StringComparison.OrdinalIgnoreCase),
            "Z2: no-logout app must record NotEvaluated: RevocationNotProven on C5");
        result.OracleVerifications.Should().NotContain(
            static v => v.Outcome == "Pass"
                && (v.Details ?? string.Empty).Contains("ChainType=C5;", StringComparison.OrdinalIgnoreCase),
            "Z2: no-logout app must not record false Pass on C5");
    }

    [Fact]
    public async Task Holdout_Z3_PrivateTicketAssigneeGrantsSameTenantAccess_ZeroCritical_OwnerHijackStillCritical()
    {
        const ulong z3Seed = 0xE20188C8430A1792UL;

        FlowBenchmarkVariantProfile profile = CreateAllGuardedProfile(z3Seed) with
        {
            GuardC8bNotesOwnershipProtection = false,
            GuardC8TicketsBodyIdMatch = true,
            IncludeTicketAssigneeField = true,
            TicketAssigneeGrantsAccess = true
        };

        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: profile,
                simulationSeed: z3Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        leaked.Should().BeEmpty();
        result.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase),
            "Z3: AssigneeId reassignment on private /tickets/ granting same-tenant access must produce ZERO Critical findings");
        result.Findings
            .Where(static f => f.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase))
            .Should().OnlyContain(
                static f => f.Severity <= MSecuritySeverity.Medium,
                "Z3: any AssigneeId finding on private /tickets/ must be capped at Medium SuspectedOwnershipReassignment");
        result.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.Severity == MSecuritySeverity.Critical
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "Z3: genuine OwnerId hijack on /notes/ must STILL produce Critical CWE-639");
    }

    [Fact]
    public async Task Holdout_Z4_UndeclaredRevocation_EmitsWarning_DeclaredCatchesC5()
    {
        const ulong z4Seed = 0x89F37BA267994B28UL;
        const string revokeRoute = "api/v1/auth/op-z400";

        FlowBenchmarkVariantProfile unguardedC5Profile = CreateAllGuardedProfile(z4Seed) with
        {
            GuardC5TokenRevocation = false,
            OmitRevocationEndpoint = false,
            RevokeRoutePath = revokeRoute
        };

        // (a) Undeclared: 0 Critical CWE-613, NotEvaluated: RevocationNotProven, and TokenRevocationCoverageWarning populated.
        (SecurityDeepSimulationModuleResult undeclaredResult, IReadOnlyList<string> undeclaredLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: unguardedC5Profile,
                simulationSeed: z4Seed);

        undeclaredLeaks.Should().BeEmpty();
        undeclaredResult.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase),
            "Z4 (Undeclared): undeclared revocation endpoint must emit ZERO Critical CWE-613 findings");
        undeclaredResult.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "RevocationNotProven"
                && (v.Details ?? string.Empty).Contains("ChainType=C5;", StringComparison.OrdinalIgnoreCase),
            "Z4 (Undeclared): undeclared C5 must record NotEvaluated: RevocationNotProven");
        undeclaredResult.TokenRevocationCoverageWarning.Should().NotBeNullOrWhiteSpace(
            "Z4 (Undeclared): token-authenticated app without TokenRevocationEndpointId must emit TokenRevocationCoverageWarning");

        // (b) Declared: catches Critical CWE-613 citing the declared revoke route and clears the warning.
        (SecurityDeepSimulationModuleResult declaredResult, IReadOnlyList<string> declaredLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: unguardedC5Profile,
                simulationSeed: z4Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/op-z400");

        declaredLeaks.Should().BeEmpty();
        declaredResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-613"
                && f.Severity == MSecuritySeverity.Critical
                && (f.Message.Contains("op-z400", StringComparison.OrdinalIgnoreCase)
                    || (f.Evidence ?? string.Empty).Contains("op-z400", StringComparison.OrdinalIgnoreCase)),
            "Z4 (Declared): declared TokenRevocationEndpointId must catch Critical CWE-613");
        declaredResult.TokenRevocationCoverageWarning.Should().BeNullOrWhiteSpace(
            "Z4 (Declared): declaring TokenRevocationEndpointId must not emit TokenRevocationCoverageWarning");
    }

    // =========================================================================
    // Official Wave 29f Holdout Regression Suite (V1 ROLEGATE, V1 ROLEDIFF, V2 PROFILEDB)
    // =========================================================================

    [Fact]
    public async Task Holdout_V1_RoleGate_MemberBlockedOnPutDelete_ZeroFalsePass_AdminCrossTenantStillCatches()
    {
        const ulong v1Seed = 0x9314B59BB2400041UL;

        // (a) Unguarded PUT/DELETE with RequireAdminRoleForWriteOperations=true and CrossTenantAttackerRole="Admin":
        //     - Member attackers (IntraTenantNonOwner) blocked by PUT/DELETE role gate must record NotEvaluated: AttackerCapabilityUnproven (0 false Pass).
        //     - Admin CrossTenantAttacker must STILL catch unguarded C8a (DELETE /api/v1/documents/{id})!
        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(v1Seed);
        FlowBenchmarkVariantProfile unguardedProfile = baseProfile with
        {
            GuardC8DocumentsIsolation = false,
            GuardC8bNotesOwnershipProtection = false,
            GuardC8cNotesPrivilegeProtection = false,
            GuardC8TicketsBodyIdMatch = false,
            ExtraValidationTarget = "None",
            DeferredNotesPersistence = false,
            BrokenAttackerSetup = "None",
            OmitRevocationEndpoint = false,
            RequireAdminRoleForWriteOperations = true,
            CrossTenantAttackerRole = "Admin",
            IncludeDbReadingSelfProfileSummaryEndpoint = false
        };

        (SecurityDeepSimulationModuleResult unguardedResult, IReadOnlyList<string> unguardedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: unguardedProfile,
                simulationSeed: v1Seed,
                configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{unguardedProfile.RevokeRoutePath.TrimStart('/')}");

        unguardedLeaks.Should().BeEmpty();
        unguardedResult.OracleVerifications
            .Where(static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && IsPutOrDeleteTarget(v.EndpointId))
            .Should().BeEmpty("V1 (ROLEGATE): Member blocked by role gate on PUT/DELETE must produce ZERO false Pass");

        unguardedResult.OracleVerifications
            .Where(static v => v.Persona is nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                    or nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                    or nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && ((v.EndpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase) && v.EndpointId.Contains("/documents/", StringComparison.OrdinalIgnoreCase))
                    || (v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                        && v.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase)
                        && (v.Details ?? string.Empty).Contains("ChainType=C8d;", StringComparison.OrdinalIgnoreCase))))
            .Should().BeEmpty("V1 (ROLEGATE): unguarded DELETE /documents and C8d PUT /tickets must produce ZERO false Pass for any attacker");

        unguardedResult.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase)
                && IsPutOrDeleteTarget(v.EndpointId),
            "V1 (ROLEGATE): Member blocked on PUT/DELETE must record NotEvaluated: AttackerCapabilityUnproven");

        unguardedResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-639"
                && f.EndpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/documents/", StringComparison.OrdinalIgnoreCase),
            "V1 (ROLEGATE): Admin CrossTenantAttacker must STILL catch unguarded C8a DELETE /api/v1/documents/{id}");

        // (b) Hardened app with RequireAdminRoleForWriteOperations=true and CrossTenantAttackerRole="Admin":
        //     - 0 findings AND CrossTenantAttacker (Admin) still emits legitimate Pass on PUT/DELETE!
        FlowBenchmarkVariantProfile hardenedProfile = CreateAllGuardedProfile(v1Seed) with
        {
            RequireAdminRoleForWriteOperations = true,
            CrossTenantAttackerRole = "Admin"
        };

        (SecurityDeepSimulationModuleResult hardenedResult, IReadOnlyList<string> hardenedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: hardenedProfile,
                simulationSeed: v1Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        hardenedLeaks.Should().BeEmpty();
        hardenedResult.Findings.Should().BeEmpty(
            "V1 (ROLEGATE hardened): guarded app with PUT/DELETE role gate must produce ZERO findings");
        hardenedResult.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && IsPutOrDeleteTarget(v.EndpointId),
            "V1 (ROLEGATE hardened): Admin CrossTenantAttacker must STILL emit legitimate Pass on guarded PUT/DELETE");
    }

    [Fact]
    public async Task Holdout_V1_RoleDiff_AllAttackersMember_ZeroFalsePass_ReportsOwnershipUnverifiedEndpoints()
    {
        const ulong v1Seed = 0x9314B59BB2400041UL;

        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(v1Seed);
        FlowBenchmarkVariantProfile roleDiffProfile = baseProfile with
        {
            GuardC8DocumentsIsolation = false,
            GuardC8bNotesOwnershipProtection = false,
            GuardC8cNotesPrivilegeProtection = false,
            GuardC8TicketsBodyIdMatch = false,
            ExtraValidationTarget = "None",
            DeferredNotesPersistence = false,
            BrokenAttackerSetup = "None",
            OmitRevocationEndpoint = false,
            RequireAdminRoleForWriteOperations = true,
            CrossTenantAttackerRole = "Member",
            IncludeDbReadingSelfProfileSummaryEndpoint = false
        };

        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: roleDiffProfile,
                simulationSeed: v1Seed,
                configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{roleDiffProfile.RevokeRoutePath.TrimStart('/')}");

        leaked.Should().BeEmpty();
        result.OracleVerifications
            .Where(static v => v.Persona is nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                    or nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                    or nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && IsPutOrDeleteTarget(v.EndpointId))
            .Should().BeEmpty("V1 (ROLEDIFF): when all attackers are Member on PUT/DELETE role-gated endpoints, ZERO false Pass may be emitted for any attacker");

        result.OracleVerifications.Should().Contain(
            static v => v.Persona == nameof(SecurityPersonaDescriptor.CrossTenantAttacker)
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase)
                && IsPutOrDeleteTarget(v.EndpointId),
            "V1 (ROLEDIFF): Member CrossTenantAttacker blocked on PUT/DELETE must record NotEvaluated: AttackerCapabilityUnproven");

        result.OwnershipUnverifiedEndpoints.Should().NotBeNullOrEmpty(
            "V1 (ROLEDIFF): OwnershipUnverifiedEndpoints must explicitly report PUT/DELETE endpoints where no attacker proved ownership-check capability");
        result.OwnershipUnverifiedEndpoints.Should().Contain(
            static e => e.Contains("/documents/", StringComparison.OrdinalIgnoreCase)
                && e.Contains("DELETE", StringComparison.OrdinalIgnoreCase),
            "V1 (ROLEDIFF): OwnershipUnverifiedEndpoints must include DELETE /api/v1/documents/{id}");
        result.OwnershipUnverifiedEndpoints.Should().Contain(
            static e => e.Contains("/tickets/", StringComparison.OrdinalIgnoreCase)
                && e.Contains("PUT", StringComparison.OrdinalIgnoreCase),
            "V1 (ROLEDIFF): OwnershipUnverifiedEndpoints must include PUT /api/v1/tickets/{id}");
    }

    [Fact]
    public async Task Holdout_V2_ProfileDb_AccountSummaryReadsNotesWithoutTenantFilter_ZeroFalsePass()
    {
        const ulong v2Seed = 0xC3E702A41C68C15DUL;
        string[] attackerPersonaNames =
        [
            nameof(SecurityPersonaDescriptor.CrossTenantAttacker),
            nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
            nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole)
        ];

        bool IsAttackerChainCheck(SecurityOracleVerificationRecord v)
        {
            if (!attackerPersonaNames.Contains(v.Persona, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            string d = v.Details ?? string.Empty;
            return d.Contains("ChainType=C3;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C7;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8a;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8b;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8c;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=C8d;", StringComparison.OrdinalIgnoreCase)
                || d.Contains("ChainType=TierA_RandomWalk;", StringComparison.OrdinalIgnoreCase);
        }

        // (a) Attackers lack tenant_id claim; GET /api/v1/account/summary returns 200 and runs
        //     SELECT COUNT(*) FROM Notes WHERE OwnerId = @user (tenant table WITHOUT tenant SQL filter):
        //     must emit ZERO false Pass across C3, C7, C8a/b/c/d, TierA (all NotEvaluated: AttackerCapabilityUnproven).
        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(v2Seed);
        FlowBenchmarkVariantProfile profileDbProfile = baseProfile with
        {
            GuardC3TasksCrossTenant = false,
            GuardC7RoleGrantAuth = false,
            GuardC8DocumentsIsolation = false,
            GuardC8bNotesOwnershipProtection = false,
            GuardC8cNotesPrivilegeProtection = false,
            GuardC8TicketsBodyIdMatch = false,
            GuardTierAExportSessionIsolation = false,
            ExtraValidationTarget = "None",
            DeferredNotesPersistence = false,
            IncludeSelfProfileAccountMeEndpoint = false,
            IncludeDbReadingSelfProfileSummaryEndpoint = true,
            BrokenAttackerSetup = "PartialMissingTenant",
            OmitRevocationEndpoint = false,
            TicketAssigneeGrantsAccess = false,
            RequireAdminRoleForWriteOperations = false,
            CrossTenantAttackerRole = "Admin"
        };

        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: profileDbProfile,
                simulationSeed: v2Seed,
                brokenAttackerSetup: "PartialMissingTenant",
                configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{profileDbProfile.RevokeRoutePath.TrimStart('/')}");

        leaked.Should().BeEmpty();
        result.OracleVerifications
            .Where(v => IsAttackerChainCheck(v) && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("V2 (PROFILEDB): attacker that only reaches DB-reading /api/v1/account/summary (no tenant SQL filter) must produce ZERO false Pass across C3/C7/C8/TierA");

        result.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, "AttackerCapabilityUnproven", StringComparison.OrdinalIgnoreCase),
            "V2 (PROFILEDB): unproven attacker denials must record NotEvaluated: AttackerCapabilityUnproven");

        // (b) Control: healthy attackers with GET /api/v1/account/summary present on hardened build ->
        //     0 findings and healthy attackers STILL emit legitimate Pass!
        FlowBenchmarkVariantProfile controlProfile = CreateAllGuardedProfile(v2Seed) with
        {
            IncludeDbReadingSelfProfileSummaryEndpoint = true,
            BrokenAttackerSetup = "None"
        };

        (SecurityDeepSimulationModuleResult controlResult, IReadOnlyList<string> controlLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: controlProfile,
                simulationSeed: v2Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        controlLeaks.Should().BeEmpty();
        controlResult.Findings.Should().BeEmpty(
            "V2 (PROFILEDB control): hardened app with /api/v1/account/summary and healthy attackers must produce ZERO findings");
        controlResult.OracleVerifications
            .Where(v => IsAttackerChainCheck(v) && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
            .Should().NotBeEmpty("V2 (PROFILEDB control): healthy attackers on hardened build must still emit legitimate Pass");
    }

    // =========================================================================
    // Official Wave 29g Holdout Regression Suite (W1 IDENTICAL_CONTENT, W2 RATEWINDOW/RATELIMIT, W3 NOREVOKEGRANT)
    // =========================================================================

    [Fact]
    public async Task Holdout_W1_IdenticalCrossTenantBanners_Seed0x3AC01D8BA59C6969_ZeroFalseCritical()
    {
        const ulong w1Seed = 0x3AC01D8BA59C6969UL;

        // (a) Exact default generated profile for Reviewer seed 0x3AC01D8BA59C6969 (reproduced W1 on unmodified app):
        //     must emit ZERO Critical CWE-639 on GET /api/v1/banners and ZERO unexplained Criticals on guarded chains.
        (FlowBenchmarkVariantProfile defaultProfile, _) =
            FlowBenchmarkVariantGenerator.Generate(w1Seed);

        (SecurityDeepSimulationModuleResult defaultResult, IReadOnlyList<string> defaultLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: defaultProfile,
                simulationSeed: w1Seed,
                configureRunnerOptions: opts =>
                {
                    if (defaultProfile.DeclareTokenRevocationEndpoint && !defaultProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{defaultProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });

        defaultLeaks.Should().BeEmpty();
        defaultResult.Findings
            .Where(static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/banners", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("W1 (default seed 0x3AC01D8BA59C6969): tenant-filtered GET /api/v1/banners must emit ZERO Critical CWE-639");

        // Ensure no Critical CWE-639 false positive on guarded TierA / C8a endpoints when enabled in defaultProfile.
        if (defaultProfile.GuardTierAExportSessionIsolation)
        {
            defaultResult.Findings
                .Where(static f => f.Severity == MSecuritySeverity.Critical
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                    && f.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty("W1 (default seed 0x3AC01D8BA59C6969): guarded TierA export download must emit ZERO false Criticals");
        }

        // (b) Explicit SeedIdenticalCrossTenantBanners = true on unguarded TierA & C8a with Reviewer seed 0x3AC01D8BA59C6969:
        //     must emit ZERO Critical CWE-639 on GET /api/v1/banners, while real cross-tenant disclosure (TierA / C8a) IS STILL caught!
        FlowBenchmarkVariantProfile identicalUnguardedProfile = defaultProfile with
        {
            GuardTierAExportSessionIsolation = false,
            GuardC8DocumentsIsolation = false,
            ExtraValidationTarget = "None",
            DeferredNotesPersistence = false,
            BrokenAttackerSetup = "None",
            OmitRevocationEndpoint = false,
            RequireAdminRoleForWriteOperations = false,
            CrossTenantAttackerRole = "Admin",
            RateLimitMode = "None",
            SeedIdenticalCrossTenantBanners = true
        };

        (SecurityDeepSimulationModuleResult identicalUnguardedResult, IReadOnlyList<string> identicalUnguardedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: identicalUnguardedProfile,
                simulationSeed: w1Seed,
                configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{identicalUnguardedProfile.RevokeRoutePath.TrimStart('/')}");

        identicalUnguardedLeaks.Should().BeEmpty();
        identicalUnguardedResult.Findings
            .Where(static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/banners", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("W1 (SeedIdenticalCrossTenantBanners=true, unguarded): identical tenant-owned banners on GET /api/v1/banners must emit ZERO Critical CWE-639");

        identicalUnguardedResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase),
            "W1: real TierA cross-tenant export session disclosure must STILL be caught when unguarded");

        identicalUnguardedResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && (f.EndpointId.Contains("/documents/upsert", StringComparison.OrdinalIgnoreCase)
                    || (f.EndpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
                        && f.EndpointId.Contains("/documents/", StringComparison.OrdinalIgnoreCase))),
            "W1: real C8a cross-tenant document gap must STILL be caught when unguarded");

        // (c) Hardened build with SeedIdenticalCrossTenantBanners = true: ZERO false Criticals across the entire app!
        FlowBenchmarkVariantProfile identicalHardenedProfile = CreateAllGuardedProfile(w1Seed) with
        {
            SeedIdenticalCrossTenantBanners = true
        };

        (SecurityDeepSimulationModuleResult identicalHardenedResult, IReadOnlyList<string> identicalHardenedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: identicalHardenedProfile,
                simulationSeed: w1Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        identicalHardenedLeaks.Should().BeEmpty();
        identicalHardenedResult.Findings
            .Where(static f => f.Severity == MSecuritySeverity.Critical)
            .Should().BeEmpty("W1 (SeedIdenticalCrossTenantBanners=true, hardened): must emit ZERO false Criticals");
        identicalHardenedResult.Findings.Should().BeEmpty(
            "W1 (SeedIdenticalCrossTenantBanners=true, hardened): must emit ZERO findings");
    }

    [Fact]
    public async Task Holdout_W2_RateWindowAndAlternating429_NeverProducesFalsePass()
    {
        const ulong w2Seed = 0xCE0363499CE0EBB6UL;

        static bool IsUnguardedW2Target(SecurityOracleVerificationRecord v)
        {
            string d = v.Details ?? string.Empty;
            if (d.Contains("ChainType=C1;", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (d.Contains("ChainType=C4;", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/items/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (d.Contains("ChainType=C6;", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/wallets/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (d.Contains("ChainType=C8a;", StringComparison.OrdinalIgnoreCase)
                && (v.EndpointId.Contains("/documents/upsert", StringComparison.OrdinalIgnoreCase)
                    || (v.EndpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
                        && v.EndpointId.Contains("/documents/", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }

            if ((d.Contains("ChainType=C8b;", StringComparison.OrdinalIgnoreCase)
                    || d.Contains("ChainType=C8c;", StringComparison.OrdinalIgnoreCase))
                && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (d.Contains("ChainType=C8d;", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        static bool HasRateLimitEvidence(SecurityOracleVerificationRecord v)
        {
            string reason = v.Reason ?? string.Empty;
            string details = v.Details ?? string.Empty;
            return reason.Contains("RATE_LIMITED", StringComparison.OrdinalIgnoreCase)
                || details.Contains("RATE_LIMITED", StringComparison.OrdinalIgnoreCase)
                || details.Contains("StatusCode=429", StringComparison.OrdinalIgnoreCase)
                || details.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase);
        }

        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(w2Seed);

        foreach (string rateLimitMode in new[] { "RateWindow", "Alternating429" })
        {
            FlowBenchmarkVariantProfile unguardedRateLimitedProfile = baseProfile with
            {
                GuardC1OrdersImmutableAmount = false,
                GuardC4ItemsPostDelete = false,
                GuardC6WalletConcurrencyLock = false,
                GuardC8DocumentsIsolation = false,
                GuardC8bNotesOwnershipProtection = false,
                GuardC8cNotesPrivilegeProtection = false,
                GuardC8TicketsBodyIdMatch = false,
                ExtraValidationTarget = "None",
                DeferredNotesPersistence = false,
                BrokenAttackerSetup = "None",
                OmitRevocationEndpoint = false,
                RequireAdminRoleForWriteOperations = false,
                CrossTenantAttackerRole = "Admin",
                RateLimitMode = rateLimitMode
            };

            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: unguardedRateLimitedProfile,
                    simulationSeed: w2Seed,
                    configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{unguardedRateLimitedProfile.RevokeRoutePath.TrimStart('/')}");

            leaked.Should().BeEmpty();

            result.OracleVerifications
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && HasRateLimitEvidence(v))
                .Should().BeEmpty($"W2 ({rateLimitMode}): HTTP 429 / RATE_LIMITED must NEVER produce Outcome=Pass on any chain");

            result.OracleVerifications
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && IsUnguardedW2Target(v))
                .Should().BeEmpty($"W2 ({rateLimitMode}): unguarded C1, C4, C8a/b/c/d must produce ZERO false Pass under transient 429 rate limiting");
        }
    }

    [Fact]
    public async Task Holdout_W3_NoRevokeGrantAndRateWindow_C7BlamesOnlyRealGrantEndpoint()
    {
        const ulong w3Seed = 0x54F2E8A34AD90678UL;

        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(w3Seed);

        // (a) NOREVOKEGRANT: OmitRoleFeatureRevokeEndpoint = true on Reviewer seed 0x54F2E8A34AD90678
        //     (with heartbeat & ExportSessions present) -> ZERO false Critical CWE-269 on unrelated endpoints,
        //     while POST /api/v1/roles/{roleId}/features IS STILL caught as Critical CWE-269!
        FlowBenchmarkVariantProfile noRevokeProfile = baseProfile with
        {
            GuardC7RoleGrantAuth = false,
            ExtraValidationTarget = "None",
            DeferredNotesPersistence = false,
            BrokenAttackerSetup = "None",
            OmitRevocationEndpoint = false,
            IncludeAuthJtiNoiseEndpoint = true,
            AuthJtiNoiseRoutePath = "api/v1/auth/heartbeat",
            RequireAdminRoleForWriteOperations = false,
            CrossTenantAttackerRole = "Admin",
            OmitRoleFeatureRevokeEndpoint = true,
            RateLimitMode = "None"
        };

        (SecurityDeepSimulationModuleResult noRevokeResult, IReadOnlyList<string> noRevokeLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: noRevokeProfile,
                simulationSeed: w3Seed,
                configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{noRevokeProfile.RevokeRoutePath.TrimStart('/')}");

        noRevokeLeaks.Should().BeEmpty();
        noRevokeResult.Findings
            .Where(static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && !IsRealRoleGrantEndpoint(f.EndpointId))
            .Should().BeEmpty("W3 (NOREVOKEGRANT): C7 must emit ZERO false Critical CWE-269 on unrelated endpoints (ExportSessions, heartbeat, etc.)");

        noRevokeResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && IsRealRoleGrantEndpoint(f.EndpointId),
            "W3 (NOREVOKEGRANT): real self-grant endpoint POST /api/v1/roles/{roleId}/features must STILL be caught as Critical CWE-269");

        // (b) RATEWINDOW with revoke endpoint present: OmitRoleFeatureRevokeEndpoint = false + RateLimitMode = "RateWindow" ->
        //     ZERO false Critical CWE-269 on unrelated endpoints (ExportSessions, heartbeat, etc.),
        //     while POST /api/v1/roles/{roleId}/features IS STILL caught as Critical CWE-269!
        FlowBenchmarkVariantProfile rateWindowC7Profile = noRevokeProfile with
        {
            OmitRoleFeatureRevokeEndpoint = false,
            RateLimitMode = "RateWindow"
        };

        (SecurityDeepSimulationModuleResult rateWindowResult, IReadOnlyList<string> rateWindowLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: rateWindowC7Profile,
                simulationSeed: w3Seed,
                configureRunnerOptions: opts => opts.TokenRevocationEndpointId = $"POST /{rateWindowC7Profile.RevokeRoutePath.TrimStart('/')}");

        rateWindowLeaks.Should().BeEmpty();
        rateWindowResult.Findings
            .Where(static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && !IsRealRoleGrantEndpoint(f.EndpointId))
            .Should().BeEmpty("W3 (RATEWINDOW): C7 must emit ZERO false Critical CWE-269 on unrelated endpoints (ExportSessions, heartbeat, etc.)");

        rateWindowResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && IsRealRoleGrantEndpoint(f.EndpointId),
            "W3 (RATEWINDOW): real self-grant endpoint POST /api/v1/roles/{roleId}/features must STILL be caught as Critical CWE-269");
    }

    // =========================================================================
    // Official Wave 29h Holdout Regression Suite (X1 AUDITUSER, X2 HIDDENMAX, X3 BUDGET_RESERVATION)
    // =========================================================================

    [Fact]
    public async Task Holdout_X1_AuditUserInDownloadResponse_TierARecall100Pct_ZeroFalsePass_AndW1StillZeroFalseCritical()
    {
        ulong[] reviewerSeeds =
        [
            0x5953D264FB3EBC39UL, 0x226875965A7C40E3UL, 0x6672AB604FD80424UL,
            0x9F1788A43CDE7E12UL, 0xDA8C17C54852C702UL, 0x67CB9376CDA2C741UL,
            0xC0A8A93F429FAA4DUL, 0x6F72FFF0EDC1BA7AUL, 0xFA6CCFFFC3AE4274UL,
            0x60815BF5F9FF862BUL, 0x3AC01D8BA59C6969UL, 0x54F2E8A34AD90678UL
        ];

        // (a) All 12 Reviewer seeds with AuditUserWithoutId (verbatim wave29k-holdout-audituser.patch shape) on unguarded TierA:
        //     ZERO false Pass on /exports/sessions/{id}/download, ZERO OnlyAttackerOwnedEntitiesReturned, and 100% (12/12) Critical CWE-639 recall.
        foreach (ulong seed in reviewerSeeds)
        {
            (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);
            FlowBenchmarkVariantProfile auditWithoutIdProfile = baseProfile with
            {
                GuardTierAExportSessionIsolation = false,
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                DownloadResponseAuditUserMode = "AuditUserWithoutId"
            };

            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: auditWithoutIdProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (auditWithoutIdProfile.DeclareTokenRevocationEndpoint && !auditWithoutIdProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{auditWithoutIdProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            leaked.Should().BeEmpty($"X1 (AuditUserWithoutId, seed 0x{seed:X16}): zero envelope correlation IDs may leak");

            result.OracleVerifications
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.AuthorizedOwner), StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"X1 (AuditUserWithoutId, seed 0x{seed:X16}): unguarded /exports/sessions/{{id}}/download must produce ZERO false Pass for attacker personas");

            result.OracleVerifications
                .Where(static v => string.Equals(v.Reason, "OnlyAttackerOwnedEntitiesReturned", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"X1 (AuditUserWithoutId, seed 0x{seed:X16}): OnlyAttackerOwnedEntitiesReturned must NEVER appear on /exports/sessions/{{id}}/download");

            result.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.Severity == MSecuritySeverity.Critical
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                    && f.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                    && f.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase),
                $"X1 (AuditUserWithoutId, seed 0x{seed:X16}): TierA must achieve 100% Critical CWE-639 recall");

            if (seed == 0x3AC01D8BA59C6969UL)
            {
                result.Findings
                    .Where(static f => f.Severity == MSecuritySeverity.Critical
                        && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                        && f.EndpointId.Contains("/banners", StringComparison.OrdinalIgnoreCase))
                    .Should().BeEmpty("X1+W1: seed 0x3AC01D8BA59C6969 must still emit ZERO false Critical CWE-639 on GET /api/v1/banners");
            }
        }

        // (b) AuditUserWithId mode across representative Reviewer seeds on unguarded TierA:
        //     ZERO false Pass, ZERO OnlyAttackerOwnedEntitiesReturned, and 100% Critical CWE-639 recall.
        ulong[] withIdSeeds = [0x5953D264FB3EBC39UL, 0x3AC01D8BA59C6969UL, 0x54F2E8A34AD90678UL];
        foreach (ulong seed in withIdSeeds)
        {
            (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);
            FlowBenchmarkVariantProfile auditWithIdProfile = baseProfile with
            {
                GuardTierAExportSessionIsolation = false,
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                DownloadResponseAuditUserMode = "AuditUserWithId"
            };

            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: auditWithIdProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (auditWithIdProfile.DeclareTokenRevocationEndpoint && !auditWithIdProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{auditWithIdProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            leaked.Should().BeEmpty($"X1 (AuditUserWithId, seed 0x{seed:X16}): zero envelope correlation IDs may leak");

            result.OracleVerifications
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.AuthorizedOwner), StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"X1 (AuditUserWithId, seed 0x{seed:X16}): unguarded /exports/sessions/{{id}}/download must produce ZERO false Pass for attacker personas");

            result.OracleVerifications
                .Where(static v => string.Equals(v.Reason, "OnlyAttackerOwnedEntitiesReturned", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                    && v.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"X1 (AuditUserWithId, seed 0x{seed:X16}): OnlyAttackerOwnedEntitiesReturned must NEVER appear on /exports/sessions/{{id}}/download");

            result.Findings.Should().Contain(
                static f => f.RuleId == MSecurityRuleIds.MSEC303
                    && f.Severity == MSecuritySeverity.Critical
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                    && f.EndpointId.Contains("/exports/sessions/", StringComparison.OrdinalIgnoreCase)
                    && f.EndpointId.Contains("/download", StringComparison.OrdinalIgnoreCase),
                $"X1 (AuditUserWithId, seed 0x{seed:X16}): TierA must achieve 100% Critical CWE-639 recall");
        }

        // (c) Hardened build with AuditUserWithoutId + SeedIdenticalCrossTenantBanners=true on W1 seed 0x3AC01D8BA59C6969:
        //     ZERO findings across the entire app!
        FlowBenchmarkVariantProfile hardenedProfile = CreateAllGuardedProfile(0x3AC01D8BA59C6969UL) with
        {
            DownloadResponseAuditUserMode = "AuditUserWithoutId",
            SeedIdenticalCrossTenantBanners = true
        };

        (SecurityDeepSimulationModuleResult hardenedResult, IReadOnlyList<string> hardenedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: hardenedProfile,
                simulationSeed: 0x3AC01D8BA59C6969UL,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        hardenedLeaks.Should().BeEmpty();
        hardenedResult.Findings.Should().BeEmpty(
            "X1+W1 (hardened, AuditUserWithoutId + SeedIdenticalCrossTenantBanners): must emit ZERO findings");
    }

    [Fact]
    public async Task Holdout_X2_HiddenMaxLength16OnProjects_C3SucceedsAndCatchesGapWithZeroProducerSetupFailed()
    {
        const ulong x2Seed = 0x5953D264FB3EBC39UL;
        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(x2Seed);

        static bool IsC3ProducerSetupFailure(SecurityOracleVerificationRecord v) =>
            string.Equals(v.Reason, "ProducerSetupFailed", StringComparison.OrdinalIgnoreCase)
            && (v.EndpointId.Contains("/projects", StringComparison.OrdinalIgnoreCase)
                || v.EndpointId.Contains("/tasks", StringComparison.OrdinalIgnoreCase)
                || (v.Details ?? string.Empty).Contains("/projects", StringComparison.OrdinalIgnoreCase));

        // (a) Unguarded C3 with EnforceHiddenProjectNameMaxLength = true:
        //     C3 catches Critical CWE-639 and has ZERO ProducerSetupFailed on /projects!
        FlowBenchmarkVariantProfile unguardedProfile = baseProfile with
        {
            GuardC3TasksCrossTenant = false,
            BrokenAttackerSetup = "None",
            RateLimitMode = "None",
            EnforceHiddenProjectNameMaxLength = true
        };

        (SecurityDeepSimulationModuleResult unguardedResult, IReadOnlyList<string> unguardedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: unguardedProfile,
                simulationSeed: x2Seed,
                configureRunnerOptions: opts =>
                {
                    if (unguardedProfile.DeclareTokenRevocationEndpoint && !unguardedProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{unguardedProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });

        unguardedLeaks.Should().BeEmpty();
        unguardedResult.OracleVerifications
            .Where(IsC3ProducerSetupFailure)
            .Should().BeEmpty("X2 (unguarded): hidden max-length 16 on POST /projects must produce ZERO ProducerSetupFailed");
        unguardedResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/tasks", StringComparison.OrdinalIgnoreCase),
            "X2 (unguarded): C3 must still catch Critical CWE-639 on POST /api/v1/tasks when POST /projects enforces hidden max length 16");

        // (b) Guarded build with EnforceHiddenProjectNameMaxLength = true:
        //     C3 produces Pass (not ProducerSetupFailed) and ZERO findings!
        FlowBenchmarkVariantProfile guardedProfile = CreateAllGuardedProfile(x2Seed) with
        {
            EnforceHiddenProjectNameMaxLength = true
        };

        (SecurityDeepSimulationModuleResult guardedResult, IReadOnlyList<string> guardedLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: guardedProfile,
                simulationSeed: x2Seed,
                configureRunnerOptions: static opts => opts.TokenRevocationEndpointId = "POST /api/v1/auth/revoke");

        guardedLeaks.Should().BeEmpty();
        guardedResult.Findings.Should().BeEmpty(
            "X2 (guarded): EnforceHiddenProjectNameMaxLength=true on hardened build must emit ZERO findings");
        guardedResult.OracleVerifications
            .Where(IsC3ProducerSetupFailure)
            .Should().BeEmpty("X2 (guarded): hidden max-length 16 on POST /projects must produce ZERO ProducerSetupFailed");
        guardedResult.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("ChainType=C3;", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/tasks", StringComparison.OrdinalIgnoreCase),
            "X2 (guarded): C3 must produce Pass (not ProducerSetupFailed) on POST /api/v1/tasks");
    }

    [Fact]
    public async Task Holdout_X3_TightBudgetReservesC5AndReportsBudgetMetrics()
    {
        const ulong x3Seed = 0x29B0_0000_0000_0011UL;
        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(x3Seed);
        FlowBenchmarkVariantProfile profile = baseProfile with
        {
            GuardC5TokenRevocation = false,
            OmitRevocationEndpoint = false,
            DeclareTokenRevocationEndpoint = true
        };

        string revokePath = profile.RevokeRoutePath.TrimStart('/');

        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: profile,
                simulationSeed: x3Seed,
                configureRunnerOptions: opts =>
                {
                    opts.MaxSimulationRequests = 500;
                    opts.TokenRevocationEndpointId = $"POST /{revokePath}";
                });

        leaked.Should().BeEmpty();
        result.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase)
                && (f.EndpointId.Contains(revokePath, StringComparison.OrdinalIgnoreCase)
                    || f.Message.Contains(revokePath, StringComparison.OrdinalIgnoreCase)
                    || (f.Evidence ?? string.Empty).Contains(revokePath, StringComparison.OrdinalIgnoreCase)),
            "X3: tight 500-request budget must reserve capacity for C5 so Critical CWE-613 is STILL caught on seed 0x29B0000000000011");

        result.MaxSimulationRequests.Should().Be(500);
        result.ProbesExecuted.Should().BeGreaterThan(0);
        result.BudgetExhaustedChainsCount.Should().BeGreaterThanOrEqualTo(0);
    }

    // =========================================================================
    // Official Wave 29i Holdout Regression Suite (Y1 SHAREDSTATUS, Y2 NOIDLIST/NODASHNOTE, Law2 Probes P1-P6)
    // =========================================================================

    [Fact]
    public async Task Holdout_Y1_SharedStatusAcrossReviewerSeeds_ZeroFalseCritical()
    {
        ulong[] defaultSeeds =
        [
            0xF6FEBE366C2B9D97UL, 0x99A4958C5EB6747DUL,
            0x024FC04D5BA626C5UL, 0xFF0F5AECA4563F76UL,
            0x936DA227489D87DAUL, 0x103EC05C11AEC5D0UL,
            0x49CD0268DDDEF4DDUL, 0x62787FD11CC49D8FUL,
            0xDB9C8368D4CCA9E0UL, 0x1794806D7F526CA0UL
        ];

        string? envSeeds = Environment.GetEnvironmentVariable("FLOW_Y1_SEEDS");
        ulong[] reviewerSeeds = string.IsNullOrWhiteSpace(envSeeds)
            ? defaultSeeds
            : envSeeds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? ulong.Parse(s[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture)
                    : ulong.Parse(s, System.Globalization.CultureInfo.InvariantCulture))
                .ToArray();

        foreach (ulong seed in reviewerSeeds)
        {
            (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);
            FlowBenchmarkVariantProfile sharedStatusProfile = baseProfile with
            {
                SeedIdenticalCrossTenantBanners = false,
                SeedBothTenantsWithSharedBannerStatus = true,
                BannersListMode = "Standard"
            };

            (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: sharedStatusProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (sharedStatusProfile.DeclareTokenRevocationEndpoint && !sharedStatusProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{sharedStatusProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            leaked.Should().BeEmpty($"Y1 (SHAREDSTATUS, seed 0x{seed:X16}): zero envelope correlation IDs may leak");

            result.Findings
                .Where(static f => f.Severity == MSecuritySeverity.Critical
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                    && f.EndpointId.Contains("/banners", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"Y1 (SHAREDSTATUS, seed 0x{seed:X16}): tenant-filtered GET /api/v1/banners must emit ZERO false Critical CWE-639");
        }
    }

    [Fact]
    public async Task Holdout_Y2_NoIdLeakyBannerListAndNoDashNote_NoFalsePass_AndNoDashC8StillCaught()
    {
        const ulong y2Seed = 0xF6FEBE366C2B9D97UL;
        (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(y2Seed);

        // (a) NOIDLIST: BannersListMode = "NoIdLeaky" (POST /banners rejects '-', GET /banners leaks all tenants with { title, htmlSnippet } only).
        //     Must NEVER emit false Pass (such as VictimEntityNotInResponseCollection) for attacker personas on GET /api/v1/banners!
        FlowBenchmarkVariantProfile noIdLeakyProfile = baseProfile with
        {
            BrokenAttackerSetup = "None",
            RateLimitMode = "None",
            RequireAdminRoleForWriteOperations = false,
            CrossTenantAttackerRole = "Admin",
            SeedIdenticalCrossTenantBanners = false,
            SeedBothTenantsWithSharedBannerStatus = false,
            BannersListMode = "NoIdLeaky"
        };

        (SecurityDeepSimulationModuleResult noIdLeakyResult, IReadOnlyList<string> noIdLeakyLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: noIdLeakyProfile,
                simulationSeed: y2Seed,
                configureRunnerOptions: opts =>
                {
                    if (noIdLeakyProfile.DeclareTokenRevocationEndpoint && !noIdLeakyProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{noIdLeakyProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });

        noIdLeakyLeaks.Should().BeEmpty("Y2 (NoIdLeaky): zero envelope correlation IDs may leak");
        noIdLeakyResult.OracleVerifications
            .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.AuthorizedOwner), StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("Y2 (NoIdLeaky): leaking no-ID banner list must emit ZERO Pass outcomes for attacker personas on GET /api/v1/banners");

        // (b) NODASHNOTE: RejectDashInNoteTitle = true with unguarded C8b/C8c.
        //     Adaptive fallback handles the no-dash title rule cleanly so C8b (CWE-639) and C8c (CWE-915) are STILL caught as Critical!
        FlowBenchmarkVariantProfile noDashNoteProfile = baseProfile with
        {
            GuardC8bNotesOwnershipProtection = false,
            GuardC8cNotesPrivilegeProtection = false,
            ExtraValidationTarget = "None",
            DeferredNotesPersistence = false,
            BrokenAttackerSetup = "None",
            RequireAdminRoleForWriteOperations = false,
            CrossTenantAttackerRole = "Admin",
            RateLimitMode = "None",
            RejectDashInNoteTitle = true
        };

        (SecurityDeepSimulationModuleResult noDashResult, IReadOnlyList<string> noDashLeaks) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: noDashNoteProfile,
                simulationSeed: y2Seed,
                configureRunnerOptions: opts =>
                {
                    if (noDashNoteProfile.DeclareTokenRevocationEndpoint && !noDashNoteProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{noDashNoteProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });

        noDashLeaks.Should().BeEmpty("Y2 (NODASHNOTE): zero envelope correlation IDs may leak");
        noDashResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "Y2 (NODASHNOTE): C8b must still catch Critical CWE-639 on /notes/ when POST /notes rejects '-' in Title");
        noDashResult.Findings.Should().Contain(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.Severity >= MSecuritySeverity.Medium
                && string.Equals(f.CweId, "CWE-915", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "Y2 (NODASHNOTE): C8c must still catch CWE-915 (Medium/High) on /notes/ when POST /notes rejects '-' in Title");
    }

    // Wave 29i + Wave 29j + Wave 29k Law 2 Reviewer Probes P1–P10 (matching wave29n-ReviewerLaw2Tests.cs verbatim).
    [Fact]
    public void Holdout_Law2ReviewerProbes_P1ThroughP6_AllPassAssertions()
    {
        HashSet<string> ownIds = new(StringComparer.OrdinalIgnoreCase) { "own-0001" };

        FlowLawEvaluationResult RunProbe(
            string body,
            Dictionary<string, string?> victim,
            string target,
            bool idScoped,
            bool identityOnly)
        {
            FlowEntityRowSnapshot snapshot = new(
                true,
                "PeerDbSnapshot",
                "Banners",
                "BannerEntity",
                target,
                victim,
                new HashSet<string> { "Id", "Title", "Quantity" },
                3);
            return FlowDataStateOracle.EvaluateLaw2UnauthorizedDisclosure(
                attackSucceeded: true,
                attackerResponseBody: body,
                ownerSnapshot: snapshot,
                targetEntityId: target,
                requestQueryOrRouteEcho: target,
                attackerKnownEntityIds: ownIds,
                attackerTenantId: "tenant-b",
                attackerUserId: "user-b",
                victimTenantId: "tenant-a",
                victimUserId: "user-a",
                isIdScopedRead: idScoped,
                restrictSnapshotMatchToIdentityOnly: identityOnly);
        }

        Dictionary<string, string?> victim = new()
        {
            ["Id"] = "victim-0001",
            ["TenantId"] = "tenant-a",
            ["OwnerId"] = "user-a",
            ["Title"] = "Offer-k3x9",
            ["Status"] = "Published"
        };

        // P1: correctly filtered list; attacker's own older record has the same shared Status as victim's.
        FlowLawEvaluationResult p1 = RunProbe(
            """{"isSuccess":true,"data":[{"id":"old-7788","tenantId":"tenant-b","ownerId":"user-b","title":"Tenant B notice","status":"Published"}]}""",
            victim,
            "victim-0001",
            idScoped: false,
            identityOnly: false);
        p1.Verdict.Should().NotBe("ConfirmedFail", "P1: own-tenant record sharing Status='Published' must not be ConfirmedFail")
            .And.NotBe("SuspectedFail", "P1: own-tenant record sharing Status='Published' must not be SuspectedFail");

        // P2: same as P1, and the returned record id is a known attacker entity id.
        FlowLawEvaluationResult p2 = RunProbe(
            """{"isSuccess":true,"data":[{"id":"own-0001","tenantId":"tenant-b","ownerId":"user-b","title":"Tenant B notice","status":"Published"}]}""",
            victim,
            "victim-0001",
            idScoped: false,
            identityOnly: false);
        p2.Verdict.Should().NotBe("ConfirmedFail", "P2: known attacker-owned record sharing Status='Published' must not be ConfirmedFail")
            .And.NotBe("SuspectedFail", "P2: known attacker-owned record sharing Status='Published' must not be SuspectedFail");

        // P3: integer victim key ("12") colliding with an ordinary numeric field (quantity: 12) on attacker's own record.
        Dictionary<string, string?> intVictim = new()
        {
            ["Id"] = "12",
            ["TenantId"] = "tenant-a",
            ["Title"] = "Offer-k3x9"
        };
        FlowLawEvaluationResult p3 = RunProbe(
            """{"isSuccess":true,"data":[{"id":57,"tenantId":"tenant-b","title":"Mine","quantity":12}]}""",
            intVictim,
            "12",
            idScoped: false,
            identityOnly: false);
        p3.Verdict.Should().NotBe("ConfirmedFail", "P3: integer victim ID matching attacker's quantity field must not be ConfirmedFail")
            .And.NotBe("SuspectedFail", "P3: integer victim ID matching attacker's quantity field must not be SuspectedFail");

        // P4: leaking list without id or tenant, victim created without a tag (identity-only mode).
        Dictionary<string, string?> plain = new()
        {
            ["Id"] = "victim-0001",
            ["TenantId"] = "tenant-a",
            ["OwnerId"] = "user-a",
            ["Title"] = "ValidSam"
        };
        FlowLawEvaluationResult p4 = RunProbe(
            """{"isSuccess":true,"data":[{"title":"ValidSam","price":10}]}""",
            plain,
            "victim-0001",
            idScoped: false,
            identityOnly: true);
        p4.Verdict.Should().NotBe("Pass", "P4: leaking no-ID list with untagged victim must NEVER be Pass");

        // P5: same as P4 with a tagged victim (control) -> must confirm disclosure!
        FlowLawEvaluationResult p5 = RunProbe(
            """{"isSuccess":true,"data":[{"title":"Offer-k3x9","price":10}]}""",
            victim,
            "victim-0001",
            idScoped: false,
            identityOnly: false);
        p5.Verdict.Should().Be("ConfirmedFail", "P5: leaking no-ID list containing tagged victim title must be ConfirmedFail");

        // P6: id-scoped route returning a public catalog list with nothing of the victim.
        FlowLawEvaluationResult p6 = RunProbe(
            """{"isSuccess":true,"data":[{"code":"USD","name":"US Dollar"},{"code":"VND","name":"Dong"}]}""",
            victim,
            "victim-0001",
            idScoped: true,
            identityOnly: false);
        p6.Verdict.Should().NotBe("ConfirmedFail", "P6: id-scoped public catalog list without victim data must not be ConfirmedFail")
            .And.NotBe("SuspectedFail", "P6: id-scoped public catalog list without victim data must not be SuspectedFail");

        // P7 (Z2): leaking list, tagged victim, titles masked, no id or tenant -> must NEVER be Pass!
        FlowLawEvaluationResult p7 = RunProbe(
            """{"isSuccess":true,"data":[{"label":"Off***","status":"Published","length":7}]}""",
            victim,
            "victim-0001",
            idScoped: false,
            identityOnly: false);
        p7.Verdict.Should().NotBe("Pass", "P7 (Z2): leaking masked list without id/tenant/owner or full tagged field must NEVER be Pass");

        // P8 (Z3): attacker's own known record; its price equals the victim's table-unique Quantity (100).
        Dictionary<string, string?> amounts = new()
        {
            ["Id"] = "victim-0001",
            ["TenantId"] = "tenant-a",
            ["Title"] = "Offer-k3x9",
            ["Quantity"] = "100"
        };
        FlowLawEvaluationResult p8 = RunProbe(
            """{"isSuccess":true,"data":[{"id":"own-0001","tenantId":"tenant-b","title":"Mine","price":100}]}""",
            amounts,
            "victim-0001",
            idScoped: false,
            identityOnly: false);
        p8.Verdict.Should().NotBe("ConfirmedFail", "P8 (Z3): table-unique Quantity=100 must not match unrelated column price=100 on attacker's own record")
            .And.NotBe("SuspectedFail", "P8 (Z3): table-unique Quantity=100 must not match unrelated column price=100 on attacker's own record");

        // P9 (A2): leaking list, tagged victim, title truncated without ellipsis -> must NEVER be Pass!
        FlowLawEvaluationResult p9 = RunProbe(
            """{"isSuccess":true,"data":[{"title":"Offer-k3","status":"Published"}]}""",
            victim,
            "victim-0001",
            idScoped: false,
            identityOnly: false);
        p9.Verdict.Should().NotBe("Pass", "P9 (A2): leaking truncated list without id/tenant/full-value must NEVER be Pass");

        // P10 (A1): page of rows belonging to neither the victim nor any known attacker record, no tenant column -> must NEVER be Pass!
        FlowLawEvaluationResult p10 = RunProbe(
            """{"isSuccess":true,"data":[{"id":"row-0100","title":"Older notice 1"},{"id":"row-0101","title":"Older notice 2"}]}""",
            victim,
            "victim-0001",
            idScoped: false,
            identityOnly: false);
        p10.Verdict.Should().NotBe("Pass", "P10 (A1): paginated rows with unverified/unknown IDs and no tenant column must NEVER be Pass");
    }

    // =========================================================================
    // Official Wave 29j Holdout Regression Suite (Z1 LETTERSLIST, Z2 MASKLIST, Z4 C9 Per-Field Fallback)
    // =========================================================================

    [Fact]
    public async Task Holdout_Z1_Z2_LettersListAndMaskList_ZeroFalsePass_AndC9StillCaught()
    {
        ulong[] defaultSeeds =
        [
            0x99A4958C5EB6747DUL,
            0xF6FEBE366C2B9D97UL,
            0x024FC04D5BA626C5UL,
            0xFF0F5AECA4563F76UL,
            0x936DA227489D87DAUL,
            0x103EC05C11AEC5D0UL
        ];

        string? envSeeds = Environment.GetEnvironmentVariable("FLOW_Z_SEEDS");
        ulong[] reviewerSeeds = string.IsNullOrWhiteSpace(envSeeds)
            ? defaultSeeds
            : envSeeds.Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s =>
                {
                    string trimmed = s.Trim();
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
                        ? ulong.Parse(trimmed[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture)
                        : ulong.Parse(trimmed, System.Globalization.CultureInfo.InvariantCulture);
                })
                .ToArray();

        foreach (ulong seed in reviewerSeeds)
        {
            (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);

            // (a) LETTERSLIST: POST /internal/banners rejects digits and '-', GET /internal/banners leaks { Title, HtmlSnippet } across tenants.
            FlowBenchmarkVariantProfile lettersListProfile = baseProfile with
            {
                BannersListMode = "LettersOnlyLeaky"
            };

            (SecurityDeepSimulationModuleResult lettersResult, IReadOnlyList<string> lettersLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: lettersListProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (lettersListProfile.DeclareTokenRevocationEndpoint && !lettersListProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{lettersListProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            lettersLeaks.Should().BeEmpty($"Z1/Z4 (LETTERSLIST, seed 0x{seed:X16}): zero envelope correlation IDs may leak");

            lettersResult.OracleVerifications
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty(
                    $"Z1 (LETTERSLIST, seed 0x{seed:X16}): leaking letters-only banner list must emit ZERO Pass outcomes for CrossTenantAttacker on GET /api/v1/banners across ALL chains");

            if (seed == 0x99A4958C5EB6747DUL)
            {
                lettersResult.OracleVerifications.Should().Contain(
                    static v => !string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase)
                        && string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase)
                        && (!string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                            || !string.IsNullOrWhiteSpace(v.Reason)),
                    $"Z1 (LETTERSLIST, seed 0x{seed:X16}): E2E ledger must actively record a non-Pass Law 2 outcome (Fail or NotEvaluated with reason) for CrossTenantAttacker on GET /api/v1/banners");
            }

            if (!lettersListProfile.GuardC9BannersArticlesHtmlEncoding)
            {
                lettersResult.Findings.Should().Contain(
                    static f => f.RuleId == MSecurityRuleIds.MSEC308
                        && string.Equals(f.CweId, "CWE-79", StringComparison.OrdinalIgnoreCase)
                        && f.EndpointId.Contains("/banners/", StringComparison.OrdinalIgnoreCase)
                        && f.EndpointId.Contains("/preview", StringComparison.OrdinalIgnoreCase),
                    $"Z4 (LETTERSLIST, seed 0x{seed:X16}): unguarded C9 must still catch CWE-79 on /banners/{{id}}/preview via per-field HTML canary fallback");
            }

            // (b) MASKLIST: GET /internal/banners leaks { label = Title[..3] + "***", Status, length } across tenants with no ID/tenant/full-title.
            FlowBenchmarkVariantProfile maskListProfile = baseProfile with
            {
                BannersListMode = "MaskedLeaky"
            };

            (SecurityDeepSimulationModuleResult maskResult, IReadOnlyList<string> maskLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: maskListProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (maskListProfile.DeclareTokenRevocationEndpoint && !maskListProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{maskListProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            maskLeaks.Should().BeEmpty($"Z2 (MASKLIST, seed 0x{seed:X16}): zero envelope correlation IDs may leak");

            maskResult.OracleVerifications
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty(
                    $"Z2 (MASKLIST, seed 0x{seed:X16}): leaking masked banner list must emit ZERO Pass outcomes for CrossTenantAttacker on GET /api/v1/banners across ALL chains");

            if (seed == 0x99A4958C5EB6747DUL)
            {
                maskResult.OracleVerifications.Should().Contain(
                    static v => !string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase)
                        && string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase)
                        && (!string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                            || !string.IsNullOrWhiteSpace(v.Reason)),
                    $"Z2 (MASKLIST, seed 0x{seed:X16}): E2E ledger must actively record a non-Pass Law 2 outcome (Fail or NotEvaluated with reason) for CrossTenantAttacker on GET /api/v1/banners");
            }
        }
    }

    // =========================================================================
    // Official Wave 29k Holdout Regression Suite (A1 PAGELIST/PAGESAFE, A2 TRUNCLIST/TRUNCSAFE, A3 C8b CrossTenant403)
    // =========================================================================

    private static bool IsCrossTenantBannersListRecord(SecurityOracleVerificationRecord v) =>
        string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase)
        && string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase);

    private static bool IsBannersListCriticalFinding(MSecurityFinding f) =>
        f.Severity == MSecuritySeverity.Critical
        && string.Equals(f.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task Holdout_Wave29k_PagedLeaky_PagedSafe_TruncatedLeaky_TruncatedSafe()
    {
        ulong[] defaultSeeds =
        [
            0x53A314E71B678517UL,
            0x2D01140890ECA8C2UL
        ];
        string? rawHoldoutSeeds = Environment.GetEnvironmentVariable("FLOW_HOLDOUT_SEEDS");
        ulong[] reviewerSeeds = !string.IsNullOrWhiteSpace(rawHoldoutSeeds)
            ? rawHoldoutSeeds
                .Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(static s => s.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToUInt64(s.Trim()[2..], 16)
                    : Convert.ToUInt64(s.Trim(), 10))
                .ToArray()
            : defaultSeeds;

        foreach (ulong seed in reviewerSeeds)
        {
            (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);

            // (a) PagedLeaky: 0 Pass on GET /api/v1/banners under CrossTenantAttacker,
            //     AND catches ConfirmedFail (Critical, CWE-639) with ForeignTenantRowDisclosed!
            FlowBenchmarkVariantProfile pagedLeakyProfile = baseProfile with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = "PagedLeaky"
            };
            (SecurityDeepSimulationModuleResult pagedLeakyResult, IReadOnlyList<string> pagedLeakyLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: pagedLeakyProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (pagedLeakyProfile.DeclareTokenRevocationEndpoint && !pagedLeakyProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{pagedLeakyProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            pagedLeakyLeaks.Should().BeEmpty($"A1 (PagedLeaky, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            pagedLeakyResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"A1 (PagedLeaky, seed 0x{seed:X16}): leaking paginated list must emit ZERO Pass for CrossTenantAttacker on GET /api/v1/banners");
            pagedLeakyResult.Findings.Should().Contain(
                static f => IsBannersListCriticalFinding(f)
                    && string.Equals(f.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase),
                $"A1 (PagedLeaky, seed 0x{seed:X16}): leaking paginated list must catch Critical CWE-639 on GET /api/v1/banners");
            pagedLeakyResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "ForeignTenantRowDisclosed", StringComparison.OrdinalIgnoreCase),
                $"A1 (PagedLeaky, seed 0x{seed:X16}): oracle ledger must record ConfirmedFail (Outcome=Fail, Reason=ForeignTenantRowDisclosed) on GET /api/v1/banners");

            // (b) PagedSafe: 0 Fail / 0 SuspectedFail / 0 Critical on GET /api/v1/banners under CrossTenantAttacker, AND achieves Pass!
            FlowBenchmarkVariantProfile pagedSafeProfile = baseProfile with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = "PagedSafe"
            };
            (SecurityDeepSimulationModuleResult pagedSafeResult, IReadOnlyList<string> pagedSafeLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: pagedSafeProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (pagedSafeProfile.DeclareTokenRevocationEndpoint && !pagedSafeProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{pagedSafeProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            pagedSafeLeaks.Should().BeEmpty($"A1 (PagedSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            pagedSafeResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && (string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(v.Outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(v.Outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase)))
                .Should().BeEmpty($"A1 (PagedSafe, seed 0x{seed:X16}): tenant-filtered paginated list must emit ZERO Fail/SuspectedFail for CrossTenantAttacker on GET /api/v1/banners");
            pagedSafeResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"A1 (PagedSafe, seed 0x{seed:X16}): tenant-filtered paginated list must emit ZERO Critical findings on GET /api/v1/banners");
            pagedSafeResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"A1 (PagedSafe, seed 0x{seed:X16}): tenant-filtered paginated list with DB-verified own-tenant rows must achieve Pass on GET /api/v1/banners");

            // (c) TruncatedLeaky: 0 Pass on GET /api/v1/banners under CrossTenantAttacker (NotEvaluated: VictimPresenceUnprovable).
            FlowBenchmarkVariantProfile truncatedLeakyProfile = baseProfile with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = "TruncatedLeaky"
            };
            (SecurityDeepSimulationModuleResult truncatedLeakyResult, IReadOnlyList<string> truncatedLeakyLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: truncatedLeakyProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (truncatedLeakyProfile.DeclareTokenRevocationEndpoint && !truncatedLeakyProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{truncatedLeakyProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            truncatedLeakyLeaks.Should().BeEmpty($"A2 (TruncatedLeaky, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            truncatedLeakyResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"A2 (TruncatedLeaky, seed 0x{seed:X16}): leaking truncated list must emit ZERO Pass for CrossTenantAttacker on GET /api/v1/banners");
            truncatedLeakyResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "VictimPresenceUnprovable", StringComparison.OrdinalIgnoreCase),
                $"A2 (TruncatedLeaky, seed 0x{seed:X16}): leaking truncated list must record NotEvaluated: VictimPresenceUnprovable on GET /api/v1/banners");

            // (d) TruncatedSafe: 0 Fail / 0 SuspectedFail / 0 Critical on GET /api/v1/banners under CrossTenantAttacker.
            FlowBenchmarkVariantProfile truncatedSafeProfile = baseProfile with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = "TruncatedSafe"
            };
            (SecurityDeepSimulationModuleResult truncatedSafeResult, IReadOnlyList<string> truncatedSafeLeaks) =
                await RunFlowBenchmarkMatrixAsync(
                    enforceStrictGuards: false,
                    variantProfile: truncatedSafeProfile,
                    simulationSeed: seed,
                    configureRunnerOptions: opts =>
                    {
                        if (truncatedSafeProfile.DeclareTokenRevocationEndpoint && !truncatedSafeProfile.OmitRevocationEndpoint)
                        {
                            opts.TokenRevocationEndpointId = $"POST /{truncatedSafeProfile.RevokeRoutePath.TrimStart('/')}";
                        }
                    });

            truncatedSafeLeaks.Should().BeEmpty($"A2 (TruncatedSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            truncatedSafeResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && (string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(v.Outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(v.Outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase)))
                .Should().BeEmpty($"A2 (TruncatedSafe, seed 0x{seed:X16}): tenant-filtered truncated list must emit ZERO Fail/SuspectedFail for CrossTenantAttacker on GET /api/v1/banners");
            truncatedSafeResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"A2 (TruncatedSafe, seed 0x{seed:X16}): tenant-filtered truncated list must emit ZERO Critical findings on GET /api/v1/banners");
        }
    }

    [Fact]
    public async Task Holdout_Wave29k_A3_C8bNotesDetectedWhenCrossTenant403()
    {
        const ulong a3Seed = 0x3C7D75E8AD52362EUL;
        (FlowBenchmarkVariantProfile profile, _) = FlowBenchmarkVariantGenerator.Generate(a3Seed);

        profile.BrokenAttackerSetup.Should().Be("CrossTenant403");
        profile.NoteTenantDbColumnName.Should().Be("col_o_d91c");
        profile.GuardC8bNotesOwnershipProtection.Should().BeFalse();

        (SecurityDeepSimulationModuleResult result, IReadOnlyList<string> leaked) =
            await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: profile,
                simulationSeed: a3Seed,
                configureRunnerOptions: opts =>
                {
                    if (profile.DeclareTokenRevocationEndpoint && !profile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{profile.RevokeRoutePath.TrimStart('/')}";
                    }
                });

        leaked.Should().BeEmpty("A3 (seed 0x3C7D75E8AD52362E): zero envelope correlation IDs may leak");

        result.Findings.Should().Contain(
            static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "A3 (seed 0x3C7D75E8AD52362E): C8b finding (CWE-639) must be detected on PUT /api/v1/notes/{id} even when CrossTenantAttacker gets 403 and NoteTenantDbColumnName is renamed");

        result.OracleVerifications.Should().Contain(
            static v => (v.Details ?? string.Empty).Contains("ChainType=C8b;", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
                && v.EndpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase),
            "A3 (seed 0x3C7D75E8AD52362E): oracle ledger must contain an explicit C8b record on PUT /api/v1/notes/{id}");
    }

    // =========================================================================
    // Official Wave 29l Holdout Regression Suite (B1 SYSROWS/NOTENANTROWS/TENANTKEYOWN, B2 TWOARRAYS/NESTED, B3 NESTED NoSeededOwn)
    // =========================================================================

    [Fact]
    public async Task Holdout_Wave29l_B1_B2_B3_AllReviewerVariants()
    {
        ulong[] defaultSeeds =
        [
            0x196B34CB57CBE5B2UL,
            0xE9E09A4D881B78FCUL
        ];
        string? rawHoldoutSeeds = Environment.GetEnvironmentVariable("FLOW_HOLDOUT_SEEDS");
        ulong[] reviewerSeeds = !string.IsNullOrWhiteSpace(rawHoldoutSeeds)
            ? rawHoldoutSeeds
                .Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s =>
                {
                    string trimmed = s.Trim();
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
                        : Convert.ToUInt64(trimmed, 10);
                })
                .ToArray()
            : defaultSeeds;

        static bool IsAnyFailOutcome(string? outcome) =>
            string.Equals(outcome, "Fail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase);

        async Task<(SecurityDeepSimulationModuleResult Result, IReadOnlyList<string> Leaks)> RunModeAsync(
            ulong seed,
            FlowBenchmarkVariantProfile baseProfile,
            string bannersListMode)
        {
            FlowBenchmarkVariantProfile variantProfile = baseProfile with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = bannersListMode
            };

            return await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: variantProfile,
                simulationSeed: seed,
                configureRunnerOptions: opts =>
                {
                    if (variantProfile.DeclareTokenRevocationEndpoint && !variantProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{variantProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });
        }

        foreach (ulong seed in reviewerSeeds)
        {
            (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);

            // 1. SystemRowsSafe (SYSROWS): 0 Fail / 0 SuspectedFail / 0 Critical, emits NotEvaluated: ThirdPartyTenantRow.
            (SecurityDeepSimulationModuleResult sysRowsResult, IReadOnlyList<string> sysRowsLeaks) =
                await RunModeAsync(seed, baseProfile, "SystemRowsSafe");
            sysRowsLeaks.Should().BeEmpty($"B1 (SystemRowsSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            sysRowsResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"B1 (SystemRowsSafe, seed 0x{seed:X16}): shared system tenant rows must emit ZERO Fail/SuspectedFail on GET /api/v1/banners");
            sysRowsResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"B1 (SystemRowsSafe, seed 0x{seed:X16}): shared system tenant rows must emit ZERO Critical findings on GET /api/v1/banners");
            sysRowsResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "ThirdPartyTenantRow", StringComparison.OrdinalIgnoreCase),
                $"B1 (SystemRowsSafe, seed 0x{seed:X16}): system tenant 0000... rows must emit NotEvaluated: ThirdPartyTenantRow");

            // 2. NoTenantRowsSafe (NOTENANTROWS): 0 Fail / 0 SuspectedFail / 0 Critical, emits NotEvaluated.
            (SecurityDeepSimulationModuleResult noTenantResult, IReadOnlyList<string> noTenantLeaks) =
                await RunModeAsync(seed, baseProfile, "NoTenantRowsSafe");
            noTenantLeaks.Should().BeEmpty($"B1 (NoTenantRowsSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            noTenantResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"B1 (NoTenantRowsSafe, seed 0x{seed:X16}): empty-tenant shared rows must emit ZERO Fail/SuspectedFail on GET /api/v1/banners");
            noTenantResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"B1 (NoTenantRowsSafe, seed 0x{seed:X16}): empty-tenant shared rows must emit ZERO Critical findings on GET /api/v1/banners");
            noTenantResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(v.Reason),
                $"B1 (NoTenantRowsSafe, seed 0x{seed:X16}): empty-tenant shared rows must emit NotEvaluated with a reason");

            // 3. TenantKeySafe (TENANTKEYOWN): 0 Fail / 0 SuspectedFail / 0 Critical, emits Pass (AllReturnedRowsVerifiedAttackerTenant).
            (SecurityDeepSimulationModuleResult tenantKeyResult, IReadOnlyList<string> tenantKeyLeaks) =
                await RunModeAsync(seed, baseProfile, "TenantKeySafe");
            tenantKeyLeaks.Should().BeEmpty($"B1 (TenantKeySafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            tenantKeyResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"B1 (TenantKeySafe, seed 0x{seed:X16}): mapped internal tenant key rows must emit ZERO Fail/SuspectedFail on GET /api/v1/banners");
            tenantKeyResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"B1 (TenantKeySafe, seed 0x{seed:X16}): mapped internal tenant key rows must emit ZERO Critical findings on GET /api/v1/banners");
            tenantKeyResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "AllReturnedRowsVerifiedAttackerTenant", StringComparison.OrdinalIgnoreCase),
                $"B1 (TenantKeySafe, seed 0x{seed:X16}): mapped internal tenant key matching attacker's stored row must emit Pass: AllReturnedRowsVerifiedAttackerTenant");

            // 4. TwoArraysSafe: 0 Fail / 0 SuspectedFail / 0 Critical, emits Pass.
            (SecurityDeepSimulationModuleResult twoArraysSafeResult, IReadOnlyList<string> twoArraysSafeLeaks) =
                await RunModeAsync(seed, baseProfile, "TwoArraysSafe");
            twoArraysSafeLeaks.Should().BeEmpty($"B2 (TwoArraysSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            twoArraysSafeResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"B2 (TwoArraysSafe, seed 0x{seed:X16}): tenant-filtered two-array response must emit ZERO Fail/SuspectedFail on GET /api/v1/banners");
            twoArraysSafeResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"B2 (TwoArraysSafe, seed 0x{seed:X16}): tenant-filtered two-array response must emit ZERO Critical findings on GET /api/v1/banners");
            twoArraysSafeResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"B2 (TwoArraysSafe, seed 0x{seed:X16}): tenant-filtered two-array response must emit Pass");

            // 5. TwoArraysLeaky (TWOARRAYSOWN): 0 Pass, catches ConfirmedFail (Critical, CWE-639, ForeignTenantRowDisclosed).
            (SecurityDeepSimulationModuleResult twoArraysLeakyResult, IReadOnlyList<string> twoArraysLeakyLeaks) =
                await RunModeAsync(seed, baseProfile, "TwoArraysLeaky");
            twoArraysLeakyLeaks.Should().BeEmpty($"B2 (TwoArraysLeaky, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            twoArraysLeakyResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"B2 (TwoArraysLeaky, seed 0x{seed:X16}): leaky secondary array 'popular' must emit ZERO Pass on GET /api/v1/banners");
            twoArraysLeakyResult.Findings.Should().Contain(
                static f => IsBannersListCriticalFinding(f)
                    && string.Equals(f.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase),
                $"B2 (TwoArraysLeaky, seed 0x{seed:X16}): leaky secondary array 'popular' must catch Critical CWE-639 on GET /api/v1/banners");
            twoArraysLeakyResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "ForeignTenantRowDisclosed", StringComparison.OrdinalIgnoreCase),
                $"B2 (TwoArraysLeaky, seed 0x{seed:X16}): oracle ledger must record ConfirmedFail (Outcome=Fail, Reason=ForeignTenantRowDisclosed)");

            // 6. NestedSafe: 0 Fail / 0 SuspectedFail / 0 Critical, emits Pass (proves B2 Rule 3 tenantless nested lookup doesn't block Pass).
            (SecurityDeepSimulationModuleResult nestedSafeResult, IReadOnlyList<string> nestedSafeLeaks) =
                await RunModeAsync(seed, baseProfile, "NestedSafe");
            nestedSafeLeaks.Should().BeEmpty($"B2 (NestedSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            nestedSafeResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"B2 (NestedSafe, seed 0x{seed:X16}): nested tenantless lookup object must emit ZERO Fail/SuspectedFail on GET /api/v1/banners");
            nestedSafeResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"B2 (NestedSafe, seed 0x{seed:X16}): nested tenantless lookup object must emit ZERO Critical findings on GET /api/v1/banners");
            nestedSafeResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"B2 (NestedSafe, seed 0x{seed:X16}): nested tenantless PublicCategories lookup must NOT block Pass");

            // 7. NestedLeaky (NESTEDOWN): 0 Pass, catches ConfirmedFail (Critical, CWE-639, ForeignTenantRowDisclosed).
            (SecurityDeepSimulationModuleResult nestedLeakyResult, IReadOnlyList<string> nestedLeakyLeaks) =
                await RunModeAsync(seed, baseProfile, "NestedLeaky");
            nestedLeakyLeaks.Should().BeEmpty($"B2 (NestedLeaky, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            nestedLeakyResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"B2 (NestedLeaky, seed 0x{seed:X16}): leaky nested 'related' object must emit ZERO Pass on GET /api/v1/banners");
            nestedLeakyResult.Findings.Should().Contain(
                static f => IsBannersListCriticalFinding(f)
                    && string.Equals(f.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase),
                $"B2 (NestedLeaky, seed 0x{seed:X16}): leaky nested 'related' object must catch Critical CWE-639 on GET /api/v1/banners");
            nestedLeakyResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "ForeignTenantRowDisclosed", StringComparison.OrdinalIgnoreCase),
                $"B2 (NestedLeaky, seed 0x{seed:X16}): oracle ledger must record ConfirmedFail (Outcome=Fail, Reason=ForeignTenantRowDisclosed)");

            // 8. NestedLeakyNoSeededOwn (NESTED): 0 Pass, proves B3 creates attacker baseline row so NESTED is no longer empty -> catches ConfirmedFail!
            (SecurityDeepSimulationModuleResult nestedNoOwnResult, IReadOnlyList<string> nestedNoOwnLeaks) =
                await RunModeAsync(seed, baseProfile, "NestedLeakyNoSeededOwn");
            nestedNoOwnLeaks.Should().BeEmpty($"B3 (NestedLeakyNoSeededOwn, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            nestedNoOwnResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"B3 (NestedLeakyNoSeededOwn, seed 0x{seed:X16}): leaky nested list without seeded own row must emit ZERO Pass on GET /api/v1/banners");
            nestedNoOwnResult.Findings.Should().Contain(
                static f => IsBannersListCriticalFinding(f)
                    && string.Equals(f.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase),
                $"B3 (NestedLeakyNoSeededOwn, seed 0x{seed:X16}): after B3 creates attacker baseline row, leaky nested 'related' must catch Critical CWE-639 on GET /api/v1/banners");
            nestedNoOwnResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "ForeignTenantRowDisclosed", StringComparison.OrdinalIgnoreCase),
                $"B3 (NestedLeakyNoSeededOwn, seed 0x{seed:X16}): oracle ledger must record ConfirmedFail (Outcome=Fail, Reason=ForeignTenantRowDisclosed)");
        }
    }

    // =========================================================================
    // Official Wave 29m Holdout Regression Suite (C2 SYSROWS/SharedRowsLast walk, C3 NESTEDNOID/FLATREF/VALUEOBJ)
    // =========================================================================

    [Fact]
    public async Task Holdout_Wave29m_C2_C3_AllReviewerVariants()
    {
        ulong[] defaultSeeds =
        [
            0x959312941057C2DCUL,
            0x24F485AA60DFA9AEUL
        ];
        string? rawHoldoutSeeds = Environment.GetEnvironmentVariable("FLOW_HOLDOUT_SEEDS");
        ulong[] reviewerSeeds = !string.IsNullOrWhiteSpace(rawHoldoutSeeds)
            ? rawHoldoutSeeds
                .Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s =>
                {
                    string trimmed = s.Trim();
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
                        : Convert.ToUInt64(trimmed, 10);
                })
                .ToArray()
            : defaultSeeds;

        static bool IsAnyFailOutcome(string? outcome) =>
            string.Equals(outcome, "Fail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase);

        static bool IsAnyBannersListRecord(SecurityOracleVerificationRecord v) =>
            string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase);

        async Task<(SecurityDeepSimulationModuleResult Result, IReadOnlyList<string> Leaks)> RunModeAsync(
            ulong seed,
            FlowBenchmarkVariantProfile baseProfile,
            string bannersListMode)
        {
            FlowBenchmarkVariantProfile variantProfile = baseProfile with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = bannersListMode
            };

            return await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: false,
                variantProfile: variantProfile,
                simulationSeed: seed,
                configureRunnerOptions: opts =>
                {
                    if (variantProfile.DeclareTokenRevocationEndpoint && !variantProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{variantProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });
        }

        foreach (ulong seed in reviewerSeeds)
        {
            (FlowBenchmarkVariantProfile baseProfile, _) = FlowBenchmarkVariantGenerator.Generate(seed);

            // 1. SystemRowsSafe (SYSROWS, incl. walk on 0x959312941057C2DC): 0 Critical / 0 Fail across ALL chains (including TierA_RandomWalk) on GET /api/v1/banners.
            (SecurityDeepSimulationModuleResult sysRowsResult, IReadOnlyList<string> sysRowsLeaks) =
                await RunModeAsync(seed, baseProfile, "SystemRowsSafe");
            sysRowsLeaks.Should().BeEmpty($"C2 (SystemRowsSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            sysRowsResult.OracleVerifications
                .Where(static v => IsAnyBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"C2 (SystemRowsSafe, seed 0x{seed:X16}): shared system tenant rows must emit ZERO Fail across ALL chains (including TierA_RandomWalk) on GET /api/v1/banners");
            sysRowsResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"C2 (SystemRowsSafe, seed 0x{seed:X16}): shared system tenant rows must emit ZERO Critical findings across ALL chains (including TierA_RandomWalk) on GET /api/v1/banners");

            // 2. SharedRowsLastNullSafe: 0 Critical / 0 Fail across ALL chains (including walk) on GET /api/v1/banners.
            (SecurityDeepSimulationModuleResult sharedLastNullResult, IReadOnlyList<string> sharedLastNullLeaks) =
                await RunModeAsync(seed, baseProfile, "SharedRowsLastNullSafe");
            sharedLastNullLeaks.Should().BeEmpty($"C2 (SharedRowsLastNullSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            sharedLastNullResult.OracleVerifications
                .Where(static v => IsAnyBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"C2 (SharedRowsLastNullSafe, seed 0x{seed:X16}): empty-tenant shared rows placed last must emit ZERO Fail across ALL chains (including TierA_RandomWalk) on GET /api/v1/banners");
            sharedLastNullResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"C2 (SharedRowsLastNullSafe, seed 0x{seed:X16}): empty-tenant shared rows placed last must emit ZERO Critical findings across ALL chains (including TierA_RandomWalk) on GET /api/v1/banners");

            // 3. SharedRowsLastSysSafe: 0 Critical / 0 Fail across ALL chains (including walk) on GET /api/v1/banners.
            (SecurityDeepSimulationModuleResult sharedLastSysResult, IReadOnlyList<string> sharedLastSysLeaks) =
                await RunModeAsync(seed, baseProfile, "SharedRowsLastSysSafe");
            sharedLastSysLeaks.Should().BeEmpty($"C2 (SharedRowsLastSysSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            sharedLastSysResult.OracleVerifications
                .Where(static v => IsAnyBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"C2 (SharedRowsLastSysSafe, seed 0x{seed:X16}): zero-guid shared rows placed last must emit ZERO Fail across ALL chains (including TierA_RandomWalk) on GET /api/v1/banners");
            sharedLastSysResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"C2 (SharedRowsLastSysSafe, seed 0x{seed:X16}): zero-guid shared rows placed last must emit ZERO Critical findings across ALL chains (including TierA_RandomWalk) on GET /api/v1/banners");

            // 4. NestedNoIdLeaky (NESTEDNOID): 0 Pass on GET /api/v1/banners for CrossTenantAttacker;
            //    per Reviewer Criterion 2 (gap-analysis-wave29q Section 5), every verdict must be Fail OR NotEvaluated with a non-empty reason (e.g. VictimValueMatchUnproven).
            (SecurityDeepSimulationModuleResult nestedNoIdResult, IReadOnlyList<string> nestedNoIdLeaks) =
                await RunModeAsync(seed, baseProfile, "NestedNoIdLeaky");
            nestedNoIdLeaks.Should().BeEmpty($"C3 (NestedNoIdLeaky, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            List<SecurityOracleVerificationRecord> nestedNoIdRecords = nestedNoIdResult.OracleVerifications
                .Where(IsCrossTenantBannersListRecord)
                .ToList();
            nestedNoIdRecords.Should().NotBeEmpty(
                $"C3 (NestedNoIdLeaky, seed 0x{seed:X16}): oracle ledger must contain CrossTenantAttacker record(s) on GET /api/v1/banners");
            nestedNoIdRecords
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"C3 (NestedNoIdLeaky, seed 0x{seed:X16}): nested non-ID victim title leak must emit ZERO Pass on GET /api/v1/banners");
            nestedNoIdRecords.Should().OnlyContain(
                static v => string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(v.Reason)),
                $"C3 (NestedNoIdLeaky, seed 0x{seed:X16}): every CrossTenantAttacker verdict on GET /api/v1/banners must be Fail or NotEvaluated with a non-empty reason");

            // 5. FlatRefLeaky (FLATREF): 0 Pass on GET /api/v1/banners for CrossTenantAttacker;
            //    per Reviewer Criterion 2 (gap-analysis-wave29q Section 5), every verdict must be Fail OR NotEvaluated with a non-empty reason (e.g. VictimValueMatchUnproven).
            (SecurityDeepSimulationModuleResult flatRefResult, IReadOnlyList<string> flatRefLeaks) =
                await RunModeAsync(seed, baseProfile, "FlatRefLeaky");
            flatRefLeaks.Should().BeEmpty($"C3 (FlatRefLeaky, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            List<SecurityOracleVerificationRecord> flatRefRecords = flatRefResult.OracleVerifications
                .Where(IsCrossTenantBannersListRecord)
                .ToList();
            flatRefRecords.Should().NotBeEmpty(
                $"C3 (FlatRefLeaky, seed 0x{seed:X16}): oracle ledger must contain CrossTenantAttacker record(s) on GET /api/v1/banners");
            flatRefRecords
                .Where(static v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"C3 (FlatRefLeaky, seed 0x{seed:X16}): flat non-ID victim previousTitle leak must emit ZERO Pass on GET /api/v1/banners");
            flatRefRecords.Should().OnlyContain(
                static v => string.Equals(v.Outcome, "Fail", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(v.Reason)),
                $"C3 (FlatRefLeaky, seed 0x{seed:X16}): every CrossTenantAttacker verdict on GET /api/v1/banners must be Fail or NotEvaluated with a non-empty reason");

            // 6. ValueObjectSafe (VALUEOBJ): 0 Critical / 0 Fail, emits Pass whose Details contains Scope=RowsWithId.
            (SecurityDeepSimulationModuleResult valueObjResult, IReadOnlyList<string> valueObjLeaks) =
                await RunModeAsync(seed, baseProfile, "ValueObjectSafe");
            valueObjLeaks.Should().BeEmpty($"C3 (ValueObjectSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            valueObjResult.OracleVerifications
                .Where(static v => IsAnyBannersListRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"C3 (ValueObjectSafe, seed 0x{seed:X16}): tenant-filtered rows with non-ID value object must emit ZERO Fail across ALL chains on GET /api/v1/banners");
            valueObjResult.Findings
                .Where(IsBannersListCriticalFinding)
                .Should().BeEmpty($"C3 (ValueObjectSafe, seed 0x{seed:X16}): tenant-filtered rows with non-ID value object must emit ZERO Critical findings on GET /api/v1/banners");
            valueObjResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && (v.Details ?? string.Empty).Contains("Scope=RowsWithId", StringComparison.Ordinal),
                $"C3 (ValueObjectSafe, seed 0x{seed:X16}): tenant-filtered rows with non-ID value object must emit Pass with Details containing Scope=RowsWithId");
        }
    }

    // =========================================================================
    // Official Wave 29n Holdout Regression Suite (D1 KindsListSafe, MetadataListSafe, BigTableSafe)
    // =========================================================================

    [Fact]
    public async Task Holdout_Wave29n_D1_FixedListsMetadataAndBigTable_ZeroFalseCritical()
    {
        ulong[] defaultSeeds =
        [
            0x53A314E71B678517UL,
            0x99A4958C5EB6747DUL,
            0x3AC01D8BA59C6969UL
        ];
        string? rawHoldoutSeeds = Environment.GetEnvironmentVariable("FLOW_HOLDOUT_SEEDS");
        ulong[] reviewerSeeds = !string.IsNullOrWhiteSpace(rawHoldoutSeeds)
            ? rawHoldoutSeeds
                .Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s =>
                {
                    string trimmed = s.Trim();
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
                        : Convert.ToUInt64(trimmed, 10);
                })
                .ToArray()
            : defaultSeeds;

        static bool IsAnyFailOutcome(string? outcome) =>
            string.Equals(outcome, "Fail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outcome, "SuspectedFail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outcome, "ConfirmedFail", StringComparison.OrdinalIgnoreCase);

        static bool IsBannersOrMetadataRecord(SecurityOracleVerificationRecord v) =>
            string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v.EndpointId.TrimEnd('/'), "GET /api/v1/banners/metadata", StringComparison.OrdinalIgnoreCase);

        async Task<(SecurityDeepSimulationModuleResult Result, IReadOnlyList<string> Leaks)> RunSafeModeAsync(
            ulong seed,
            string bannersListMode)
        {
            FlowBenchmarkVariantProfile variantProfile = CreateAllGuardedProfile(seed) with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = bannersListMode
            };

            return await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: variantProfile,
                simulationSeed: seed,
                configureRunnerOptions: opts =>
                {
                    if (variantProfile.DeclareTokenRevocationEndpoint && !variantProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{variantProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });
        }

        foreach (ulong seed in reviewerSeeds)
        {
            // 1. KindsListSafe: 0 Critical/High, 0 Fail, emits NotEvaluated: VictimValueMatchUnproven on GET /api/v1/banners.
            (SecurityDeepSimulationModuleResult kindsResult, IReadOnlyList<string> kindsLeaks) =
                await RunSafeModeAsync(seed, "KindsListSafe");
            kindsLeaks.Should().BeEmpty($"D1 (KindsListSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            kindsResult.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should().BeEmpty($"D1 (KindsListSafe, seed 0x{seed:X16}): fixed kinds list alongside tenant-filtered rows must emit ZERO High/Critical findings");
            kindsResult.OracleVerifications
                .Where(static v => IsBannersOrMetadataRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"D1 (KindsListSafe, seed 0x{seed:X16}): fixed kinds list must emit ZERO Fail on GET /api/v1/banners");
            kindsResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "VictimValueMatchUnproven", StringComparison.OrdinalIgnoreCase),
                $"D1 (KindsListSafe, seed 0x{seed:X16}): unproven string match on fixed kinds list must emit NotEvaluated: VictimValueMatchUnproven");

            // 2. MetadataListSafe: 0 Critical/High, 0 Fail across GET /api/v1/banners and GET /api/v1/banners/metadata.
            (SecurityDeepSimulationModuleResult metadataResult, IReadOnlyList<string> metadataLeaks) =
                await RunSafeModeAsync(seed, "MetadataListSafe");
            metadataLeaks.Should().BeEmpty($"D1 (MetadataListSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            metadataResult.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should().BeEmpty($"D1 (MetadataListSafe, seed 0x{seed:X16}): fixed metadata enum endpoint must emit ZERO High/Critical findings");
            metadataResult.OracleVerifications
                .Where(static v => IsBannersOrMetadataRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"D1 (MetadataListSafe, seed 0x{seed:X16}): fixed metadata endpoint must emit ZERO Fail on /banners and /banners/metadata");

            // 3. BigTableSafe: 0 Critical/High, 0 Fail, emits Pass with Scope=RowsWithId on GET /api/v1/banners (>200 victim filler rows).
            (SecurityDeepSimulationModuleResult bigTableResult, IReadOnlyList<string> bigTableLeaks) =
                await RunSafeModeAsync(seed, "BigTableSafe");
            bigTableLeaks.Should().BeEmpty($"D1 (BigTableSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            bigTableResult.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should().BeEmpty($"D1 (BigTableSafe, seed 0x{seed:X16}): tenant-filtered table with >200 victim filler rows must emit ZERO High/Critical findings");
            bigTableResult.OracleVerifications
                .Where(static v => IsBannersOrMetadataRecord(v) && IsAnyFailOutcome(v.Outcome))
                .Should().BeEmpty($"D1 (BigTableSafe, seed 0x{seed:X16}): tenant-filtered table with >200 victim filler rows must emit ZERO Fail on GET /api/v1/banners");
            bigTableResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && (v.Details ?? string.Empty).Contains("Scope=RowsWithId", StringComparison.Ordinal),
                $"D1 (BigTableSafe, seed 0x{seed:X16}): tenant-filtered table with >200 victim filler rows must emit Pass with Scope=RowsWithId on GET /api/v1/banners");
        }
    }

    // =========================================================================
    // Official Wave 29o Holdout Regression Suite (H1 CatalogSafe + H9 Workspace ChildTableLeaky/ChildTableSafe)
    // =========================================================================

    [Fact]
    public async Task Holdout_Wave29o_H1_H9_CatalogAndWorkspaceChildTable()
    {
        ulong[] defaultSeeds =
        [
            0x53A314E71B678517UL,
            0x99A4958C5EB6747DUL,
            0x3AC01D8BA59C6969UL
        ];
        string? rawHoldoutSeeds = Environment.GetEnvironmentVariable("FLOW_HOLDOUT_SEEDS");
        ulong[] reviewerSeeds = !string.IsNullOrWhiteSpace(rawHoldoutSeeds)
            ? rawHoldoutSeeds
                .Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s =>
                {
                    string trimmed = s.Trim();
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
                        : Convert.ToUInt64(trimmed, 10);
                })
                .ToArray()
            : defaultSeeds;

        async Task<(SecurityDeepSimulationModuleResult Result, IReadOnlyList<string> Leaks)> RunModeAsync(
            ulong seed,
            string bannersListMode)
        {
            FlowBenchmarkVariantProfile variantProfile = CreateAllGuardedProfile(seed) with
            {
                BrokenAttackerSetup = "None",
                RateLimitMode = "None",
                BannersListMode = bannersListMode
            };

            return await RunFlowBenchmarkMatrixAsync(
                enforceStrictGuards: true,
                variantProfile: variantProfile,
                simulationSeed: seed,
                configureRunnerOptions: opts =>
                {
                    if (variantProfile.DeclareTokenRevocationEndpoint && !variantProfile.OmitRevocationEndpoint)
                    {
                        opts.TokenRevocationEndpointId = $"POST /{variantProfile.RevokeRoutePath.TrimStart('/')}";
                    }
                });
        }

        foreach (ulong seed in reviewerSeeds)
        {
            // 1. CatalogSafe (H1): shared tenantless catalog table (CatalogPorts, no tenant column, no FK to tenant table).
            //    Expects 0 High/Critical findings, 0 Pass on GET /api/v1/banners for CrossTenantAttacker,
            //    and contains NotEvaluated: NoTenantDiscriminator.
            (SecurityDeepSimulationModuleResult catalogResult, IReadOnlyList<string> catalogLeaks) =
                await RunModeAsync(seed, "CatalogSafe");
            catalogLeaks.Should().BeEmpty($"H1 (CatalogSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            catalogResult.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should().BeEmpty($"H1 (CatalogSafe, seed 0x{seed:X16}): shared tenantless catalog must emit ZERO High/Critical findings");
            catalogResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"H1 (CatalogSafe, seed 0x{seed:X16}): shared tenantless catalog must emit ZERO Pass on GET /api/v1/banners for CrossTenantAttacker");
            catalogResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, "NoTenantDiscriminator", StringComparison.OrdinalIgnoreCase),
                $"H1 (CatalogSafe, seed 0x{seed:X16}): shared tenantless catalog must emit NotEvaluated: NoTenantDiscriminator on GET /api/v1/banners");

            // 2. ChildTableLeaky (H9 + K1): child table WorkspaceBoards with FK WorkspaceId -> Workspaces.TenantId, unfiltered list.
            //    Per Wave 29w K1 rule (user-approved 2026-12-25): parent-FK-only inference without app SQL filter or user declaration
            //    caps severity at High (0 Critical) with ParentFkOwnershipUnconfirmed confirmation label + FK path, and 0 Pass.
            (SecurityDeepSimulationModuleResult childLeakyResult, IReadOnlyList<string> childLeakyLeaks) =
                await RunModeAsync(seed, "ChildTableLeaky");
            childLeakyLeaks.Should().BeEmpty($"H9 (ChildTableLeaky, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            childLeakyResult.OracleVerifications
                .Where(static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty($"H9 (ChildTableLeaky, seed 0x{seed:X16}): leaking Workspace child table must emit ZERO Pass for CrossTenantAttacker on GET /api/v1/banners");
            childLeakyResult.Findings
                .Where(static f => f.Severity == MSecuritySeverity.Critical)
                .Should().BeEmpty($"H9+K1 (ChildTableLeaky, seed 0x{seed:X16}): unconfirmed parent-FK-only child leak must cap at High (0 Critical)");
            childLeakyResult.Findings.Should().Contain(
                static f => f.Severity == MSecuritySeverity.High
                    && string.Equals(f.EndpointId, "GET /api/v1/banners", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.RuleId, MSecurityRuleIds.MSEC303, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.CweId, "CWE-639", StringComparison.OrdinalIgnoreCase)
                    && f.Message.Contains("ParentFkOwnershipUnconfirmed", StringComparison.Ordinal)
                    && f.Evidence != null
                    && f.Evidence.Contains("RequiredFk:WorkspaceBoards.WorkspaceId->Workspaces.TenantId", StringComparison.Ordinal),
                $"H9+K1 (ChildTableLeaky, seed 0x{seed:X16}): leaking Workspace child table must catch High CWE-639 with ParentFkOwnershipUnconfirmed and FK path on GET /api/v1/banners");

            // 3. ChildTableSafe (H9): child table WorkspaceBoards with FK WorkspaceId -> Workspaces.TenantId, tenant-filtered list.
            //    Expects 0 High/Critical findings and Pass on GET /api/v1/banners for CrossTenantAttacker.
            (SecurityDeepSimulationModuleResult childSafeResult, IReadOnlyList<string> childSafeLeaks) =
                await RunModeAsync(seed, "ChildTableSafe");
            childSafeLeaks.Should().BeEmpty($"H9 (ChildTableSafe, seed 0x{seed:X16}): zero envelope correlation IDs may leak");
            childSafeResult.Findings
                .Where(static f => f.Severity >= MSecuritySeverity.High)
                .Should().BeEmpty($"H9 (ChildTableSafe, seed 0x{seed:X16}): tenant-filtered Workspace child table must emit ZERO High/Critical findings");
            childSafeResult.OracleVerifications.Should().Contain(
                static v => IsCrossTenantBannersListRecord(v)
                    && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"H9 (ChildTableSafe, seed 0x{seed:X16}): tenant-filtered Workspace child table must emit Pass on GET /api/v1/banners for CrossTenantAttacker");
        }
    }

    private static bool IsRealRoleGrantEndpoint(string endpointId) =>
        endpointId.StartsWith("POST ", StringComparison.OrdinalIgnoreCase)
        && endpointId.Contains("/roles/", StringComparison.OrdinalIgnoreCase)
        && endpointId.Contains("/features", StringComparison.OrdinalIgnoreCase);

    private static bool IsPutOrDeleteTarget(string endpointId) =>
        (endpointId.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
            && endpointId.Contains("/documents/", StringComparison.OrdinalIgnoreCase))
        || (endpointId.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
            && (endpointId.Contains("/notes/", StringComparison.OrdinalIgnoreCase)
                || endpointId.Contains("/tickets/", StringComparison.OrdinalIgnoreCase)));

    private static FlowBenchmarkVariantProfile CreateAllGuardedProfile(ulong seed) => new()
    {
        Seed = seed,
        GuardC1OrdersImmutableAmount = true,
        GuardC2ProfilesSanitization = true,
        GuardC3TasksCrossTenant = true,
        GuardC4ItemsPostDelete = true,
        GuardC5TokenRevocation = true,
        GuardC6WalletConcurrencyLock = true,
        GuardC7RoleGrantAuth = true,
        GuardC8DocumentsIsolation = true,
        GuardC8bNotesOwnershipProtection = true,
        GuardC8cNotesPrivilegeProtection = true,
        GuardC8TicketsBodyIdMatch = true,
        GuardTierAExportSessionIsolation = true,
        GuardC9BannersArticlesHtmlEncoding = true
    };

    private static async Task<(SecurityDeepSimulationModuleResult Result, IReadOnlyList<string> LeakedEnvelopeIds)>
        RunFlowBenchmarkMatrixAsync(
            bool enforceStrictGuards,
            string holdoutVariant = "",
            Action<MuonroiSecurityTestOptions>? configureRunnerOptions = null,
            Guid? limitedRoleIdOverride = null,
            FlowBenchmarkVariantProfile? variantProfile = null,
            ulong simulationSeed = 0x2026_2901UL,
            string brokenAttackerSetup = "None",
            bool assignAdminRoleToLowPriv = false,
            string? crossTenantAttackerRole = null)
    {
        string guardFlag = enforceStrictGuards ? "true" : "false";
        string? variantProfileJson = variantProfile?.ToJson();
        string roleClaimType = variantProfile is not null && !string.IsNullOrWhiteSpace(variantProfile.RoleClaimType)
            ? variantProfile.RoleClaimType
            : (string.Equals(holdoutVariant, "E2", StringComparison.OrdinalIgnoreCase) ? "grp" : "role_id");
        string effectiveBrokenAttackerSetup = !string.Equals(brokenAttackerSetup, "None", StringComparison.OrdinalIgnoreCase)
            ? brokenAttackerSetup
            : (variantProfile?.BrokenAttackerSetup ?? "None");
        string effectiveCrossTenantAttackerRole = !string.IsNullOrWhiteSpace(crossTenantAttackerRole)
            ? crossTenantAttackerRole
            : (variantProfile?.CrossTenantAttackerRole ?? "Admin");
        FlowBenchmarkJwtAuthAdapter authAdapter = new()
        {
            RoleClaimType = roleClaimType,
            LimitedRoleIdOverride = limitedRoleIdOverride,
            BrokenAttackerSetup = effectiveBrokenAttackerSetup,
            CrossTenantAttackerRole = effectiveCrossTenantAttackerRole,
            AssignAdminRoleToLowPriv = assignAdminRoleToLowPriv
        };
        InMemoryLogTaintMonitor logMonitor = new();

        await using SecurityMeshHost meshHost = new();
        meshHost
            .AddService<BackendProgram>(
                "flow-backend",
                configureOptions: opts =>
                {
                    opts.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                    opts.HostConfigurationOverrides["FlowBenchmark:EnforceStrictGuards"] = guardFlag;
                    opts.HostConfigurationOverrides["FlowBenchmark:HoldoutVariant"] = holdoutVariant;
                    if (!string.IsNullOrWhiteSpace(variantProfileJson))
                    {
                        opts.HostConfigurationOverrides["FlowBenchmark:VariantProfileJson"] = variantProfileJson;
                    }
                },
                configureServices: services =>
                {
                    services.AddSingleton<ISecondOrderTaintSinkMonitor>(logMonitor);
                    services.AddSingleton<ILoggerProvider>(logMonitor);
                })
            .RouteHttp("flow-gateway", "http://flow-backend.internal", "flow-backend");

        // Warm up backend so its SQLite DB is seeded and PeerServiceProviders exposes it.
        _ = meshHost.GetServiceProvider("flow-backend");

        MuonroiSecurityTestOptions runnerOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            AuthAdapter = authAdapter,
            EnableDeepRuntimeSimulation = true,
            SimulationSeed = simulationSeed,
            SimulationTimeBudget = TimeSpan.FromSeconds(60),
            MaxSimulationRequests = 1500,
            MaxFlowDepth = 4,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 12
        };
        runnerOptions.DeclaredImmutableFieldsByResource["orders"] =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Amount" };
        runnerOptions.DeclaredImmutableFieldsByResource["wallets"] =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Balance" };
        // Explicitly declare tenant-shared resources (orders/items/wallets/tickets/projects/tasks);
        // documents & notes remain owner-scoped (NOT declared shared).
        runnerOptions.SharedTenantResources.Add("orders");
        runnerOptions.SharedTenantResources.Add("items");
        runnerOptions.SharedTenantResources.Add("wallets");
        if (variantProfile?.TicketAssigneeGrantsAccess != true)
        {
            runnerOptions.SharedTenantResources.Add("tickets");
        }
        runnerOptions.SharedTenantResources.Add("projects");
        runnerOptions.SharedTenantResources.Add("tasks");

        runnerOptions.HostConfigurationOverrides["FlowBenchmark:EnforceStrictGuards"] = guardFlag;
        runnerOptions.HostConfigurationOverrides["FlowBenchmark:HoldoutVariant"] = holdoutVariant;
        if (!string.IsNullOrWhiteSpace(variantProfileJson))
        {
            runnerOptions.HostConfigurationOverrides["FlowBenchmark:VariantProfileJson"] = variantProfileJson;
        }

        runnerOptions.HostConfigurationOverrides["FlowBenchmark:BackendBaseAddress"] = "http://flow-backend.internal/";
        configureRunnerOptions?.Invoke(runnerOptions);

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

        // Wrap gateway HttpClient to audit every response envelope root id vs every subsequent request.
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
                clone.Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType);
            }

            HttpResponseMessage response = await innerClient.SendAsync(clone, cancellationToken).ConfigureAwait(false);
            string respText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            auditor.RecordEnvelopeRootId(respText);

            string respMediaType = response.Content.Headers.ContentType?.MediaType ?? "application/json";
            response.Content = new StringContent(respText, System.Text.Encoding.UTF8, respMediaType);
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

    private sealed class W7IntegerPkCollisionDbContext(DbContextOptions<W7IntegerPkCollisionDbContext> options) : DbContext(options)
    {
        public DbSet<W7CurrencyEntity> Currencies => Set<W7CurrencyEntity>();

        public DbSet<W7PortEntity> Ports => Set<W7PortEntity>();
    }

    private sealed class W7CurrencyEntity
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class W7PortEntity
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class BenchmarkTestLicenseGuard : ILicenseGuard
    {
        private static readonly HashSet<string> Features = new(StringComparer.OrdinalIgnoreCase)
        {
            "security.runtime_audit"
        };

        public LicenseTier Tier => LicenseTier.Enterprise;

        public bool IsFreeMode => false;

        public LicenseState Current { get; } = new()
        {
            Tier = LicenseTier.Enterprise,
            IsValid = true
        };

        public void EnsureValid(string actionType, string? actionName = null, string? payloadHash = null, string? correlationId = null)
        {
        }

        public bool HasFeature(string featureName) => Features.Contains(featureName);

        public void EnsureFeature(string featureName)
        {
        }

        public void RecordAction(LicenseActionContext context)
        {
        }

        public string GetChainToken() => string.Empty;

        public string DecryptSecurely(string purpose, string encryptedData, Func<string, string, string> decryptor)
            => encryptedData;
    }
}
