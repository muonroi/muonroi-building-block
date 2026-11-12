using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.RuleEngine.Proliferation;
using Muonroi.RuleEngine.Proliferation.Brain;
using Muonroi.RuleEngine.Proliferation.Models;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.RuleGen.Tests;

[Collection(BuildSerialCollection.Name)]
public sealed class SecurityAuditCommandTests
{
    private static readonly JsonSerializerOptions GraphJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task SecurityAudit_WhenNeitherGraphFileNorAssemblyProvided_ShouldReturnExitCode1()
    {
        CliRunResult result = await CliProcess.RunAsync("security-audit");

        result.ExitCode.Should().Be(1);
        result.Combined.Should().Contain("Either --graph-file <path.json> or --assembly <path.dll> is required");
    }

    [Fact]
    public async Task SecurityAudit_VulnerableGraph_ShouldReturnNonZeroExitCode_AndWriteValidSarifV210()
    {
        using TempAuditWorkspace workspace = new();
        MApiSecurityGraph vulnerableGraph = BuildVulnerableSecurityGraph();
        string graphPath = workspace.WriteJson("vulnerable-graph.json", vulnerableGraph);
        string sarifPath = workspace.ResolvePath("reports/vulnerable.sarif.json");

        CliRunResult result = await CliProcess.RunAsync(
            "security-audit",
            "--graph-file", graphPath,
            "--output", sarifPath);

        result.ExitCode.Should().Be(2, because: $"unsuppressed MSEC001/MSEC002 findings must fail the CI gate. Output:\n{result.Combined}");
        File.Exists(sarifPath).Should().BeTrue();

        JsonElement sarif = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(sarifPath));
        sarif.GetProperty("version").GetString().Should().Be("2.1.0");
        sarif.GetProperty("$schema").GetString().Should().Be("https://json.schemastore.org/sarif-2.1.0.json");

        JsonElement run = sarif.GetProperty("runs")[0];
        run.GetProperty("tool").GetProperty("driver").GetProperty("name").GetString()
            .Should().Be("Muonroi.SecurityTesting");

        string[] ruleIds =
        [
            .. run.GetProperty("results")
                .EnumerateArray()
                .Select(r => r.GetProperty("ruleId").GetString() ?? string.Empty)
        ];

