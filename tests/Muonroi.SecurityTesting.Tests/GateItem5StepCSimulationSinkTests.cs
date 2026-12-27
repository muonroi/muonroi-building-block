using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2 Gate item 5 Step (c): verifies that <see cref="WriteSinkRunTracker"/>,
/// <see cref="ScopedEfSqlAuditListener"/>, <see cref="InsideOutDifferentialOracle"/>, and
/// <see cref="EventConsumerSecuritySimulationModule"/> classify writes strictly from statement semantics,
/// EF Core <see cref="DbContext"/> model structure, per-request/per-message pipeline observation, and
/// caller-scoped read-back (zero built-in table-name lists).
/// </summary>
[Collection("SqlDiagnosticListenerSequential")]
public sealed class GateItem5StepCSimulationSinkTests
{
    private sealed class SimUser
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class SimApiLog
    {
        public int Id { get; set; }
        public string Method { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public int StatusCode { get; set; }
    }

    private sealed class SimAuditLog
    {
        public int Id { get; set; }
        public string Action { get; set; } = string.Empty;
    }

    private sealed class SimDomainSinkArchive
    {
        public int Id { get; set; }
        public string Payload { get; set; } = string.Empty;
    }

    private sealed class SimStandaloneNote
    {
        public int Id { get; set; }
        public string Body { get; set; } = string.Empty;
    }

    private sealed class SimSinkDbContext(DbContextOptions<SimSinkDbContext> options) : DbContext(options)
    {
        public DbSet<SimUser> Users => Set<SimUser>();
        public DbSet<SimApiLog> ApiLogs => Set<SimApiLog>();
        public DbSet<SimAuditLog> AuditLogs => Set<SimAuditLog>();
        public DbSet<SimDomainSinkArchive> BillingDispatchArchives => Set<SimDomainSinkArchive>();
        public DbSet<SimStandaloneNote> StandaloneNotes => Set<SimStandaloneNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SimUser>().ToTable("Users");
            modelBuilder.Entity<SimApiLog>().ToTable("ApiLogs");
            modelBuilder.Entity<SimAuditLog>().ToTable("AuditLogs");
            modelBuilder.Entity<SimDomainSinkArchive>().ToTable("BillingDispatchArchives");
            modelBuilder.Entity<SimStandaloneNote>().ToTable("StandaloneNotes");
        }
    }

