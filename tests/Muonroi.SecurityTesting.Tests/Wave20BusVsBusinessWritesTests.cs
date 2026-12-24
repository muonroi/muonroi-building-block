using System.Diagnostics;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave20BusVsBusinessWritesTests
{
    // =========================================================================
    // 1. IsInfrastructureBusTable Unit Matrix
    // =========================================================================

    [Theory]
    [InlineData("tcis_bus.Inbox", true)]
    [InlineData("tcis_bus.Published", true)]
    [InlineData("[tcis_bus].[Lock]", true)]
    [InlineData("cap.Received", true)]
    [InlineData("cap.Published", true)]
    [InlineData("hangfire.Job", true)]
    [InlineData("quartz.Triggers", true)]
    [InlineData("masstransit.InboxState", true)]
    [InlineData("OutboxMessages", true)]
    [InlineData("tcis_bus_inbox", true)]
    [InlineData("dbo.cap_received", true)]
    [InlineData("dbo.cap_published", true)]
    [InlineData("dbo.QRTZ_TRIGGERS", true)]
    [InlineData("dbo.Hangfire_State", true)]
    [InlineData("dbo.ReceivedMessages", true)]
    [InlineData("dbo.PublishedMessages", true)]
    [InlineData("dbo.ScheduledJobs", true)]
    [InlineData("dbo.DistributedLocks", true)]
    [InlineData("dbo.BusLock", true)]
    [InlineData("dbo.BusOwner", true)]
    [InlineData("dbo.tbus_state", true)]
    [InlineData("bus_infra.Published", true)]
    [InlineData("event_bus.Owner", true)]
    [InlineData("dbo.PortCalls", false)]
    [InlineData("dbo.PortCallAudits", false)]
    [InlineData("notification.Notification", false)]
    [InlineData("dbo.VesselVisits", false)]
    [InlineData("dbo.Orders", false)]
    [InlineData("dbo.Received", false)]
    [InlineData("dbo.Published", false)]
    [InlineData("business.Published", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void D3_IsInfrastructureBusTable_ClassifiesBusVsBusinessTablesAccurately(string tableName, bool expected)
    {
        EventConsumerSecuritySimulationModule.IsInfrastructureBusTable(tableName).Should().Be(expected);
    }

    // =========================================================================
    // 2. Bus-Only Consumer vs Business+Outbox Consumer Write Classification
    // =========================================================================

    [Fact]
    public async Task D3_EventConsumer_SeparatesBusOnlyWritesFromBusinessPlusOutboxWrites()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W20-A";
        const string tenantBCode = "TENANT-W20-B";

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = tenantAGuid.ToString("D"),
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = tenantACode,
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Id"] = "22222222-2222-4222-8222-222222222222",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Identifier"] = tenantBCode
            }
        };

        using MuonroiSecurityWebAppFactory<Wave20BusVsBusinessStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave20BusVsBusinessApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        // Consumer A: writes ONLY to tcis_bus_inbox + OutboxMessages
        SecurityAsyncSurfaceRecord inboxOutboxSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave20InboxOutboxOnlyConsumer)).Subject;
        inboxOutboxSurface.Status.Should().Be("ReachedHandler");
        inboxOutboxSurface.Notes.Should().NotBeNullOrWhiteSpace();
        inboxOutboxSurface.Notes.Should().Contain("BusinessEffect=InfraBusWritesOnly");
        SecurityAsyncPhaseOutcome inboxOutboxValid = inboxOutboxSurface.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        inboxOutboxValid.Details.Should().NotBeNullOrWhiteSpace();
        inboxOutboxValid.Details.Should().Contain("WriteTables=[");
        inboxOutboxValid.Details.Should().Contain("tcis_bus_inbox");
        inboxOutboxValid.Details.Should().Contain("OutboxMessages");
        inboxOutboxValid.Details.Should().Contain("InfraBusWritesOnly=True");
        inboxOutboxValid.Details.Should().NotContain("BusinessWriteTables=[");

        // Consumer B: writes ONLY to tcis_bus.Inbox + tcis_bus.Published (SqlWrites > 0 via Published)
        SecurityAsyncSurfaceRecord busPublishedSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave20BusPublishedOnlyConsumer)).Subject;
        busPublishedSurface.Status.Should().Be("ReachedHandler");
        busPublishedSurface.Notes.Should().NotBeNullOrWhiteSpace();
        busPublishedSurface.Notes.Should().Contain("BusinessEffect=InfraBusWritesOnly");
        SecurityAsyncPhaseOutcome busPublishedValid = busPublishedSurface.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        busPublishedValid.Outcome.Should().Be("Completed");
        busPublishedValid.SqlWrites.Should().BeGreaterThan(0);
        busPublishedValid.Details.Should().NotBeNullOrWhiteSpace();
        busPublishedValid.Details.Should().Contain("WriteTables=[");
        busPublishedValid.Details.Should().Contain("tcis_bus.Inbox");
        busPublishedValid.Details.Should().Contain("tcis_bus.Published");
        busPublishedValid.Details.Should().Contain("InfraBusWritesOnly=True");
        busPublishedValid.Details.Should().NotContain("BusinessWriteTables=[");

        // Consumer C: writes to dbo.Orders + OutboxMessages (business + infra write)
        SecurityAsyncSurfaceRecord businessSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave20OrdersAndOutboxConsumer)).Subject;
        businessSurface.Status.Should().Be("ReachedHandler");
        (businessSurface.Notes ?? string.Empty).Should().NotContain("BusinessEffect=InfraBusWritesOnly");
        SecurityAsyncPhaseOutcome businessValid = businessSurface.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        businessValid.Outcome.Should().Be("Completed");
        businessValid.SqlWrites.Should().BeGreaterThan(0);
        businessValid.Details.Should().NotBeNullOrWhiteSpace();
        businessValid.Details.Should().Contain("WriteTables=[");
        businessValid.Details.Should().Contain("BusinessWriteTables=[dbo.Orders]");
        businessValid.Details.Should().Contain("InfraWriteTables=[OutboxMessages]");
        businessValid.Details.Should().NotContain("InfraBusWritesOnly=True");

        // End-to-end coverage axis check over the live simulation surface records
        MSecurityCoverageAxisReport coverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 1,
            boundaryMutationsExecuted: 0,
            unhandledServerErrors: 0,
            personaProbesExecuted: 0,
            iastProbesExecuted: 0,
            businessLogicProbesExecuted: 0,
            simulationFlowChainsExecuted: 0,
            asyncSurfaceRecords: result.SurfaceRecords,
            authSchemeName: "Default",
            unsupportedPersonas: [],
            skippedRoleGatedEndpoints: []);

        coverage.EventConsumersDiscovered.Should().Be(3);
        coverage.EventConsumersCompleted.Should().Be(3);
        coverage.EventConsumersCompletedWithWrites.Should().Be(2); // BusPublishedOnly + OrdersAndOutbox
        coverage.EventConsumersCompletedWithBusinessWrites.Should().Be(1); // OrdersAndOutbox only
    }

    // =========================================================================
    // 3. SecurityAuditOrchestrator.BuildCoverageAxisReport Unit Tests
    // =========================================================================

    [Fact]
    public void D3_BuildCoverageAxisReport_DistinguishesBusinessWritesFromBusOnlyWrites()
    {
        List<SecurityAsyncSurfaceRecord> asyncSurfaces =
        [
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "BusinessWriterConsumer",
                Status = "ReachedHandler",
                ObservedSqlWrites = 2,
                PhaseOutcomes =
                [
                    new SecurityAsyncPhaseOutcome(
                        "ValidEvent",
                        "Completed",
                        SqlReads: 1,
                        SqlWrites: 2,
                        Details: "WriteTables=[dbo.Orders, OutboxMessages]; BusinessWriteTables=[dbo.Orders]; InfraWriteTables=[OutboxMessages]")
                ]
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "BusOnlyWriterConsumer",
                Status = "ReachedHandler",
                ObservedSqlWrites = 2,
                Notes = "BusinessEffect=InfraBusWritesOnly",
                PhaseOutcomes =
                [
                    new SecurityAsyncPhaseOutcome(
                        "ValidEvent",
                        "Completed",
                        SqlReads: 1,
                        SqlWrites: 2,
                        Details: "WriteTables=[tcis_bus.Inbox, tcis_bus.Published]; InfraBusWritesOnly=True")
                ]
            },
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "ZeroWriteConsumer",
                Status = "ReachedHandler",
                ObservedSqlWrites = 0,
                Notes = "BusinessEffect=NoSqlWrites",
                PhaseOutcomes =
                [
                    new SecurityAsyncPhaseOutcome(
                        "ValidEvent",
                        "CompletedNoBusinessEffect",
                        SqlReads: 1,
                        SqlWrites: 0,
                        Details: "NoSqlWrites")
                ]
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

        coverage.EventConsumersDiscovered.Should().Be(3);
        coverage.EventConsumersCompleted.Should().Be(3);
        coverage.EventConsumersCompletedWithWrites.Should().Be(2);
        coverage.EventConsumersCompletedWithBusinessWrites.Should().Be(1);
    }

    [Fact]
    public void D3_BuildCoverageAxisReport_HandlesLegacyRecordsWithoutPhaseOutcomesOrInfraFlag()
    {
        List<SecurityAsyncSurfaceRecord> asyncSurfaces =
        [
            // Legacy Wave 16/17 record without PhaseOutcomes, genuine business write
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "LegacyBusinessWriter",
                Status = "ReachedHandler",
                ObservedSqlWrites = 3,
                Notes = "Idempotency=Verified",
                PhaseOutcomes = null
            },
            // Legacy record without PhaseOutcomes, marked InfraBusWritesOnly in Notes
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "LegacyBusOnlyWriter",
                Status = "ReachedHandler",
                ObservedSqlWrites = 2,
                Notes = "BusinessEffect=InfraBusWritesOnly",
                PhaseOutcomes = null
            },
            // Wave 19 record with WriteTables=[tcis_bus.Published] before InfraBusWritesOnly=True flag existed
            new()
            {
                SurfaceKind = "EventConsumer",
                ServiceName = "Wave19BusOnlyWriter",
                Status = "ReachedHandler",
                ObservedSqlWrites = 1,
                PhaseOutcomes =
                [
                    new SecurityAsyncPhaseOutcome(
                        "ValidEvent",
                        "Completed",
                        SqlReads: 0,
                        SqlWrites: 1,
                        Details: "WriteTables=[tcis_bus.Published]")
                ]
            }
        ];

        MSecurityCoverageAxisReport coverage = SecurityAuditOrchestrator.BuildCoverageAxisReport(
            totalEndpoints: 2,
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

        coverage.EventConsumersCompleted.Should().Be(3);
        coverage.EventConsumersCompletedWithWrites.Should().Be(3);
        coverage.EventConsumersCompletedWithBusinessWrites.Should().Be(1);
    }

    // =========================================================================
    // 4. MSEC311 Message Precision Polish
    // =========================================================================

    [Fact]
    public async Task MSEC311_BootstrappedPoisonPill_WithDurableBoundedRetry_UsesEvidenceFaithfulMessage()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W20-A";
        const string tenantBCode = "TENANT-W20-B";

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = tenantAGuid.ToString("D"),
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = tenantACode,
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Id"] = "22222222-2222-4222-8222-222222222222",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Identifier"] = tenantBCode
            }
        };

        using MuonroiSecurityWebAppFactory<Wave20DurableRetryPoisonStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave20Msec311MessageApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        MSecurityFinding finding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(Wave20NullablePayloadConsumer), StringComparison.Ordinal)).Subject;

        finding.Severity.Should().Be(MSecuritySeverity.Low);
        finding.Message.Should().Contain("configured DurableStoreBoundedRetry(FailedRetryCount=50, IntervalSec=60) indicates durable bounded-retry handling rather than unbounded broker partition stall");
        finding.Message.Should().NotContain("marks message Failed after bounded retries");
    }

    // =========================================================================
    // Test Fixtures
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class Wave20TenantContext
    {
        public string? TenantId { get; set; }

        public string? TenantIdentifier { get; set; }
    }

    public sealed class Wave20TenantAccessor(Wave20TenantContext context)
    {
        public string ActiveTenantId => !string.IsNullOrWhiteSpace(context.TenantId)
            ? context.TenantId
            : throw new InvalidOperationException("Tenant context not initialized.");
    }

    public sealed class Wave20DummyEntity
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public sealed class Wave20ConsumerDbContext(DbContextOptions<Wave20ConsumerDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave20DummyEntity> DummyEntities => Set<Wave20DummyEntity>();
    }

    public sealed class Wave20InboxOutboxEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public string Label { get; set; } = string.Empty;
    }

    public sealed class Wave20BusPublishedEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public string Label { get; set; } = string.Empty;
    }

    public sealed class Wave20OrderEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public string OrderCode { get; set; } = string.Empty;
    }

    public sealed class Wave20InboxOutboxOnlyConsumer(
        Wave20TenantAccessor tenantAccessor,
        Wave20ConsumerDbContext db) : INotificationHandler<Wave20InboxOutboxEvent>
    {
        public async Task Handle(Wave20InboxOutboxEvent notification, CancellationToken cancellationToken)
        {
            _ = tenantAccessor.ActiveTenantId;
            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS tcis_bus_inbox (Id TEXT NOT NULL, Payload TEXT NOT NULL);",
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS OutboxMessages (Id TEXT NOT NULL, Payload TEXT NOT NULL);",
                cancellationToken);

            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO tcis_bus_inbox (Id, Payload) VALUES ({0}, {1});",
                [notification.EventId.ToString("D"), notification.Label],
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO OutboxMessages (Id, Payload) VALUES ({0}, {1});",
                [notification.EventId.ToString("D"), notification.Label],
                cancellationToken);
        }
    }

    public sealed class Wave20BusPublishedOnlyConsumer(
        Wave20TenantAccessor tenantAccessor,
        Wave20ConsumerDbContext db) : INotificationHandler<Wave20BusPublishedEvent>
    {
        public async Task Handle(Wave20BusPublishedEvent notification, CancellationToken cancellationToken)
        {
            _ = tenantAccessor.ActiveTenantId;
            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            try
            {
                await db.Database.ExecuteSqlRawAsync("ATTACH DATABASE ':memory:' AS tcis_bus;", cancellationToken);
            }
            catch (SqliteException ex)
            {
                // Already attached on the shared SQLite in-memory connection; log for diagnostics.
                Trace.WriteLine($"[Wave20BusPublishedOnlyConsumer] ATTACH tcis_bus skipped: {ex.Message}");
            }

            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS tcis_bus.Inbox (Id TEXT NOT NULL, Body TEXT NOT NULL);",
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS tcis_bus.Published (Id TEXT NOT NULL, Body TEXT NOT NULL);",
                cancellationToken);

            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [tcis_bus].[Inbox] (Id, Body) VALUES ({0}, {1});",
                [notification.EventId.ToString("D"), notification.Label],
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [tcis_bus].[Published] (Id, Body) VALUES ({0}, {1});",
                [notification.EventId.ToString("D"), notification.Label],
                cancellationToken);
        }
    }

    public sealed class Wave20OrdersAndOutboxConsumer(
        Wave20TenantAccessor tenantAccessor,
        Wave20ConsumerDbContext db) : INotificationHandler<Wave20OrderEvent>
    {
        public async Task Handle(Wave20OrderEvent notification, CancellationToken cancellationToken)
        {
            string tenantId = tenantAccessor.ActiveTenantId;
            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            try
            {
                await db.Database.ExecuteSqlRawAsync("ATTACH DATABASE ':memory:' AS dbo;", cancellationToken);
            }
            catch (SqliteException ex)
            {
                // Already attached on the shared SQLite in-memory connection; log for diagnostics.
                Trace.WriteLine($"[Wave20OrdersAndOutboxConsumer] ATTACH dbo skipped: {ex.Message}");
            }

            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS dbo.Orders (Id TEXT NOT NULL, TenantId TEXT NOT NULL, Code TEXT NOT NULL);",
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS OutboxMessages (Id TEXT NOT NULL, Payload TEXT NOT NULL);",
                cancellationToken);

            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [dbo].[Orders] (Id, TenantId, Code) VALUES ({0}, {1}, {2});",
                [notification.EventId.ToString("D"), tenantId, notification.OrderCode],
                cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO OutboxMessages (Id, Payload) VALUES ({0}, {1});",
                [notification.EventId.ToString("D"), notification.OrderCode],
                cancellationToken);
        }
    }

    public sealed class Wave20BusVsBusinessStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave20ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave20TenantContext>();
            services.AddScoped<Wave20TenantAccessor>();
            services.AddScoped<INotificationHandler<Wave20InboxOutboxEvent>, Wave20InboxOutboxOnlyConsumer>();
            services.AddScoped<INotificationHandler<Wave20BusPublishedEvent>, Wave20BusPublishedOnlyConsumer>();
            services.AddScoped<INotificationHandler<Wave20OrderEvent>, Wave20OrdersAndOutboxConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public interface IInbox
    {
        bool Exists(Guid id);
    }

    public sealed class Wave20DurableInbox : IInbox
    {
        public bool Exists(Guid id) => false;
    }

    public sealed class Wave20EventBusOptions
    {
        public int FailedRetryCount { get; set; } = 50;

        public int FailedRetryInterval { get; set; } = 60;
    }

    public sealed class Wave20PayloadDetail
    {
        public string Code { get; set; } = "OK";
    }

    public sealed class Wave20NullablePayloadEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public Wave20PayloadDetail? Detail { get; set; }
    }

    public sealed class Wave20NullablePayloadConsumer(
        Wave20TenantAccessor tenantAccessor,
        Wave20ConsumerDbContext db) : INotificationHandler<Wave20NullablePayloadEvent>
    {
        public async Task Handle(Wave20NullablePayloadEvent notification, CancellationToken cancellationToken)
        {
            _ = tenantAccessor.ActiveTenantId;
            string code = notification.Detail!.Code;

            db.DummyEntities.Add(new Wave20DummyEntity
            {
                Name = $"{notification.EventId:D}:{code}"
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave20DurableRetryPoisonStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.Configure<Wave20EventBusOptions>(o =>
            {
                o.FailedRetryCount = 50;
                o.FailedRetryInterval = 60;
            });
            services.AddScoped<IInbox, Wave20DurableInbox>();
            services.AddDbContext<Wave20ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave20TenantContext>();
            services.AddScoped<Wave20TenantAccessor>();
            services.AddScoped<INotificationHandler<Wave20NullablePayloadEvent>, Wave20NullablePayloadConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }
}
