using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using Muonroi.Mediator.Mediator.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Probes;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave12StaticAndOrchestratorTests
{
    #region T7 — MSEC111 Control Probe Differential & Static IL Record-with Detection

    [Fact]
    public async Task T7_DeserializationProbe_Reclassifies_NullBody500_As_Medium_CWE476_And_Keeps_TrueNesting_As_High_CWE502()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<T7DifferentialStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = true;
                options.EnableDeepRuntimeSimulation = false;
            });

        MSecurityFinding[] msec111 = report.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC111)
            .ToArray();

        // 1. Endpoint crashing with 500 on null / '{' / deep nesting -> reclassified to Medium CWE-476
        //    and deduplicated cleanly with the static IL MSEC111 CWE-476 finding (single row!)
        MSecurityFinding[] nullCrashFindings = msec111
            .Where(static f => f.EndpointId == "PUT /api/t7/records/{id:guid}")
            .ToArray();
        nullCrashFindings.Should().ContainSingle();
        MSecurityFinding nullCrash = nullCrashFindings[0];
        nullCrash.Severity.Should().Be(MSecuritySeverity.Medium);
        nullCrash.CweId.Should().Be("CWE-476");
        nullCrash.IsRuntimeFinding.Should().BeTrue();
        nullCrash.Message.Should().Contain("NOT deep JSON nesting DoS");
        nullCrash.Evidence.Should().Contain("ProbeKind=UnboundNullBodyCrash");
        nullCrash.Evidence.Should().Contain("ControlNullStatus=500");
        nullCrash.Evidence.Should().Contain("ControlMalformedStatus=500");
        nullCrash.Evidence.Should().Contain("NestingStatus=500");
        nullCrash.Evidence.Should().Contain("ServerException=");
        nullCrash.Evidence.Should().Contain("StaticAuditEvidence=CWE-476");

        // 2. Endpoint rejecting null and '{' with 400 while crashing on 128-level nesting -> kept High CWE-502
        MSecurityFinding trueNesting = msec111.Single(static f => f.EndpointId == "POST /api/t7/true-nesting");
        trueNesting.Severity.Should().Be(MSecuritySeverity.High);
        trueNesting.CweId.Should().Be("CWE-502");
        trueNesting.IsRuntimeFinding.Should().BeTrue();
        trueNesting.Evidence.Should().Contain("ProbeKind=DeepJsonNesting");
        trueNesting.Evidence.Should().Contain("ControlNullStatus=400");
        trueNesting.Evidence.Should().Contain("ControlMalformedStatus=400");
    }

    [Fact]
    public void T7_StaticIlRecordWith_Detects_Unguarded_SyncAndAsync_And_Ignores_Coalesced_Or_Query_Params()
    {
        MethodInfo syncVulnerable = typeof(T7RecordWithController).GetMethod(nameof(T7RecordWithController.UpdateSync))!;
        IlBranchSeedExtractor.TryDetectUncheckedRecordWithOnBodyParameter(
                syncVulnerable,
                syncVulnerable.GetParameters(),
                out string? syncParam)
            .Should().BeTrue();
        syncParam.Should().Be("command");

        MethodInfo asyncVulnerable = typeof(T7RecordWithController).GetMethod(nameof(T7RecordWithController.UpdateAsync))!;
        IlBranchSeedExtractor.TryDetectUncheckedRecordWithOnBodyParameter(
                asyncVulnerable,
                asyncVulnerable.GetParameters(),
                out string? asyncParam)
            .Should().BeTrue();
        asyncParam.Should().Be("command");

        MethodInfo safeCoalesce = typeof(T7RecordWithController).GetMethod(nameof(T7RecordWithController.UpdateSafeCoalesce))!;
        IlBranchSeedExtractor.TryDetectUncheckedRecordWithOnBodyParameter(
                safeCoalesce,
                safeCoalesce.GetParameters(),
                out string? safeParam1)
            .Should().BeFalse();
        safeParam1.Should().BeNull();

        MethodInfo safeIfNull = typeof(T7RecordWithController).GetMethod(nameof(T7RecordWithController.UpdateSafeIfNull))!;
        IlBranchSeedExtractor.TryDetectUncheckedRecordWithOnBodyParameter(
                safeIfNull,
                safeIfNull.GetParameters(),
                out string? safeParam2)
            .Should().BeFalse();
        safeParam2.Should().BeNull();

        MethodInfo queryRecord = typeof(T7RecordWithController).GetMethod(nameof(T7RecordWithController.PatchFromQuery))!;
        IlBranchSeedExtractor.TryDetectUncheckedRecordWithOnBodyParameter(
                queryRecord,
                queryRecord.GetParameters(),
                out string? queryParam)
            .Should().BeFalse();
        queryParam.Should().BeNull();
    }

    #endregion

    #region T9 — MSEC003 MediatR Pipeline Validators & Domain Fallback/Truncation Precision

    [Fact]
    public void T9_MSEC003_Reads_MediatR_QueryValidator_Bounds_And_Calibrates_Truncation_Vs_Overflow_And_Fallbacks()
    {
        using MuonroiSecurityWebAppFactory<T9ValidationStartup> factory = new();
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services);

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(
            graph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });

        MSecurityFinding[] msec003 = findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC003)
            .ToArray();

        // 1. GET /api/t9/items?limit=10 constructs SearchT9ItemsQuery validated by SearchT9ItemsQueryValidator (InclusiveBetween 1..200)
        //    -> ZERO pagination MSEC003 findings!
        MApiSecurityEndpointNode searchNode = graph.Endpoints.Single(static e => e.EndpointId == "GET /api/t9/items");
        searchNode.Mediator.Should().NotBeNull();
        searchNode.Mediator!.RequestTypeName.Should().Contain(nameof(SearchT9ItemsQuery));
        searchNode.ValidationAndStorage.FieldConstraints.Should().Contain(static f =>
            string.Equals(f.FieldPath, "Limit", StringComparison.OrdinalIgnoreCase)
            && f.GreaterThanOrEqual == 1m
            && f.LessThanOrEqual == 200m);
        msec003.Should().NotContain(static f => f.EndpointId == "GET /api/t9/items");

        // 2. PUT /api/t9/items/{code}:
        //    - Scope (DTO 100 vs DB 10, entity NormalizeScope truncates via Substring) -> Low "Silent data truncation risk"
        //    - Name (DTO 200 vs DB 100, unguarded overflow) -> Medium
        //    - Note (DB NOT NULL, entity SetNote does note?.Trim() ?? string.Empty) -> suppressed (no false NOT NULL drift!)
        //    - CreatedBy (DB NOT NULL, handler falls back via IsNullOrWhiteSpace ? "system" : request.CreatedBy) -> suppressed!
        MSecurityFinding scopeFinding = msec003.Single(static f =>
            f.EndpointId == "PUT /api/t9/items/{code}"
            && string.Equals(f.LocationMember, "Scope", StringComparison.OrdinalIgnoreCase));
        scopeFinding.Severity.Should().Be(MSecuritySeverity.Low);
        scopeFinding.Message.Should().Contain("Silent data truncation risk");
        scopeFinding.Evidence.Should().Contain("DomainTruncationDetected=True");

        MSecurityFinding nameFinding = msec003.Single(static f =>
            f.EndpointId == "PUT /api/t9/items/{code}"
            && string.Equals(f.LocationMember, "Name", StringComparison.OrdinalIgnoreCase));
        nameFinding.Severity.Should().Be(MSecuritySeverity.Medium);

        msec003.Should().NotContain(static f =>
            f.EndpointId == "PUT /api/t9/items/{code}"
            && string.Equals(f.LocationMember, "Note", StringComparison.OrdinalIgnoreCase));
        msec003.Should().NotContain(static f =>
            f.EndpointId == "PUT /api/t9/items/{code}"
            && string.Equals(f.LocationMember, "CreatedBy", StringComparison.OrdinalIgnoreCase));
    }

    #endregion

    #region T15 & T16 — DownstreamUnavailable (503/INFRA_*) & SchemaProvisioningGap Classification + Deduplication

    [Fact]
    public void T15_T16_RuntimeFailureClassifier_And_Orchestrator_Classify_And_Deduplicate_Cleanly()
    {
        // T15: 503 INFRA_GRPC_UNAVAILABLE -> DownstreamUnavailable
        RuntimeFailureClassifier.IsDownstreamUnavailable(
                StatusCodes.Status503ServiceUnavailable,
                "{\"code\":\"INFRA_GRPC_UNAVAILABLE\",\"message\":\"eliner: Error connecting to subchannel.\"}",
                null)
            .Should().BeTrue();

        // T16: Missing SQL Server / Postgres / SQLite tables -> SchemaProvisioningGap
        RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(
                null,
                "ServerException=SqlException: Invalid object name 'dbo.Terminals'.",
                out string? sqlServerMissing)
            .Should().BeTrue();
        sqlServerMissing.Should().Be("dbo.Terminals");

        RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(
                "42P01: relation \"public.vessels\" does not exist",
                null,
                out string? pgMissing)
            .Should().BeTrue();
        pgMissing.Should().Be("public.vessels");

        RuntimeFailureClassifier.TryDetectSchemaProvisioningGap(
                "SQLite Error 1: 'no such table: legacy_ports'.",
                null,
                out string? sqliteMissing)
            .Should().BeTrue();
        sqliteMissing.Should().Be("legacy_ports");

        // Orchestrator consolidation:
        // - 2 DownstreamUnavailable findings collapse into 1 concise Info summary
        // - 2 identical SchemaProvisioningGap findings across MSEC303 + MSEC307 collapse into 1 Info finding preserving BOTH TraceIds
        // - Neither is counted in UnhandledServerErrors!
        List<MSecurityFinding> findings =
        [
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC303,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/vessel-visits",
                Message = "Graceful 503 downstream unavailable.",
                Evidence = "Cause=DownstreamUnavailable; Status=HTTP 503; Response=INFRA_GRPC_UNAVAILABLE",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/vessel-visits/{id}",
                Message = "Graceful 503 downstream unavailable.",
                Evidence = "Cause=DownstreamUnavailable; Status=HTTP 503; Response=INFRA_GRPC_UNAVAILABLE",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC303,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/mdm/terminals",
                Message = "Missing schema table dbo.Terminals.",
                Evidence = "ProbeId=msec-111; Cause=SchemaProvisioningGap; MissingObject=dbo.Terminals; TraceId=trace-aaa-111; ServerException=SqlException: Invalid object name 'dbo.Terminals'",
                IsRuntimeFinding = true
            },
            new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC307,
                Severity = MSecuritySeverity.Info,
                EndpointId = "GET /api/mdm/terminals",
                Message = "Missing schema table dbo.Terminals.",
                Evidence = "ProbeId=msec-222; Cause=SchemaProvisioningGap; MissingObject=dbo.Terminals; TraceId=trace-bbb-222; ServerException=SqlException: Invalid object name 'dbo.Terminals'",
                IsRuntimeFinding = true
            }
        ];

        SecurityAuditOrchestrator.ConsolidateFindings(findings);
        SecurityAuditOrchestrator.CountSimulationUnhandledServerErrors(findings).Should().Be(0);

        MSecurityFinding downstreamSummary = findings.Single(static f =>
            f.Evidence?.Contains("Cause=DownstreamUnavailable", StringComparison.OrdinalIgnoreCase) == true);
        downstreamSummary.Severity.Should().Be(MSecuritySeverity.Info);
        downstreamSummary.EndpointId.Should().Be("DOWNSTREAM (2 endpoints)");
        downstreamSummary.Evidence.Should().Contain("AffectedEndpointCount=2");

        MSecurityFinding schemaDedup = findings.Single(static f =>
            f.Evidence?.Contains("Cause=SchemaProvisioningGap", StringComparison.OrdinalIgnoreCase) == true);
        schemaDedup.Severity.Should().Be(MSecuritySeverity.Info);
        schemaDedup.EndpointId.Should().Be("GET /api/mdm/terminals");
        schemaDedup.Evidence.Should().Contain("trace-aaa-111");
        schemaDedup.Evidence.Should().Contain("trace-bbb-222");
        schemaDedup.Evidence.Should().Contain("DeduplicatedRules=MSEC303,MSEC307");
    }

    [Fact]
    public async Task T15_T16_LiveFuzzModules_Classify_503_And_MissingTable_As_Info_With_Zero_UnhandledServerErrors()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<T15T16SimulationStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableDeepRuntimeSimulation = true;
                options.EnableIlBranchSeedFuzzing = true;
                options.EnableCoverageGuidedFuzzing = true;
                options.MaxCoverageFuzzIterations = 12;
                options.MaxAdaptiveWalkChains = 6;
                options.MaxBranchSeedProbesPerEndpoint = 4;
            });

        report.Coverage.UnhandledServerErrors.Should().Be(0);

        // 503 INFRA_GRPC_UNAVAILABLE must NEVER produce Medium/High MSEC303/MSEC307
        report.Findings.Should().NotContain(static f =>
            f.EndpointId.Contains("/api/t15/downstream", StringComparison.OrdinalIgnoreCase)
            && f.Severity >= MSecuritySeverity.Medium);

        // Missing table 'dbo.Terminals' must be Info SchemaProvisioningGap, never Medium/High
        report.Findings.Should().NotContain(static f =>
            f.EndpointId.Contains("/api/t16/terminals", StringComparison.OrdinalIgnoreCase)
            && f.Severity >= MSecuritySeverity.Medium);

        report.Findings.Should().Contain(static f =>
            f.Severity == MSecuritySeverity.Info
            && f.Evidence != null
            && f.Evidence.Contains("Cause=DownstreamUnavailable", StringComparison.OrdinalIgnoreCase));

        report.Findings.Should().Contain(static f =>
            f.Severity == MSecuritySeverity.Info
            && f.Evidence != null
            && f.Evidence.Contains("Cause=SchemaProvisioningGap", StringComparison.OrdinalIgnoreCase)
            && f.Evidence.Contains("MissingObject=dbo.Terminals", StringComparison.OrdinalIgnoreCase));
    }

    #endregion

    #region T17 & Provenance — AsyncSurfaceExecution, Coverage Counters & RuntimeProvenance

    [Fact]
    public async Task T17_Orchestrator_Populates_RuntimeProvenance_AsyncSurfaceExecution_And_CoverageCounters()
    {
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            AuthAdapter = new StubDevHeaderAuthAdapter()
        };
        options.CustomSimulationModules.Add(new StubAsyncSurfaceModule());

        using MuonroiSecurityWebAppFactory<T17ProvenanceStartup> factory = new(
            options,
            services =>
            {
                services.AddSingleton<ISecuritySuiteEnterprisePlugin, StubEnterprisePlugin>();
            });

        ISecurityTestHostContext hostContext = factory;
        hostContext.Properties["Muonroi.SecurityTesting.SignalRSurfaceRecords"] = new List<SecurityAsyncSurfaceRecord>
        {
            new()
            {
                SurfaceKind = "SignalRHub",
                ServiceName = "RealtimeDispatchHub",
                MemberName = "JoinPortGroup",
                Target = "HUB /hubs/realtime::JoinPortGroup",
                Status = "AuthRejected",
                ProbesRun = 2
            }
        };

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(hostContext, options);

        // RuntimeProvenance populated with non-empty version & 64-char SHA-256
        report.RuntimeProvenance.Should().NotBeEmpty();
        SecurityRuntimeAssemblyProvenance coreProv = report.RuntimeProvenance
            .Single(static p => string.Equals(p.AssemblyName, "Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase));
        coreProv.Version.Should().NotBeNullOrWhiteSpace();
        coreProv.InformationalVersion.Should().NotBeNullOrWhiteSpace();
        coreProv.Sha256.Should().MatchRegex("^[0-9a-f]{64}$");

        // AsyncSurfaceExecution & Graph.AsyncSurfaces aggregated from modules + SignalR property
        report.AsyncSurfaceExecution.Should().HaveCount(5);
        report.Graph.AsyncSurfaces.Should().HaveCount(5);

        // Coverage counters
        report.Coverage.GrpcMethodsDiscovered.Should().Be(2);
        report.Coverage.GrpcMethodsProbed.Should().Be(1);
        report.Coverage.EventConsumersDiscovered.Should().Be(1);
        report.Coverage.EventConsumersReachedHandler.Should().Be(1);
        report.Coverage.BackgroundJobsDiscovered.Should().Be(1);
        report.Coverage.BackgroundJobsExecuted.Should().Be(1);
        report.Coverage.SignalRHubsDiscovered.Should().Be(1);
        report.Coverage.SignalRHubMethodsProbed.Should().Be(1);
        report.Coverage.AuthSchemeName.Should().Be("DevHeader");
        report.Coverage.UnsupportedPersonas.Should().Contain("ExpiredToken");
        report.Coverage.UnsupportedPersonas.Should().Contain("TamperedAlgorithm");
        report.Coverage.SkippedRoleGatedEndpoints.Should().Contain("PUT /api/mdm/ports/{code}");
    }

    #endregion

    #region T19 — Accurate Reproducer Generation

    [Fact]
    public void T19_ReproducerWriter_Emits_Grpcurl_RealTargetEntityId_NullBody_RealNesting_And_AppliedHeaders()
    {
        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "MaritimeOps.Api",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/workspaces/{id:guid}/pending",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/workspaces/{id:guid}/pending",
                            Parameters =
                            [
                                new MApiParameterDescriptor
                                {
                                    Name = "id",
                                    Source = "Route",
                                    TypeName = typeof(Guid).FullName!
                                }
                            ]
                        }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "PUT /api/services/{id:guid}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "PUT",
                            RouteTemplate = "/api/services/{id:guid}"
                        }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/nested-payload",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/nested-payload"
                        }
                    }
                ]
            },
            Findings =
            [
                // 1. MSEC309 gRPC finding -> valid grpcurl in .sh and HTTP/2 comment block (not invalid GRPC verb) in .http
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC309,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-306",
                    EndpointId = "GRPC /mdm.v1.MasterDataService/ListShips",
                    Message = "gRPC method accepted anonymous call on internal port.",
                    Evidence = "Persona=Anonymous; GrpcPort=50051; AppliedHeaders=x-site-code:CTL; GrpcStatus=0",
                    IsRuntimeFinding = true
                },
                // 2. MSEC103 BOLA finding with TargetEntityId + AppliedHeaders (non-JWT DevHeader)
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC103,
                    Severity = MSecuritySeverity.Critical,
                    CweId = "CWE-639",
                    EndpointId = "GET /api/workspaces/{id:guid}/pending",
                    Message = "Cross-tenant read allowed.",
                    Evidence = "Persona=CrossTenantAttacker; TargetEntityId=882d3899-1234-4567-89ab-112233445566; AppliedHeaders=X-Site-Code:TCTT, X-Dev-User-Id:user-b, X-Dev-Tenant-Id:tenant-b; Status=HTTP 200",
                    IsRuntimeFinding = true
                },
                // 3. MSEC111 CWE-476 UnboundNullBodyCrash -> actual 'null' body
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC111,
                    Severity = MSecuritySeverity.Medium,
                    CweId = "CWE-476",
                    EndpointId = "PUT /api/services/{id:guid}",
                    Message = "Endpoint crashed with HTTP 500 on null request body.",
                    Evidence = "ProbeKind=UnboundNullBodyCrash; ControlNullStatus=500; ControlMalformedStatus=500; NestingStatus=500; AppliedHeaders=X-Dev-User-Id:user-a",
                    IsRuntimeFinding = true
                },
                // 4. MSEC111 CWE-502 DeepJsonNesting -> actual 128-level nested JSON, NEVER placeholder text
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC111,
                    Severity = MSecuritySeverity.High,
                    CweId = "CWE-502",
                    EndpointId = "POST /api/nested-payload",
                    Message = "Endpoint crashed on 128-level deeply nested JSON.",
                    Evidence = "ProbeKind=DeepJsonNesting; Depth=128; Status=HTTP 500",
                    IsRuntimeFinding = true
                }
            ]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpFile = writer.BuildHttpFile(report, "http://localhost:5000");
        string curlScript = writer.BuildCurlScript(report, "http://localhost:5000");

        // 1. gRPC checks
        curlScript.Should().Contain("grpcurl -plaintext -H 'x-site-code: CTL' -d '{}' localhost:50051 mdm.v1.MasterDataService/ListShips");
        httpFile.Should().NotContain("GRPC http://");
        httpFile.Should().Contain("# Non-HTTP/1.1 gRPC (HTTP/2 h2c) Reproducer");
        httpFile.Should().Contain("grpcurl -plaintext -H 'x-site-code: CTL' -d '{}' localhost:50051 mdm.v1.MasterDataService/ListShips");

        // 2. TargetEntityId + AppliedHeaders checks (no dummy GUID, no dummy Authorization/X-Tenant-Id)
        httpFile.Should().Contain("GET http://localhost:5000/api/workspaces/882d3899-1234-4567-89ab-112233445566/pending");
        httpFile.Should().NotContain("00000000-0000-0000-0000-000000000001/pending");
        httpFile.Should().Contain("X-Site-Code: TCTT");
        httpFile.Should().Contain("X-Dev-User-Id: user-b");
        httpFile.Should().Contain("X-Dev-Tenant-Id: tenant-b");
        httpFile.Should().NotContain("X-Tenant-Id: tenant-b");
        curlScript.Should().Contain("http://localhost:5000/api/workspaces/882d3899-1234-4567-89ab-112233445566/pending");
        curlScript.Should().Contain("-H 'X-Site-Code: TCTT'");

        // 3. MSEC111 CWE-476 real 'null' body
        curlScript.Should().Contain("-d 'null'");
        httpFile.Replace("\r\n", "\n", StringComparison.Ordinal).Should().Contain("\nnull\n");

        // 4. MSEC111 CWE-502 real 128-level nested JSON (no placeholder text!)
        httpFile.Should().NotContain("128 levels nested JSON");
        curlScript.Should().NotContain("128 levels nested JSON");
        string expected128 = string.Concat(Enumerable.Repeat("{\"a\":", 128)) + "1" + new string('}', 128);
        httpFile.Should().Contain(expected128);
        curlScript.Should().Contain(expected128);
    }

    #endregion

    #region Test Fixtures

    public sealed record T7UpdateRecordCommand(Guid Id, string Name);

    [ApiController]
    [Route("api/t7")]
    public sealed class T7RecordWithController : ControllerBase
    {
        [HttpPut("records/{id:guid}")]
        [MPublicEndpoint("T7 unguarded record with endpoint")]
        public async Task<IActionResult> UpdateAsync(Guid id, [FromBody] T7UpdateRecordCommand command)
        {
            await Task.Yield();
            T7UpdateRecordCommand bound = command with { Id = id };
            return Ok(bound);
        }

        [HttpPost("true-nesting")]
        [MPublicEndpoint("T7 true deep JSON nesting endpoint")]
        public IActionResult TrueNesting([FromBody] JsonElement? payload)
        {
            foreach (Microsoft.AspNetCore.Mvc.ModelBinding.ModelError error in ModelState.Values.SelectMany(static v => v.Errors))
            {
                if (error.ErrorMessage.Contains("maximum configured depth", StringComparison.OrdinalIgnoreCase)
                    || (error.Exception?.Message.Contains("maximum configured depth", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    return StatusCode(
                        StatusCodes.Status500InternalServerError,
                        "System.Text.Json.JsonException: The maximum configured depth of 64 has been exceeded.");
                }
            }

            if (!ModelState.IsValid || payload is null || payload.Value.ValueKind == JsonValueKind.Null)
            {
                return BadRequest(new { error = "Body is required." });
            }

            if (MeasureNestingDepth(payload.Value) > 64)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, "System.Text.Json.JsonException: Maximum depth exceeded.");
            }

            return Ok(new { ok = true });
        }

        [NonAction]
        public IActionResult UpdateSync(Guid id, [FromBody] T7UpdateRecordCommand command)
        {
            T7UpdateRecordCommand bound = command with { Id = id };
            return Ok(bound);
        }

        [NonAction]
        public async Task<IActionResult> UpdateSafeCoalesce(Guid id, [FromBody] T7UpdateRecordCommand? command)
        {
            await Task.Yield();
            T7UpdateRecordCommand bound = (command ?? new T7UpdateRecordCommand(Guid.Empty, string.Empty)) with { Id = id };
            return Ok(bound);
        }

        [NonAction]
        public IActionResult UpdateSafeIfNull(Guid id, [FromBody] T7UpdateRecordCommand? command)
        {
            if (command is null)
            {
                return BadRequest();
            }

            T7UpdateRecordCommand bound = command with { Id = id };
            return Ok(bound);
        }

        [NonAction]
        public IActionResult PatchFromQuery(Guid id, [FromQuery] T7UpdateRecordCommand command)
        {
            T7UpdateRecordCommand bound = command with { Id = id };
            return Ok(bound);
        }

        private static int MeasureNestingDepth(JsonElement element)
        {
            int depth = 0;
            JsonElement current = element;
            while (current.ValueKind == JsonValueKind.Object && current.TryGetProperty("a", out JsonElement next))
            {
                depth++;
                current = next;
            }

            return depth;
        }
    }

    public sealed class T7DifferentialStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddControllers()
                .ConfigureApiBehaviorOptions(static opts =>
                {
                    // Simulate host suppressing automatic ModelStateInvalidFilter (like TCIS.AspNetCore)
                    opts.SuppressModelStateInvalidFilter = true;
                })
                .ConfigureApplicationPartManager(static mgr =>
                {
                    mgr.ApplicationParts.Clear();
                    mgr.FeatureProviders.Add(new SingleTypeControllerFeatureProvider(typeof(T7RecordWithController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.Use(async (ctx, next) =>
            {
                try
                {
                    await next();
                }
                catch (NullReferenceException ex)
                {
                    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await ctx.Response.WriteAsync($"NullReferenceException: {ex.Message}");
                }
            });
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed record SearchT9ItemsQuery(int Limit) : IRequest<IReadOnlyList<string>>;

    public sealed class SearchT9ItemsQueryValidator : AbstractValidator<SearchT9ItemsQuery>
    {
        public SearchT9ItemsQueryValidator()
        {
            RuleFor(static x => x.Limit).InclusiveBetween(1, 200);
        }
    }

    public sealed class T9ItemEntity
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Scope { get; private set; } = string.Empty;
        public string Note { get; private set; } = string.Empty;
        public string CreatedBy { get; set; } = string.Empty;

        public void SetScope(string scope)
        {
            Scope = NormalizeScope(scope);
        }

        public void SetNote(string? note)
        {
            Note = note?.Trim() ?? string.Empty;
        }

        private static string NormalizeScope(string? scope)
        {
            string trimmed = scope?.Trim() ?? string.Empty;
            return trimmed.Length > 10 ? trimmed.Substring(0, 10) : trimmed;
        }
    }

    public sealed class T9DbContext(DbContextOptions<T9DbContext> options) : DbContext(options)
    {
        public DbSet<T9ItemEntity> Items => Set<T9ItemEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<T9ItemEntity>(static b =>
            {
                b.HasKey(static e => e.Id);
                b.Property(static e => e.Name).HasMaxLength(100).IsRequired();
                b.Property(static e => e.Scope).HasMaxLength(10).IsRequired();
                b.Property(static e => e.Note).HasMaxLength(500).IsRequired();
                b.Property(static e => e.CreatedBy).HasMaxLength(100).IsRequired();
            });
        }
    }

    public sealed class UpsertT9ItemCommand : IRequest<string>
    {
        [MaxLength(200)]
        [Required]
        public string Name { get; set; } = string.Empty;

        [MaxLength(100)]
        [Required]
        public string Scope { get; set; } = string.Empty;

        [MaxLength(500)]
        public string Note { get; set; } = string.Empty;

        [MaxLength(100)]
        public string CreatedBy { get; set; } = string.Empty;
    }

    public sealed class UpsertT9ItemCommandHandler : IRequestHandler<UpsertT9ItemCommand, string>
    {
        public Task<string> Handle(UpsertT9ItemCommand request, CancellationToken cancellationToken)
        {
            string actor = string.IsNullOrWhiteSpace(request.CreatedBy) ? "system-actor" : request.CreatedBy;
            T9ItemEntity entity = new() { Name = request.Name, CreatedBy = actor };
            entity.SetScope(request.Scope);
            entity.SetNote(request.Note);
            return Task.FromResult(entity.Name);
        }
    }

    [ApiController]
    [Route("api/t9")]
    public sealed class T9ItemController : ControllerBase
    {
        [HttpGet("items")]
        [MPublicEndpoint("T9 MediatR query validated endpoint")]
        public Task<IActionResult> Search([FromQuery] int limit = 20)
        {
            SearchT9ItemsQuery query = new(limit);
            return Task.FromResult<IActionResult>(Ok(new { query.Limit }));
        }

        [HttpPut("items/{code}")]
        [MPublicEndpoint("T9 upsert endpoint")]
        public Task<IActionResult> Upsert(string code, [FromBody] UpsertT9ItemCommand command)
        {
            return Task.FromResult<IActionResult>(Ok(new { code, command.Name }));
        }
    }

    public sealed class T9ValidationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<T9DbContext>(static opts => opts.UseSqlite("Data Source=:memory:"));
            services.AddSingleton<IValidator<SearchT9ItemsQuery>, SearchT9ItemsQueryValidator>();
            services.AddControllers()
                .ConfigureApplicationPartManager(static mgr =>
                {
                    mgr.ApplicationParts.Clear();
                    mgr.FeatureProviders.Add(new SingleTypeControllerFeatureProvider(typeof(T9ItemController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    [ApiController]
    [Route("api")]
    public sealed class T15T16Controller : ControllerBase
    {
        [HttpGet("t15/downstream")]
        [MPublicEndpoint("T15 downstream 503 test endpoint")]
        public IActionResult GetDownstream([FromQuery] string? mode)
        {
            if (string.Equals(mode, "unavailable", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(mode))
            {
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    "{\"code\":\"INFRA_GRPC_UNAVAILABLE\",\"message\":\"eliner: Error connecting to subchannel.\"}");
            }

            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                "{\"code\":\"INFRA_GRPC_UNAVAILABLE\",\"message\":\"eliner: Error connecting to subchannel.\"}");
        }

        [HttpGet("t16/terminals")]
        [MPublicEndpoint("T16 missing DB table test endpoint")]
        public IActionResult GetTerminals([FromQuery] string? code)
        {
            if (string.Equals(code, "CTL", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(code))
            {
                throw new InvalidOperationException("Invalid object name 'dbo.Terminals'.");
            }

            throw new InvalidOperationException("Invalid object name 'dbo.Terminals'.");
        }
    }

    public sealed class T15T16SimulationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddControllers()
                .ConfigureApplicationPartManager(static mgr =>
                {
                    mgr.ApplicationParts.Clear();
                    mgr.FeatureProviders.Add(new SingleTypeControllerFeatureProvider(typeof(T15T16Controller)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.Use(async (ctx, next) =>
            {
                try
                {
                    await next();
                }
                catch (InvalidOperationException ex)
                {
                    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await ctx.Response.WriteAsync(ex.Message);
                }
            });
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    [ApiController]
    [Route("api/t17")]
    public sealed class T17SimpleController : ControllerBase
    {
        [HttpGet("ping")]
        [MPublicEndpoint("T17 ping")]
        public IActionResult Ping() => Ok(new { ok = true });
    }

    public sealed class T17ProvenanceStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddControllers()
                .ConfigureApplicationPartManager(static mgr =>
                {
                    mgr.ApplicationParts.Clear();
                    mgr.FeatureProviders.Add(new SingleTypeControllerFeatureProvider(typeof(T17SimpleController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class StubAsyncSurfaceModule : ISecurityDeepSimulationModule
    {
        public string Name => nameof(StubAsyncSurfaceModule);

        public Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
            SecurityScenarioContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityDeepSimulationModuleResult
            {
                ProbesExecuted = 4,
                SurfaceRecords =
                [
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "GrpcMethod",
                        ServiceName = "MasterDataGrpcService",
                        MemberName = "ListShips",
                        Target = "GRPC /mdm.v1.MasterData/ListShips",
                        Status = "ReachedHandler",
                        ProbesRun = 1
                    },
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "GrpcMethod",
                        ServiceName = "MasterDataGrpcService",
                        MemberName = "ListPorts",
                        Target = "GRPC /mdm.v1.MasterData/ListPorts",
                        Status = "Discovered",
                        ProbesRun = 0
                    },
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "EventConsumer",
                        ServiceName = "PlanningEventsSubscriber",
                        MemberName = "ApplyPortCallApproval",
                        Target = "EVENT PlanningEventsSubscriber.ApplyPortCallApproval",
                        Status = "ReachedHandler",
                        ProbesRun = 2,
                        ObservedSqlWrites = 1
                    },
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "BackgroundJob",
                        ServiceName = "EmailDeliveryWorker",
                        MemberName = "ExecuteAsync",
                        Target = "JOB EmailDeliveryWorker",
                        Status = "Executed",
                        ProbesRun = 1,
                        ObservedSqlReads = 2
                    }
                ]
            });
        }
    }

    private sealed class StubEnterprisePlugin : ISecuritySuiteEnterprisePlugin
    {
        public Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
            ISecurityTestHostContext hostContext,
            MApiSecurityGraph graph,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new MSecurityEnterpriseRunResult
            {
                PersonaProbesExecuted = 3,
                UnsupportedPersonas = ["RevokedToken"],
                SkippedRoleGatedEndpoints = ["PUT /api/mdm/ports/{code}"]
            });
        }
    }

    private sealed class StubDevHeaderAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "DevHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is not (SecurityPersonaDescriptor.ExpiredToken
                or SecurityPersonaDescriptor.TamperedAlgorithm
                or SecurityPersonaDescriptor.RevokedToken);

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = SupportsPersona(request.Persona),
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-User-Id"] = request.UserId,
                    ["X-Dev-Tenant-Id"] = request.TenantId
                }
            });
        }
    }

    private sealed class SingleTypeControllerFeatureProvider(params Type[] controllerTypes)
        : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            foreach (Type t in controllerTypes)
            {
                feature.Controllers.Add(t.GetTypeInfo());
            }
        }
    }

    #endregion
}
