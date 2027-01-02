using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;
using Muonroi.SecurityTesting.Testcontainers;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave6DeepSimulationTests
{
    [Fact]
    public void IlBranchSeedExtractor_UnwrapsAsyncStateMachine_And_ExtractsHiddenBranchConstants()
    {
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/promo/apply",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/promo/apply",
                ControllerTypeName = typeof(HiddenBranchPromoController).FullName,
                ActionMethodName = nameof(HiddenBranchPromoController.ApplyAsync),
                RequestBodyTypeName = typeof(PromoApplyRequest).FullName
            }
        };

        IlBranchSeedExtractor extractor = new();
        EndpointBranchSeedCorpus corpus = extractor.Extract(endpoint);

        corpus.HasAnySeeds.Should().BeTrue();
        corpus.InspectedMethodCount.Should().BeGreaterThanOrEqualTo(2);
        corpus.StringSeeds.Should().Contain("VIP_CRASH_2026");
        corpus.NumericSeeds.Should().Contain([9998L, 9999L, 10000L]);
        corpus.EnumSeedsByField.Should().ContainKey(nameof(PromoApplyRequest.Tier));
        corpus.EnumSeedsByField[nameof(PromoApplyRequest.Tier)].Should().Contain(["Standard", "Enterprise"]);
    }

    [Fact]
    public async Task BranchGuidedFuzzSimulationModule_TriggersHiddenBranchCrash_MSEC307_And_ZeroFpWhenHardened()
    {
        MSecurityAuditReport vulnerableReport = await AspNetSecurityAudit.RunDeepSimulationAsync<VulnerableBranchStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = true;
                options.EnableAdaptiveRandomWalk = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        vulnerableReport.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC307
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "POST /api/v1/promo/apply"
                && f.Evidence != null
                && f.Evidence.Contains("VIP_CRASH_2026", StringComparison.Ordinal));

        MSecurityAuditReport hardenedReport = await AspNetSecurityAudit.RunDeepSimulationAsync<HardenedBranchStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = true;
                options.EnableAdaptiveRandomWalk = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        hardenedReport.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC307);
    }

    [Fact]
    public void ResourceFlowGraphBuilder_ClassifiesRpcCompoundRoutesAndActionNames()
    {
        ResourceFlowGraphBuilder builder = new();

        MApiSecurityEndpointNode lockNode = CreateNode("PATCH", "/api/v1/account/lock-user", "LockOrUnlockUser", "LockOrUnlockUserCommand");
        MApiSecurityEndpointNode deleteNode = CreateNode("PATCH", "/api/v1/account/user", "DeleteUser", "DeleteUserCommand");
        MApiSecurityEndpointNode renewPwdNode = CreateNode("POST", "/api/v1/account/renew-password", "SendDefaultPasswordResetCode", "RenewPasswordCommand");
        MApiSecurityEndpointNode downloadNode = CreateNode("GET", "/api/v1/homepage/guides/{id:guid}/download", "Download", null);

        builder.ClassifyArchetype(lockNode).Should().Be(SecurityEndpointArchetype.Transition);
        builder.ClassifyArchetype(deleteNode).Should().Be(SecurityEndpointArchetype.Deleter);
        builder.ClassifyArchetype(renewPwdNode).Should().Be(SecurityEndpointArchetype.PrivilegeSession);
        builder.ClassifyArchetype(downloadNode).Should().Be(SecurityEndpointArchetype.ConsumerExporter);
    }

    [Fact]
    public async Task CombinatorialFlowMatrixRunner_TierAAdaptiveRandomWalk_DiscoversMultiStepRpcCrash_And_Shrinks()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<StatefulRpcTwoStepCrashStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableAdaptiveRandomWalk = true;
                options.MaxAdaptiveWalkChains = 30;
                options.MaxFlowDepth = 4;
                options.MaxSimulationRequests = 250;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Coverage.SimulationFlowChainsExecuted.Should().BeGreaterThanOrEqualTo(5);
        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC307
                && f.Severity == MSecuritySeverity.Medium
                && f.LocationMember == "TierA_AdaptiveRandomWalk"
                && f.EndpointId == "POST /api/v1/rpc/trigger");
        report.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.LocationMember == "TierA_AdaptiveRandomWalk"
                && f.EndpointId == "POST /api/v1/rpc/trigger",
            "HTTP 5xx in adaptive random walk must be reported under MSEC307 Medium, never MSEC303 High");
    }

    [Fact]
    public async Task VirtualGrpcDownstreamVerifier_DetectsConfusedDeputy_MSEC305_And_FaultResilience_MSEC306()
    {
        VirtualGrpcDownstreamHandler virtualGrpc = new("grpc.backend.local");

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpClient("GrpcBackend", c => c.BaseAddress = new Uri("http://grpc.backend.local"));
        builder.Services.AddVirtualGrpcDownstream(virtualGrpc);

        await using WebApplication app = builder.Build();

        // Endpoint A: drops TenantId when calling downstream gRPC (Confused Deputy!) and crashes with 500 on gRPC fault
        app.MapGet("/api/bff/broken-grpc", async (IHttpClientFactory factory) =>
        {
            HttpClient client = factory.CreateClient("GrpcBackend");
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.Billing/GetBalance")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

            using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
            string grpcStatus = ReadGrpcStatus(grpcRes);
            byte[] payload = await grpcRes.Content.ReadAsByteArrayAsync();
            if (grpcStatus != "0" || (payload.Length >= 5 && payload[4] == 0x7F))
            {
                return Results.Problem(detail: "Grpc.Core.RpcException: Status(StatusCode=Unavailable)   at Acme.Client()", statusCode: 500);
            }

            return Results.Ok(new { ok = true });
        });

        // Endpoint B: propagates TenantId cleanly and degrades gracefully to 503 on gRPC faults
        app.MapGet("/api/bff/safe-grpc", async (HttpContext http, IHttpClientFactory factory) =>
        {
            HttpClient client = factory.CreateClient("GrpcBackend");
            using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.Billing/GetBalance")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            if (http.Request.Headers.TryGetValue("TenantId", out var tenantVal))
            {
                grpcReq.Headers.TryAddWithoutValidation("TenantId", tenantVal.ToString());
            }

            using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
            string grpcStatus = ReadGrpcStatus(grpcRes);
            byte[] payload = await grpcRes.Content.ReadAsByteArrayAsync();
            if (grpcStatus != "0" || (payload.Length >= 5 && payload[4] == 0x7F))
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Ok(new { ok = true });
        });

        await app.StartAsync();
        try
        {
            using HttpClient client = app.GetTestClient();
            VirtualGrpcDownstreamVerifier verifier = new();

            IReadOnlyList<MSecurityFinding> brokenDeputy = await verifier.VerifyConfusedDeputyMetadataAsync(
                client, virtualGrpc, HttpMethod.Get, "/api/bff/broken-grpc", "TenantId", "tenant-a");
            brokenDeputy.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC305 && f.Severity == MSecuritySeverity.Critical);

            IReadOnlyList<MSecurityFinding> safeDeputy = await verifier.VerifyConfusedDeputyMetadataAsync(
                client, virtualGrpc, HttpMethod.Get, "/api/bff/safe-grpc", "TenantId", "tenant-a");
            safeDeputy.Should().BeEmpty();

            IReadOnlyList<MSecurityFinding> brokenResilience = await verifier.VerifyResilienceAsync(
                client, virtualGrpc, HttpMethod.Get, "/api/bff/broken-grpc");
            MSecurityFinding consolidatedMsec306 = brokenResilience.Should()
                .ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC306 && f.Severity == MSecuritySeverity.High)
                .Subject;
            consolidatedMsec306.Evidence.Should().Contain("FailedModes=[Unavailable, DeadlineExceeded, InternalError, CorruptedFrame] (4/4)");
            consolidatedMsec306.Evidence.Should().Contain("ObservedStatus=500");
            consolidatedMsec306.Evidence.Should().Contain("LeakedStackTrace=True");

            IReadOnlyList<MSecurityFinding> safeResilience = await verifier.VerifyResilienceAsync(
                client, virtualGrpc, HttpMethod.Get, "/api/bff/safe-grpc");
            safeResilience.Should().BeEmpty();
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task InsideOutDifferentialOracle_DetectsPlainText401_WhenStrictRestEnabled_And_AllowsEmpty401()
    {
        DelegateAuthAdapter ownerAdapter = new("TestBearer", req => new SecurityAuthEnvelope
        {
            Persona = req.Persona,
            BearerToken = req.Persona == SecurityPersonaDescriptor.AuthorizedOwner ? "valid-token" : null
        });

        MSecurityAuditReport plainTextReport = await AspNetSecurityAudit.RunDeepSimulationAsync<PlainText401AuthStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.GlobalAuthMiddlewareEnabled = true;
                options.AuthAdapter = ownerAdapter;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableAdaptiveRandomWalk = false;
                options.EnableStrictRestContractChecks = true;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        plainTextReport.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC304
                && f.Evidence != null
                && f.Evidence.Contains("AuthMiddlewareRejection", StringComparison.Ordinal)
                && f.Evidence.Contains("text/plain", StringComparison.OrdinalIgnoreCase));

        MSecurityAuditReport empty401Report = await AspNetSecurityAudit.RunDeepSimulationAsync<Empty401AuthStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.GlobalAuthMiddlewareEnabled = true;
                options.AuthAdapter = ownerAdapter;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableAdaptiveRandomWalk = false;
                options.EnableStrictRestContractChecks = true;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        empty401Report.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC304);
    }

    [Fact]
    public async Task BranchGuidedFuzzSimulationModule_ExtractsAndTriggersMinimalApiLambdaBranch_MSEC307()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<MinimalApiHiddenBranchStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = true;
                options.EnableAdaptiveRandomWalk = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC307
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "POST /api/v1/minimal-promo"
                && f.Evidence != null
                && f.Evidence.Contains("MINIMAL_SECRET_42", StringComparison.Ordinal));
    }

    [Fact]
    public void VirtualGrpcDownstreamHandler_PlacesGrpcStatusInTrailingHeadersOnly_ForHealthyAndCorruptedFrames()
    {
        VirtualGrpcDownstreamHandler handler = new()
        {
            CustomProtobufResponder = _ => [0x08, 0x01]
        };

        using HttpRequestMessage healthyReq = new(HttpMethod.Post, "http://grpc.local/acme.v1.Auth/VerifyToken")
        {
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        healthyReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

        using HttpResponseMessage healthyRes = handler.BuildGrpcResponse(healthyReq);
        healthyRes.Headers.Contains("grpc-status").Should().BeFalse(
            "putting grpc-status in initial HTTP/2 Headers causes Grpc.Net.Client to treat the response as Trailers-Only and skip the protobuf body");
        healthyRes.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? healthyTrailers).Should().BeTrue();
        healthyTrailers!.Should().ContainSingle("0");

        handler.Mode = VirtualGrpcFaultMode.CorruptedFrame;
        using HttpResponseMessage corruptedRes = handler.BuildGrpcResponse(healthyReq);
        corruptedRes.Headers.Contains("grpc-status").Should().BeFalse();
        corruptedRes.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? corruptedTrailers).Should().BeTrue();
        corruptedTrailers!.Should().ContainSingle("0");
    }

    [Fact]
    public void IlBranchSeedExtractor_ExtractsGenericEnumTryParseNames_And_ResourceValuePoolHarvestsLicenseKey()
    {
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/keys/generate",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/keys/generate",
                ControllerTypeName = typeof(EnumParseKeyProducerController).FullName,
                ActionMethodName = nameof(EnumParseKeyProducerController.Generate),
                RequestBodyTypeName = typeof(GenerateKeyDto).FullName
            }
        };

        IlBranchSeedExtractor extractor = new();
        EndpointBranchSeedCorpus corpus = extractor.Extract(endpoint);

        corpus.ParsedEnumTypes.Should().ContainKey(nameof(PromoTier));
        corpus.ParsedEnumTypes[nameof(PromoTier)].Should().Contain(["Standard", "Enterprise"]);
        corpus.StringSeeds.Should().Contain(["Standard", "Enterprise"]);

        ResourceValuePool pool = new();
        pool.ExtractAndRecordFromJson(
            "keys",
            SecurityPersonaDescriptor.AuthorizedOwner,
            """{"licenseKey":"MRR-test-key-001","signingKey":"rsa-private-ignore","publicKey":"pem-ignore"}""");

        IReadOnlyList<string> harvestedIds = pool.GetAllIds("keys");
        harvestedIds.Should().Contain("MRR-test-key-001");
        harvestedIds.Should().NotContain("rsa-private-ignore");
        harvestedIds.Should().NotContain("pem-ignore");
    }

    [Fact]
    public async Task CombinatorialFlowMatrixRunner_SeedsProducerWithIlParsedEnum_And_ChainsHarvestedKeyToConsumer()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<KeyProducerConsumerStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableAdaptiveRandomWalk = true;
                options.MaxAdaptiveWalkChains = 20;
                options.MaxSimulationRequests = 150;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Coverage.SimulationFlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);
        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC307
                && f.EndpointId == "POST /api/v1/keys/{licenseKey}/renew",
            "warmed-up producer should generate a valid key using IL-parsed PromoTier enum and chain it into the renew endpoint");
    }

    [Fact]
    public async Task SecurityFindingReproducerWriter_ExportsMultiStepFlowTranscripts_InHttpCurlAndXunit()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "msec-multistep-repro-" + Guid.NewGuid().ToString("N"));
        try
        {
            const ulong customSeed = 0x123456789ABCDEF0UL;
            MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<StatefulRpcTwoStepCrashStartup>(
                options =>
                {
                    options.EnvironmentName = Environments.Production;
                    options.Profile = SecurityAuditProfile.SingleTenant;
                    options.EnableBoundaryValidationRunner = false;
                    options.EnableBuiltInBusinessLogicPacks = false;
                    options.EnableBuiltInSinkProbes = false;
                    options.EnableIlBranchSeedFuzzing = false;
                    options.EnableAdaptiveRandomWalk = true;
                    options.SimulationSeed = customSeed;
                    options.MaxAdaptiveWalkChains = 30;
                    options.MaxFlowDepth = 4;
                    options.MaxSimulationRequests = 250;
                    options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                    options.ReproducerOutputDirectory = tempDir;
                });

            report.FlowTranscripts.Should().NotBeEmpty();
            report.FlowTranscripts.Should().Contain(t =>
                t.RuleId == MSecurityRuleIds.MSEC307
                && t.EndpointId == "POST /api/v1/rpc/trigger"
                && t.MinimalShrunkSteps.Count >= 1);

            string httpContent = await File.ReadAllTextAsync(Path.Combine(tempDir, "reproduce.http"));
            string curlContent = await File.ReadAllTextAsync(Path.Combine(tempDir, "reproduce.sh"));
            string xunitContent = await File.ReadAllTextAsync(Path.Combine(tempDir, "SecurityRegressionReproducerTests.cs"));

            httpContent.Should().Contain("Multi-Step Flow Reproducer [MSEC307]");
            httpContent.Should().Contain("Seed: 0x123456789ABCDEF0");
            httpContent.Should().Contain("Step 1/");

            curlContent.Should().Contain("# Multi-Step Flow [MSEC307]");
            curlContent.Should().Contain("Seed: 0x123456789ABCDEF0");
            curlContent.Should().Contain("# Step 1/");
            curlContent.Should().Contain("curl -i -X ");

            xunitContent.Should().Contain("RunDeepSimulationAsync<Program>");
            xunitContent.Should().Contain("options.SimulationSeed = 0x123456789ABCDEF0UL;");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CombinatorialFlowMatrixRunner_ChainC2_DetectsSecondOrderSqlInjection_MSEC308_ViaEfCoreDiagnosticListener()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<SecondOrderSqlStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableAdaptiveRandomWalk = false;
                options.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
            });

        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC308
                && f.Severity == MSecuritySeverity.Critical
                && f.CweId == "CWE-89"
                && f.EndpointId == "GET /api/v1/notes/export"
                && f.Evidence != null
                && f.Evidence.Contains("SecondOrderSqlTaintDetected", StringComparison.Ordinal));

        report.FlowTranscripts.Should().Contain(
            t => t.RuleId == MSecurityRuleIds.MSEC308
                && t.EndpointId == "GET /api/v1/notes/export"
                && t.MinimalShrunkSteps.Count == 2);
    }

    [Fact]
    public void TestcontainersSecurityDatabaseProvider_SupportsPostgreSqlSqlServerAndMySql()
    {
        TestcontainersSecurityDatabaseProvider provider = new();

        provider.CanHandle("PostgreSql").Should().BeTrue();
        provider.CanHandle("SqlServer").Should().BeTrue();
        provider.CanHandle("MySql").Should().BeTrue();
        provider.CanHandle("mysql").Should().BeTrue();
        provider.CanHandle("Oracle").Should().BeFalse();
        provider.CanHandle(string.Empty).Should().BeFalse();
    }

    [Fact]
    public async Task NightlyHardening_PerFlowDatabaseReset_MemoryWatchdog_And_PeriodicCheckpointExport()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "msec-nightly-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string checkpointPath = Path.Combine(tempDir, "checkpoint.json");
        string watchdogCheckpointPath = Path.Combine(tempDir, "watchdog-checkpoint.json");

        try
        {
            // 1. Per-flow DB reset + periodic checkpoint export
            MSecurityAuditReport completedReport = await AspNetSecurityAudit.RunDeepSimulationAsync<SecondOrderSqlStartup>(
                options =>
                {
                    options.EnvironmentName = Environments.Production;
                    options.Profile = SecurityAuditProfile.SingleTenant;
                    options.EnableBoundaryValidationRunner = false;
                    options.EnableBuiltInBusinessLogicPacks = false;
                    options.EnableBuiltInSinkProbes = false;
                    options.EnableIlBranchSeedFuzzing = false;
                    options.EnableAdaptiveRandomWalk = true;
                    options.MaxAdaptiveWalkChains = 4;
                    options.EnablePerFlowDatabaseReset = true;
                    options.SimulationCheckpointOutputPath = checkpointPath;
                    options.SimulationCheckpointIntervalChains = 2;
                    options.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
                });

            File.Exists(checkpointPath).Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(checkpointPath)))
            {
                doc.RootElement.GetProperty("Status").GetString().Should().Be("Completed");
                doc.RootElement.GetProperty("FlowChainsExecuted").GetInt32().Should().BeGreaterThanOrEqualTo(4);
                doc.RootElement.GetProperty("HaltedByMemoryWatchdog").GetBoolean().Should().BeFalse();
            }

            // 2. MemoryWatchdog graceful halt with checkpoint when threshold is exceeded
            _ = await AspNetSecurityAudit.RunDeepSimulationAsync<SecondOrderSqlStartup>(
                options =>
                {
                    options.EnvironmentName = Environments.Production;
                    options.Profile = SecurityAuditProfile.SingleTenant;
                    options.EnableBoundaryValidationRunner = false;
                    options.EnableBuiltInBusinessLogicPacks = false;
                    options.EnableBuiltInSinkProbes = false;
                    options.EnableIlBranchSeedFuzzing = false;
                    options.EnableAdaptiveRandomWalk = true;
                    options.MaxAdaptiveWalkChains = 50;
                    options.MaxSimulationWorkingSetMb = 1; // Always below active test process WorkingSet64
                    options.SimulationCheckpointOutputPath = watchdogCheckpointPath;
                    options.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
                });

            File.Exists(watchdogCheckpointPath).Should().BeTrue();
            using (JsonDocument watchdogDoc = JsonDocument.Parse(await File.ReadAllTextAsync(watchdogCheckpointPath)))
            {
                watchdogDoc.RootElement.GetProperty("Status").GetString().Should().Be("HaltedByMemoryWatchdog");
                watchdogDoc.RootElement.GetProperty("HaltedByMemoryWatchdog").GetBoolean().Should().BeTrue();
            }

            completedReport.Graph.Endpoints.Should().NotBeEmpty();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    public sealed class NoteEntity
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public sealed class SecondOrderSqlDbContext(DbContextOptions<SecondOrderSqlDbContext> options) : DbContext(options)
    {
        public DbSet<NoteEntity> Notes => Set<NoteEntity>();
    }

    public sealed class CreateNoteDto
    {
        public string Name { get; set; } = string.Empty;
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/notes")]
    public sealed class SecondOrderSqlNotesController(SecondOrderSqlDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateNoteDto request)
        {
            // Step 1: Parameterized EF Core write — 100% safe in single-API tests!
            NoteEntity entity = new() { Name = request.Name ?? string.Empty };
            db.Notes.Add(entity);
            await db.SaveChangesAsync();
            return Ok(new { id = entity.Id });
        }

        [HttpGet("export")]
        public async Task<IActionResult> Export()
        {
            // Step 2: Vulnerable second-order raw SQL concatenation of stored database value!
            NoteEntity? latest = await db.Notes.OrderByDescending(n => n.Id).FirstOrDefaultAsync();
            if (latest is null)
            {
                return Ok(new { count = 0 });
            }

            string unsafeSql = $"SELECT * FROM \"Notes\" WHERE \"Name\" = '{latest.Name}'";
            List<NoteEntity> matched = await db.Notes.FromSqlRaw(unsafeSql).ToListAsync();
            return Ok(new { count = matched.Count });
        }
    }

    public sealed class SecondOrderSqlStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddDbContext<SecondOrderSqlDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            ConfigureSingleController(services, typeof(SecondOrderSqlNotesController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    private static string ReadGrpcStatus(HttpResponseMessage response)
    {
        if (response.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? trailingVals))
        {
            return trailingVals.FirstOrDefault() ?? "0";
        }

        if (response.Headers.TryGetValues("grpc-status", out IEnumerable<string>? headerVals))
        {
            return headerVals.FirstOrDefault() ?? "0";
        }

        return "0";
    }

    public sealed class GenerateKeyDto
    {
        public string OrganizationId { get; set; } = string.Empty;
        public string Tier { get; set; } = string.Empty;
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/keys")]
    public sealed class EnumParseKeyProducerController : ControllerBase
    {
        [HttpPost("generate")]
        public IActionResult Generate([FromBody] GenerateKeyDto req)
        {
            if (!Enum.TryParse<PromoTier>(req.Tier, ignoreCase: true, out _))
            {
                return BadRequest(new { error = "invalid_tier" });
            }

            return Ok(new { licenseKey = "MRR-generated-001" });
        }
    }

    public sealed class KeyProducerConsumerStartup
    {
        private readonly HashSet<string> _issuedKeys = new(StringComparer.Ordinal);

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/keys/generate", [AllowAnonymous] (GenerateKeyDto req) =>
                {
                    if (string.IsNullOrWhiteSpace(req.OrganizationId)
                        || !Enum.TryParse<PromoTier>(req.Tier, ignoreCase: true, out _))
                    {
                        return Results.BadRequest(new { error = "invalid_input" });
                    }

                    string key = $"MRR-{Guid.NewGuid():N}";
                    lock (_issuedKeys)
                    {
                        _issuedKeys.Add(key);
                    }

                    return Results.Ok(new { licenseKey = key });
                });

                endpoints.MapPost("/api/v1/keys/{licenseKey}/renew", [AllowAnonymous] (string licenseKey) =>
                {
                    bool exists;
                    lock (_issuedKeys)
                    {
                        exists = _issuedKeys.Contains(licenseKey);
                    }

                    if (exists)
                    {
                        return Results.StatusCode(StatusCodes.Status500InternalServerError);
                    }

                    return Results.NotFound(new { error = "not_found" });
                });
            });
        }
    }

    public sealed class MinimalApiHiddenBranchStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/minimal-promo", [AllowAnonymous] async (PromoApplyRequest req) =>
                {
                    await Task.Yield();
                    if (string.Equals(req.PromoCode, "MINIMAL_SECRET_42", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Unhandled Minimal API secret branch crash.");
                    }

                    return Results.Ok(new { ok = true });
                });
            });
        }
    }

    private static MApiSecurityEndpointNode CreateNode(string method, string route, string action, string? bodyType)
        => new()
        {
            EndpointId = $"{method} {route}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = method,
                RouteTemplate = route,
                ActionMethodName = action,
                RequestBodyTypeName = bodyType
            }
        };

    public enum PromoTier
    {
        Standard = 0,
        Enterprise = 1
    }

    public sealed class PromoApplyRequest
    {
        public string PromoCode { get; set; } = string.Empty;
        public int Threshold { get; set; }
        public PromoTier Tier { get; set; }
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/promo")]
    public sealed class HiddenBranchPromoController : ControllerBase
    {
        [HttpPost("apply")]
        public async Task<IActionResult> ApplyAsync([FromBody] PromoApplyRequest request)
        {
            await Task.Yield();
            if (string.Equals(request.PromoCode, "VIP_CRASH_2026", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Unhandled secret promo branch failure.");
            }

            if (request.Threshold == 9999)
            {
                return Ok(new { thresholdHit = true });
            }

            return Ok(new { applied = false });
        }
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/promo")]
    public sealed class HardenedBranchPromoController : ControllerBase
    {
        [HttpPost("apply")]
        public async Task<IActionResult> ApplyAsync([FromBody] PromoApplyRequest request)
        {
            await Task.Yield();
            if (string.Equals(request.PromoCode, "VIP_CRASH_2026", StringComparison.Ordinal))
            {
                return BadRequest(new { error = "promo_disabled" });
            }

            return Ok(new { applied = false });
        }
    }

    public sealed class VulnerableBranchStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(HiddenBranchPromoController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    public sealed class HardenedBranchStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(HardenedBranchPromoController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    public sealed class TwoStepRpcState
    {
        public bool IsArmed { get; set; }
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/rpc")]
    public sealed class TwoStepRpcController(TwoStepRpcState state) : ControllerBase
    {
        [HttpPost("arm")]
        public IActionResult Arm()
        {
            state.IsArmed = true;
            return Ok(new { armed = true });
        }

        [HttpPost("trigger")]
        public IActionResult Trigger()
        {
            if (state.IsArmed)
            {
                state.IsArmed = false;
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Two-step state collision" });
            }

            return Ok(new { triggered = false });
        }
    }

    public sealed class StatefulRpcTwoStepCrashStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<TwoStepRpcState>();
            ConfigureSingleController(services, typeof(TwoStepRpcController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    [ApiController]
    [Authorize]
    [Route("api/v1/protected-items")]
    public sealed class ProtectedItemsController : ControllerBase
    {
        [HttpGet]
        public IActionResult Get() => Ok(new { items = Array.Empty<string>() });
    }

    public sealed class PlainText401AuthStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(ProtectedItemsController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.Use(async (ctx, next) =>
            {
                if (!ctx.Request.Headers.ContainsKey("Authorization"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    await ctx.Response.WriteAsync("AccessToken is missing.");
                    return;
                }

                await next();
            });
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    public sealed class Empty401AuthStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(ProtectedItemsController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.Use(async (ctx, next) =>
            {
                if (!ctx.Request.Headers.ContainsKey("Authorization"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.Headers.WWWAuthenticate = "Bearer";
                    return;
                }

                await next();
            });
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    private static void ConfigureSingleController(IServiceCollection services, Type controllerType)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(Wave6DeepSimulationTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new SingleControllerFeatureProvider(controllerType));
        });
    }

    private sealed class SingleControllerFeatureProvider(Type allowed) : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == allowed;
    }
}
