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
    // 1. Model-and-Statement Write-Sink Classification (Gate item 5: zero table-name lists)
    // =========================================================================

    [Theory]
    [InlineData("tcis_bus.Inbox", WriteSinkPassiveReason.NotInModel)]
    [InlineData("tcis_bus.Published", WriteSinkPassiveReason.NotInModel)]
    [InlineData("[tcis_bus].[Lock]", WriteSinkPassiveReason.NotInModel)]
    [InlineData("cap.Received", WriteSinkPassiveReason.NotInModel)]
    [InlineData("OutboxMessages", WriteSinkPassiveReason.NotInModel)]
    [InlineData("dbo.Orders", WriteSinkPassiveReason.None)]
    public void D3_WriteSinkClassifier_SeparatesUnmappedBusTablesFromMappedDomainTables_ZeroNameList(
        string tableName,
        WriteSinkPassiveReason expectedReason)
    {
        ServiceCollection services = new();
        services.AddDbContext<Wave20ConsumerDbContext>(opt => opt.UseInMemoryDatabase($"wave20-sink-{Guid.NewGuid():N}"));
        using ServiceProvider sp = services.BuildServiceProvider();
        WriteSinkRunTracker tracker = WriteSinkRunTracker.FromServices(sp);

        ObservedSqlCommand insertCmd = new("INSERT", tableName, $"INSERT INTO {tableName} (Id) VALUES (@p0)", false, DateTimeOffset.UtcNow);
        tracker.ClassifyWrite("consumer", insertCmd).Should().Be(expectedReason);

        // Existing-row mutations (UPDATE/DELETE) ALWAYS count as substantive regardless of table name.
        ObservedSqlCommand deleteCmd = new("DELETE", tableName, $"DELETE FROM {tableName} WHERE Id = @p0", false, DateTimeOffset.UtcNow);
        tracker.ClassifyWrite("consumer", deleteCmd).Should().Be(WriteSinkPassiveReason.None);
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

        // Consumer B: writes ONLY to tcis_bus.Inbox + tcis_bus.Published (both NotInModel under Gate item 5)
        SecurityAsyncSurfaceRecord busPublishedSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave20BusPublishedOnlyConsumer)).Subject;
        busPublishedSurface.Status.Should().Be("ReachedHandler");
        busPublishedSurface.Notes.Should().NotBeNullOrWhiteSpace();
        busPublishedSurface.Notes.Should().Contain("BusinessEffect=InfraBusWritesOnly");
        busPublishedSurface.Notes.Should().Contain("PassiveReason=NotInModel");
        SecurityAsyncPhaseOutcome busPublishedValid = busPublishedSurface.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        busPublishedValid.Outcome.Should().Be("CompletedNoBusinessEffect");
        busPublishedValid.SqlWrites.Should().Be(0);
        busPublishedValid.Details.Should().NotBeNullOrWhiteSpace();
        busPublishedValid.Details.Should().Contain("WriteTables=[");
        busPublishedValid.Details.Should().Contain("tcis_bus.Inbox");
        busPublishedValid.Details.Should().Contain("tcis_bus.Published");
        busPublishedValid.Details.Should().Contain("InfraBusWritesOnly=True");
        busPublishedValid.Details.Should().Contain("PassiveReason=NotInModel");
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
        coverage.EventConsumersCompletedWithWrites.Should().Be(1); // OrdersAndOutbox only (bus-only consumers have 0 substantive business writes)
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
            // Record tagged InfraBusWritesOnly=True; PassiveReason=NotInModel (zero hardcoded table-name lists)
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
                        Details: "WriteTables=[tcis_bus.Published]; InfraBusWritesOnly=True; PassiveReason=NotInModel")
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

    public sealed class Wave20OrderEntity
    {
        public string Id { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
    }

    public sealed class Wave20OrderLineEntity
    {
        public int Id { get; set; }
        public string OrderId { get; set; } = string.Empty;
        public Wave20OrderEntity? Order { get; set; }
    }

    public sealed class Wave20ConsumerDbContext(DbContextOptions<Wave20ConsumerDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave20DummyEntity> DummyEntities => Set<Wave20DummyEntity>();
        public DbSet<Wave20OrderEntity> Orders => Set<Wave20OrderEntity>();
        public DbSet<Wave20OrderLineEntity> OrderLines => Set<Wave20OrderLineEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Wave20OrderEntity>().ToTable("Orders");
            modelBuilder.Entity<Wave20OrderLineEntity>(b =>
            {
                b.ToTable("OrderLines");
                b.HasOne(l => l.Order).WithMany().HasForeignKey(l => l.OrderId);
            });
        }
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