        ruleIds.Should().Contain(MSecurityRuleIds.MSEC001);
        ruleIds.Should().Contain(MSecurityRuleIds.MSEC002);
    }

    [Fact]
    public async Task SecurityAudit_CompliantAndBaselinedMsec002Graph_ShouldReturnExitCode0_AndRecordSarifSuppression()
    {
        using TempAuditWorkspace workspace = new();
        MApiSecurityGraph graph = BuildCompliantWithBaselinedMsec002Graph();
        string graphPath = workspace.WriteJson("baselined-graph.json", graph);

        SecurityBaselineDocument baseline = new()
        {
            Version = "1.0",
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Entries =
            [
                new SecurityBaselineEntry
                {
                    RuleId = MSecurityRuleIds.MSEC002,
                    EndpointId = "POST /api/v1/legacy-orders",
                    LocationMember = "CreateLegacyOrder",
                    IsRuntimeFinding = false,
                    Justification = "SEC-1042 legacy entity binding scheduled for v2 DTO refactor"
                }
            ]
        };
        string baselinePath = workspace.WriteJson("security-baseline.json", baseline);
        string sarifPath = workspace.ResolvePath("baselined.sarif.json");

        CliRunResult result = await CliProcess.RunAsync(
            "security-audit",
            "--graph-file", graphPath,
            "--baseline-file", baselinePath,
            "--output", sarifPath);

        result.ExitCode.Should().Be(0, because: $"all findings are baselined MSEC002 or compliant. Output:\n{result.Combined}");
        File.Exists(sarifPath).Should().BeTrue();

        JsonElement sarif = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(sarifPath));
        sarif.GetProperty("version").GetString().Should().Be("2.1.0");

        JsonElement[] results = [.. sarif.GetProperty("runs")[0].GetProperty("results").EnumerateArray()];
        results.Should().ContainSingle();
        results[0].GetProperty("ruleId").GetString().Should().Be(MSecurityRuleIds.MSEC002);
        results[0].GetProperty("suppressions")[0].GetProperty("kind").GetString().Should().Be("external");
    }

    [Fact]
    public async Task SecurityAudit_InvalidBaselineAttemptingToSuppressMsec001_ShouldReturnExitCode1()
    {
        using TempAuditWorkspace workspace = new();
        MApiSecurityGraph graph = BuildVulnerableSecurityGraph();
        string graphPath = workspace.WriteJson("vulnerable-graph.json", graph);

        SecurityBaselineDocument invalidBaseline = new()
        {
            Version = "1.0",
            Entries =
            [
                new SecurityBaselineEntry
                {
                    RuleId = MSecurityRuleIds.MSEC001,
                    EndpointId = "POST /api/v1/orders",
                    LocationMember = "CreateOrder",
                    Justification = "Illegal attempt to baseline critical missing authentication"
                }
            ]
        };
        string baselinePath = workspace.WriteJson("invalid-baseline.json", invalidBaseline);
        string sarifPath = workspace.ResolvePath("invalid.sarif.json");

        CliRunResult result = await CliProcess.RunAsync(
            "security-audit",
            "--graph-file", graphPath,
            "--baseline-file", baselinePath,
            "--output", sarifPath);

        result.ExitCode.Should().Be(1);
        result.Combined.Should().Contain("Invalid security baseline");
    }

    [Fact]
    public async Task SecurityAudit_ReportOnlyModeWithJsonFormat_ShouldReturnExitCode0()
    {
        using TempAuditWorkspace workspace = new();
        string graphPath = workspace.WriteJson("vulnerable-graph.json", BuildVulnerableSecurityGraph());
        string jsonReportPath = workspace.ResolvePath("audit-report.json");

        CliRunResult result = await CliProcess.RunAsync(
            "security-audit",
            "--graph-file", graphPath,
            "--output", jsonReportPath,
            "--format", "json",
            "--fail-on-findings", "false");

        result.ExitCode.Should().Be(0);
        File.Exists(jsonReportPath).Should().BeTrue();

        JsonElement report = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(jsonReportPath));
        report.GetProperty("hasBlockingFailures").GetBoolean().Should().BeTrue();
        report.GetProperty("findings").GetArrayLength().Should().BeGreaterOrEqualTo(2);
    }

    [Fact]
    public async Task SecurityAudit_OfflineAssemblyMode_ShouldBuildGraphFromCompiledDll_AndDetectViolations()
    {
        using TempAuditWorkspace workspace = new();
        string compiledDllPath = workspace.CompileSampleControllerAssembly(
            "OfflineSampleApi",
            """
            using System;
            using Muonroi.Core.Abstractions.SecurityTesting;

            namespace SampleOfflineApi;

            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
            public sealed class ApiControllerAttribute : Attribute { }

            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
            public sealed class RouteAttribute(string template) : Attribute
            {
                public string Template { get; } = template;
            }

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class HttpGetAttribute(string? template = null) : Attribute
            {
                public string? Template { get; } = template;
            }

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class HttpPostAttribute(string? template = null) : Attribute
            {
                public string? Template { get; } = template;
            }

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class HttpDeleteAttribute(string? template = null) : Attribute
            {
                public string? Template { get; } = template;
            }

            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
            public sealed class AuthorizeAttribute : Attribute
            {
                public string? Roles { get; set; }
                public string? Policy { get; set; }
            }

            public abstract class MEntity
            {
                public long Id { get; set; }
            }

            public sealed class OrderEntity : MEntity
            {
                public decimal Amount { get; set; }
            }

            [ApiController]
            [Route("api/orders")]
            public sealed class OrdersController
            {
                [HttpGet("ping")]
                [MPublicEndpoint("Health check probe")]
                public string Ping() => "pong";

                [HttpPost]
                [Authorize(Roles = "Admin")]
                [MOwnerScoped]
                public void Create(OrderEntity entity)
                {
                }

                [HttpDelete("{id}")]
                public void DeleteUnprotected(string id)
                {
                }
            }
            """);

        string sarifPath = workspace.ResolvePath("offline-assembly.sarif.json");

        CliRunResult result = await CliProcess.RunAsync(
            "security-audit",
            "--assembly", compiledDllPath,
            "--output", sarifPath);

        result.ExitCode.Should().Be(2, because: $"offline assembly has unauthenticated DELETE and MEntity binding. Output:\n{result.Combined}");
        File.Exists(sarifPath).Should().BeTrue();

        JsonElement sarif = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(sarifPath));
        JsonElement[] results = [.. sarif.GetProperty("runs")[0].GetProperty("results").EnumerateArray()];

        results.Should().Contain(r =>
            r.GetProperty("ruleId").GetString() == MSecurityRuleIds.MSEC001 &&
            r.GetProperty("properties").GetProperty("endpointId").GetString() == "DELETE /api/orders/{id}");

        results.Should().Contain(r =>
            r.GetProperty("ruleId").GetString() == MSecurityRuleIds.MSEC002 &&
            r.GetProperty("properties").GetProperty("endpointId").GetString() == "POST /api/orders");

        results.Should().NotContain(r =>
            r.GetProperty("properties").GetProperty("endpointId").GetString() == "GET /api/orders/ping");
    }

    [Fact]
    public async Task SecurityAudit_ProliferateWithBrainOverride_ShouldConvertSecurityGraphToRuleSets_AndSaveScenarios()
    {
        using TempAuditWorkspace workspace = new();
        MApiSecurityGraph graph = BuildRichProliferationSecurityGraph();
        string graphPath = workspace.WriteJson("proliferate-graph.json", graph);
        string sarifPath = workspace.ResolvePath("proliferate-audit.sarif.json");
        string expectedScenariosPath = workspace.ResolvePath("proliferate-audit.scenarios.json");

        CommandContext context = new()
        {
            WorkingDirectory = workspace.RootPath,
            Config = new RuleGenConfig(),
            RawOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["graph-file"] = graphPath,
                ["output"] = sarifPath,
                ["proliferate"] = "true",
                ["max-scenarios"] = "4",
                ["fail-on-findings"] = "false"
            }
        };

        SpyProliferationBrain spyBrain = new();
        int exitCode = await SecurityAuditCommand.RunAsync(context, spyBrain, CancellationToken.None);

        exitCode.Should().Be(0);
        spyBrain.Calls.Should().HaveCount(2);

        SpyProliferationCall postOrderCall = spyBrain.Calls.Single(c => c.SeedRuleCode == "POST_api_v1_orders");
        postOrderCall.Context.RuleSetKind.Should().Be(RuleSetKind.DecisionTable);
        postOrderCall.Context.FocusAreas.Should().Contain("bfla-privilege-escalation");
        postOrderCall.Context.FocusAreas.Should().Contain("cross-tenant-bola");
        postOrderCall.Context.FocusAreas.Should().Contain("intra-tenant-owner-bola");
        postOrderCall.Context.FocusAreas.Should().Contain("rule-flow-and-sink-taint");

        JsonElement ruleSetRoot = JsonSerializer.Deserialize<JsonElement>(postOrderCall.RuleSetJson);
        string[] fieldNames =
        [
            .. ruleSetRoot.GetProperty("inputColumns")
                .EnumerateArray()
                .Select(c => c.GetProperty("name").GetString() ?? string.Empty)
        ];

        fieldNames.Should().Contain(["orderId", "Amount", "CustomerEmail", "__auth_persona", "__permission_grant", "__tenant_id", "__owner_user_id", "__rule_threshold_probe"]);
        ruleSetRoot.GetProperty("securityContract").GetProperty("endpointId").GetString()
            .Should().Be("POST /api/v1/orders");

        File.Exists(expectedScenariosPath).Should().BeTrue();
        JsonElement exported = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(expectedScenariosPath));
        exported.GetProperty("endpointsProliferated").GetInt32().Should().Be(2);
        exported.GetProperty("totalScenarios").GetInt32().Should().Be(4);
        exported.GetProperty("aiModelsUsed")[0].GetString().Should().Be("spy-security-brain");
        exported.GetProperty("scenarios").GetArrayLength().Should().Be(4);
    }

    [Fact]
    public async Task SecurityAudit_CliProliferateWithSyntheticProvider_ShouldGenerateScenariosEndToEnd()
    {
        using TempAuditWorkspace workspace = new();
        MApiSecurityGraph graph = BuildRichProliferationSecurityGraph();
        string graphPath = workspace.WriteJson("cli-proliferate-graph.json", graph);
        string sarifPath = workspace.ResolvePath("cli-audit.sarif.json");
        string expectedScenariosPath = workspace.ResolvePath("cli-audit.scenarios.json");

        CliRunResult result = await CliProcess.RunAsync(
            "security-audit",
            "--graph-file", graphPath,
            "--output", sarifPath,
            "--proliferate",
            "--max-scenarios", "5",
            "--brain-provider", "synthetic");

        result.ExitCode.Should().Be(0, because: $"compliant graph with synthetic proliferation should succeed. Output:\n{result.Combined}");
        File.Exists(sarifPath).Should().BeTrue();
        File.Exists(expectedScenariosPath).Should().BeTrue();

        JsonElement exported = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(expectedScenariosPath));
        int totalScenarios = exported.GetProperty("totalScenarios").GetInt32();
        totalScenarios.Should().BeGreaterThan(0);
        totalScenarios.Should().BeLessOrEqualTo(5);
    }

    private static MApiSecurityGraph BuildVulnerableSecurityGraph()
    {
        return new MApiSecurityGraph
        {
            ApplicationName = "VulnerableSampleApp",
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = "Production",
                SwaggerExposedPublicly = false,
                DeepTraceHeaderAllowedInNonDevelopment = false,
                RequireTenantClaimForAuthenticatedUser = true
            },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/orders",
                        ControllerTypeName = "Sample.Controllers.OrdersController",
                        ActionMethodName = "CreateOrder",
                        RequestBodyTypeName = "Sample.Entities.OrderEntity",
                        BindsEntityDirectly = true
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAllowAnonymous = false,
                        HasPublicEndpointAttribute = false,
                        HasAuthorizeAttribute = false,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };
    }

    private static MApiSecurityGraph BuildCompliantWithBaselinedMsec002Graph()
    {
        return new MApiSecurityGraph
        {
            ApplicationName = "BaselinedSampleApp",
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = "Production",
                SwaggerExposedPublicly = false,
                DeepTraceHeaderAllowedInNonDevelopment = false,
                RequireTenantClaimForAuthenticatedUser = true
            },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/health",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/health",
                        ControllerTypeName = "Sample.Controllers.HealthController",
                        ActionMethodName = "Check"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasPublicEndpointAttribute = true,
                        PublicEndpointReason = "Kubernetes readiness probe",
                        RequiresTenantIsolation = false
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/legacy-orders",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/legacy-orders",
                        ControllerTypeName = "Sample.Controllers.LegacyOrdersController",
                        ActionMethodName = "CreateLegacyOrder",
                        RequestBodyTypeName = "Sample.Entities.LegacyOrderEntity",
                        BindsEntityDirectly = true
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Roles = ["Admin"],
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };
    }

    private static MApiSecurityGraph BuildRichProliferationSecurityGraph()
    {
        return new MApiSecurityGraph
        {
            ApplicationName = "ProliferationSampleApp",
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = "Production",
                SwaggerExposedPublicly = false,
                DeepTraceHeaderAllowedInNonDevelopment = false,
                RequireTenantClaimForAuthenticatedUser = true
            },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/orders",
                        ControllerTypeName = "Sample.Controllers.OrdersController",
                        ActionMethodName = "CreateOrder",
                        RequestBodyTypeName = "Sample.Contracts.CreateOrderDto",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "orderId",
                                Source = "Query",
                                TypeName = "System.Int32",
                                IsOptional = false
                            }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Roles = ["OrderManager"],
                        Permissions =
                        [
                            new MPermissionRequirementDescriptor
                            {
                                PermissionName = "Orders.Write",
                                BitmaskValue = 2,
                                SourceAttribute = "PermissionAttribute"
                            }
                        ],
                        IsOwnerScoped = true,
                        OwnerPropertyName = "CreatorUserId",
                        OwnerRouteParameterName = "id",
                        RequiresTenantIsolation = true
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        ValidatorTypeName = "Sample.Validators.CreateOrderValidator",
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "Amount",
                                TypeName = "System.Decimal",
                                IsNotNull = true,
                                GreaterThan = 0m,
                                LessThanOrEqual = 10000m
                            },
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "CustomerEmail",
                                TypeName = "System.String",
                                IsNotEmpty = true,
                                MaxLength = 128,
                                IsEmail = true
                            }
                        ]
                    },
                    RuleEngineAndSinks = new MRuleFlowEndpointSummary
                    {
                        WorkflowNames = ["order-risk-check"],
                        NumericThresholds = [5000m],
                        ExternalSinks =
                        [
                            new MExternalSinkDescriptor
                            {
                                SinkKind = "Http",
                                TargetName = "FraudGateway"
                            }
                        ]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/public-catalog",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/public-catalog",
                        ControllerTypeName = "Sample.Controllers.CatalogController",
                        ActionMethodName = "ListCatalog",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "search",
                                Source = "Query",
                                TypeName = "System.String",
                                IsOptional = true
                            }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasPublicEndpointAttribute = true,
                        PublicEndpointReason = "Public storefront catalog",
                        RequiresTenantIsolation = false
                    }
                }
            ]
        };
    }

    private sealed record SpyProliferationCall(
        string SeedRuleCode,
        string RuleSetJson,
        ProliferationContext Context);

    private sealed class SpyProliferationBrain : IRuleProliferationBrain
    {
        public List<SpyProliferationCall> Calls { get; } = [];

        public Task<ProliferationPlan> AnalyzeAsync(
            string seedRuleCode,
            string ruleSetJson,
            JsonElement? executionResult,
            JsonElement? factBagSnapshot,
            ProliferationContext context,
            CancellationToken ct = default)
        {
            Calls.Add(new SpyProliferationCall(seedRuleCode, ruleSetJson, context));

            int count = Math.Min(Math.Max(1, context.RemainingBudget), 3);
            List<NeuronScenario> scenarios = [];
            for (int i = 0; i < count; i++)
            {
                using JsonDocument doc = JsonDocument.Parse($$"""{"probeIndex": {{i}}, "endpoint": "{{seedRuleCode}}"}""");
                scenarios.Add(new NeuronScenario
                {
                    Id = $"{seedRuleCode}-sec-{i + 1}",
                    SeedRuleCode = seedRuleCode,
                    ScenarioName = $"AbuseProbe_{seedRuleCode}_{i + 1}",
                    Type = ScenarioType.Technical,
                    Scope = context.Scope,
                    GenerationDepth = context.CurrentDepth,
                    ProliferationReason = "Multi-step security abuse test",
                    InputFacts = doc.RootElement.Clone(),
                    ExpectedBehavior = "HTTP 401/403/400 rejection",
                    Status = ScenarioStatus.Pending,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }

            return Task.FromResult(new ProliferationPlan
            {
                SeedRuleCode = seedRuleCode,
                Scope = context.Scope,
                AiModelUsed = "spy-security-brain",
                Scenarios = scenarios,
                GenerationDuration = TimeSpan.FromMilliseconds(5)
            });
        }
    }

    private sealed class TempAuditWorkspace : IDisposable
    {
        public string RootPath { get; }

        public TempAuditWorkspace()
        {
            RootPath = Path.Combine(Path.GetTempPath(), "muonroi-security-audit-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RootPath);
        }

        public string ResolvePath(string relativePath) => Path.Combine(RootPath, relativePath);

        public string WriteJson<T>(string relativePath, T payload)
        {
            string fullPath = ResolvePath(relativePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, JsonSerializer.Serialize(payload, GraphJsonOptions), Encoding.UTF8);
            return fullPath;
        }

        public string CompileSampleControllerAssembly(string assemblyName, string csharpSource)
        {
            SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(csharpSource);
            string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)
                ?? AppContext.BaseDirectory;

            MetadataReference[] references =
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
                MetadataReference.CreateFromFile(typeof(MPublicEndpointAttribute).Assembly.Location)
            ];

            CSharpCompilation compilation = CSharpCompilation.Create(
                assemblyName,
                [syntaxTree],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            string dllPath = ResolvePath($"{assemblyName}.dll");
            EmitResult emitResult = compilation.Emit(dllPath);
            if (!emitResult.Success)
            {
                string diagnostics = string.Join(Environment.NewLine, emitResult.Diagnostics.Select(static d => d.ToString()));
                throw new InvalidOperationException($"Failed to compile test assembly '{assemblyName}':\n{diagnostics}");
            }

            return dllPath;
        }

        public void Dispose()
        {
            if (!Directory.Exists(RootPath))
            {
                return;
            }

            try
            {
                Directory.Delete(RootPath, recursive: true);
            }
            catch (Exception ex)
            {
                // Best-effort temp folder cleanup on Windows file locks; logged at debug level.
                Debug.WriteLine($"[SecurityAuditCommandTests] TempAuditWorkspace cleanup warning for '{RootPath}': {ex.Message}");
            }
        }
    }
}
