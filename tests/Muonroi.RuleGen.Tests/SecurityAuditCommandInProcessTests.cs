using System.Net;
using System.Net.Sockets;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.RuleGen.Tests;

[Collection(BuildSerialCollection.Name)]
public sealed class SecurityAuditCommandInProcessTests
{
    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muonroi-rulegen-secaudit-inproc", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SecurityAuditCommandInProcessTests] Cleanup warning for '{dir}': {ex.Message}");
        }
    }

    private static CommandContext CreateContext(string workingDirectory, Dictionary<string, string> rawOptions)
    {
        return new CommandContext
        {
            WorkingDirectory = workingDirectory,
            Config = new RuleGenConfig(),
            RawOptions = new Dictionary<string, string>(rawOptions, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static int GetUnusedLoopbackPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string CompileSimpleApiDll(string dir, string assemblyName)
    {
        const string source = """
            using System;
            using Muonroi.Core.Abstractions.SecurityTesting;

            namespace MiniApi;

            [AttributeUsage(AttributeTargets.Class)]
            public sealed class ApiControllerAttribute : Attribute { }

            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
            public sealed class RouteAttribute(string template) : Attribute { public string Template { get; } = template; }

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class HttpGetAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class HttpDeleteAttribute(string? template = null) : Attribute { public string? Template { get; } = template; }

            [ApiController]
            [Route("api/items")]
            public sealed class ItemsController
            {
                [HttpGet("health")]
                [MPublicEndpoint("health probe")]
                public string Health() => "ok";

                [HttpDelete("{id}")]
                public void Delete(string id) { }
            }
            """;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? AppContext.BaseDirectory;
        MetadataReference[] refs =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(typeof(MPublicEndpointAttribute).Assembly.Location)
        ];

        CSharpCompilation comp = CSharpCompilation.Create(
            assemblyName,
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        string dllPath = Path.Combine(dir, $"{assemblyName}.dll");
        EmitResult emit = comp.Emit(dllPath);
        emit.Success.Should().BeTrue();
        return dllPath;
    }

    private static MApiSecurityGraph BuildSampleGraph(bool includeVulnerability)
    {
        List<MApiSecurityEndpointNode> endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/v1/orders",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/v1/orders",
                    ControllerTypeName = "Sample.OrdersController",
                    ActionMethodName = "CreateOrder",
                    BindsEntityDirectly = includeVulnerability,
                    Parameters =
                    [
                        new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.Int64", IsOptional = false },
                        new MApiParameterDescriptor { Name = "id", Source = "Query", TypeName = "System.Int64", IsOptional = true },
                        new MApiParameterDescriptor { Name = "flag", Source = "Query", TypeName = "bool", IsOptional = true },
                        new MApiParameterDescriptor { Name = "ratio", Source = "Query", TypeName = "System.Double", IsOptional = true },
                        new MApiParameterDescriptor { Name = "tag", Source = "Query", TypeName = "", IsOptional = true }
                    ]
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = !includeVulnerability,
                    Roles = includeVulnerability ? [] : ["Admin"],
                    RequiresTenantIsolation = true,
                    IsOwnerScoped = true
                },
                Mediator = new MMediatorAuthMetadata
                {
                    RequestTypeName = "CreateOrderCommand",
                    HasMAuthorize = true,
                    Permissions = ["Orders.Write"],
                    ImplementsTenantRequest = true
                },
                ValidationAndStorage = new MValidationAndStorageMetadata
                {
                    FieldConstraints =
                    [
                        new MFieldConstraintDescriptor
                        {
                            FieldPath = "id",
                            TypeName = "System.Int32",
                            IsNotNull = true
                        },
                        new MFieldConstraintDescriptor
                        {
                            FieldPath = "SecretCode",
                            TypeName = "System.String",
                            IsNotNull = true,
                            MinLength = 4,
                            MaxLength = 20,
                            GreaterThan = 1m,
                            GreaterThanOrEqual = 2m,
                            LessThan = 100m,
                            LessThanOrEqual = 99m,
                            RegexPattern = "^[A-Z]+$",
                            IsEmail = true,
                            IsSensitive = true
                        }
                    ]
                },
                RuleEngineAndSinks = new MRuleFlowEndpointSummary
                {
                    WorkflowNames = ["wf-orders"],
                    NumericThresholds = [100m, 500m]
                }
            },
            new MApiSecurityEndpointNode
            {
                EndpointId = "GET /",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "",
                    RouteTemplate = "/",
                    ControllerTypeName = "Sample.RootController",
                    ActionMethodName = "Root"
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasPublicEndpointAttribute = true,
                    PublicEndpointReason = "Root ping",
                    RequiresTenantIsolation = false
                }
            }
        ];

        return new MApiSecurityGraph
        {
            ApplicationName = "InProcTestApp",
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = "Production",
                SwaggerExposedPublicly = false,
                DeepTraceHeaderAllowedInNonDevelopment = false,
                RequireTenantClaimForAuthenticatedUser = true
            },
            Endpoints = endpoints
        };
    }

    [Fact]
    public async Task RunAsync_ErrorPaths_MissingArgsInvalidFormatCorruptGraphAndMissingBaseline_ShouldReturn1()
    {
        string tempDir = CreateTempDir();
        try
        {
            // 1. Neither graph-file nor assembly
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, []))).Should().Be(1);

            // 2. Unsupported format
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = "g.json",
                ["format"] = "xml"
            }))).Should().Be(1);

            // 3. Missing graph file
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = Path.Combine(tempDir, "missing.json")
            }))).Should().Be(1);

            // 4. Graph file deserializes to null
            string nullGraph = Path.Combine(tempDir, "null.json");
            await File.WriteAllTextAsync(nullGraph, "null");
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = nullGraph
            }))).Should().Be(1);

            // 5. Malformed JSON graph file
            string badGraph = Path.Combine(tempDir, "bad.json");
            await File.WriteAllTextAsync(badGraph, "{ not valid json");
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = badGraph
            }))).Should().Be(1);

            // 6. Missing assembly file
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["assembly"] = Path.Combine(tempDir, "missing.dll")
            }))).Should().Be(1);

            // 7. Corrupt assembly file
            string badDll = Path.Combine(tempDir, "corrupt.dll");
            await File.WriteAllTextAsync(badDll, "not a valid PE image");
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["assembly"] = badDll
            }))).Should().Be(1);

            // 8. Missing baseline file
            string validGraphPath = Path.Combine(tempDir, "valid-graph.json");
            await File.WriteAllTextAsync(validGraphPath, JsonSerializer.Serialize(BuildSampleGraph(includeVulnerability: false), WriteJsonOptions));
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = validGraphPath,
                ["baseline-file"] = Path.Combine(tempDir, "missing-baseline.json")
            }))).Should().Be(1);

            // 9. Invalid baseline trying to suppress MSEC001
            string vulnGraphPath = Path.Combine(tempDir, "vuln-graph.json");
            await File.WriteAllTextAsync(vulnGraphPath, JsonSerializer.Serialize(BuildSampleGraph(includeVulnerability: true), WriteJsonOptions));
            string badBaselinePath = Path.Combine(tempDir, "bad-baseline.json");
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
                        Justification = "not allowed"
                    }
                ]
            };
            await File.WriteAllTextAsync(badBaselinePath, JsonSerializer.Serialize(invalidBaseline, WriteJsonOptions));
            (await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = vulnGraphPath,
                ["baseline-file"] = badBaselinePath,
                ["output"] = Path.Combine(tempDir, "out.sarif.json")
            }))).Should().Be(1);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RunAsync_InProcess_AssemblyJsonSarifBaselineAndProliferationPaths()
    {
        string tempDir = CreateTempDir();
        string? prevEndpoint = Environment.GetEnvironmentVariable("MUONROI_Proliferation__OllamaEndpoint");
        string? prevFallback = Environment.GetEnvironmentVariable("MUONROI_Proliferation__FallbackModel");
        string? prevTimeout = Environment.GetEnvironmentVariable("MUONROI_Proliferation__AiTimeoutSeconds");
        try
        {
            int closedPort = GetUnusedLoopbackPort();
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__OllamaEndpoint", $"http://127.0.0.1:{closedPort}");
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__FallbackModel", "");
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__AiTimeoutSeconds", "1");

            // 1. Compiled assembly mode (SARIF, fail-on-findings=true -> exit 2)
            string dll = CompileSimpleApiDll(tempDir, "InProcMiniApi");
            string asmSarif = Path.Combine(tempDir, "sub", "asm.sarif.json");
            int rcAsm = await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["assembly"] = dll,
                ["output"] = asmSarif
            }));
            rcAsm.Should().Be(2);
            File.Exists(asmSarif).Should().BeTrue();

            // 2. JSON format + synthetic proliferation + explicit --scenarios-output + fail-on-findings=false
            string vulnGraphPath = Path.Combine(tempDir, "vuln.json");
            await File.WriteAllTextAsync(vulnGraphPath, JsonSerializer.Serialize(BuildSampleGraph(includeVulnerability: true), WriteJsonOptions));
            string jsonOut = Path.Combine(tempDir, "report.json");
            string explicitScenarios = Path.Combine(tempDir, "custom", "my-scenarios.json");

            int rcJsonSynth = await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = vulnGraphPath,
                ["output"] = jsonOut,
                ["format"] = "json",
                ["fail-on-findings"] = "false",
                ["proliferate"] = "true",
                ["max-scenarios"] = "4",
                ["brain-provider"] = "synthetic",
                ["scenarios-output"] = explicitScenarios
            }));
            rcJsonSynth.Should().Be(0);
            File.Exists(jsonOut).Should().BeTrue();
            File.Exists(explicitScenarios).Should().BeTrue();

            // 3. Valid baseline suppressing MSEC002 + DI-backed proliferation (ollama -> instant fallback to synthetic) + non-.sarif.json scenario path derivation
            MApiSecurityGraph graphForBaseline = BuildSampleGraph(includeVulnerability: false);
            graphForBaseline.Endpoints[0].Transport.BindsEntityDirectly = true;
            string baselinedGraphPath = Path.Combine(tempDir, "baselined.json");
            await File.WriteAllTextAsync(baselinedGraphPath, JsonSerializer.Serialize(graphForBaseline, WriteJsonOptions));

            SecurityBaselineDocument validBaseline = new()
            {
                Version = "1.0",
                Entries =
                [
                    new SecurityBaselineEntry
                    {
                        RuleId = MSecurityRuleIds.MSEC002,
                        EndpointId = "POST /api/v1/orders",
                        LocationMember = "CreateOrder",
                        Justification = "Tracked for v2 refactor"
                    }
                ]
            };
            string baselinePath = Path.Combine(tempDir, "valid-baseline.json");
            await File.WriteAllTextAsync(baselinePath, JsonSerializer.Serialize(validBaseline, WriteJsonOptions));

            string reportPath = Path.Combine(tempDir, "baselined-report.json");
            int rcDiProlif = await SecurityAuditCommand.RunAsync(CreateContext(tempDir, new Dictionary<string, string>
            {
                ["graph-file"] = baselinedGraphPath,
                ["baseline-file"] = baselinePath,
                ["output"] = reportPath,
                ["format"] = "json",
                ["proliferate"] = "true",
                ["max-scenarios"] = "3",
                ["brain-provider"] = "ollama"
            }));
            rcDiProlif.Should().Be(0);
            File.Exists(Path.Combine(tempDir, "baselined-report.scenarios.json")).Should().BeTrue();

            // 4. Verify BuildEndpointSecurityRuleSetJson with empty method/route -> ENDPOINT_ROOT
            string rootRuleSet = SecurityAuditCommand.BuildEndpointSecurityRuleSetJson(graphForBaseline.Endpoints[1], []);
            rootRuleSet.Should().Contain("ENDPOINT_ROOT");

            // 5. Verify ResolveScenariosOutputPath branches
            SecurityAuditCommand.ResolveScenariosOutputPath(Path.Combine(tempDir, "a.sarif.json"), null, tempDir)
                .Should().EndWith("a.scenarios.json");
            SecurityAuditCommand.ResolveScenariosOutputPath(Path.Combine(tempDir, "a.json"), null, tempDir)
                .Should().EndWith("a.scenarios.json");
            SecurityAuditCommand.ResolveScenariosOutputPath(Path.Combine(tempDir, "a.json"), "explicit.json", tempDir)
                .Should().Be(Path.Combine(tempDir, "explicit.json"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__OllamaEndpoint", prevEndpoint);
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__FallbackModel", prevFallback);
            Environment.SetEnvironmentVariable("MUONROI_Proliferation__AiTimeoutSeconds", prevTimeout);
            SafeDeleteDir(tempDir);
        }
    }
}
