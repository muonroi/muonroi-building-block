using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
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
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave17ConsumerAndOrchestratorTests
{
    // =========================================================================
    // A5 + P0: BootstrappedPoisonPill catches MSEC105 SQL taint in multi-tenant
    //          app, AmbientFreePoisonPill records DiFailedWithoutTenant honestly,
    //          and ExceptionSummary is not polluted when ValidEvent succeeds.
    // =========================================================================

    [Fact]
    public async Task A5_BootstrappedPoisonPill_CatchesSqlTaint_AndRecordsHonestPhaseOutcomes()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = "11111111-1111-4111-8111-111111111111",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = "TENANT-W17-A",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Id"] = "22222222-2222-4222-8222-222222222222",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Identifier"] = "TENANT-W17-B"
            }
        };

        using MuonroiSecurityWebAppFactory<Wave17TaintedMultiTenantStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave17TaintConsumerApp" },
            Client = client,
            TenantAId = "TENANT-W17-A",
            TenantBId = "TENANT-W17-B"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        // MSEC105 Critical SQL taint must be caught inside BootstrappedPoisonPill (where ambient-free DI failed)
        result.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC105
            && f.Severity == MSecuritySeverity.Critical
            && f.Evidence != null
            && f.Evidence.Contains("BootstrappedPoisonPillSqlTaint", StringComparison.Ordinal));

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave17MultiTenantTaintedConsumer)).Subject;

        record.Status.Should().Be("ReachedHandler");
        record.Notes.Should().Contain("AmbientFreePoisonPill=NotEvaluated(DiFailedWithoutTenant)");

        // ValidEvent succeeded cleanly — fail-closed AmbientFreePoisonPill DI failure must NOT pollute ExceptionSummary
        record.ExceptionSummary.Should().BeNull();

        record.PhaseOutcomes.Should().NotBeNull();
        IReadOnlyList<SecurityAsyncPhaseOutcome> phases = record.PhaseOutcomes!;
        phases.Should().ContainSingle(p => p.Phase == "AmbientFreePoisonPill" && p.Outcome == "DiFailedWithoutTenant");
        phases.Should().ContainSingle(p => p.Phase == "BootstrappedPoisonPill" && p.Outcome == "Completed");
        phases.Should().ContainSingle(p => p.Phase == "ValidEvent" && p.Outcome == "Completed" && p.SqlWrites >= 1);
        phases.Should().ContainSingle(p => p.Phase == "DuplicateRedelivery" && p.Outcome == "IdempotencyVerified");
        phases.Should().ContainSingle(p => p.Phase == "CrossTenantProbe" && p.Outcome == "Rejected");
    }

    // =========================================================================
    // A6: Seeded Entity ID Injection & CompletedNoBusinessEffect Phase Outcome
    // =========================================================================

    [Fact]
    public async Task A6_EventConsumer_InjectsSeededEntityGuids_AndMarksZeroWriteAsCompletedNoBusinessEffect()
    {
        Guid seededShipmentId = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee");
        Guid seededCustomerId = Guid.Parse("12345678-1234-4123-8123-1234567890ab");

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEventConsumerSimulation = true
        };

        using MuonroiSecurityWebAppFactory<Wave17SeededIdReadOnlyStartup> factory = new(options);
        ISecurityTestHostContext hostContext = factory;
        hostContext.Properties["Muonroi.SecurityTesting.SeededEntityIds"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["shipments"] = seededShipmentId.ToString("D"),
            ["/api/v1/customers/{id}"] = seededCustomerId.ToString("D")
        };

        Wave17ObservedSeededPayloadStore store = factory.Services.GetRequiredService<Wave17ObservedSeededPayloadStore>();
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = hostContext,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave17SeededIdApp" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave17ReadOnlySeededConsumer)).Subject;

        // Top-level Status remains ReachedHandler for backward compatibility, while ValidEvent phase + Notes mark no business effect
        record.Status.Should().Be("ReachedHandler");
        record.ObservedSqlWrites.Should().Be(0);
        record.Notes.Should().Contain("BusinessEffect=NoSqlWrites");
        record.PhaseOutcomes.Should().ContainSingle(p =>
            p.Phase == "ValidEvent"
            && p.Outcome == "CompletedNoBusinessEffect"
            && p.SqlWrites == 0);

        store.ObservedValidEvents.Should().Contain(e =>
            e.ShipmentId == seededShipmentId
            && e.CustomerId == seededCustomerId.ToString("D")
            && e.EventId != seededShipmentId
            && e.EventId != Guid.Empty);
    }

    // =========================================================================
    // P0: Distinct Consumer Coverage Counters
    // =========================================================================

    [Fact]
    public void P0_BuildCoverageAxisReport_ComputesAllSevenDistinctEventConsumerCounters()
    {
        List<SecurityAsyncSurfaceRecord> asyncSurfaces =
        [
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "CompletedWithWritesConsumer",
                Status = "ReachedHandler",
                ObservedSqlWrites = 2,
                PhaseOutcomes = [new SecurityAsyncPhaseOutcome("ValidEvent", "Completed", SqlReads: 1, SqlWrites: 2)]
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "CompletedNoEffectConsumer",
                Status = "ReachedHandler",
                ObservedSqlWrites = 0,
                PhaseOutcomes = [new SecurityAsyncPhaseOutcome("ValidEvent", "CompletedNoBusinessEffect", SqlReads: 1, SqlWrites: 0)]
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "FailedBeforeLogicConsumer",
                Status = "HandlerFailedBeforeBusinessLogic",
                ObservedSqlWrites = 0,
                PhaseOutcomes = [new SecurityAsyncPhaseOutcome("ValidEvent", "FailedBeforeBusinessLogic", SqlReads: 0, SqlWrites: 0)]
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "InvalidSetupConsumer",
                Status = "InvalidProbeSetup",
                ObservedSqlWrites = 0,
                PhaseOutcomes = [new SecurityAsyncPhaseOutcome("ValidEvent", "InvalidProbeSetup", SqlReads: 0, SqlWrites: 0)]
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "CrashedConsumer",
                Status = "Crashed",
                ObservedSqlWrites = 0,
                PhaseOutcomes = [new SecurityAsyncPhaseOutcome("ValidEvent", "Crashed", SqlReads: 0, SqlWrites: 0)]
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "NotEvaluatedConsumer",
                Status = "NotEvaluated",
                ObservedSqlWrites = 0
            }
        ];

        MSecurityCoverageAxisReport coverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 4,
            boundaryMutationsExecuted: 0,
            unhandledServerErrors: 0,
            personaProbesExecuted: 0,
            iastProbesExecuted: 0,
            businessLogicProbesExecuted: 0,
            simulationFlowChainsExecuted: 0,
            asyncSurfaceRecords: asyncSurfaces,
            authSchemeName: "Default",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: []);

        coverage.EventConsumersDiscovered.Should().Be(6);
        coverage.EventConsumersReachedHandler.Should().Be(4); // CompletedWithWrites + CompletedNoEffect + FailedBeforeLogic + Crashed
        coverage.EventConsumersCompleted.Should().Be(2); // CompletedWithWrites + CompletedNoEffect
        coverage.EventConsumersCompletedWithWrites.Should().Be(1); // CompletedWithWrites only
        coverage.EventConsumersFailedBeforeBusinessLogic.Should().Be(1);
        coverage.EventConsumersInvalidSetup.Should().Be(1);
        coverage.EventConsumersCrashed.Should().Be(1);
    }

    // =========================================================================
    // A4: EventConsumerSimulation Runs BEFORE Enterprise Plugin (Deduplicated)
    // =========================================================================

    [Fact]
    public async Task A4_Orchestrator_RunsEventConsumerSimulationBeforeEnterprisePlugin_AndDeduplicates()
    {
        Wave17SeedingConsumer.ResetCounter();
        OrderCheckingEnterprisePlugin plugin = new();

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            Profile = SecurityAuditProfile.SingleTenant,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = false,
            EnableBackgroundJobSimulation = false,
            EnableEventConsumerSimulation = true,
            EnableEnterprisePluginIfRegistered = true
        };

        using MuonroiSecurityWebAppFactory<Wave17OrderingStartup> factory = new(
            options,
            services =>
            {
                services.AddSingleton<ISecuritySuiteEnterprisePlugin>(plugin);
            });

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        plugin.ExecuteCalled.Should().BeTrue();
        plugin.ObservedNotificationCountDuringEnterpriseRun.Should().BeGreaterThanOrEqualTo(
            1,
            "EventConsumerSecuritySimulationModule must seed SQL rows BEFORE Enterprise BOLA executes");

        // Consumer surface must appear exactly once (not duplicated during Phase 8 deep simulation)
        report.AsyncSurfaceExecution.Should().ContainSingle(r =>
            r.SurfaceKind == "EventConsumer"
            && r.ServiceName == nameof(Wave17SeedingConsumer));
        report.Coverage.EventConsumersDiscovered.Should().Be(1);
        report.Coverage.EventConsumersCompletedWithWrites.Should().Be(1);

        // Deduplicated: consumer only ran during pre-Enterprise phase (not twice across Phase 5 + Phase 8)
        Wave17SeedingConsumer.ValidEventInsertCount.Should().Be(1);
    }

    // =========================================================================
    // A8 + StartupReadinessStatus: AuditOutputDirectory & Preflight Readiness
    // =========================================================================

    [Fact]
    public async Task A8_Orchestrator_PropagatesAuditOutputDirectoryAndStartupReadinessStatus()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wave17-a8-{Guid.NewGuid():N}");
        string reproducerDir = Path.Combine(tempRoot, "reproducers");
        CapturingAuditDirEnterprisePlugin plugin = new();

        try
        {
            MuonroiSecurityTestOptions options = new()
            {
                Profile = SecurityAuditProfile.SingleTenant,
                EnableBoundaryValidationRunner = false,
                EnableBuiltInBusinessLogicPacks = false,
                EnableBuiltInSinkProbes = false,
                EnableDeepRuntimeSimulation = false,
                EnableEventConsumerSimulation = false,
                EnableEnterprisePluginIfRegistered = true,
                ReproducerOutputDirectory = reproducerDir
            };

            using MuonroiSecurityWebAppFactory<Wave17PingStartup> factory = new(
                options,
                services =>
                {
                    services.AddSingleton<ISecuritySuiteEnterprisePlugin>(plugin);
                });

            // Trigger host startup preflight before overriding StartupReadinessStatus on hostContext.Properties
            using HttpClient _ = factory.CreateClient();
            ISecurityTestHostContext hostContext = factory;
            hostContext.Properties["Muonroi.SecurityTesting.StartupReadinessStatus"] =
                "Healthy (HTTP 200; Checks=db:Healthy,eventbus-outbox:Healthy)";

            SecurityAuditOrchestrator orchestrator = new();
            MSecurityAuditReport report = await orchestrator.RunAuditAsync(hostContext, options);

            string expectedAuditDir = Path.GetFullPath(tempRoot);
            plugin.ObservedAuditOutputDirectory.Should().Be(expectedAuditDir);
            hostContext.Properties["Muonroi.SecurityTesting.AuditOutputDirectory"].Should().Be(expectedAuditDir);
            report.StartupReadinessStatus.Should().Be("Healthy (HTTP 200; Checks=db:Healthy,eventbus-outbox:Healthy)");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    // =========================================================================
    // Y2: MSEC003 POST Reproducer Non-Static ID & Follow-Up GET Comment
    // =========================================================================

    [Fact]
    public void Y2_Msec003_PostTruncationReproducer_OmitsOptionalId_RandomizesRequiredId_AndEmitsFollowUpGetHint()
    {
        const string optionalEndpointId = "POST /api/v1/records";
        const string requiredEndpointId = "POST /api/v1/records-explicit";

        MApiSecurityEndpointNode optionalIdEndpoint = new()
        {
            EndpointId = optionalEndpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/records"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Id", TypeName = typeof(Guid).FullName!, IsNotNull = false, IsNotEmpty = false },
                    new MFieldConstraintDescriptor { FieldPath = "Title", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 200 }
                ]
            }
        };

        MApiSecurityEndpointNode requiredIdEndpoint = new()
        {
            EndpointId = requiredEndpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/records-explicit"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Id", TypeName = typeof(Guid).FullName!, IsNotEmpty = true },
                    new MFieldConstraintDescriptor { FieldPath = "Title", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 200 }
                ]
            }
        };

        MSecurityFinding optionalFinding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = optionalEndpointId,
            LocationMember = "Title",
            Message = "Silent data truncation risk on 'Title': DTO MaxLength is 200, but database column 'Title' enforces MaxLength(50).",
            Evidence = "DtoMaxLength=200; DbColumn=Title; DbMaxLength=50; DomainTruncationDetected=True"
        };

        MSecurityFinding requiredFinding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = requiredEndpointId,
            LocationMember = "Title",
            Message = "Silent data truncation risk on 'Title': DTO MaxLength is 200, but database column 'Title' enforces MaxLength(50).",
            Evidence = "DtoMaxLength=200; DbColumn=Title; DbMaxLength=50"
        };

        SecurityFindingReproducerWriter writer = new();

        // 1. Optional 'id' on POST must be omitted and follow-up GET comment emitted
        MSecurityAuditReport optionalReport = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave17Y2OptionalApp", Endpoints = [optionalIdEndpoint] },
            Findings = [optionalFinding]
        };

        string optionalHttp = writer.BuildHttpFile(optionalReport, "http://localhost:5050");
        string optionalCurl = writer.BuildCurlScript(optionalReport, "http://localhost:5050");

        optionalHttp.Should().NotContain("00000000-0000-0000-0000-000000000001");
        optionalHttp.Should().Contain("# Follow-up verification: GET http://localhost:5050/api/v1/records/<created-id>");
        optionalHttp.Should().Contain("50 chars");
        optionalCurl.Should().Contain("# Follow-up verification: curl -i -X GET 'http://localhost:5050/api/v1/records/<created-id>'");

        string optionalJson = ExtractJsonBodyFromHttpFile(optionalHttp);
        using (JsonDocument doc = JsonDocument.Parse(optionalJson))
        {
            doc.RootElement.TryGetProperty("id", out _).Should().BeFalse("optional client-supplied 'id' should be omitted on POST");
            doc.RootElement.GetProperty("title").GetString().Should().Be(new string('A', 51));
        }

        // 2. Required 'id' on POST must emit a fresh non-static UUID (never 00000000-0000-0000-0000-000000000001)
        MSecurityAuditReport requiredReport = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave17Y2RequiredApp", Endpoints = [requiredIdEndpoint] },
            Findings = [requiredFinding]
        };

        string requiredHttp = writer.BuildHttpFile(requiredReport, "http://localhost:5050");
        requiredHttp.Should().NotContain("00000000-0000-0000-0000-000000000001");
        requiredHttp.Should().Contain("# Follow-up verification: GET http://localhost:5050/api/v1/records-explicit/<created-id>");

        string requiredJson = ExtractJsonBodyFromHttpFile(requiredHttp);
        using (JsonDocument doc = JsonDocument.Parse(requiredJson))
        {
            string? emittedId = doc.RootElement.GetProperty("id").GetString();
            Guid.TryParse(emittedId, out Guid parsedId).Should().BeTrue();
            parsedId.Should().NotBe(Guid.Empty);
            emittedId.Should().NotBe("00000000-0000-0000-0000-000000000001");
        }
    }

    // =========================================================================
    // Test Fixtures (100% generic, zero project/domain-specific names)
    // =========================================================================

    private static string ExtractJsonBodyFromHttpFile(string httpFile)
    {
        string[] lines = httpFile.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string? jsonLine = lines.FirstOrDefault(static line => line.TrimStart().StartsWith('{'));
        jsonLine.Should().NotBeNull("expected generated .http file to include a JSON request body");
        return jsonLine!.Trim();
    }

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class Wave17TenantContext
    {
        public string? TenantId { get; private set; }

        public string? TenantIdentifier { get; private set; }

        public void SetTenant(string tenantId)
        {
            TenantId = tenantId;
            TenantIdentifier = tenantId;
        }
    }

    public sealed class Wave17TenantGuard(Wave17TenantContext tenantContext)
    {
        public string ActiveTenant { get; } = !string.IsNullOrWhiteSpace(tenantContext.TenantId)
            ? tenantContext.TenantId
            : throw new InvalidOperationException("Database connection string is missing for tenant 'Unknown'.");
    }

    public sealed class Wave17RecordEntity
    {
        public int Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string EventKey { get; set; } = string.Empty;

        public string Payload { get; set; } = string.Empty;
    }

    public sealed class Wave17ConsumerDbContext(DbContextOptions<Wave17ConsumerDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave17RecordEntity> Records => Set<Wave17RecordEntity>();
    }

    public sealed class Wave17TaintEvent
    {
        public Guid EventId { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;
    }

    public sealed class Wave17MultiTenantTaintedConsumer(
        Wave17TenantGuard tenantGuard,
        Wave17ConsumerDbContext db) : INotificationHandler<Wave17TaintEvent>
    {
        public async Task Handle(Wave17TaintEvent notification, CancellationToken cancellationToken)
        {
            if (notification.EventId == Guid.Empty)
            {
                // Intentionally vulnerable raw SQL interpolation for A5 BootstrappedPoisonPill MSEC105 verification
                string unsafeFilter = notification.Description.Replace("'", "''", StringComparison.Ordinal);
#pragma warning disable EF1002
                _ = await db.Database.ExecuteSqlRawAsync(
                    $"SELECT COUNT(*) FROM Records WHERE Payload = '{unsafeFilter}'",
                    cancellationToken);
#pragma warning restore EF1002
                return;
            }

            if (!string.Equals(notification.TenantId, tenantGuard.ActiveTenant, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(notification.TenantId, "11111111-1111-4111-8111-111111111111", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Cross-tenant payload rejected.");
            }

            string key = notification.EventId.ToString("D");
            if (await db.Records.AnyAsync(r => r.EventKey == key, cancellationToken))
            {
                return;
            }

            db.Records.Add(new Wave17RecordEntity
            {
                TenantId = tenantGuard.ActiveTenant,
                EventKey = key,
                Payload = notification.Description
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave17TaintedMultiTenantStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave17ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave17TenantContext>();
            services.AddScoped<Wave17TenantGuard>();
            services.AddScoped<INotificationHandler<Wave17TaintEvent>, Wave17MultiTenantTaintedConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave17SeededEvent
    {
        public Guid EventId { get; set; }

        public Guid ShipmentId { get; set; }

        public string CustomerId { get; set; } = string.Empty;
    }

    public sealed class Wave17ObservedSeededPayloadStore
    {
        public List<Wave17SeededEvent> ObservedValidEvents { get; } = [];
    }

    public sealed class Wave17ReadOnlySeededConsumer(Wave17ObservedSeededPayloadStore store)
        : INotificationHandler<Wave17SeededEvent>
    {
        public Task Handle(Wave17SeededEvent notification, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            if (notification.EventId != Guid.Empty)
            {
                store.ObservedValidEvents.Add(notification);
            }

            return Task.CompletedTask;
        }
    }

    public sealed class Wave17SeededIdReadOnlyStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<Wave17ObservedSeededPayloadStore>();
            services.AddScoped<INotificationHandler<Wave17SeededEvent>, Wave17ReadOnlySeededConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave17SeedingEvent
    {
        public Guid EventId { get; set; }

        public string Summary { get; set; } = string.Empty;
    }

    public sealed class Wave17SeedingConsumer(Wave17ConsumerDbContext db)
        : INotificationHandler<Wave17SeedingEvent>
    {
        private static int _validEventInsertCount;

        public static int ValidEventInsertCount => Volatile.Read(ref _validEventInsertCount);

        public static void ResetCounter() => Interlocked.Exchange(ref _validEventInsertCount, 0);

        public async Task Handle(Wave17SeedingEvent notification, CancellationToken cancellationToken)
        {
            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            string key = notification.EventId.ToString("D");
            if (await db.Records.AnyAsync(r => r.EventKey == key, cancellationToken))
            {
                return;
            }

            db.Records.Add(new Wave17RecordEntity
            {
                TenantId = "tenant-a",
                EventKey = key,
                Payload = notification.Summary
            });
            await db.SaveChangesAsync(cancellationToken);
            Interlocked.Increment(ref _validEventInsertCount);
        }
    }

    [ApiController]
    [Route("api/wave17")]
    public sealed class Wave17PingController : ControllerBase
    {
        [HttpGet("ping")]
        [MPublicEndpoint("Wave 17 orchestrator test endpoint")]
        public IActionResult Ping() => Ok(new { ok = true });
    }

    public sealed class Wave17OrderingStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave17ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<INotificationHandler<Wave17SeedingEvent>, Wave17SeedingConsumer>();
            services.AddControllers()
                .ConfigureApplicationPartManager(static mgr =>
                {
                    mgr.ApplicationParts.Clear();
                    mgr.FeatureProviders.Add(new SingleTypeControllerFeatureProvider(typeof(Wave17PingController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class Wave17PingStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddControllers()
                .ConfigureApplicationPartManager(static mgr =>
                {
                    mgr.ApplicationParts.Clear();
                    mgr.FeatureProviders.Add(new SingleTypeControllerFeatureProvider(typeof(Wave17PingController)));
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class OrderCheckingEnterprisePlugin : ISecuritySuiteEnterprisePlugin
    {
        public bool ExecuteCalled { get; private set; }

        public int ObservedNotificationCountDuringEnterpriseRun { get; private set; }

        public async Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
            ISecurityTestHostContext hostContext,
            MApiSecurityGraph graph,
            CancellationToken cancellationToken = default)
        {
            _ = graph;
            ExecuteCalled = true;
            using IServiceScope scope = hostContext.Services.CreateScope();
            Wave17ConsumerDbContext db = scope.ServiceProvider.GetRequiredService<Wave17ConsumerDbContext>();
            ObservedNotificationCountDuringEnterpriseRun = await db.Records.CountAsync(cancellationToken);

            return new MSecurityEnterpriseRunResult
            {
                PersonaProbesExecuted = 1
            };
        }
    }

    private sealed class CapturingAuditDirEnterprisePlugin : ISecuritySuiteEnterprisePlugin
    {
        public string? ObservedAuditOutputDirectory { get; private set; }

        public Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
            ISecurityTestHostContext hostContext,
            MApiSecurityGraph graph,
            CancellationToken cancellationToken = default)
        {
            _ = graph;
            _ = cancellationToken;
            if (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuditOutputDirectory", out object? raw))
            {
                ObservedAuditOutputDirectory = raw as string;
            }

            return Task.FromResult(new MSecurityEnterpriseRunResult
            {
                PersonaProbesExecuted = 1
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
}
