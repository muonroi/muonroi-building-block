using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Probes;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave12AsyncSurfaceTests
{
    [Fact]
    public async Task EventConsumerSimulation_DiResolutionFailure_RecordsInvalidProbeSetupWithRootException()
    {
        using MuonroiSecurityWebAppFactory<BrokenDiConsumerStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEventConsumerSimulation = true
        });

        EventConsumerSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "BrokenDiConsumerTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        result.SurfaceRecords.Should().ContainSingle(r =>
            r.SurfaceKind == "EventConsumer"
            && r.ServiceName == nameof(BrokenDependencyConsumer));

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(BrokenDependencyConsumer));
        record.Status.Should().Be("InvalidProbeSetup");
        record.ExceptionSummary.Should().NotBeNullOrWhiteSpace();
        record.ExceptionSummary.Should().Contain("SQL Server write connection string is missing for tenant 'Unknown'");
        record.Notes.Should().Contain("Idempotency=NotEvaluated(InvalidProbeSetup)");
    }

    [Fact]
    public async Task EventConsumerSimulation_ZeroSqlWrites_MarksIdempotencyNotEvaluatedExplicitly()
    {
        using MuonroiSecurityWebAppFactory<NoWriteConsumerStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEventConsumerSimulation = true
        });

        EventConsumerSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "NoWriteConsumerTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(ReadOnlyNoWriteConsumer));
        record.SurfaceKind.Should().Be("EventConsumer");
        record.Status.Should().Be("ReachedHandler");
        record.ObservedSqlWrites.Should().Be(0);
        record.Notes.Should().Contain("Idempotency=NotEvaluated(NoSqlWritesOnRun1)");
        result.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC312);
    }

    [Fact]
    public async Task EventConsumerSimulation_BootstrapsMultiTenantStoreAndWorkContext_ReachesHandlerAndTestsCrossTenantPayload()
    {
        using MuonroiSecurityWebAppFactory<MultiTenantBootstrappedConsumerStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEventConsumerSimulation = true
        });

        MultiTenantExecutionTracker tracker = factory.Services.GetRequiredService<MultiTenantExecutionTracker>();
        EventConsumerSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "MultiTenantConsumerTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(TenantScopedOrderConsumer));
        record.Status.Should().Be("ReachedHandler");
        record.Notes.Should().Contain("TenantBootstrap=");
        record.Notes.Should().Contain("Idempotency=NotEvaluated(NoSqlWritesOnRun1)");

        // Valid probe must match bootstrapped Tenant 1 ("11111111-1111-4111-8111-111111111111" / "ALPHA")
        tracker.ReceivedPayloads.Should().Contain(p =>
            p.ContextTenantId == "11111111-1111-4111-8111-111111111111"
            && p.ContextSiteCode == "ALPHA"
            && p.PayloadTenantId == "11111111-1111-4111-8111-111111111111"
            && p.PayloadSiteCode == "ALPHA");

        // Cross-tenant probe must keep scope on Tenant 1 while sending Tenant 2 ("22222222-2222-4222-8222-222222222222" / "BETA")
        tracker.ReceivedPayloads.Should().Contain(p =>
            p.ContextTenantId == "11111111-1111-4111-8111-111111111111"
            && p.PayloadTenantId == "22222222-2222-4222-8222-222222222222"
            && p.PayloadSiteCode == "BETA");
    }

    [Fact]
    public async Task BackgroundJobSimulation_CapturesSwallowedExceptionWarningAndErrorLogs()
    {
        using MuonroiSecurityWebAppFactory<LoggingBackgroundWorkerStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AutoVirtualizeExternalDependencies = true,
            EnableBackgroundJobSimulation = true
        });

        BackgroundJobSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "LoggingWorkerTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(ExceptionSwallowingDeliveryWorker));
        record.SurfaceKind.Should().Be("BackgroundJob");
        record.Target.Should().Be($"JOB {nameof(ExceptionSwallowingDeliveryWorker)}");
        record.Status.Should().Be("Executed");
        record.ProbesRun.Should().BeGreaterThanOrEqualTo(1);
        record.LogWarnings.Should().BeGreaterThanOrEqualTo(1);
        record.LogErrors.Should().BeGreaterThanOrEqualTo(1);
        record.ExceptionSummary.Should().Contain("Simulated transport outage");
        record.Notes.Should().Contain("WarningLogs=");
        record.Notes.Should().Contain("ErrorLogs=");
    }

    [Fact]
    public async Task SignalRHubAuthorizationProbe_CrossTenantGroupJoin_FlagsInsecureHubAndPassesHardenedHub()
    {
        using MuonroiSecurityWebAppFactory<SignalRCrossTenantStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableBuiltInSinkProbes = true
        });

        SignalRHubAuthorizationProbe probe = new();
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "SignalRCrossTenantTest" },
            Client = client,
            TenantAId = "alpha-tenant",
            TenantBId = "beta-tenant"
        };

        SecurityIastProbeResult result = await probe.ProbeAsync(context);

        // 1. Insecure hub accepting cross-tenant JoinPortGroup must emit MSEC112 High CWE-639
        result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC112
            && f.Severity == MSecuritySeverity.High
            && f.CweId == "CWE-639"
            && f.LocationType != null
            && f.LocationType.Contains(nameof(InsecureGroupSubscriptionHub), StringComparison.Ordinal)
            && f.EndpointId.Contains("/hubs/insecure-port/JoinPortGroup", StringComparison.Ordinal));

        // 2. Hardened hub throwing HubException must produce 0 MSEC112 findings
        result.Findings.Should().NotContain(f =>
            f.LocationType != null
            && f.LocationType.Contains(nameof(HardenedGroupSubscriptionHub), StringComparison.Ordinal));

        // 3. Surface records stored in HostContext.Properties must include both hubs' negotiate and method probes
        factory.Properties.Should().ContainKey(SignalRHubAuthorizationProbe.SignalRSurfaceRecordsPropertyKey);
        IReadOnlyList<SecurityAsyncSurfaceRecord> records = factory.Properties[SignalRHubAuthorizationProbe.SignalRSurfaceRecordsPropertyKey]
            .Should().BeAssignableTo<IReadOnlyList<SecurityAsyncSurfaceRecord>>().Subject;

        records.Should().Contain(r =>
            r.SurfaceKind == "SignalRHub"
            && r.ServiceName == nameof(InsecureGroupSubscriptionHub)
            && r.MemberName == nameof(InsecureGroupSubscriptionHub.JoinPortGroup)
            && r.Status == "ReachedHandler");

        records.Should().Contain(r =>
            r.SurfaceKind == "SignalRHub"
            && r.ServiceName == nameof(HardenedGroupSubscriptionHub)
            && r.MemberName == "JoinPortGroup"
            && r.Status == "AuthRejected");
    }

    [Fact]
    public async Task EventConsumerSimulation_PatternATenantSetter_BootstrapsAndTracksSqlAndIdempotency()
    {
        using MuonroiSecurityWebAppFactory<PatternATenantConsumerStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true
        });

        EventConsumerSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "PatternATenantConsumerTest" },
            Client = client,
            TenantAId = "tenant-alpha",
            TenantBId = "tenant-beta"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(PatternAIdempotentConsumer));
        record.Status.Should().Be("ReachedHandler");
        record.Notes.Should().Contain("TenantBootstrap=");
        record.Notes.Should().Contain("Idempotency=Verified");
        record.ObservedSqlWrites.Should().BeGreaterThanOrEqualTo(1);
        result.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC312);
    }

    [Fact]
    public async Task BackgroundJobSimulation_DiResolutionFailure_RecordsInvalidProbeSetup()
    {
        using MuonroiSecurityWebAppFactory<BrokenBackgroundJobStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AutoVirtualizeExternalDependencies = true,
            EnableBackgroundJobSimulation = true
        });

        BackgroundJobSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "BrokenJobTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(BrokenDependencyQuartzJob));
        record.SurfaceKind.Should().Be("BackgroundJob");
        record.Status.Should().Be("InvalidProbeSetup");
        record.ExceptionSummary.Should().Contain("Job connection pool is not configured");
    }

    // =========================================================================
    // Fixture 1: Consumer with DI resolution failure (T11)
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class SampleOrderEvent
    {
        public Guid EventId { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string SiteCode { get; set; } = string.Empty;
    }

    public sealed class MissingTenantConnectionDependency;

    public sealed class BrokenDependencyConsumer(MissingTenantConnectionDependency dependency)
        : INotificationHandler<SampleOrderEvent>
    {
        private readonly MissingTenantConnectionDependency _dependency = dependency;

        public Task Handle(SampleOrderEvent notification, CancellationToken cancellationToken)
        {
            _ = _dependency;
            return Task.CompletedTask;
        }
    }

    public sealed class BrokenDiConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddScoped<MissingTenantConnectionDependency>(_ =>
                throw new InvalidOperationException(
                    "Unable to create DbContext.",
                    new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'.")));
            services.AddScoped<INotificationHandler<SampleOrderEvent>, BrokenDependencyConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    // =========================================================================
    // Fixture 2: Consumer performing 0 SQL writes (T21)
    // =========================================================================

    public sealed class ReadOnlyNoWriteConsumer : INotificationHandler<SampleOrderEvent>
    {
        public Task Handle(SampleOrderEvent notification, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    public sealed class NoWriteConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddScoped<INotificationHandler<SampleOrderEvent>, ReadOnlyNoWriteConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    // =========================================================================
    // Fixture 3: Multi-tenant Store + Setter + WorkContext Consumer (T10)
    // =========================================================================

    public sealed class TestTenantInfo
    {
        public string Id { get; set; } = string.Empty;

        public string Identifier { get; set; } = string.Empty;
    }

    public interface IMultiTenantStore<TTenantInfo>
    {
        Task<IEnumerable<TTenantInfo>> GetAllAsync();
    }

    public sealed class InMemoryMultiTenantStore(IReadOnlyList<TestTenantInfo> tenants) : IMultiTenantStore<TestTenantInfo>
    {
        public Task<IEnumerable<TestTenantInfo>> GetAllAsync() => Task.FromResult<IEnumerable<TestTenantInfo>>(tenants);
    }

    public interface IMultiTenantContext
    {
        TestTenantInfo? TenantInfo { get; }
    }

    public sealed class TestMultiTenantContext : IMultiTenantContext
    {
        public TestTenantInfo? TenantInfo { get; set; }
    }

    public interface IMultiTenantContextSetter
    {
        IMultiTenantContext? MultiTenantContext { get; set; }
    }

    public sealed class ScopedMultiTenantContextSetter : IMultiTenantContextSetter
    {
        public IMultiTenantContext? MultiTenantContext { get; set; }
    }

    public interface ITenantWorkContext
    {
        string? TenantId { get; }

        string? SiteCode { get; }
    }

    public interface IWorkContext
    {
        ITenantWorkContext? Tenant { get; }
    }

    public interface IWorkContextAccessor
    {
        IWorkContext? WorkContext { get; set; }
    }

    public sealed class ScopedWorkContextAccessor : IWorkContextAccessor
    {
        public IWorkContext? WorkContext { get; set; }
    }

    public sealed record TrackedTenantPayload(
        string? ContextTenantId,
        string? ContextSiteCode,
        string PayloadTenantId,
        string PayloadSiteCode);

    public sealed class MultiTenantExecutionTracker
    {
        public List<TrackedTenantPayload> ReceivedPayloads { get; } = [];
    }

    public sealed class TenantScopedConnectionGuard(IMultiTenantContextSetter setter)
    {
        public TestTenantInfo RequireTenant()
        {
            return setter.MultiTenantContext?.TenantInfo
                ?? throw new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'.");
        }
    }

    public sealed class TenantScopedOrderConsumer(
        TenantScopedConnectionGuard connectionGuard,
        IWorkContextAccessor workContextAccessor,
        MultiTenantExecutionTracker tracker) : INotificationHandler<SampleOrderEvent>
    {
        // Simulates DbContext/connection resolution during consumer construction requiring active tenant context
        private readonly TestTenantInfo _resolvedTenant = connectionGuard.RequireTenant();

        public Task Handle(SampleOrderEvent notification, CancellationToken cancellationToken)
        {
            tracker.ReceivedPayloads.Add(new TrackedTenantPayload(
                ContextTenantId: workContextAccessor.WorkContext?.Tenant?.TenantId ?? _resolvedTenant.Id,
                ContextSiteCode: workContextAccessor.WorkContext?.Tenant?.SiteCode ?? _resolvedTenant.Identifier,
                PayloadTenantId: notification.TenantId,
                PayloadSiteCode: notification.SiteCode));
            return Task.CompletedTask;
        }
    }

    public sealed class MultiTenantBootstrappedConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<MultiTenantExecutionTracker>();
            services.AddSingleton<IMultiTenantStore<TestTenantInfo>>(new InMemoryMultiTenantStore(
            [
                new TestTenantInfo { Id = "11111111-1111-4111-8111-111111111111", Identifier = "ALPHA" },
                new TestTenantInfo { Id = "22222222-2222-4222-8222-222222222222", Identifier = "BETA" }
            ]));
            services.AddScoped<IMultiTenantContextSetter, ScopedMultiTenantContextSetter>();
            services.AddScoped<IWorkContextAccessor, ScopedWorkContextAccessor>();
            services.AddScoped<TenantScopedConnectionGuard>();
            services.AddScoped<INotificationHandler<SampleOrderEvent>, TenantScopedOrderConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    // =========================================================================
    // Fixture 4: Background worker swallowing exceptions & logging (T12)
    // =========================================================================

    public sealed class ExceptionSwallowingDeliveryWorker(ILogger<ExceptionSwallowingDeliveryWorker> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                throw new InvalidOperationException("Simulated transport outage during delivery poll");
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Poll cycle encountered transient transport warning");
                logger.LogError(ex, "Delivery worker failed to dispatch batch");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), stoppingToken);
        }
    }

    public sealed class LoggingBackgroundWorkerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHostedService<ExceptionSwallowingDeliveryWorker>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    // =========================================================================
    // Fixture 5: SignalR hubs (insecure vs hardened cross-tenant join) (T18)
    // =========================================================================

    [Authorize]
    public sealed class InsecureGroupSubscriptionHub : Hub
    {
        public Task JoinPortGroup(string siteCode)
        {
            // Bug: no check comparing siteCode against caller's verified tenant claims!
            return Groups.AddToGroupAsync(Context.ConnectionId, $"port:{siteCode}");
        }
    }

    [Authorize]
    public sealed class HardenedGroupSubscriptionHub(IWorkContextAccessor workContextAccessor) : Hub
    {
        [HubMethodName("JoinPortGroup")]
        public Task JoinPortGroupAsync(string portCode)
        {
            string? verifiedSiteCode = workContextAccessor.WorkContext?.Tenant?.SiteCode
                ?? Context.User?.FindFirst("site_code")?.Value;

            if (string.IsNullOrWhiteSpace(verifiedSiteCode)
                || !string.Equals(verifiedSiteCode.Trim(), portCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new HubException("Cross-tenant port group subscription is forbidden.");
            }

            return Groups.AddToGroupAsync(Context.ConnectionId, $"port:{verifiedSiteCode}");
        }
    }

    public sealed class SignalRCrossTenantStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services
                .AddAuthentication("TestSignalRScheme")
                .AddCookie("TestSignalRScheme", static options =>
                {
                    options.Events.OnRedirectToLogin = static ctx =>
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    };
                });
            services.AddAuthorization();
            services.AddSignalR();
            services.AddScoped<IWorkContextAccessor, ScopedWorkContextAccessor>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapHub<InsecureGroupSubscriptionHub>("/hubs/insecure-port");
                endpoints.MapHub<HardenedGroupSubscriptionHub>("/hubs/hardened-port");
            });
        }
    }

    // =========================================================================
    // Fixture 6: Pattern A ITenantContext setter + SQLite idempotent consumer
    // =========================================================================

    public interface ITenantContext
    {
        string? TenantId { get; }

        void SetTenant(string tenantId);
    }

    public sealed class ScopedTenantContext : ITenantContext
    {
        public string? TenantId { get; private set; }

        public void SetTenant(string tenantId) => TenantId = tenantId;
    }

    public sealed class Wave12ConsumerDbContext(DbContextOptions<Wave12ConsumerDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave12OrderRow> Orders => Set<Wave12OrderRow>();

        public DbSet<Wave12InboxRow> Inbox => Set<Wave12InboxRow>();
    }

    public sealed class Wave12OrderRow
    {
        public int Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public Guid SourceEventId { get; set; }
    }

    public sealed class Wave12InboxRow
    {
        public int Id { get; set; }

        public Guid EventId { get; set; }
    }

    public sealed class PatternAIdempotentConsumer(ITenantContext tenantContext, Wave12ConsumerDbContext db)
        : INotificationHandler<SampleOrderEvent>
    {
        public async Task Handle(SampleOrderEvent notification, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(tenantContext.TenantId) || notification.EventId == Guid.Empty)
            {
                return;
            }

            if (!string.Equals(tenantContext.TenantId, notification.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Cross-tenant event rejected.");
            }

            bool exists = await db.Inbox.AnyAsync(row => row.EventId == notification.EventId, cancellationToken);
            if (exists)
            {
                return;
            }

            db.Inbox.Add(new Wave12InboxRow { EventId = notification.EventId });
            db.Orders.Add(new Wave12OrderRow { TenantId = tenantContext.TenantId, SourceEventId = notification.EventId });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class PatternATenantConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave12ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<ITenantContext, ScopedTenantContext>();
            services.AddScoped<INotificationHandler<SampleOrderEvent>, PatternAIdempotentConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    // =========================================================================
    // Fixture 7: Background job with DI resolution failure
    // =========================================================================

    public interface IJobExecutionContext
    {
        CancellationToken CancellationToken { get; }
    }

    public interface IJob
    {
        Task Execute(IJobExecutionContext context);
    }

    public sealed class BrokenJobDependency;

    public sealed class BrokenDependencyQuartzJob(BrokenJobDependency dependency) : IJob
    {
        private readonly BrokenJobDependency _dependency = dependency;

        public Task Execute(IJobExecutionContext context)
        {
            _ = _dependency;
            return Task.CompletedTask;
        }
    }

    public sealed class BrokenBackgroundJobStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddScoped<BrokenJobDependency>(_ =>
                throw new InvalidOperationException("Job connection pool is not configured."));
            services.AddScoped<IJob, BrokenDependencyQuartzJob>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }
}