    private static ServiceProvider BuildProvider()
    {
        ServiceCollection services = new();
        services.AddDbContext<SimSinkDbContext>(o => o.UseInMemoryDatabase($"gate5-stepc-{Guid.NewGuid():N}"));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void WriteSinkRunTracker_ApiLogsMiddlewareAcrossThreeEndpointsWith401_IsPerRequestPipelineWrite_EvenWhenAdminListsLogs()
    {
        using ServiceProvider sp = BuildProvider();
        WriteSinkRunTracker tracker = WriteSinkRunTracker.FromServices(sp);

        // Admin reads ApiLogs (200 OK).
        _ = tracker.Summarize(
            "GET /api/admin/api-logs",
            callerKey: "Admin",
            succeeded: true,
            refusedBeforeHandler: false,
            commands: [new ObservedSqlCommand("SELECT", "ApiLogs", "SELECT * FROM \"ApiLogs\"", false, DateTimeOffset.UtcNow)]);

        const string middlewareSql = "INSERT INTO \"ApiLogs\" (\"Method\", \"Path\", \"StatusCode\") VALUES (@p0, @p1, @p2)";
        ObservedSqlCommand insertCmd = new("INSERT", "ApiLogs", middlewareSql, false, DateTimeOffset.UtcNow);

        // 3 distinct endpoints emit the same INSERT shape; endpoint 1 was refused with 401.
        _ = tracker.RecordCommandsAndObserve("GET /api/orders", "Anonymous", succeeded: false, refusedBeforeHandler: true, [insertCmd]);
        _ = tracker.RecordCommandsAndObserve("GET /api/invoices", "Admin", succeeded: true, refusedBeforeHandler: false, [insertCmd]);
        bool promoted = tracker.RecordCommandsAndObserve("POST /api/shipments", "Attacker", succeeded: true, refusedBeforeHandler: false, [insertCmd]);

        promoted.Should().BeTrue();

        foreach (string caller in new[] { "Anonymous", "Admin", "Attacker" })
        {
            ScopedSqlCommandSummary summary = tracker.Summarize(
                "GET /api/orders",
                callerKey: caller,
                succeeded: caller != "Anonymous",
                refusedBeforeHandler: caller == "Anonymous",
                commands: [insertCmd]);
            summary.WriteCount.Should().Be(0);
            summary.PassiveWriteCount.Should().Be(1);
            summary.PassiveWriteReasons.Should().Equal([WriteSinkPassiveReason.PerRequestPipelineWrite]);
        }
    }

    [Fact]
    public void WriteSinkRunTracker_DomainInsertReadBackByAttackerIsSubstantive_AdminOnlyReadDoesNotCount_AndUnreadDomainSinkIsWriteOnlySink()
    {
        using ServiceProvider sp = BuildProvider();
        WriteSinkRunTracker tracker = WriteSinkRunTracker.FromServices(sp);

        // Admin reads AuditLogs (200 OK); attacker gets 403 on AuditLogs.
        _ = tracker.RecordCommandsAndObserve(
            "GET /api/admin/audit-logs",
            callerKey: "Admin",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("SELECT", "AuditLogs", "SELECT * FROM \"AuditLogs\"", false, DateTimeOffset.UtcNow)]);
        _ = tracker.RecordCommandsAndObserve(
            "GET /api/admin/audit-logs",
            callerKey: "Attacker",
            succeeded: false,
            refusedBeforeHandler: true,
            [new ObservedSqlCommand("SELECT", "AuditLogs", "SELECT * FROM \"AuditLogs\"", false, DateTimeOffset.UtcNow)]);

        // Attacker writes AuditLogs on 1 endpoint -> STILL passive WriteOnlySink (admin's read does not count).
        ScopedSqlCommandSummary auditWriteByAttacker = tracker.Summarize(
            "POST /api/action",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("INSERT", "AuditLogs", "INSERT INTO \"AuditLogs\" (\"Action\") VALUES (@p0)", false, DateTimeOffset.UtcNow)]);
        auditWriteByAttacker.WriteCount.Should().Be(0);
        auditWriteByAttacker.PassiveWriteCount.Should().Be(1);
        auditWriteByAttacker.PassiveWriteReasons.Should().Equal([WriteSinkPassiveReason.WriteOnlySink]);

