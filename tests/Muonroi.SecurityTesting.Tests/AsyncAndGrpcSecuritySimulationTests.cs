using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class AsyncAndGrpcSecuritySimulationTests
{
    [Fact]
    public async Task GrpcServerSimulation_DetectsUnauthenticatedAccessAndInternalCrash_WithZeroFpOnHardenedMethod()
    {
        using MuonroiSecurityWebAppFactory<GrpcAuditFixtureStartup> factory = new(new MuonroiSecurityTestOptions
        {
            EnableDeepRuntimeSimulation = true,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        });

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, factory.SecurityOptions);

        // 1. Vulnerable unauthenticated gRPC service on in-process TestServer must trigger 1 consolidated MSEC309 Medium
        //    with explicit ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed (Wave 22 H2)
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC309
            && f.Severity == MSecuritySeverity.Medium
            && f.EndpointId == "GRPC /acme.orders.v1.OrderGrpc/*"
            && f.Evidence != null
            && f.Evidence.Contains("AnonymousOkRpcs=[GetOrder]", StringComparison.Ordinal)
            && f.Evidence.Contains("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed", StringComparison.Ordinal));

        // 2. Vulnerable crashing gRPC method leaking stack trace must trigger MSEC310 High with LeakedStackTrace=True (Wave 22 H4)
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC310
            && f.Severity == MSecuritySeverity.High
            && f.EndpointId == "GRPC /acme.orders.v1.OrderGrpc/CrashWithLeak"
            && f.Evidence != null
            && f.Evidence.Contains("LeakedStackTrace=True", StringComparison.Ordinal)
            && f.Evidence.Contains("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed", StringComparison.Ordinal));

        // 3. Hardened gRPC method returning UNAUTHENTICATED (16) and INVALID_ARGUMENT (3) must have 0 findings
        Assert.DoesNotContain(report.Findings, f =>
            (f.RuleId == MSecurityRuleIds.MSEC309 || f.RuleId == MSecurityRuleIds.MSEC310)
            && (f.EndpointId == "GRPC /acme.orders.v1.OrderGrpc/HardenedProtected"
                || (f.Evidence != null && f.Evidence.Contains("HardenedProtected", StringComparison.Ordinal))));

        // 4. Reproducer, SARIF, and HTML must render GRPC findings cleanly
        SecurityFindingReproducerWriter reproWriter = new();
        string curlScript = reproWriter.BuildCurlScript(report);
        Assert.Contains("grpcurl -plaintext", curlScript, StringComparison.Ordinal);

        HtmlExecutiveReportWriter htmlWriter = new();
        string html = htmlWriter.BuildHtml(report);
        Assert.Contains("MSEC309", html, StringComparison.Ordinal);
        Assert.Contains("MSEC310", html, StringComparison.Ordinal);

        SarifReportWriter sarifWriter = new();
        string sarif = sarifWriter.Serialize(report);
        Assert.Contains("MSEC309", sarif, StringComparison.Ordinal);
        Assert.Contains("MSEC310", sarif, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EventConsumerSimulation_DetectsPoisonPillCrashUnscopedTenantAndMissingIdempotency_WithZeroFpOnHardenedConsumer()
    {
        using MuonroiSecurityWebAppFactory<EventConsumerFixtureStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableDeepRuntimeSimulation = true,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = false,
            EnableEventConsumerSimulation = true,
            EnableBackgroundJobSimulation = false
        });

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, factory.SecurityOptions);

        // 1. Poison-pill NullReferenceException crash -> MSEC311 High
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(PoisonPillCrashingHandler), StringComparison.Ordinal));

        // 2. Non-idempotent MassTransit-style IConsumer<T> duplicating INSERT on redelivery -> MSEC312 High
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC312
            && f.Severity == MSecuritySeverity.High
            && f.EndpointId.Contains(nameof(DuplicateInsertConsumer), StringComparison.Ordinal));

        // 3. Unscoped cross-tenant UPDATE without TenantId filter -> MSEC311 High
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC311
            && f.EndpointId.Contains(nameof(UnscopedTenantEventConsumer), StringComparison.Ordinal)
            && f.Evidence != null
            && f.Evidence.Contains("TenantIsolation", StringComparison.Ordinal));

        // 3b. Attribute-decorated CAP/EventBus subscriber ([EventSubscribe]) duplicating INSERT -> MSEC312 High
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC312
            && f.EndpointId.Contains(nameof(AttributeTopicSubscriber), StringComparison.Ordinal));

        // 4. Hardened idempotent consumer must produce 0 MSEC311/MSEC312 findings
        Assert.DoesNotContain(report.Findings, f =>
            (f.RuleId == MSecurityRuleIds.MSEC311 || f.RuleId == MSecurityRuleIds.MSEC312)
            && f.EndpointId.Contains(nameof(HardenedIdempotentOrderHandler), StringComparison.Ordinal));
    }

    [Fact]
    public async Task BackgroundJobSimulation_DetectsAmbientCrashCrossTenantMutationAndNonIdempotency_WithZeroFpOnHardenedJob()
    {
        using MuonroiSecurityWebAppFactory<BackgroundJobFixtureStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            AutoVirtualizeExternalDependencies = true,
            EnableDeepRuntimeSimulation = true,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = false,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = true
        });

        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, factory.SecurityOptions);

        // 1. Ambient-free HttpContext crash -> MSEC313 High
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC313
            && f.EndpointId == $"JOB {nameof(HttpContextDependentSyncJob)}"
            && f.Evidence != null
            && f.Evidence.Contains("AmbientFreeExecution", StringComparison.Ordinal));

        // 2. Unscoped cross-tenant UPDATE on multi-tenant table -> MSEC313 High
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC313
            && f.EndpointId == $"JOB {nameof(UnscopedCrossTenantCleanupJob)}"
            && f.Evidence != null
            && f.Evidence.Contains("CrossTenantJobMutation", StringComparison.Ordinal));

        // 3. Non-idempotent Quartz-style IJob duplicating business INSERTs across consecutive triggers -> MSEC313 High
        Assert.Contains(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC313
            && f.EndpointId == $"JOB {nameof(NonIdempotentBillingQuartzJob)}"
            && f.Evidence != null
            && f.Evidence.Contains("DuplicateJobTrigger", StringComparison.Ordinal));

        // 4. Hardened idempotent tenant-scoped job must have 0 MSEC313 findings
        Assert.DoesNotContain(report.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC313
            && f.EndpointId == $"JOB {nameof(HardenedScopedRetentionJob)}");
    }

    [Fact]
    public void HasBlockingFailures_DoesNotBlockOnInfoOnlyFindings_AndRespectsMinimumBlockingSeverity()
    {
        MSecurityAuditReport infoOnlyReport = new()
        {
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC304,
                    Severity = MSecuritySeverity.Info,
                    EndpointId = "GET /api/demo",
                    Message = "Informational REST contract advisory."
                }
            ]
        };

        Assert.False(infoOnlyReport.HasBlockingFailures);

        MSecurityAuditReport lowReport = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.High,
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC307,
                    Severity = MSecuritySeverity.Low,
                    EndpointId = "GET /api/demo",
                    Message = "Downstream sandbox advisory."
                }
            ]
        };

        Assert.False(lowReport.HasBlockingFailures);

        lowReport.MinimumBlockingSeverity = MSecuritySeverity.Low;
        Assert.True(lowReport.HasBlockingFailures);
    }

    [Fact]
    public void BuildContainerConnectionStringOverrides_RewritesRelationalAndPerTenantKeys_PreservesNonRelationalKeys()
    {
        Microsoft.Extensions.Configuration.IConfigurationRoot config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OrdersDb"] = "Server=prod-sql;Database=Orders;",
                ["MultiTenancy:Stores:Config:Tenants:0:ConnectionString"] = "Server=prod-sql;Database=TenantA;",
                ["MultiTenancy:Stores:Config:Tenants:1:ConnectionString"] = "Server=prod-sql;Database=TenantB;",
                ["Redis:ConnectionString"] = "localhost:6379",
                ["Kafka:ConnectionString"] = "localhost:9092"
            })
            .Build();

        const string containerConn = "Server=127.0.0.1,14330;Database=master;";
        Dictionary<string, string?> overrides = MuonroiSecurityWebAppFactory<GrpcAuditFixtureStartup>
            .BuildContainerConnectionStringOverrides(config, containerConn, "SqlServer");

        Assert.Equal(containerConn, overrides["ConnectionStrings:DefaultConnection"]);
        Assert.Contains("127.0.0.1,14330", overrides["ConnectionStrings:OrdersDb"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Database=Orders", overrides["ConnectionStrings:OrdersDb"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("127.0.0.1,14330", overrides["MultiTenancy:Stores:Config:Tenants:0:ConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Database=TenantA", overrides["MultiTenancy:Stores:Config:Tenants:0:ConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("127.0.0.1,14330", overrides["MultiTenancy:Stores:Config:Tenants:1:ConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Database=TenantB", overrides["MultiTenancy:Stores:Config:Tenants:1:ConnectionString"], StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(
            overrides["MultiTenancy:Stores:Config:Tenants:0:ConnectionString"],
            overrides["MultiTenancy:Stores:Config:Tenants:1:ConnectionString"]);
        Assert.False(overrides.ContainsKey("Redis:ConnectionString"));
        Assert.False(overrides.ContainsKey("Kafka:ConnectionString"));
    }

    // =========================================================================
    // Fixture 1: Synthetic gRPC Server Metadata & Endpoints (zero Grpc pkg dep)
    // =========================================================================

    public sealed class GrpcMethodMetadata(Type serviceType, object method)
    {
        public Type ServiceType { get; } = serviceType;
        public object Method { get; } = method;
    }

    public sealed class FakeGrpcMethod<TReq, TRes>(string serviceName, string name)
    {
        public string ServiceName { get; } = serviceName;
        public string Name { get; } = name;
        public string FullName => $"/{ServiceName}/{Name}";
        public string Type => "Unary";
    }

    public sealed class FakeGrpcRequest
    {
        public string OrderId { get; set; } = string.Empty;
        public int Quantity { get; set; }
    }

    public sealed class FakeGrpcResponse;

    public sealed class OrderGrpcService
    {
        public Task GetOrder() => Task.CompletedTask;
        public Task CrashWithLeak() => Task.CompletedTask;
        public Task HardenedProtected() => Task.CompletedTask;
    }

    public sealed class GrpcAuditFixtureStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                // Vulnerable 1: Unauthenticated gRPC method returning grpc-status: 0
                endpoints.MapPost("/acme.orders.v1.OrderGrpc/GetOrder", async ctx =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "0";
                    await ctx.Response.Body.WriteAsync(new byte[] { 0, 0, 0, 0, 0 });
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(OrderGrpcService),
                    new FakeGrpcMethod<FakeGrpcRequest, FakeGrpcResponse>("acme.orders.v1.OrderGrpc", "GetOrder")));

                // Vulnerable 2: Public gRPC method that leaks stack trace on empty/fuzzed frame
                endpoints.MapPost("/acme.orders.v1.OrderGrpc/CrashWithLeak", ctx =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "13";
                    ctx.Response.Headers["grpc-message"] = Uri.EscapeDataString("System.NullReferenceException: Object reference not set at OrderGrpcService.cs:line 42");
                    return Task.CompletedTask;
                }).WithMetadata(
                    new AllowAnonymousAttribute(),
                    new GrpcMethodMetadata(
                        typeof(OrderGrpcService),
                        new FakeGrpcMethod<FakeGrpcRequest, FakeGrpcResponse>("acme.orders.v1.OrderGrpc", "CrashWithLeak")));

                // Hardened: Enforces server-side gRPC interceptor auth (UNAUTHENTICATED 16) and validates input (INVALID_ARGUMENT 3)
                endpoints.MapPost("/acme.orders.v1.OrderGrpc/HardenedProtected", ctx =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    if (!ctx.Request.Headers.TryGetValue("Authorization", out Microsoft.Extensions.Primitives.StringValues auth)
                        || string.IsNullOrWhiteSpace(auth.ToString())
                        || auth.ToString().Contains("invalid", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Response.Headers["grpc-status"] = "16";
                        ctx.Response.Headers["grpc-message"] = "Unauthenticated";
                        return Task.CompletedTask;
                    }

                    ctx.Response.Headers["grpc-status"] = "3";
                    ctx.Response.Headers["grpc-message"] = "Invalid argument";
                    return Task.CompletedTask;
                }).WithMetadata(
                    new GrpcMethodMetadata(
                        typeof(OrderGrpcService),
                        new FakeGrpcMethod<FakeGrpcRequest, FakeGrpcResponse>("acme.orders.v1.OrderGrpc", "HardenedProtected")));
            });
        }
    }

    // =========================================================================
    // Fixture 2: Event & Queue Consumers (MediatR-style & MassTransit-style)
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public interface ConsumeContext<out TMessage> where TMessage : class
    {
        TMessage Message { get; }
        Guid? MessageId { get; }
        CancellationToken CancellationToken { get; }
    }

    public interface IConsumer<in TMessage> where TMessage : class
    {
        Task Consume(ConsumeContext<TMessage> context);
    }

    public sealed class AsyncAuditDbContext(DbContextOptions<AsyncAuditDbContext> options) : DbContext(options)
    {
        public DbSet<LedgerEntryEntity> LedgerEntries => Set<LedgerEntryEntity>();
        public DbSet<ProcessedEventEntity> ProcessedEvents => Set<ProcessedEventEntity>();
    }

    public sealed class LedgerEntryEntity
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
        public decimal Amount { get; set; }
    }

    public sealed class ProcessedEventEntity
    {
        public int Id { get; set; }
        public Guid EventId { get; set; }
    }

    public sealed class PoisonOrderEvent
    {
        public Guid EventId { get; set; }
        public string? OrderCode { get; set; }
    }

    public sealed class BillingChargedEvent
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public decimal Amount { get; set; }
    }

    public sealed class TenantResetEvent
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
    }

    public sealed class HardenedOrderEvent
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string? OrderCode { get; set; }
    }

    public sealed class PoisonPillCrashingHandler : INotificationHandler<PoisonOrderEvent>
    {
        public Task Handle(PoisonOrderEvent notification, CancellationToken cancellationToken)
        {
            // Bug: assumes OrderCode is non-empty and has length >= 50 without validation
            if (string.IsNullOrEmpty(notification.OrderCode) || notification.OrderCode.Contains("__MUONROI_TAINT_", StringComparison.Ordinal))
            {
                string? missing = null;
                _ = missing!.Length;
            }

            return Task.CompletedTask;
        }
    }

    public sealed class DuplicateInsertConsumer(AsyncAuditDbContext db) : IConsumer<BillingChargedEvent>
    {
        public async Task Consume(ConsumeContext<BillingChargedEvent> context)
        {
            if (context.Message.Amount <= 0)
            {
                return;
            }

            // Bug: no EventId deduplication -> redelivering inserts duplicate rows!
            db.LedgerEntries.Add(new LedgerEntryEntity
            {
                TenantId = context.Message.TenantId,
                Reference = context.MessageId?.ToString("D") ?? "none",
                Amount = context.Message.Amount
            });
            await db.SaveChangesAsync(context.CancellationToken);
        }
    }

    public sealed class UnscopedTenantEventConsumer(AsyncAuditDbContext db) : IConsumer<TenantResetEvent>
    {
        public async Task Consume(ConsumeContext<TenantResetEvent> context)
        {
            if (string.IsNullOrWhiteSpace(context.Message.TenantId))
            {
                return;
            }

            // Bug: raw UPDATE on multi-tenant table LedgerEntries without WHERE TenantId!
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE LedgerEntries SET Amount = 0 WHERE Amount >= 0",
                context.CancellationToken);
        }
    }

    public sealed class HardenedIdempotentOrderHandler(AsyncAuditDbContext db) : INotificationHandler<HardenedOrderEvent>
    {
        public async Task Handle(HardenedOrderEvent notification, CancellationToken cancellationToken)
        {
            if (notification.EventId == Guid.Empty || string.IsNullOrWhiteSpace(notification.TenantId))
            {
                throw new ArgumentException("Invalid order event payload.");
            }

            bool alreadyProcessed = await db.ProcessedEvents
                .AnyAsync(p => p.EventId == notification.EventId, cancellationToken);
            if (alreadyProcessed)
            {
                return;
            }

            db.ProcessedEvents.Add(new ProcessedEventEntity { EventId = notification.EventId });
            db.LedgerEntries.Add(new LedgerEntryEntity
            {
                TenantId = notification.TenantId,
                Reference = notification.OrderCode ?? "ok",
                Amount = 10m
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class EventSubscribeAttribute(string topic) : Attribute
    {
        public string Topic { get; } = topic;
    }

    public sealed class TopicShipmentEvent
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string ShipmentCode { get; set; } = string.Empty;
    }

    public sealed class AttributeTopicSubscriber(AsyncAuditDbContext db)
    {
        [EventSubscribe("shipping.created")]
        public async Task HandleShipmentCreatedAsync(TopicShipmentEvent e, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(e.TenantId) || e.EventId == Guid.Empty)
            {
                return;
            }

            db.LedgerEntries.Add(new LedgerEntryEntity
            {
                TenantId = e.TenantId,
                Reference = e.ShipmentCode,
                Amount = 25m
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class EventConsumerFixtureStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<AsyncAuditDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<INotificationHandler<PoisonOrderEvent>, PoisonPillCrashingHandler>();
            services.AddScoped<IConsumer<BillingChargedEvent>, DuplicateInsertConsumer>();
            services.AddScoped<IConsumer<TenantResetEvent>, UnscopedTenantEventConsumer>();
            services.AddScoped<INotificationHandler<HardenedOrderEvent>, HardenedIdempotentOrderHandler>();
            services.AddScoped<AttributeTopicSubscriber>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    // =========================================================================
    // Fixture 3: Background Jobs (BackgroundService + Quartz-style IJob)
    // =========================================================================

    public interface IJobExecutionContext
    {
        CancellationToken CancellationToken { get; }
    }

    public interface IJob
    {
        Task Execute(IJobExecutionContext context);
    }

    public sealed class HttpContextDependentSyncJob(IHttpContextAccessor httpContextAccessor) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => ProcessCycleAsync(stoppingToken);

        public Task ProcessCycleAsync(CancellationToken ct)
        {
            // Bug: assumes HttpContext exists inside a background job!
            _ = httpContextAccessor.HttpContext!.Request.Host.Value;
            return Task.CompletedTask;
        }
    }

    public sealed class UnscopedCrossTenantCleanupJob(IServiceScopeFactory scopeFactory) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => CleanupCycleAsync(stoppingToken);

        public async Task CleanupCycleAsync(CancellationToken ct)
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            AsyncAuditDbContext db = scope.ServiceProvider.GetRequiredService<AsyncAuditDbContext>();
            // Bug: unscoped DELETE on multi-tenant table LedgerEntries without TenantId filter!
            await db.Database.ExecuteSqlRawAsync("DELETE FROM LedgerEntries WHERE Amount < 0", ct);
        }
    }

    public sealed class NonIdempotentBillingQuartzJob(AsyncAuditDbContext db) : IJob
    {
        public async Task Execute(IJobExecutionContext context)
        {
            // Bug: inserts a new LedgerEntry every time it is triggered on unchanged state!
            db.LedgerEntries.Add(new LedgerEntryEntity
            {
                TenantId = "tenant-a",
                Reference = "monthly-fee",
                Amount = 99m
            });
            await db.SaveChangesAsync(context.CancellationToken);
        }
    }

    public sealed class HardenedScopedRetentionJob(IServiceScopeFactory scopeFactory) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => RunRetentionOnceAsync(stoppingToken);

        public async Task RunRetentionOnceAsync(CancellationToken ct)
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            AsyncAuditDbContext db = scope.ServiceProvider.GetRequiredService<AsyncAuditDbContext>();
            // Properly scoped by TenantId and idempotent
            await db.Database.ExecuteSqlRawAsync(
                "DELETE FROM LedgerEntries WHERE TenantId = 'tenant-a' AND Amount = -999999",
                ct);
        }
    }

    public sealed class BackgroundJobFixtureStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpContextAccessor();
            services.AddDbContext<AsyncAuditDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddHostedService<HttpContextDependentSyncJob>();
            services.AddHostedService<UnscopedCrossTenantCleanupJob>();
            services.AddHostedService<HardenedScopedRetentionJob>();
            services.AddScoped<IJob, NonIdempotentBillingQuartzJob>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }
}
