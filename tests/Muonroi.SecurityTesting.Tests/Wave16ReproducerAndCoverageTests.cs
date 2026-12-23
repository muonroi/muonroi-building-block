using System.Globalization;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave16ReproducerAndCoverageTests
{
    // =========================================================================
    // Y2: Constraint-Aware Sibling Field Synthesis in MSEC003 Reproducers
    // =========================================================================

    [Fact]
    public void Y2_Msec003_Reproducer_RespectsSiblingStringMaxAndMinLengthConstraints()
    {
        const string endpointId = "PUT /api/v1/locations/{code}";
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/locations/{code}"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "UnCode", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 5 },
                    new MFieldConstraintDescriptor { FieldPath = "UnCountryCode", TypeName = typeof(string).FullName!, IsNotEmpty = true, MinLength = 2, MaxLength = 2 },
                    new MFieldConstraintDescriptor { FieldPath = "Summary", TypeName = typeof(string).FullName!, MinLength = 10 },
                    new MFieldConstraintDescriptor { FieldPath = "Status", TypeName = typeof(string).FullName!, RegexPattern = "^(ACTIVE|ARCHIVED)$" },
                    new MFieldConstraintDescriptor { FieldPath = "Name", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 200 }
                ]
            }
        };

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationMember = "Name",
            Message = "Validation drift on 'Name': DTO MaxLength is 200, but database column 'Name' enforces MaxLength(100).",
            Evidence = "DtoMaxLength=200; DbColumn=Name; DbMaxLength=100",
            IsRuntimeFinding = false
        };

        MSecurityAuditReport report = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Wave16SiblingConstraintApp",
                Endpoints = [endpoint]
            },
            Findings = [finding]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpOutput = writer.BuildHttpFile(report, "http://localhost:5050");
        string curlOutput = writer.BuildCurlScript(report, "http://localhost:5050");

        string expectedOverflow = new('A', 101);
        httpOutput.Should().Contain($"\"name\":\"{expectedOverflow}\"");
        curlOutput.Should().Contain($"\"name\":\"{expectedOverflow}\"");

        string jsonBody = ExtractJsonBodyFromHttpFile(httpOutput);
        using JsonDocument parsed = JsonDocument.Parse(jsonBody);
        JsonElement root = parsed.RootElement;

        root.GetProperty("name").GetString().Should().Be(expectedOverflow);

        string unCode = root.GetProperty("unCode").GetString()!;
        unCode.Should().NotBeNullOrEmpty();
        unCode.Length.Should().BeLessThanOrEqualTo(5);

        string unCountryCode = root.GetProperty("unCountryCode").GetString()!;
        unCountryCode.Should().HaveLength(2);

        string summary = root.GetProperty("summary").GetString()!;
        summary.Length.Should().BeGreaterThanOrEqualTo(10);

        root.GetProperty("status").GetString().Should().Be("ACTIVE");
    }

    [Fact]
    public void Y2_Msec003_Reproducer_OrdersPairedNumericAndDateRangeFields_AlongsideOverflow()
    {
        const string endpointId = "POST /api/v1/schedules";
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/schedules"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Scope", TypeName = typeof(string).FullName!, MaxLength = 100 },
                    new MFieldConstraintDescriptor { FieldPath = "RangeStartMs", TypeName = typeof(long).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "RangeEndMs", TypeName = typeof(long).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "EffectiveFromUtc", TypeName = typeof(DateTimeOffset).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "EffectiveToUtc", TypeName = typeof(DateTimeOffset).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "MinQuota", TypeName = typeof(int).FullName!, GreaterThanOrEqual = 5000m },
                    new MFieldConstraintDescriptor { FieldPath = "MaxQuota", TypeName = typeof(int).FullName! }
                ]
            }
        };

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Low,
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationMember = "Scope",
            Message = "DTO property 'Scope' allows 100 chars, but database column 'LevelCode' enforces MaxLength(10).",
            Evidence = "DtoMaxLength=100; DbColumn=LevelCode; DbMaxLength=10",
            IsRuntimeFinding = false
        };

        MSecurityAuditReport report = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Low,
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Wave16RangeOrderingApp",
                Endpoints = [endpoint]
            },
            Findings = [finding]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpOutput = writer.BuildHttpFile(report, "http://localhost:5050");
        string jsonBody = ExtractJsonBodyFromHttpFile(httpOutput);

        using JsonDocument parsed = JsonDocument.Parse(jsonBody);
        JsonElement root = parsed.RootElement;

        root.GetProperty("scope").GetString().Should().Be(new string('A', 11));

        long rangeStartMs = root.GetProperty("rangeStartMs").GetInt64();
        long rangeEndMs = root.GetProperty("rangeEndMs").GetInt64();
        rangeEndMs.Should().BeGreaterThan(rangeStartMs);

        DateTimeOffset fromUtc = DateTimeOffset.Parse(
            root.GetProperty("effectiveFromUtc").GetString()!,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        DateTimeOffset toUtc = DateTimeOffset.Parse(
            root.GetProperty("effectiveToUtc").GetString()!,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        toUtc.Should().BeAfter(fromUtc);

        int minQuota = root.GetProperty("minQuota").GetInt32();
        int maxQuota = root.GetProperty("maxQuota").GetInt32();
        minQuota.Should().BeGreaterThanOrEqualTo(5000);
        maxQuota.Should().BeGreaterThan(minQuota);
    }

    // =========================================================================
    // Z4 / P0 / P1: Coverage Breakdown (BOLA, Event Consumers, Null-Body 5xx)
    // =========================================================================

    [Fact]
    public void Z4_BuildCoverageAxisReport_ComputesBolaEventConsumerAndDeserializationNullBodyBreakdown()
    {
        List<SecurityAsyncSurfaceRecord> asyncSurfaces =
        [
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "OrderCreatedConsumer",
                MemberName = "HandleAsync",
                Target = "EVENT OrderCreatedConsumer",
                Status = "ReachedHandler",
                ProbesRun = 2
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "ShipmentUpdatedConsumer",
                MemberName = "HandleAsync",
                Target = "EVENT ShipmentUpdatedConsumer",
                Status = "ReachedHandler",
                ProbesRun = 2
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "InboxBlockedConsumer",
                MemberName = "HandleAsync",
                Target = "EVENT InboxBlockedConsumer",
                Status = "HandlerFailedBeforeBusinessLogic",
                ProbesRun = 1
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "BrokenDiConsumer",
                MemberName = "HandleAsync",
                Target = "EVENT BrokenDiConsumer",
                Status = "InvalidProbeSetup",
                ProbesRun = 0
            }
        ];

        List<SecurityOracleVerificationRecord> oracleVerifications =
        [
            new(MSecurityRuleIds.MSEC103, "CrossTenantAttacker", "GET /api/v1/items/{id}", "Pass", 404, "ResourceNotFound"),
            new(MSecurityRuleIds.MSEC103, "CrossTenantAttacker", "PUT /api/v1/items/{id}", "Pass", 403, "RejectedByAuthOrTenantGate"),
            new(MSecurityRuleIds.MSEC103, "CrossTenantAttacker", "DELETE /api/v1/items/{id}", "NotEvaluated", 404, "TargetNotOwnedByBaseline"),
            new(MSecurityRuleIds.MSEC101, "TenantHeaderClaimMismatch", "GET /api/v1/items/{id}", "Pass", 200, "AuthoritativeClaimParity")
        ];

        List<MSecurityFinding> findings =
        [
            new()
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.Critical,
                EndpointId = "GET /api/v1/records/{id}",
                Evidence = "Persona=CrossTenantAttacker; Status=HTTP 200",
                IsRuntimeFinding = true
            },
            new()
            {
                RuleId = MSecurityRuleIds.MSEC103,
                Severity = MSecuritySeverity.Critical,
                EndpointId = "GET /api/v1/suppressed/{id}",
                Evidence = "Persona=CrossTenantAttacker; Status=HTTP 200",
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = true
            },
            new()
            {
                RuleId = MSecurityRuleIds.MSEC111,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-476",
                EndpointId = "PUT /api/v1/items/{id}",
                Evidence = "ProbeKind=UnboundNullBodyCrash; ControlNullStatus=500; NestingStatus=500",
                IsRuntimeFinding = true
            },
            new()
            {
                RuleId = MSecurityRuleIds.MSEC111,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-476",
                EndpointId = "POST /api/v1/items",
                Evidence = "ProbeKind=UnboundNullBodyCrash; ControlNullStatus=500; NestingStatus=500",
                IsRuntimeFinding = true
            },
            new()
            {
                RuleId = MSecurityRuleIds.MSEC111,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-476",
                EndpointId = "PATCH /api/v1/static-only/{id}",
                Evidence = "StaticIlRecordWith",
                IsRuntimeFinding = false
            },
            new()
            {
                RuleId = MSecurityRuleIds.MSEC111,
                Severity = MSecuritySeverity.High,
                CweId = "CWE-502",
                EndpointId = "POST /api/v1/deep-nesting",
                Evidence = "ProbeKind=DeepJsonNesting; ControlNullStatus=400; NestingStatus=500",
                IsRuntimeFinding = true
            }
        ];

        MSecurityCoverageAxisReport coverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 6,
            boundaryMutationsExecuted: 24,
            unhandledServerErrors: 1,
            personaProbesExecuted: 14,
            iastProbesExecuted: 12,
            businessLogicProbesExecuted: 5,
            simulationFlowChainsExecuted: 3,
            asyncSurfaceRecords: asyncSurfaces,
            authSchemeName: "JwtBearer",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: [],
            oracleVerifications: oracleVerifications,
            findings: findings);

        coverage.EventConsumersDiscovered.Should().Be(4);
        coverage.EventConsumersCompleted.Should().Be(2);
        coverage.EventConsumersReachedHandler.Should().Be(3);
        coverage.EventConsumersFailedBeforeBusinessLogic.Should().Be(1);
        coverage.EventConsumersInvalidSetup.Should().Be(1);

        // 3 MSEC103 oracles (2 Pass + 1 NotEvaluated) + 1 unsuppressed MSEC103 finding not in oracles = 4 total, 3 evaluated
        coverage.BolaProbesTotal.Should().Be(4);
        coverage.BolaProbesEvaluated.Should().Be(3);

        // Only runtime unsuppressed MSEC111 CWE-476 / UnboundNullBodyCrash findings count (excludes static CWE-476 and CWE-502 nesting)
        coverage.DeserializationNullBody5xxCount.Should().Be(2);
    }

    // =========================================================================
    // Z5: Consolidated Evidence Pack Finalization & EnvironmentHealthGaps
    // =========================================================================

    [Fact]
    public async Task Z5_Orchestrator_FinalizesEvidencePackPostConsolidation_BeforeHtmlExport_AndSurfacesHealthGaps()
    {
        FinalizingStubEnterprisePlugin plugin = new();
        string tempHtmlPath = Path.Combine(
            Path.GetTempPath(),
            $"wave16-z5-report-{Guid.NewGuid():N}.html");

        try
        {
            MuonroiSecurityTestOptions options = new()
            {
                Profile = SecurityAuditProfile.SingleTenant,
                EnableBoundaryValidationRunner = false,
                EnableBuiltInBusinessLogicPacks = false,
                EnableBuiltInSinkProbes = false,
                EnableDeepRuntimeSimulation = false,
                EnableEnterprisePluginIfRegistered = true,
                HtmlReportOutputPath = tempHtmlPath
            };
            options.CustomIastProbes.Add(new CountingStubIastProbe(probesExecuted: 3));

            using MuonroiSecurityWebAppFactory<Wave16OrchestratorStartup> factory = new(
                options,
                services =>
                {
                    services.AddSingleton<ISecuritySuiteEnterprisePlugin>(plugin);
                });

            ISecurityTestHostContext hostContext = factory;
            hostContext.Properties["Muonroi.SecurityTesting.EnvironmentHealthGaps"] = new List<string>
            {
                "ReadinessCheck '/health/ready' returned 503 (Degraded)",
                "ReadinessCheck '/health/ready' returned 503 (Degraded)"
            };

            SecurityAuditOrchestrator orchestrator = new();
            MSecurityAuditReport report = await orchestrator.RunAuditAsync(hostContext, options);

            plugin.FinalizeCalled.Should().BeTrue();
            plugin.ObservedFinalIastProbes.Should().Be(5, "FinalizeEvidencePackAsync must see 2 Enterprise + 3 OSS IAST probes");
            plugin.ObservedFinalGraphSha256.Should().NotBeNullOrWhiteSpace();
            plugin.ObservedEnvironmentHealthGaps.Should().ContainSingle()
                .Which.Should().Be("ReadinessCheck '/health/ready' returned 503 (Degraded)");

            report.EvidencePackFilePath.Should().Be("/artifacts/evidence-pack-final.json");
            report.EvidencePackSha256.Should().Be("finalized-sha256-digest-wave16");
            report.EnvironmentHealthGaps.Should().ContainSingle()
                .Which.Should().Be("ReadinessCheck '/health/ready' returned 503 (Degraded)");

            File.Exists(tempHtmlPath).Should().BeTrue();
            string html = await File.ReadAllTextAsync(tempHtmlPath);
            html.Should().Contain("finalized-sha256-digest-wave16");
            html.Should().NotContain("initial-sha256-pre-consolidation");
        }
        finally
        {
            if (File.Exists(tempHtmlPath))
            {
                File.Delete(tempHtmlPath);
            }
        }
    }

    // =========================================================================
    // Helpers & Minimal Test Fixtures
    // =========================================================================

    private static string ExtractJsonBodyFromHttpFile(string httpFile)
    {
        string[] lines = httpFile.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string? jsonLine = lines.FirstOrDefault(static line => line.TrimStart().StartsWith('{'));
        jsonLine.Should().NotBeNull("expected generated .http file to include a JSON request body");
        return jsonLine!.Trim();
    }

    [ApiController]
    [Route("api/wave16")]
    public sealed class Wave16PingController : ControllerBase
    {
        [HttpGet("ping")]
        [MPublicEndpoint("Wave 16 Z5 orchestrator test endpoint")]
        public IActionResult Ping() => Ok(new { ok = true });
    }

    public sealed class Wave16OrchestratorStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddControllers()
                .ConfigureApplicationPartManager(static mgr =>
                {
                    mgr.ApplicationParts.Clear();
                    mgr.FeatureProviders.Add(new SingleTypeControllerFeatureProvider(typeof(Wave16PingController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class CountingStubIastProbe(int probesExecuted) : ISecurityIastProbe
    {
        public string Name => nameof(CountingStubIastProbe);

        public string RuleId => MSecurityRuleIds.MSEC111;

        public Task<SecurityIastProbeResult> ProbeAsync(
            SecurityScenarioContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityIastProbeResult
            {
                ProbesExecuted = probesExecuted,
                Findings = []
            });
        }
    }

    private sealed class FinalizingStubEnterprisePlugin : ISecuritySuiteEnterprisePlugin
    {
        public bool FinalizeCalled { get; private set; }

        public int ObservedFinalIastProbes { get; private set; }

        public string? ObservedFinalGraphSha256 { get; private set; }

        public IReadOnlyList<string> ObservedEnvironmentHealthGaps { get; private set; } = [];

        public Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
            ISecurityTestHostContext hostContext,
            MApiSecurityGraph graph,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new MSecurityEnterpriseRunResult
            {
                PersonaProbesExecuted = 4,
                IastProbesExecuted = 2,
                EvidencePackFilePath = "/artifacts/evidence-pack-initial.json",
                EvidencePackSha256 = "initial-sha256-pre-consolidation"
            });
        }

        public Task<(string? EvidencePackFilePath, string? EvidencePackSha256)> FinalizeEvidencePackAsync(
            MSecurityAuditReport report,
            CancellationToken cancellationToken = default)
        {
            FinalizeCalled = true;
            ObservedFinalIastProbes = report.Coverage.IastProbesExecuted;
            ObservedFinalGraphSha256 = report.FinalGraphSha256;
            ObservedEnvironmentHealthGaps = report.EnvironmentHealthGaps;

            return Task.FromResult<(string?, string?)>(
                ("/artifacts/evidence-pack-final.json", "finalized-sha256-digest-wave16"));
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
}
