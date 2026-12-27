using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave19ConsumerMsec311AndSeedTests
{
    // =========================================================================
    // C2: BootstrappedPoisonPill MSEC311 Severity, Bus-Aware Message,
    //     TopAppFrame, NullContractFields, BusRetryPolicy, Headers, PayloadJson
    // =========================================================================

    [Fact]
    public async Task C2_BootstrappedPoisonPill_NullSnapshotWithDurableBoundedRetryBus_EmitsLowSeverityWithRichEvidence()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W19-A";
        const string tenantBCode = "TENANT-W19-B";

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

        using MuonroiSecurityWebAppFactory<Wave19DurableBusPoisonStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave19C2DurableBusApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        MSecurityFinding finding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(Wave19NullableSnapshotConsumer), StringComparison.Ordinal)).Subject;

        // Durable inbox + bounded retry (FailedRetryCount=50, IntervalSec=60) + ValidEvent succeeds -> Low severity
        finding.Severity.Should().Be(MSecuritySeverity.Low);
        finding.Message.Should().NotContain("Kafka/RabbitMQ partition stall");
        finding.Message.Should().NotContain("Kafka partition stall");
        finding.Message.Should().Contain("DurableStoreBoundedRetry(FailedRetryCount=50, IntervalSec=60)");
        finding.Message.Should().Contain(nameof(Wave19NullableSnapshotConsumer));

        finding.Evidence.Should().NotBeNullOrWhiteSpace();
        string evidence = finding.Evidence!;
        evidence.Should().Contain("Probe=BootstrappedPoisonPill;");
        evidence.Should().Contain($"EventType={typeof(Wave19SnapshotEvent).FullName};");
        string expectedNestedTypeFramePrefix = typeof(Wave19NullableSnapshotConsumer).FullName!.Replace('+', '.');
        evidence.Should().Contain($"TopAppFrame={expectedNestedTypeFramePrefix}.Handle(Wave19ConsumerMsec311AndSeedTests.cs:");
        evidence.Should().Contain("NullContractFields=Snapshot;");
        evidence.Should().Contain("BusRetryPolicy=DurableStoreBoundedRetry(FailedRetryCount=50, IntervalSec=60);");
        evidence.Should().Contain("Headers=[");
        evidence.Should().Contain("x-tenant-id=");
        evidence.Should().Contain("PayloadJson={");
        evidence.Should().Contain("\"Snapshot\":null");

        SecurityAsyncSurfaceRecord surface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave19NullableSnapshotConsumer)).Subject;
        surface.PhaseOutcomes.Should().NotBeNull();
        surface.PhaseOutcomes!.Should().ContainSingle(p => p.Phase == "BootstrappedPoisonPill" && p.Outcome == "Crashed");
        surface.PhaseOutcomes!.Should().ContainSingle(p => p.Phase == "ValidEvent" && p.Outcome == "Completed" && p.SqlWrites >= 1);
    }

    [Fact]
    public async Task C2_BootstrappedPoisonPill_UnknownRetryPolicy_EmitsMediumSeverityWithoutAssumingKafkaStall()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W19-A";
        const string tenantBCode = "TENANT-W19-B";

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

        using MuonroiSecurityWebAppFactory<Wave19UnboundedBusPoisonStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave19C2UnboundedBusApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        MSecurityFinding finding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(Wave19NullableSnapshotConsumer), StringComparison.Ordinal)).Subject;

        finding.Severity.Should().Be(MSecuritySeverity.Medium);
        finding.Message.Should().NotContain("Kafka/RabbitMQ partition stall");
        finding.Evidence.Should().Contain("BusRetryPolicy=UnknownRetryPolicy;");
        finding.Evidence.Should().Contain("NullContractFields=Snapshot;");
    }

    // =========================================================================
    // C2 Write-Table Transparency: PhaseOutcomes.Details includes WriteTables=[...]
    // =========================================================================

    [Fact]
    public async Task C2_PhaseOutcomes_IncludeWriteTablesForPhasesWithSqlWrites()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W19-A";
        const string tenantBCode = "TENANT-W19-B";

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

        using MuonroiSecurityWebAppFactory<Wave19WriteTablesStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave19C2WriteTablesApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord surface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave19BusTableWriterConsumer)).Subject;

        surface.PhaseOutcomes.Should().NotBeNull();
        IReadOnlyList<SecurityAsyncPhaseOutcome> phases = surface.PhaseOutcomes!;

        SecurityAsyncPhaseOutcome bsPoison = phases.Should().ContainSingle(p => p.Phase == "BootstrappedPoisonPill").Subject;
        bsPoison.SqlWrites.Should().Be(0);
        bsPoison.Details.Should().NotBeNullOrWhiteSpace();
        bsPoison.Details.Should().Contain("WriteTables=[");
        bsPoison.Details.Should().Contain("bus_infra.Published");
        bsPoison.Details.Should().Contain("InfraBusWritesOnly=True");
        bsPoison.Details.Should().Contain("PassiveReason=PerMessagePipelineWrite");

        SecurityAsyncPhaseOutcome validPhase = phases.Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        validPhase.SqlWrites.Should().BeGreaterThan(0);
        validPhase.Details.Should().NotBeNullOrWhiteSpace();
        validPhase.Details.Should().Contain("WriteTables=[");
        validPhase.Details.Should().Contain("bus_infra.Published");
        validPhase.Details.Should().Contain("WorkItems");
        validPhase.Details.Should().Contain("BusinessWriteTables=[WorkItems]");
        validPhase.Details.Should().Contain("InfraWriteTables=[bus_infra.Published]");
        validPhase.Details.Should().Contain("PassiveReason=PerMessagePipelineWrite");
    }

    // =========================================================================
    // C3: Actionable Consumer Reproducer in reproduce.sh, reproduce.http, HTML
    // =========================================================================

    [Fact]
    public void C3_ReproducerWriter_RendersActionableConsumerReproducerInShellHttpAndHtml()
    {
        MSecurityFinding consumerFinding = new()
        {
            RuleId = MSecurityRuleIds.MSEC311,
            Severity = MSecuritySeverity.Low,
            CweId = "CWE-755",
            EndpointId = "EVENT SampleApprovalConsumer<SampleApprovalEvent>",
            LocationType = "SampleApp.Consumers.SampleApprovalConsumer",
            LocationMember = "HandleAsync",
            IsRuntimeFinding = true,
            Message = "Event consumer 'SampleApprovalConsumer' threw unhandled NullReferenceException on contract-nullable/poison payload at SampleApp.Consumers.SampleApprovalConsumer.HandleAsync(SampleApprovalConsumer.cs:68).",
            Evidence = "Probe=BootstrappedPoisonPill; EventType=SampleApp.Contracts.SampleApprovalEvent; TopAppFrame=SampleApp.Consumers.SampleApprovalConsumer.HandleAsync(SampleApprovalConsumer.cs:68); NullContractFields=Snapshot; BusRetryPolicy=DurableStoreBoundedRetry(FailedRetryCount=50, IntervalSec=60); Headers=[message-id=00000000-0000-4000-8000-000000000001, x-tenant-id=tenant-a, group=sample-bus]; PayloadJson={\"EventId\":\"00000000-0000-0000-0000-000000000000\",\"Snapshot\":null,\"Code\":\"__MUONROI_TAINT_event__?__msec_inj=1\"}; Exception=System.NullReferenceException: Object reference not set to an instance of an object."
        };

        MSecurityAuditReport report = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Low,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave19C3ConsumerReproApp" },
            Findings = [consumerFinding]
        };

        SecurityFindingReproducerWriter writer = new();
        string curlScript = writer.BuildCurlScript(report, "http://localhost:5090");
        string httpFile = writer.BuildHttpFile(report, "http://localhost:5090");

        HtmlExecutiveReportWriter htmlWriter = new();
        string html = htmlWriter.BuildHtml(report);

        // reproduce.sh checks
        curlScript.Should().Contain("# Handler: SampleApp.Consumers.SampleApprovalConsumer.HandleAsync");
        curlScript.Should().Contain("# EventType: SampleApp.Contracts.SampleApprovalEvent");
        curlScript.Should().Contain("# TopAppFrame: SampleApp.Consumers.SampleApprovalConsumer.HandleAsync(SampleApprovalConsumer.cs:68)");
        curlScript.Should().Contain("# NullContractFields: Snapshot");
        curlScript.Should().Contain("# BusRetryPolicy: DurableStoreBoundedRetry(FailedRetryCount=50, IntervalSec=60)");
        curlScript.Should().Contain("# Headers: [message-id=00000000-0000-4000-8000-000000000001, x-tenant-id=tenant-a, group=sample-bus]");
        curlScript.Should().Contain("# PayloadJson: {\"EventId\":\"00000000-0000-0000-0000-000000000000\",\"Snapshot\":null,\"Code\":\"__MUONROI_TAINT_event__?__msec_inj=1\"}");

        // reproduce.http checks
        httpFile.Should().Contain("# Handler: SampleApp.Consumers.SampleApprovalConsumer.HandleAsync");
        httpFile.Should().Contain("# EventType: SampleApp.Contracts.SampleApprovalEvent");
        httpFile.Should().Contain("# TopAppFrame: SampleApp.Consumers.SampleApprovalConsumer.HandleAsync(SampleApprovalConsumer.cs:68)");
        httpFile.Should().Contain("# NullContractFields: Snapshot");
        httpFile.Should().Contain("# BusRetryPolicy: DurableStoreBoundedRetry(FailedRetryCount=50, IntervalSec=60)");
        httpFile.Should().Contain("# Headers: [message-id=00000000-0000-4000-8000-000000000001, x-tenant-id=tenant-a, group=sample-bus]");
        httpFile.Should().Contain("# PayloadJson:");
        httpFile.Should().Contain("{\"EventId\":\"00000000-0000-0000-0000-000000000000\",\"Snapshot\":null,\"Code\":\"__MUONROI_TAINT_event__?__msec_inj=1\"}");

        // HTML executive report single-finding reproducer checks
        html.Should().Contain("SampleApp.Consumers.SampleApprovalConsumer.HandleAsync(SampleApprovalConsumer.cs:68)");
        html.Should().Contain("NullContractFields: Snapshot");
        html.Should().Contain("PayloadJson:");
    }

    // =========================================================================
    // C4: Consumer ValidSample Uses context.UserAId & Auto-Harvested PENDING DB ID
    // =========================================================================

    [Fact]
    public async Task C4_ConsumerValidSample_InjectsUserAIdAndAutoHarvestsPendingEntityIdOverAccepted()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        Guid userAGuid = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        Guid acceptedPortCallId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        Guid deletedPendingPortCallId = Guid.Parse("44444444-4444-4444-8444-444444444444");
        Guid tenantBPendingPortCallId = Guid.Parse("55555555-5555-4555-8555-555555555555");
        Guid actionablePendingPortCallId = Guid.Parse("66666666-6666-4666-8666-666666666666");
        const string tenantACode = "TENANT-W19-A";
        const string tenantBCode = "TENANT-W19-B";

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

        using MuonroiSecurityWebAppFactory<Wave19SeededHarvestStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        // Seed rows directly in Tenant-A DB: ACCEPTED row first, soft-deleted PENDING row second,
        // Tenant-B PENDING row third, and actionable Tenant-A PENDING row fourth.
        await using (AsyncServiceScope seedScope = factory.Services.CreateAsyncScope())
        {
            Wave19TenantContext tc = seedScope.ServiceProvider.GetRequiredService<Wave19TenantContext>();
            tc.TenantId = tenantAGuid.ToString("D");
            tc.TenantIdentifier = tenantACode;

            Wave19SeededDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave19SeededDbContext>();
            db.PortCalls.AddRange(
                new Wave19PortCall
                {
                    Id = acceptedPortCallId,
                    TenantId = tenantAGuid.ToString("D"),
                    Status = "ACCEPTED",
                    IsDeleted = false
                },
                new Wave19PortCall
                {
                    Id = deletedPendingPortCallId,
                    TenantId = tenantAGuid.ToString("D"),
                    Status = "PENDING",
                    IsDeleted = true
                },
                new Wave19PortCall
                {
                    Id = tenantBPendingPortCallId,
                    TenantId = tenantBCode,
                    Status = "PENDING",
                    IsDeleted = false
                },
                new Wave19PortCall
                {
                    Id = actionablePendingPortCallId,
                    TenantId = tenantAGuid.ToString("D"),
                    Status = "PENDING",
                    IsDeleted = false
                });
            await db.SaveChangesAsync();
        }

        // Deliberately do NOT pre-populate SeededEntityIds on context or hostContext.Properties!
        factory.Properties.ContainsKey("Muonroi.SecurityTesting.SeededEntityIds").Should().BeFalse();

        Wave19ApprovalAuditStore auditStore = factory.Services.GetRequiredService<Wave19ApprovalAuditStore>();
        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave19C4SeedHarvestApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode,
            UserAId = userAGuid.ToString("D")
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        // 1. Auto-harvest published seeded IDs into hostContext.Properties
        factory.Properties.Should().ContainKey("Muonroi.SecurityTesting.SeededEntityIds");
        IReadOnlyDictionary<string, string>? publishedIds = factory.Properties["Muonroi.SecurityTesting.SeededEntityIds"]
            as IReadOnlyDictionary<string, string>;
        publishedIds.Should().NotBeNull();
        publishedIds!.Values.Should().Contain(actionablePendingPortCallId.ToString("D"));

        // 2. Consumer ValidSample received context.UserAId for ApprovedBy & RecipientUserId AND the PENDING PortCallId
        auditStore.ProcessedEvents.Should().ContainSingle();
        Wave19PortCallApprovalEvent processed = auditStore.ProcessedEvents[0];
        processed.PortCallId.Should().Be(actionablePendingPortCallId);
        processed.ApprovedBy.Should().Be(userAGuid);
        processed.RecipientUserId.Should().Be(userAGuid);

        // 3. Consumer executed real business logic (updated PortCall + created notification for UserA)
        SecurityAsyncSurfaceRecord surface = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave19PortCallApprovalConsumer)).Subject;
        surface.PhaseOutcomes.Should().NotBeNull();
        SecurityAsyncPhaseOutcome validPhase = surface.PhaseOutcomes!.Should().ContainSingle(p => p.Phase == "ValidEvent").Subject;
        validPhase.Outcome.Should().Be("Completed");
        validPhase.SqlWrites.Should().BeGreaterThanOrEqualTo(1);
        validPhase.Details.Should().Contain("WriteTables=[");

        await using AsyncServiceScope verifyScope = factory.Services.CreateAsyncScope();
        Wave19TenantContext verifyTc = verifyScope.ServiceProvider.GetRequiredService<Wave19TenantContext>();
        verifyTc.TenantId = tenantAGuid.ToString("D");
        verifyTc.TenantIdentifier = tenantACode;

        Wave19SeededDbContext verifyDb = verifyScope.ServiceProvider.GetRequiredService<Wave19SeededDbContext>();
        Wave19PortCall? updatedPortCall = await verifyDb.PortCalls.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == actionablePendingPortCallId);
        updatedPortCall.Should().NotBeNull();
        updatedPortCall!.Status.Should().Be("APPROVED");
        updatedPortCall.ApprovedBy.Should().Be(userAGuid);

        Wave19Notification? createdNotification = await verifyDb.Notifications.AsNoTracking()
            .FirstOrDefaultAsync(n => n.PortCallId == actionablePendingPortCallId);
        createdNotification.Should().NotBeNull();
        createdNotification!.RecipientUserId.Should().Be(userAGuid);
    }

    // =========================================================================
    // Generic Test Fixtures
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public interface IInbox
    {
        Task<bool> TryStartAsync(string messageKey, CancellationToken cancellationToken);
    }

    public sealed class Wave19DurableInbox : IInbox
    {
        public Task<bool> TryStartAsync(string messageKey, CancellationToken cancellationToken)
            => Task.FromResult(true);
    }

    public sealed class Wave19EventBusOptions
    {
        public int FailedRetryCount { get; set; } = 50;

        public int FailedRetryInterval { get; set; } = 60;
    }

    public sealed class Wave19TenantContext
    {
        public string? TenantId { get; set; }

        public string? TenantIdentifier { get; set; }
    }

    public sealed class Wave19TenantAccessor(Wave19TenantContext tenantContext)
    {
        public string ActiveTenantId { get; } = !string.IsNullOrWhiteSpace(tenantContext.TenantId)
            ? tenantContext.TenantId
            : throw new InvalidOperationException("Database connection string is missing for tenant 'Unknown'.");
    }

    public sealed class Wave19WorkItem
    {
        public int Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string EventKey { get; set; } = string.Empty;

        public string Summary { get; set; } = string.Empty;
    }

    public sealed class Wave19ConsumerDbContext(DbContextOptions<Wave19ConsumerDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave19WorkItem> WorkItems => Set<Wave19WorkItem>();
    }

    public sealed class Wave19SnapshotPayload
    {
        public string Code { get; set; } = string.Empty;
    }

    public sealed class Wave19SnapshotEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public Wave19SnapshotPayload? Snapshot { get; set; }
    }

    public interface IIntegrationEventHandler<in TEvent>
    {
        Task Handle(TEvent notification, CancellationToken cancellationToken);
    }

    public sealed class Wave19NullableSnapshotConsumer(
        Wave19TenantAccessor tenantAccessor,
        Wave19ConsumerDbContext db) : IIntegrationEventHandler<Wave19SnapshotEvent>
    {
        public async Task Handle(Wave19SnapshotEvent notification, CancellationToken cancellationToken)
        {
            // Dereferences nullable Snapshot directly (crashes on BootstrappedPoisonPill where Snapshot is null,
            // succeeds on ValidEvent where Snapshot is populated).
            string snapshotCode = notification.Snapshot!.Code;

            string key = notification.EventId.ToString("D");
            if (await db.WorkItems.AnyAsync(w => w.EventKey == key, cancellationToken))
            {
                return;
            }

            db.WorkItems.Add(new Wave19WorkItem
            {
                TenantId = tenantAccessor.ActiveTenantId,
                EventKey = key,
                Summary = snapshotCode
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave19DurableBusPoisonStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.Configure<Wave19EventBusOptions>(o =>
            {
                o.FailedRetryCount = 50;
                o.FailedRetryInterval = 60;
            });
            services.AddScoped<IInbox, Wave19DurableInbox>();
            services.AddDbContext<Wave19ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave19TenantContext>();
            services.AddScoped<Wave19TenantAccessor>();
            services.AddScoped<IIntegrationEventHandler<Wave19SnapshotEvent>, Wave19NullableSnapshotConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave19UnboundedBusPoisonStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave19ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave19TenantContext>();
            services.AddScoped<Wave19TenantAccessor>();
            services.AddScoped<IIntegrationEventHandler<Wave19SnapshotEvent>, Wave19NullableSnapshotConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave19BusWriteEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public string Label { get; set; } = string.Empty;
    }

    public sealed class Wave19BusTableWriterConsumer(
        Wave19TenantAccessor tenantAccessor,
        Wave19ConsumerDbContext db) : INotificationHandler<Wave19BusWriteEvent>
    {
        public async Task Handle(Wave19BusWriteEvent notification, CancellationToken cancellationToken)
        {
            // Ensure an attached SQLite schema named bus_infra with a Published table exists so we prove schema.Table extraction
            try
            {
                await db.Database.ExecuteSqlRawAsync("ATTACH DATABASE ':memory:' AS bus_infra;", cancellationToken);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                // Already attached on the shared in-memory connection; log at debug trace level for diagnostics.
                System.Diagnostics.Trace.WriteLine($"[Wave19BusTableWriterConsumer] ATTACH bus_infra skipped: {ex.Message}");
            }

            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS bus_infra.Published (Id TEXT NOT NULL, Body TEXT NOT NULL);",
                cancellationToken);

            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [bus_infra].[Published] (Id, Body) VALUES ({0}, {1});",
                [notification.EventId.ToString("D"), notification.Label],
                cancellationToken);

            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            string key = notification.EventId.ToString("D");
            if (await db.WorkItems.AnyAsync(w => w.EventKey == key, cancellationToken))
            {
                return;
            }

            db.WorkItems.Add(new Wave19WorkItem
            {
                TenantId = tenantAccessor.ActiveTenantId,
                EventKey = key,
                Summary = notification.Label
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave19WriteTablesStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave19ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave19TenantContext>();
            services.AddScoped<Wave19TenantAccessor>();
            services.AddScoped<INotificationHandler<Wave19BusWriteEvent>, Wave19BusTableWriterConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave19PortCall
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Status { get; set; } = "PENDING";

        public bool IsDeleted { get; set; }

        public Guid? ApprovedBy { get; set; }
    }

    public sealed class Wave19Notification
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public Guid PortCallId { get; set; }

        public Guid RecipientUserId { get; set; }
    }

    public sealed class Wave19SeededDbContext(DbContextOptions<Wave19SeededDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave19PortCall> PortCalls => Set<Wave19PortCall>();

        public DbSet<Wave19Notification> Notifications => Set<Wave19Notification>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Wave19PortCall>().ToTable("PortCalls");
            modelBuilder.Entity<Wave19Notification>().ToTable("Notifications");
        }
    }

    public sealed class Wave19PortCallApprovalEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public Guid PortCallId { get; set; }

        public Guid ApprovedBy { get; set; }

        public Guid RecipientUserId { get; set; }
    }

    public sealed class Wave19ApprovalAuditStore
    {
        public List<Wave19PortCallApprovalEvent> ProcessedEvents { get; } = [];
    }

    public sealed class Wave19PortCallApprovalConsumer(
        Wave19TenantAccessor tenantAccessor,
        Wave19SeededDbContext db,
        Wave19ApprovalAuditStore auditStore) : INotificationHandler<Wave19PortCallApprovalEvent>
    {
        public async Task Handle(Wave19PortCallApprovalEvent notification, CancellationToken cancellationToken)
        {
            if (notification.EventId == Guid.Empty || notification.PortCallId == Guid.Empty)
            {
                return;
            }

            if (!string.Equals(notification.TenantId.ToString("D"), tenantAccessor.ActiveTenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Cross-tenant approval rejected.");
            }

            Wave19PortCall? portCall = await db.PortCalls
                .FirstOrDefaultAsync(
                    p => p.Id == notification.PortCallId
                         && p.TenantId == tenantAccessor.ActiveTenantId
                         && !p.IsDeleted,
                    cancellationToken);

            if (portCall is null || !string.Equals(portCall.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            portCall.Status = "APPROVED";
            portCall.ApprovedBy = notification.ApprovedBy;

            db.Notifications.Add(new Wave19Notification
            {
                Id = Guid.NewGuid(),
                TenantId = tenantAccessor.ActiveTenantId,
                PortCallId = portCall.Id,
                RecipientUserId = notification.RecipientUserId
            });

            await db.SaveChangesAsync(cancellationToken);
            auditStore.ProcessedEvents.Add(notification);
        }
    }

    public sealed class Wave19SeededHarvestStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<Wave19ApprovalAuditStore>();
            services.AddDbContext<Wave19SeededDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave19TenantContext>();
            services.AddScoped<Wave19TenantAccessor>();
            services.AddScoped<INotificationHandler<Wave19PortCallApprovalEvent>, Wave19PortCallApprovalConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }
}