        // Attacker reads StandaloneNotes (200 OK), then inserts into StandaloneNotes on 1 endpoint -> substantive!
        _ = tracker.RecordCommandsAndObserve(
            "GET /api/notes",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("SELECT", "StandaloneNotes", "SELECT * FROM \"StandaloneNotes\"", false, DateTimeOffset.UtcNow)]);
        ScopedSqlCommandSummary noteWriteByAttacker = tracker.Summarize(
            "POST /api/notes",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("INSERT", "StandaloneNotes", "INSERT INTO \"StandaloneNotes\" (\"Body\") VALUES (@p0)", false, DateTimeOffset.UtcNow)]);
        noteWriteByAttacker.WriteCount.Should().Be(1);
        noteWriteByAttacker.WriteTables.Should().Equal(["StandaloneNotes"]);
        noteWriteByAttacker.PassiveWriteCount.Should().Be(0);

        // Domain-named write-only sink (BillingDispatchArchives) never read -> passive WriteOnlySink.
        ScopedSqlCommandSummary domainSinkSummary = tracker.Summarize(
            "POST /api/billing",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("INSERT", "BillingDispatchArchives", "INSERT INTO \"BillingDispatchArchives\" (\"Payload\") VALUES (@p0)", false, DateTimeOffset.UtcNow)]);
        domainSinkSummary.WriteCount.Should().Be(0);
        domainSinkSummary.PassiveWriteCount.Should().Be(1);
        domainSinkSummary.PassiveWriteReasons.Should().Equal([WriteSinkPassiveReason.WriteOnlySink]);

        // UPDATE / DELETE on BillingDispatchArchives or AuditLogs ALWAYS count as substantive.
        ScopedSqlCommandSummary deleteSummary = tracker.Summarize(
            "DELETE /api/billing/1",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("DELETE", "BillingDispatchArchives", "DELETE FROM \"BillingDispatchArchives\" WHERE \"Id\" = @p0", false, DateTimeOffset.UtcNow)]);
        deleteSummary.WriteCount.Should().Be(1);
        deleteSummary.DeleteCount.Should().Be(1);
        deleteSummary.PassiveWriteCount.Should().Be(0);
    }

    [Fact]
    public void InsideOutDifferentialOracle_ClassifiesEntityStructurally_NotByNameList()
    {
        using ServiceProvider sp = BuildProvider();
        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);
        MuonroiSecurityTestOptions options = new();

        // Isolated unread entity (regardless of domain name) -> WriteOnlySink.
        InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity(
            nameof(SimDomainSinkArchive),
            "BillingDispatchArchives",
            options,
            resolver).Should().Be(WriteSinkPassiveReason.WriteOnlySink);

        // User entity -> always substantive (None).
        InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity(
            nameof(SimUser),
            "Users",
            options,
            resolver).Should().Be(WriteSinkPassiveReason.None);

        // Explicit SubstantiveWriteTableNames override always wins.
        options.SubstantiveWriteTableNames.Add("BillingDispatchArchives");
        InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity(
            nameof(SimDomainSinkArchive),
            "BillingDispatchArchives",
            options,
            resolver).Should().Be(WriteSinkPassiveReason.None);
    }

    [Fact]
    public async Task EventConsumer_PerMessagePipelineWrite_AcrossThreeEventTypes_ExcludesInboxFromMsec312_AndReportsOnlyDuplicateBusinessInsertOrUpdate()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true
        };

        using MuonroiSecurityWebAppFactory<ThreeEventTypePipelineStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Gate5PerMessagePipeline3TypesApp" },
            Client = client,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        // Consumer 1 (idempotent business write + pipeline table on every delivery): 0 MSEC312, Idempotency=Verified, PassiveReason=PerMessagePipelineWrite
        result.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC312
            && f.EndpointId.Contains(nameof(PipelineIdempotentAlphaConsumer), StringComparison.Ordinal));
        SecurityAsyncSurfaceRecord alphaSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(PipelineIdempotentAlphaConsumer)).Subject;
        alphaSurface.Notes.Should().Contain("Idempotency=Verified");
        alphaSurface.Notes.Should().Contain("PassiveReason=PerMessagePipelineWrite");

        // Consumer 2 (pipeline table on every delivery + duplicate business INSERT on redelivery):
        // MSEC312 High reported citing ONLY ShipmentRecords (never DeliveryLedger).
        MSecurityFinding betaFinding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC312
            && f.EndpointId.Contains(nameof(PipelineDupInsertBetaConsumer), StringComparison.Ordinal)).Subject;
        betaFinding.Severity.Should().Be(MSecuritySeverity.High);
        betaFinding.Evidence.Should().Contain("Tables=ShipmentRecords");
        betaFinding.Evidence.Should().NotContain("DeliveryLedger");
        SecurityAsyncSurfaceRecord betaSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(PipelineDupInsertBetaConsumer)).Subject;
        betaSurface.Notes.Should().Contain("PassiveReason=PerMessagePipelineWrite");

        // Consumer 3 (pipeline table on every delivery + duplicate business UPDATE on redelivery):
        // MSEC312 High reported citing ONLY InventoryBalances (never DeliveryLedger).
        MSecurityFinding gammaFinding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC312
            && f.EndpointId.Contains(nameof(PipelineDupUpdateGammaConsumer), StringComparison.Ordinal)).Subject;
        gammaFinding.Severity.Should().Be(MSecuritySeverity.High);
        gammaFinding.Evidence.Should().Contain("Tables=InventoryBalances");
        gammaFinding.Evidence.Should().NotContain("DeliveryLedger");
        SecurityAsyncSurfaceRecord gammaSurface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(PipelineDupUpdateGammaConsumer)).Subject;
        gammaSurface.Notes.Should().Contain("PassiveReason=PerMessagePipelineWrite");
    }

    [Fact]
    public async Task EventConsumer_PerMessagePipelineWrite_SingleConsumerInboxOnly_IsSilentWithPassiveReason()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true
        };

        using MuonroiSecurityWebAppFactory<SingleConsumerInboxOnlyStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Gate5InboxOnlyApp" },
            Client = client,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        result.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC312);
        SecurityAsyncSurfaceRecord surface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(InboxOnlyPipelineConsumer)).Subject;
        surface.Notes.Should().Contain("PassiveReason=PerMessagePipelineWrite");
        surface.Notes.Should().Contain("BusinessEffect=InfraBusWritesOnly");
        SecurityAsyncPhaseOutcome validPhase = surface.PhaseOutcomes!.Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        validPhase.SqlWrites.Should().Be(0);
        validPhase.Details.Should().Contain("PassiveReason=PerMessagePipelineWrite");
    }

    [Fact]
    public async Task EventConsumer_PerMessagePipelineWrite_SingleConsumerInboxPlusIdempotentBusinessWrite_VerifiesIdempotencyWithZeroMsec312()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true
        };

        using MuonroiSecurityWebAppFactory<SingleConsumerInboxPlusBusinessStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Gate5SingleConsumerInboxAndBusinessApp" },
            Client = client,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        result.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC312);
        SecurityAsyncSurfaceRecord surface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(SingleConsumerInboxAndNoticeHandler)).Subject;
        surface.Notes.Should().Contain("Idempotency=Verified");
        surface.Notes.Should().Contain("IdempotencyScope=BusinessWrites");
        surface.Notes.Should().Contain("PassiveReason=PerMessagePipelineWrite");
        SecurityAsyncPhaseOutcome validPhase = surface.PhaseOutcomes!.Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        validPhase.SqlWrites.Should().BeGreaterThan(0);
        validPhase.Details.Should().Contain("BusinessWriteTables=[BookingNotices]");
        validPhase.Details.Should().Contain("InfraWriteTables=[DeliveryLedger]");
        validPhase.Details.Should().Contain("PassiveReason=PerMessagePipelineWrite");
    }

    // =========================================================================
    // Per-Message Pipeline Write Test Fixtures (mapped EF tables, zero name lists)
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class DeliveryLedgerRow
    {
        public int Id { get; set; }
        public string MessageKey { get; set; } = string.Empty;
        public string HandlerName { get; set; } = string.Empty;
    }

    public sealed class WorkOrderRow
    {
        public int Id { get; set; }
        public string EventKey { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
    }

    public sealed class ShipmentRecordRow
    {
        public int Id { get; set; }
        public string EventKey { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
    }

    public sealed class InventoryBalanceRow
    {
        public int Id { get; set; }
        public string Sku { get; set; } = string.Empty;
        public int Quantity { get; set; }
    }

    public sealed class BookingNoticeRow
    {
        public int Id { get; set; }
        public string EventKey { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
    }

    public sealed class PipelineTestDbContext(DbContextOptions<PipelineTestDbContext> options) : DbContext(options)
    {
        public DbSet<DeliveryLedgerRow> DeliveryLedger => Set<DeliveryLedgerRow>();
        public DbSet<WorkOrderRow> WorkOrders => Set<WorkOrderRow>();
        public DbSet<ShipmentRecordRow> ShipmentRecords => Set<ShipmentRecordRow>();
        public DbSet<InventoryBalanceRow> InventoryBalances => Set<InventoryBalanceRow>();
        public DbSet<BookingNoticeRow> BookingNotices => Set<BookingNoticeRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DeliveryLedgerRow>().ToTable("DeliveryLedger");
            modelBuilder.Entity<WorkOrderRow>().ToTable("WorkOrders");
            modelBuilder.Entity<ShipmentRecordRow>().ToTable("ShipmentRecords");
            modelBuilder.Entity<InventoryBalanceRow>().ToTable("InventoryBalances");
            modelBuilder.Entity<BookingNoticeRow>().ToTable("BookingNotices");
        }
    }

    public sealed class EventAlpha
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
    }

    public sealed class EventBeta
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
    }

    public sealed class EventGamma
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Sku { get; set; } = string.Empty;
    }

    public sealed class PipelineIdempotentAlphaConsumer(PipelineTestDbContext db) : INotificationHandler<EventAlpha>
    {
        public async Task Handle(EventAlpha notification, CancellationToken cancellationToken)
        {
            // Pipeline writes DeliveryLedger on EVERY delivery (including poison and duplicate deliveries).
            db.DeliveryLedger.Add(new DeliveryLedgerRow
            {
                MessageKey = notification.EventId.ToString("D"),
                HandlerName = nameof(PipelineIdempotentAlphaConsumer)
            });
            await db.SaveChangesAsync(cancellationToken);

            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            string key = notification.EventId.ToString("D");
            if (await db.WorkOrders.AnyAsync(w => w.EventKey == key, cancellationToken))
            {
                return;
            }

            db.WorkOrders.Add(new WorkOrderRow { EventKey = key, Code = notification.Code });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class PipelineDupInsertBetaConsumer(PipelineTestDbContext db) : INotificationHandler<EventBeta>
    {
        public async Task Handle(EventBeta notification, CancellationToken cancellationToken)
        {
            db.DeliveryLedger.Add(new DeliveryLedgerRow
            {
                MessageKey = notification.EventId.ToString("D"),
                HandlerName = nameof(PipelineDupInsertBetaConsumer)
            });
            await db.SaveChangesAsync(cancellationToken);

            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            // Bug: no deduplication -> duplicate business INSERT on redelivery.
            db.ShipmentRecords.Add(new ShipmentRecordRow
            {
                EventKey = notification.EventId.ToString("D"),
                Label = notification.Label
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class PipelineDupUpdateGammaConsumer(PipelineTestDbContext db) : INotificationHandler<EventGamma>
    {
        public async Task Handle(EventGamma notification, CancellationToken cancellationToken)
        {
            db.DeliveryLedger.Add(new DeliveryLedgerRow
            {
                MessageKey = notification.EventId.ToString("D"),
                HandlerName = nameof(PipelineDupUpdateGammaConsumer)
            });
            await db.SaveChangesAsync(cancellationToken);

            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            // Ensure baseline inventory row exists, then execute a non-idempotent UPDATE on every valid delivery.
            InventoryBalanceRow? row = await db.InventoryBalances.FirstOrDefaultAsync(cancellationToken);
            if (row is null)
            {
                row = new InventoryBalanceRow { Sku = "SKU-1", Quantity = 10 };
                db.InventoryBalances.Add(row);
                await db.SaveChangesAsync(cancellationToken);
            }

            row.Quantity += 1;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class InboxOnlyPipelineConsumer(PipelineTestDbContext db) : INotificationHandler<EventAlpha>
    {
        public async Task Handle(EventAlpha notification, CancellationToken cancellationToken)
        {
            db.DeliveryLedger.Add(new DeliveryLedgerRow
            {
                MessageKey = notification.EventId.ToString("D"),
                HandlerName = nameof(InboxOnlyPipelineConsumer)
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class SingleConsumerInboxAndNoticeHandler(PipelineTestDbContext db) : INotificationHandler<EventAlpha>
    {
        public async Task Handle(EventAlpha notification, CancellationToken cancellationToken)
        {
            db.DeliveryLedger.Add(new DeliveryLedgerRow
            {
                MessageKey = notification.EventId.ToString("D"),
                HandlerName = nameof(SingleConsumerInboxAndNoticeHandler)
            });
            await db.SaveChangesAsync(cancellationToken);

            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            string key = notification.EventId.ToString("D");
            if (await db.BookingNotices.AnyAsync(n => n.EventKey == key, cancellationToken))
            {
                return;
            }

            db.BookingNotices.Add(new BookingNoticeRow { EventKey = key, Summary = notification.Code });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class ThreeEventTypePipelineStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<PipelineTestDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<INotificationHandler<EventAlpha>, PipelineIdempotentAlphaConsumer>();
            services.AddScoped<INotificationHandler<EventBeta>, PipelineDupInsertBetaConsumer>();
            services.AddScoped<INotificationHandler<EventGamma>, PipelineDupUpdateGammaConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class SingleConsumerInboxOnlyStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<PipelineTestDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<INotificationHandler<EventAlpha>, InboxOnlyPipelineConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class SingleConsumerInboxPlusBusinessStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<PipelineTestDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<INotificationHandler<EventAlpha>, SingleConsumerInboxAndNoticeHandler>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }
}
