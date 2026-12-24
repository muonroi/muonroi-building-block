using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave15ReproducerAndClassifierTests
{
    // =========================================================================
    // Y2: Actionable MSEC003 Reproducer Payloads (MaxLength & NOT NULL Drift)
    // =========================================================================

    [Fact]
    public void Y2_Msec003_MaxLengthDrift_Emits101CharOverflowName_PreservingSiblingFields_InHttpAndCurl()
    {
        const string endpointId = "POST /api/v1/catalog/plans";
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/catalog/plans"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Code", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 50 },
                    new MFieldConstraintDescriptor { FieldPath = "Name", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 200 },
                    new MFieldConstraintDescriptor { FieldPath = "IsActive", TypeName = typeof(bool).FullName! }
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
                ApplicationName = "Wave15ReproducerApp",
                Endpoints = [endpoint]
            },
            Findings = [finding]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpOutput = writer.BuildHttpFile(report, "http://localhost:5050");
        string curlOutput = writer.BuildCurlScript(report, "http://localhost:5050");

        string expectedOverflow = new('A', 101);
        httpOutput.Should().Contain($"\"name\":\"{expectedOverflow}\"");
        httpOutput.Should().Contain("\"code\":\"sample\"");
        httpOutput.Should().Contain("\"isActive\":true");

        curlOutput.Should().Contain($"\"name\":\"{expectedOverflow}\"");
        curlOutput.Should().Contain("\"code\":\"sample\"");
        curlOutput.Should().Contain("\"isActive\":true");

        string jsonBody = ExtractJsonBodyFromHttpFile(httpOutput);
        using JsonDocument parsed = JsonDocument.Parse(jsonBody);
        parsed.RootElement.GetProperty("name").GetString().Should().HaveLength(101);
        parsed.RootElement.GetProperty("code").GetString().Should().Be("sample");
        parsed.RootElement.GetProperty("isActive").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void Y2_Msec003_MaxLengthDrift_MappedDtoPropertyDiffersFromDbColumn_Emits11CharScope_InHttpAndCurl()
    {
        const string endpointId = "PUT /api/v1/catalog/plans/{id}";
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/catalog/plans/{id}"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Code", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 20 },
                    new MFieldConstraintDescriptor { FieldPath = "Scope", TypeName = typeof(string).FullName!, MaxLength = 100 }
                ]
            }
        };

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationMember = "Scope",
            Message = "DTO property 'Scope' allows 100 chars, but database column 'PlanLevelCode' enforces MaxLength(10).",
            Evidence = "DtoMaxLength=100; DbColumn=PlanLevelCode; DbMaxLength=10; DomainTruncationDetected=True",
            IsRuntimeFinding = false
        };

        MSecurityAuditReport report = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Wave15MappedColumnApp",
                Endpoints = [endpoint]
            },
            Findings = [finding]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpOutput = writer.BuildHttpFile(report, "http://localhost:5050");
        string curlOutput = writer.BuildCurlScript(report, "http://localhost:5050");

        string expectedOverflow = new('A', 11);
        httpOutput.Should().Contain($"\"scope\":\"{expectedOverflow}\"");
        httpOutput.Should().Contain("\"code\":\"sample\"");
        httpOutput.Should().NotContain("\"planLevelCode\":");

        curlOutput.Should().Contain($"\"scope\":\"{expectedOverflow}\"");
        curlOutput.Should().Contain("\"code\":\"sample\"");
        curlOutput.Should().NotContain("\"planLevelCode\":");

        string jsonBody = ExtractJsonBodyFromHttpFile(httpOutput);
        using JsonDocument parsed = JsonDocument.Parse(jsonBody);
        parsed.RootElement.GetProperty("scope").GetString().Should().HaveLength(11);
        parsed.RootElement.GetProperty("code").GetString().Should().Be("sample");
    }

    [Fact]
    public void Y2_Msec003_NotNullDrift_EmitsExplicitNullProperty_PreservingSiblingFields()
    {
        const string endpointId = "POST /api/v1/catalog/plans";
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/catalog/plans"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Code", TypeName = typeof(string).FullName!, IsNotEmpty = true },
                    new MFieldConstraintDescriptor { FieldPath = "Description", TypeName = typeof(string).FullName!, IsNotNull = false, IsNotEmpty = false }
                ]
            }
        };

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationMember = "Description",
            Message = "Validation drift on 'Description': database column 'Description' is NOT NULL, but DTO lacks [Required]/NotEmpty/NotNull validation.",
            Evidence = "DtoIsNotNull=False; DtoIsNotEmpty=False; DbColumn=Description; DbIsNullable=false",
            IsRuntimeFinding = false
        };

        MSecurityAuditReport report = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph
            {
                ApplicationName = "Wave15NullabilityApp",
                Endpoints = [endpoint]
            },
            Findings = [finding]
        };

        SecurityFindingReproducerWriter writer = new();
        string httpOutput = writer.BuildHttpFile(report, "http://localhost:5050");
        string jsonBody = ExtractJsonBodyFromHttpFile(httpOutput);

        using JsonDocument parsed = JsonDocument.Parse(jsonBody);
        parsed.RootElement.GetProperty("description").ValueKind.Should().Be(JsonValueKind.Null);
        parsed.RootElement.GetProperty("code").GetString().Should().Be("sample");
    }

    // =========================================================================
    // Y3: Generic ServiceRegistrationGap Classification & Disabled Config Flags
    // =========================================================================

    [Fact]
    public void Y3_TryDetectServiceRegistrationGap_AutofacDependencyResolutionException_ExtractsFullMissingServiceAndDisabledFlags()
    {
        const string autofacExceptionText =
            "Autofac.Core.DependencyResolutionException: An exception was thrown while activating SampleApp.Handlers.ApprovePlanCommandHandler. ---> " +
            "Autofac.Core.DependencyResolutionException: None of the constructors found with 'Autofac.Core.Activators.Reflection.DefaultConstructorFinder' " +
            "on type 'SampleApp.Handlers.ApprovePlanCommandHandler' can be invoked with the available services and parameters:\n" +
            "Cannot resolve parameter 'Acme.EventBus.MultiTenancy.IOutboxPublisher outboxPublisher' of constructor 'Void .ctor(Acme.EventBus.MultiTenancy.IOutboxPublisher, SampleApp.Data.IPlanRepository)'.";

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EventBus:Enabled"] = "false",
                ["Swagger:Enabled"] = "false",
                ["Redis:Enabled"] = "true"
            })
            .Build();

        bool detected = RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
            responseBody: null,
            exceptionText: autofacExceptionText,
            configuration: configuration,
            out string? missingService,
            out string? disabledConfigFlags);

        detected.Should().BeTrue();
        missingService.Should().Be("Acme.EventBus.MultiTenancy.IOutboxPublisher");
        disabledConfigFlags.Should().Be("EventBus:Enabled=false");
    }

    [Fact]
    public void Y3_TryDetectServiceRegistrationGap_MsDiInvalidOperationException_ExtractsFullMissingServiceAndDisabledFlags()
    {
        const string msDiUnableText =
            "System.InvalidOperationException: Unable to resolve service for type 'Acme.Caching.IRedisConnectionMultiplexer' while attempting to activate 'Acme.Services.PlanCacheService'.";

        const string msDiNoServiceText =
            "System.InvalidOperationException: No service for type 'Acme.EventBus.IInboxStore' has been registered.";

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Redis:Enabled"] = "false",
                ["EventBus:Enabled"] = "false",
                ["Telemetry:Enabled"] = "false"
            })
            .Build();

        bool detectedUnable = RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
            responseBody: null,
            exceptionText: msDiUnableText,
            configuration: configuration,
            out string? missingRedis,
            out string? redisFlags);

        detectedUnable.Should().BeTrue();
        missingRedis.Should().Be("Acme.Caching.IRedisConnectionMultiplexer");
        redisFlags.Should().Be("Redis:Enabled=false");

        bool detectedNoService = RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
            responseBody: msDiNoServiceText,
            exceptionText: null,
            configuration: configuration,
            out string? missingInbox,
            out string? eventBusFlags);

        detectedNoService.Should().BeTrue();
        missingInbox.Should().Be("Acme.EventBus.IInboxStore");
        eventBusFlags.Should().Be("EventBus:Enabled=false");
    }

    [Fact]
    public void Y3_FormatUntruncatedDiSummary_DeepNestedAutofacChain_PreservesFullMissingServiceBeforeTruncation()
    {
        string longActivationChainPrefix = new('x', 320);
        Exception innermost = new SimulatedDependencyResolutionException(
            $"None of the constructors found on type 'SampleApp.Handlers.DeepWorkflowHandler' ({longActivationChainPrefix}): " +
            "Cannot resolve parameter 'Acme.EventBus.MultiTenancy.IOutboxPublisher outboxPublisher' of constructor 'Void .ctor(Acme.EventBus.MultiTenancy.IOutboxPublisher)'.");
        Exception outer = new SimulatedDependencyResolutionException(
            "An exception was thrown while activating SampleApp.Controllers.WorkflowController -> SampleApp.Handlers.DeepWorkflowHandler.",
            innermost);

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EventBus:Enabled"] = "false"
            })
            .Build();

        string summary = RuntimeFailureClassifier.FormatUntruncatedDiSummary(outer, configuration);

        summary.Should().StartWith(
            "ServiceRegistrationGap(MissingService=Acme.EventBus.MultiTenancy.IOutboxPublisher; DisabledConfigFlags=EventBus:Enabled=false) — ");
    }

    // =========================================================================
    // Y3: EventConsumerSecuritySimulationModule Untruncated MissingService
    // =========================================================================

    [Fact]
    public async Task Y3_EventConsumerSimulation_DiRegistrationGap_PreservesUntruncatedMissingServiceInExceptionSummary()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["EventBus:Enabled"] = "false"
            }
        };

        using MuonroiSecurityWebAppFactory<MissingEventBusDiConsumerStartup> factory = new(options);
        EventConsumerSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "MissingEventBusDiConsumerTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        result.SurfaceRecords.Should().ContainSingle(r =>
            r.SurfaceKind == "EventConsumer"
            && r.ServiceName == nameof(MissingInboxDependencyConsumer));

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(MissingInboxDependencyConsumer));
        record.Status.Should().Be("InvalidProbeSetup");
        record.ExceptionSummary.Should().NotBeNullOrWhiteSpace();
        record.ExceptionSummary.Should().StartWith(
            "ServiceRegistrationGap(MissingService=Acme.EventBus.MultiTenancy.IInboxMessageStore; DisabledConfigFlags=EventBus:Enabled=false) — ");
        record.Notes.Should().Contain("Idempotency=NotEvaluated(InvalidProbeSetup)");
    }

    // =========================================================================
    // Helpers & Test Fixtures
    // =========================================================================

    private static string ExtractJsonBodyFromHttpFile(string httpFile)
    {
        string[] lines = httpFile.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string? jsonLine = lines.FirstOrDefault(static line => line.TrimStart().StartsWith('{'));
        jsonLine.Should().NotBeNull("expected generated .http file to include a JSON request body");
        return jsonLine!.Trim();
    }

    private sealed class SimulatedDependencyResolutionException(string message, Exception? innerException = null)
        : Exception(message, innerException);

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class SamplePlanApprovedEvent
    {
        public Guid EventId { get; set; }

        public string TenantId { get; set; } = string.Empty;
    }

    public sealed class MissingInboxStoreMarker;

    [Fact]
    public void Y3_BareDependencyResolutionException_WrappingRuntimeInvalidOperation_IsNotMisclassifiedAsRegistrationGap()
    {
        SimulatedDependencyResolutionException ex = new(
            "An exception was thrown while activating SampleHandler.",
            new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'."));

        bool detected = RuntimeFailureClassifier.TryDetectServiceRegistrationGap(
            responseBody: null,
            exceptionText: RuntimeFailureClassifier.CollectExceptionChainText(ex),
            configuration: null,
            out string? missingService,
            out string? disabledFlags);

        detected.Should().BeFalse();
        missingService.Should().BeNull();
        disabledFlags.Should().BeNull();
    }

    [Fact]
    public async Task X3_EventConsumerBootstrap_PreservesAsyncLocalTenantContext_IntoConsumerHandlerExecution()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableDeepRuntimeSimulation = true,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = "11111111-1111-4111-8111-111111111111",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = "TENANT-ALPHA"
            }
        };

        using MuonroiSecurityWebAppFactory<AsyncLocalTenantConsumerStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave15AsyncLocalConsumerApp" },
            Client = client,
            TenantAId = "TENANT-ALPHA",
            TenantBId = "TENANT-BETA"
        };

        EventConsumerSecuritySimulationModule module = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(scenarioContext);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(AsyncLocalTenantAwareConsumer)).Subject;

        record.Status.Should().Be("ReachedHandler");
        AsyncLocalTenantAwareConsumer.ObservedTenantIdentifiers.Should().Contain("TENANT-ALPHA");
    }

    public sealed class AsyncLocalTenantInfo
    {
        public string? Id { get; set; }
        public string? Identifier { get; set; }
    }

    public sealed class AsyncLocalMultiTenantContext
    {
        public AsyncLocalTenantInfo? TenantInfo { get; set; }
    }

    public sealed class AsyncLocalMultiTenantContextAccessor
    {
        private static readonly AsyncLocal<AsyncLocalMultiTenantContext?> Current = new();

        public AsyncLocalMultiTenantContext? MultiTenantContext
        {
            get => Current.Value;
            set => Current.Value = value;
        }
    }

    public sealed class AsyncLocalTenantStore
    {
        private readonly List<AsyncLocalTenantInfo> _tenants =
        [
            new AsyncLocalTenantInfo { Id = "11111111-1111-4111-8111-111111111111", Identifier = "TENANT-ALPHA" },
            new AsyncLocalTenantInfo { Id = "22222222-2222-4222-8222-222222222222", Identifier = "TENANT-BETA" }
        ];

        public async Task<AsyncLocalTenantInfo?> TryGetByIdentifierAsync(string identifier)
        {
            await Task.Yield();
            return _tenants.FirstOrDefault(t => string.Equals(t.Identifier, identifier, StringComparison.OrdinalIgnoreCase));
        }
    }

    public sealed class AsyncLocalTenantAwareConsumer(AsyncLocalMultiTenantContextAccessor accessor)
        : INotificationHandler<SamplePlanApprovedEvent>
    {
        public static System.Collections.Concurrent.ConcurrentBag<string> ObservedTenantIdentifiers { get; } = [];

        public Task Handle(SamplePlanApprovedEvent notification, CancellationToken cancellationToken)
        {
            string? identifier = accessor.MultiTenantContext?.TenantInfo?.Identifier;
            if (string.IsNullOrWhiteSpace(identifier))
            {
                throw new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'.");
            }

            ObservedTenantIdentifiers.Add(identifier);
            return Task.CompletedTask;
        }
    }

    public sealed class AsyncLocalTenantConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<AsyncLocalTenantStore>();
            services.AddSingleton<AsyncLocalMultiTenantContextAccessor>();
            services.AddScoped<INotificationHandler<SamplePlanApprovedEvent>, AsyncLocalTenantAwareConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class MissingInboxDependencyConsumer(MissingInboxStoreMarker inboxMarker)
        : INotificationHandler<SamplePlanApprovedEvent>
    {
        private readonly MissingInboxStoreMarker _inboxMarker = inboxMarker;

        public Task Handle(SamplePlanApprovedEvent notification, CancellationToken cancellationToken)
        {
            _ = _inboxMarker;
            return Task.CompletedTask;
        }
    }

    public sealed class MissingEventBusDiConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddScoped<MissingInboxStoreMarker>(_ =>
            {
                string longPrefix = new('p', 300);
                throw new SimulatedDependencyResolutionException(
                    "An exception was thrown while activating MissingInboxDependencyConsumer.",
                    new SimulatedDependencyResolutionException(
                        $"None of the constructors found on type 'MissingInboxDependencyConsumer' ({longPrefix}): " +
                        "Cannot resolve parameter 'Acme.EventBus.MultiTenancy.IInboxMessageStore inboxMessageStore' of constructor 'Void .ctor(Acme.EventBus.MultiTenancy.IInboxMessageStore)'."));
            });
            services.AddScoped<INotificationHandler<SamplePlanApprovedEvent>, MissingInboxDependencyConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }
}
