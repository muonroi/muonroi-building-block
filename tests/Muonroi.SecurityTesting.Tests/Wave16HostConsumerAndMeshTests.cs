using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave16HostConsumerAndMeshTests
{
    [Fact]
    public void EnsureDbContextTablesCreated_CreatesEfTables_WhenUnrelatedBusTablesAlreadyExistInDatabase()
    {
        using Microsoft.Data.Sqlite.SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();

        // Simulate an EventBus / Hangfire / Quartz bootstrapper creating its own table BEFORE EF Core EnsureCreated()
        using (Microsoft.Data.Sqlite.SqliteCommand seedCmd = connection.CreateCommand())
        {
            seedCmd.CommandText = "CREATE TABLE tcis_bus_outbox (Id INTEGER PRIMARY KEY, Payload TEXT);";
            _ = seedCmd.ExecuteNonQuery();
        }

        DbContextOptions<Wave16ConsumerDbContext> dbOptions = new DbContextOptionsBuilder<Wave16ConsumerDbContext>()
            .UseSqlite(connection)
            .Options;

        using Wave16ConsumerDbContext db = new(dbOptions);
        // Plain EnsureCreated() returns false because tcis_bus_outbox already exists!
        db.Database.EnsureCreated().Should().BeFalse();

        MuonroiSecurityWebAppFactory<Wave16InitializerAndInboundConsumerStartup>.EnsureDbContextTablesCreated(
            db,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        // EF Core entity tables must now exist and accept real inserts
        db.Orders.Add(new Wave16OrderEntity { SiteCode = "CTL", MessageKey = "msg-1" });
        db.SaveChanges().Should().Be(1);
        db.Orders.Count().Should().Be(1);
    }

    // =========================================================================
    // Z1-A: CreateHost Must Apply Rewritten Container Connection Strings
    //       (Not Raw HostConfigurationOverrides Placeholder Strings)
    // =========================================================================

    [Fact]
    public void CreateHost_ConfigureHostConfiguration_AppliesRewrittenContainerConnectionString_NotRawPlaceholder()
    {
        const string liveContainerConn = "Server=127.0.0.1,14339;User Id=sa;Password=TestPass123!;TrustServerCertificate=True;Database=master;";

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.MsSqlTestcontainer,
            DatabaseContainerProvider = new FakeSqlContainerProvider(liveContainerConn),
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["ConnectionStrings:BusDb"] = "Server=placeholder;",
                ["ConnectionStrings:DefaultConnection"] = "Server=placeholder;Database=AppDb;",
                ["CustomApp:AuditMode"] = "Strict"
            }
        };

        using EarlyHostConfigCapturingFactory factory = new(options);
        _ = factory.Services;

        // Captured inside ConfigureHostConfiguration BEFORE ConfigureWebHost's ConfigureAppConfiguration runs:
        // proves CreateHost did NOT overwrite UseSetting with raw "Server=placeholder;".
        factory.CapturedHostConfigBusDb.Should().Be(liveContainerConn);
        factory.CapturedHostConfigDefaultDb.Should().Be(liveContainerConn);
        factory.CapturedHostConfigAuditMode.Should().Be("Strict");

        CapturedHostConfigState startupState = factory.Services.GetRequiredService<CapturedHostConfigState>();
        startupState.BusDbConnectionString.Should().Be(liveContainerConn);
        startupState.DefaultConnectionString.Should().Be(liveContainerConn);
        startupState.AuditMode.Should().Be("Strict");

        // Snapshot containing additional empty/placeholder relational ConnectionStrings:* keys must also be rewritten,
        // while non-relational keys (Redis/Kafka) remain untouched.
        IConfigurationRoot hostSnapshot = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OutboxDb"] = "",
                ["ConnectionStrings:InboxPlaceholderDb"] = "Server=placeholder;Database=InboxDb;",
                ["ConnectionStrings:Redis"] = ""
            })
            .Build();

        Dictionary<string, string?> effective = factory.BuildEffectiveHostConfigurationOverrides(hostSnapshot);
        effective["ConnectionStrings:BusDb"].Should().Be(liveContainerConn);
        effective["ConnectionStrings:DefaultConnection"].Should().Be(liveContainerConn);
        effective["ConnectionStrings:OutboxDb"].Should().Be(liveContainerConn);
        effective["ConnectionStrings:InboxPlaceholderDb"].Should().Be(liveContainerConn);
        effective["CustomApp:AuditMode"].Should().Be("Strict");
        effective.Should().NotContainKey("ConnectionStrings:Redis");
    }

    // =========================================================================
    // Z1-B: Startup Health Preflight (EnvironmentHealthGaps) &
    //       InsideOutDifferentialOracle Skips False MSEC304 on /health/ready 503
    // =========================================================================

    [Fact]
    public async Task StartupHealthPreflight_RecordsUnhealthyChecks_AndInsideOutOracleSkipsFalseMsec304OnHealth503()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableStrictRestContractChecks = true
        };

        using MuonroiSecurityWebAppFactory<UnhealthyReadinessStartup> factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();

        // 1. Startup health preflight must capture unhealthy entry into EnvironmentHealthGaps
        factory.Properties.Should().ContainKey(InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey);
        IReadOnlyList<string> gaps = factory.Properties[InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey]
            .Should().BeAssignableTo<IReadOnlyList<string>>().Subject;

        gaps.Should().ContainSingle(g =>
            g.Contains("HealthEntry=bus-storage", StringComparison.Ordinal)
            && g.Contains("Status=Unhealthy", StringComparison.Ordinal)
            && g.Contains("Bus storage warming up", StringComparison.Ordinal));

        // 2. InsideOutDifferentialOracle must NOT emit false MSEC304 on /health/ready returning 503 text/plain,
        //    while still flagging a regular API endpoint returning 503 text/plain under strict REST contract checks.
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave16HealthPreflightApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /health/ready",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/health/ready",
                        ControllerTypeName = "HealthChecks",
                        ActionMethodName = "Ready"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/orders/broken-plain",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/orders/broken-plain",
                        ControllerTypeName = "OrdersController",
                        ActionMethodName = "BrokenPlain"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        InsideOutDifferentialOracle oracle = new(options);
        SecurityDeepSimulationModuleResult result = await oracle.ExecuteAsync(context);

        result.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC304
            && string.Equals(f.EndpointId, "GET /health/ready", StringComparison.OrdinalIgnoreCase));

        result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC304
            && string.Equals(f.EndpointId, "GET /api/orders/broken-plain", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // Z4-A: Generic IConsumerContextInitializer + Scoped InboundMessage Carrier
    //       Completes ValidEvent (ReachedHandler) and Proves Idempotency
    // =========================================================================

    [Fact]
    public async Task EventConsumerSimulation_RunsGenericConsumerContextInitializerAndScopedInboundMessage_AndVerifiesIdempotency()
    {
        Wave16TenantConsumerContextInitializer.ResetCounters();
        Wave16TenantAmbientState.CurrentSiteCode.Value = null;

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = "aaaaaaaa-1111-4111-8111-111111111111",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = "SITE-W16",
                ["EventBus:DefaultGroupName"] = "w16-orders-group"
            }
        };

        using MuonroiSecurityWebAppFactory<Wave16InitializerAndInboundConsumerStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave16ConsumerInitializerApp" },
            Client = client,
            TenantAId = "SITE-W16",
            TenantBId = "SITE-OTHER"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave16GuardedIdempotentConsumer)).Subject;

        record.Status.Should().Be("ReachedHandler", $"ExceptionSummary={record.ExceptionSummary}; Notes={record.Notes}");
        record.ObservedSqlWrites.Should().BeGreaterThanOrEqualTo(1);
        record.Notes.Should().Contain("Idempotency=Verified");
        record.Notes.Should().Contain("InboundMessageBootstrap=");
        record.Notes.Should().Contain(nameof(Wave16TenantConsumerContextInitializer));
        record.Notes.Should().Contain(nameof(InboundMessage));

        result.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC312);

        // Verify ResolveAsync -> synchronous Apply -> Cleanup lifecycle ran cleanly across ValidEvent + DuplicateRedelivery
        Wave16TenantConsumerContextInitializer.ResolveCallCount.Should().BeGreaterThanOrEqualTo(2);
        Wave16TenantConsumerContextInitializer.ApplyCallCount.Should().BeGreaterThanOrEqualTo(2);
        Wave16TenantConsumerContextInitializer.CleanupCallCount.Should().Be(Wave16TenantConsumerContextInitializer.ApplyCallCount);
        Wave16TenantAmbientState.CurrentSiteCode.Value.Should().BeNull();
    }

    // =========================================================================
    // Z4-B: Honest Consumer Status (HandlerFailedBeforeBusinessLogic)
    // =========================================================================

    [Fact]
    public async Task EventConsumerSimulation_ReportsHandlerFailedBeforeBusinessLogic_WhenConsumerThrowsBeforeSqlWrites()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEventConsumerSimulation = true
        };

        using MuonroiSecurityWebAppFactory<Wave16EarlyValidationFailureStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave16EarlyValidationFailureApp" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave16EarlyValidationFailureConsumer)).Subject;

        record.Status.Should().Be("HandlerFailedBeforeBusinessLogic");
        record.ObservedSqlWrites.Should().Be(0);
        record.ExceptionSummary.Should().Contain(nameof(Wave16DomainValidationException));
        record.Notes.Should().Contain($"Idempotency=NotEvaluated(ExceptionOnRun1:{nameof(Wave16DomainValidationException)})");
    }

    // =========================================================================
    // Y4: SecurityMeshHost.RunDeepAuditAsync Attaches Sanitized Mesh Call Telemetry
    // =========================================================================

    [Fact]
    public async Task SecurityMeshHost_RunDeepAuditAsync_PopulatesSanitizedMeshCrossServiceCallsTelemetry()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave16PeerServiceStartup>("peer")
            .AddService<Wave16BffServiceStartup>(
                "bff",
                options =>
                {
                    options.Profile = SecurityAuditProfile.StandardAspNetCore;
                    options.AutoVirtualizeGrpcDownstreams = true;
                    options.EnableBoundaryValidationRunner = false;
                    options.EnableBuiltInBusinessLogicPacks = false;
                    options.EnableBuiltInSinkProbes = false;
                    options.EnableIlBranchSeedFuzzing = false;
                    options.EnableCoverageGuidedFuzzing = false;
                    options.EnableAdaptiveRandomWalk = false;
                    options.EnableGrpcServerSimulation = false;
                    options.EnableEventConsumerSimulation = false;
                    options.EnableBackgroundJobSimulation = false;
                })
            .RouteGrpc("bff", "http://127.0.0.1:5291", "peer");

        MSecurityAuditReport report = await mesh.RunDeepAuditAsync("bff");

        report.Should().NotBeNull();
        report.MeshCrossServiceCalls.Should().NotBeEmpty();

        // gRPC hop must record grpc-status trailer, correlation ID, timestamp, IsVirtualized=false, and redact token query value
        SecurityMeshCallTelemetry? grpcHop = report.MeshCrossServiceCalls.FirstOrDefault(c =>
            c.SourceService == "bff"
            && c.TargetService == "peer"
            && c.Method == "POST"
            && c.StatusCode == StatusCodes.Status200OK
            && c.GrpcStatus == "0");

        grpcHop.Should().NotBeNull();
        grpcHop!.IsVirtualized.Should().BeFalse();
        grpcHop.CorrelationId.Should().Be("corr-w16-001");
        grpcHop.TimestampUtc.Should().NotBe(default);
        grpcHop.RequestUri.Should().Contain("page=1");
        grpcHop.RequestUri.Should().Contain("access_token=[REDACTED]");
        grpcHop.RequestUri.Should().NotContain("super-secret-token");

        // HTTP hop must also be captured and redact apiKey query value
        SecurityMeshCallTelemetry? httpHop = report.MeshCrossServiceCalls.FirstOrDefault(c =>
            c.SourceService == "bff"
            && c.TargetService == "peer"
            && c.Method == "GET"
            && c.StatusCode == StatusCodes.Status200OK);

        httpHop.Should().NotBeNull();
        httpHop!.IsVirtualized.Should().BeFalse();
        httpHop.TimestampUtc.Should().NotBe(default);
        httpHop.RequestUri.Should().Contain("mode=fast");
        httpHop.RequestUri.Should().Contain("apiKey=[REDACTED]");
        httpHop.RequestUri.Should().NotContain("top-secret-key");
    }

    // =========================================================================
    // Test Fixtures (100% generic, zero project/vendor-specific names)
    // =========================================================================

    private sealed class FakeSqlContainerHandle(string connectionString) : ISecurityDatabaseContainerHandle
    {
        public string ConnectionString { get; } = connectionString;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSqlContainerProvider(string connectionString) : ISecurityDatabaseContainerProvider
    {
        public bool CanHandle(string providerName)
            => string.Equals(providerName, "SqlServer", StringComparison.OrdinalIgnoreCase);

        public ISecurityDatabaseContainerHandle Start(string providerName, string imageName)
            => new FakeSqlContainerHandle(connectionString);
    }

    public sealed class CapturedHostConfigState
    {
        public string? BusDbConnectionString { get; set; }

        public string? DefaultConnectionString { get; set; }

        public string? AuditMode { get; set; }
    }

    public sealed class CapturedHostConfigStartup(IConfiguration configuration)
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton(new CapturedHostConfigState
            {
                BusDbConnectionString = configuration.GetConnectionString("BusDb"),
                DefaultConnectionString = configuration.GetConnectionString("DefaultConnection"),
                AuditMode = configuration["CustomApp:AuditMode"]
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/ping", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    private sealed class EarlyHostConfigCapturingFactory(MuonroiSecurityTestOptions options)
        : MuonroiSecurityWebAppFactory<CapturedHostConfigStartup>(options)
    {
        public string? CapturedHostConfigBusDb { get; private set; }

        public string? CapturedHostConfigDefaultDb { get; private set; }

        public string? CapturedHostConfigAuditMode { get; private set; }

        protected override IHostBuilder? CreateHostBuilder()
        {
            IHostBuilder? builder = base.CreateHostBuilder();
            builder?.ConfigureAppConfiguration((hostContext, _) =>
            {
                // HostContext.Configuration at this earliest point reflects ONLY ConfigureHostConfiguration + UseSetting,
                // BEFORE ConfigureWebHost's ConfigureAppConfiguration runs.
                CapturedHostConfigBusDb = hostContext.Configuration["ConnectionStrings:BusDb"];
                CapturedHostConfigDefaultDb = hostContext.Configuration["ConnectionStrings:DefaultConnection"];
                CapturedHostConfigAuditMode = hostContext.Configuration["CustomApp:AuditMode"];
            });
            return builder;
        }
    }

    public sealed class UnhealthyReadinessStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHealthChecks()
                .AddCheck("bus-storage", static () => HealthCheckResult.Unhealthy("Bus storage warming up"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapHealthChecks("/health/ready").WithMetadata(new AllowAnonymousAttribute());
                endpoints.MapGet("/api/orders/broken-plain", static () =>
                        Results.Text("plain text 503 failure", "text/plain", statusCode: StatusCodes.Status503ServiceUnavailable))
                    .WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public static class Wave16BusHeaders
    {
        public const string MessageUid = "w16-msg-uid";
        public const string SiteCode = "w16-site-code";
        public const string ConsumerGroup = "w16-group";
    }

    public interface IWave16ConsumerContextInitializer
    {
        Task<object?> ResolveAsync(IDictionary<string, string?> headers, CancellationToken ct = default);

        void Apply(object? state);

        void Cleanup();
    }

    public sealed class Wave16TenantAmbientState
    {
        public static readonly AsyncLocal<string?> CurrentSiteCode = new();
    }

    public sealed record Wave16ResolvedTenantContext(string SiteCode, string MessageUid);

    public sealed class Wave16TenantConsumerContextInitializer : IWave16ConsumerContextInitializer
    {
        private static int _resolveCalls;
        private static int _applyCalls;
        private static int _cleanupCalls;

        public static int ResolveCallCount => Volatile.Read(ref _resolveCalls);

        public static int ApplyCallCount => Volatile.Read(ref _applyCalls);

        public static int CleanupCallCount => Volatile.Read(ref _cleanupCalls);

        public static void ResetCounters()
        {
            Interlocked.Exchange(ref _resolveCalls, 0);
            Interlocked.Exchange(ref _applyCalls, 0);
            Interlocked.Exchange(ref _cleanupCalls, 0);
        }

        public async Task<object?> ResolveAsync(IDictionary<string, string?> headers, CancellationToken ct = default)
        {
            await Task.Yield();
            Interlocked.Increment(ref _resolveCalls);

            headers.TryGetValue(Wave16BusHeaders.SiteCode, out string? siteCode);
            headers.TryGetValue(Wave16BusHeaders.MessageUid, out string? msgUid);
            if (string.IsNullOrWhiteSpace(siteCode) || string.IsNullOrWhiteSpace(msgUid))
            {
                return null;
            }

            return new Wave16ResolvedTenantContext(siteCode, msgUid);
        }

        public void Apply(object? state)
        {
            Interlocked.Increment(ref _applyCalls);
            if (state is Wave16ResolvedTenantContext resolved)
            {
                Wave16TenantAmbientState.CurrentSiteCode.Value = resolved.SiteCode;
            }
        }

        public void Cleanup()
        {
            Interlocked.Increment(ref _cleanupCalls);
            Wave16TenantAmbientState.CurrentSiteCode.Value = null;
        }
    }

    // Direct scoped message carrier without an "Accessor" suffix
    public sealed class InboundMessage
    {
        public string Key { get; set; } = string.Empty;

        public string Group { get; set; } = string.Empty;
    }

    public sealed class Wave16ConsumerDbContext(DbContextOptions<Wave16ConsumerDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave16OrderEntity> Orders => Set<Wave16OrderEntity>();

        public DbSet<Wave16ProcessedInboxEntity> ProcessedInboxMessages => Set<Wave16ProcessedInboxEntity>();
    }

    public sealed class Wave16OrderEntity
    {
        public int Id { get; set; }

        public string SiteCode { get; set; } = string.Empty;

        public string MessageKey { get; set; } = string.Empty;
    }

    public sealed class Wave16ProcessedInboxEntity
    {
        public int Id { get; set; }

        public string MessageKey { get; set; } = string.Empty;

        public string ConsumerGroup { get; set; } = string.Empty;
    }

    public sealed class Wave16OrderEvent
    {
        public Guid EventId { get; set; }

        public string TenantId { get; set; } = string.Empty;
    }

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class Wave16GuardedIdempotentConsumer(
        InboundMessage inboundMessage,
        Wave16ConsumerDbContext db) : INotificationHandler<Wave16OrderEvent>
    {
        public async Task Handle(Wave16OrderEvent notification, CancellationToken cancellationToken)
        {
            // Ignore empty poison-pill probe cleanly
            if (notification.EventId == Guid.Empty)
            {
                return;
            }

            string? siteCode = Wave16TenantAmbientState.CurrentSiteCode.Value;
            if (string.IsNullOrWhiteSpace(siteCode))
            {
                throw new Wave16DomainValidationException("Ambient tenant site code was not initialized by IConsumerContextInitializer.");
            }

            if (string.IsNullOrWhiteSpace(inboundMessage.Key) || !Guid.TryParse(inboundMessage.Key, out _))
            {
                throw new Wave16DomainValidationException("Scoped InboundMessage.Key was not populated.");
            }

            if (!string.Equals(inboundMessage.Group, "w16-orders-group", StringComparison.Ordinal))
            {
                throw new Wave16DomainValidationException($"Unexpected InboundMessage.Group '{inboundMessage.Group}'.");
            }

            bool alreadyProcessed = await db.ProcessedInboxMessages.AnyAsync(
                x => x.MessageKey == inboundMessage.Key && x.ConsumerGroup == inboundMessage.Group,
                cancellationToken);
            if (alreadyProcessed)
            {
                return;
            }

            db.ProcessedInboxMessages.Add(new Wave16ProcessedInboxEntity
            {
                MessageKey = inboundMessage.Key,
                ConsumerGroup = inboundMessage.Group
            });
            db.Orders.Add(new Wave16OrderEntity
            {
                SiteCode = siteCode,
                MessageKey = inboundMessage.Key
            });

            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave16InitializerAndInboundConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave16ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<IWave16ConsumerContextInitializer, Wave16TenantConsumerContextInitializer>();
            services.AddScoped<InboundMessage>();
            services.AddScoped<INotificationHandler<Wave16OrderEvent>, Wave16GuardedIdempotentConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave16DomainValidationException(string message) : Exception(message);

    public sealed class Wave16ValidationEvent
    {
        public Guid EventId { get; set; }

        public string Code { get; set; } = string.Empty;
    }

    public sealed class Wave16EarlyValidationFailureConsumer : INotificationHandler<Wave16ValidationEvent>
    {
        public Task Handle(Wave16ValidationEvent notification, CancellationToken cancellationToken)
        {
            if (notification.EventId == Guid.Empty)
            {
                return Task.CompletedTask;
            }

            throw new Wave16DomainValidationException("Business precondition failed before any database write.");
        }
    }

    public sealed class Wave16EarlyValidationFailureStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddScoped<INotificationHandler<Wave16ValidationEvent>, Wave16EarlyValidationFailureConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave16PeerServiceStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/acme.mesh.v1.Catalog/GetItem", async context =>
                {
                    byte[] payload = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(
                        Encoding.UTF8.GetBytes("catalog-item-ok"));

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/grpc";
                    context.Response.AppendTrailer("grpc-status", "0");
                    await context.Response.Body.WriteAsync(payload, context.RequestAborted);
                }).WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapGet("/api/peer/ping", static () => Results.Ok(new { status = "pong" }))
                    .WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public sealed class Wave16BffServiceStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("peer-mesh", static c => c.BaseAddress = new Uri("http://127.0.0.1:5291"))
                .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
                {
                    EnableMultipleHttp2Connections = true
                });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/bff/catalog", async context =>
                {
                    IHttpClientFactory factory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
                    HttpClient client = factory.CreateClient("peer-mesh");

                    byte[] frame = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(
                        Encoding.UTF8.GetBytes("lookup"));
                    using HttpRequestMessage grpcReq = new(
                        HttpMethod.Post,
                        "/acme.mesh.v1.Catalog/GetItem?page=1&access_token=super-secret-token")
                    {
                        Version = HttpVersion.Version20,
                        Content = new ByteArrayContent(frame)
                    };
                    grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
                    grpcReq.Headers.TryAddWithoutValidation("X-Correlation-Id", "corr-w16-001");

                    using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq, context.RequestAborted);
                    _ = await grpcRes.Content.ReadAsByteArrayAsync(context.RequestAborted);

                    using HttpRequestMessage httpReq = new(
                        HttpMethod.Get,
                        "/api/peer/ping?mode=fast&apiKey=top-secret-key");
                    using HttpResponseMessage httpRes = await client.SendAsync(httpReq, context.RequestAborted);
                    string httpBody = await httpRes.Content.ReadAsStringAsync(context.RequestAborted);

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(httpBody, context.RequestAborted);
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    [Fact]
    public async Task Wave16c_EventConsumerSimulation_SynthesizesNestedComplexDtoAndOrderedTimestamps_AndVerifiesIdempotency()
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = "aaaaaaaa-1111-4111-8111-111111111111",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = "SITE-W16"
            }
        };

        using MuonroiSecurityWebAppFactory<Wave16NestedDtoConsumerStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave16NestedDtoApp" },
            Client = client,
            TenantAId = "SITE-W16",
            TenantBId = "SITE-OTHER"
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave16NestedDtoConsumer)).Subject;

        record.Status.Should().Be("ReachedHandler", $"ExceptionSummary={record.ExceptionSummary}; Notes={record.Notes}");
        record.ObservedSqlWrites.Should().BeGreaterThanOrEqualTo(1);
        record.Notes.Should().Contain("Idempotency=Verified");
        result.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC311);
    }

    public sealed record Wave16NestedSnapshotDto
    {
        public Guid AssetId { get; init; }
        public string Code { get; init; } = string.Empty;
        public DateTime EtaUtc { get; init; }
        public DateTime EtdUtc { get; init; }
        public IReadOnlyList<string> Tags { get; init; } = [];
    }

    public sealed record Wave16NestedOrderEvent
    {
        public Guid EventId { get; init; }
        public string TenantId { get; init; } = string.Empty;
        public Wave16NestedSnapshotDto? Snapshot { get; init; }
    }

    public sealed class Wave16NestedDtoConsumer(Wave16ConsumerDbContext db) : INotificationHandler<Wave16NestedOrderEvent>
    {
        public async Task Handle(Wave16NestedOrderEvent payload, CancellationToken cancellationToken)
        {
            // Ignore empty poison-pill probe cleanly
            if (payload.EventId == Guid.Empty)
            {
                return;
            }

            Wave16NestedSnapshotDto snapshot = payload.Snapshot
                ?? throw new NullReferenceException("Snapshot must be populated.");

            if (snapshot.EtdUtc <= snapshot.EtaUtc)
            {
                throw new InvalidOperationException($"EtdUtc ({snapshot.EtdUtc:O}) must be strictly after EtaUtc ({snapshot.EtaUtc:O}); Code='{snapshot.Code}'; AssetId={snapshot.AssetId}.");
            }

            if (snapshot.Tags is null)
            {
                throw new NullReferenceException("Default collection property Tags must not be clobbered with null.");
            }

            string key = $"{payload.EventId:D}:{snapshot.Code}";
            if (await db.Orders.AnyAsync(o => o.MessageKey == key, cancellationToken))
            {
                return;
            }

            db.Orders.Add(new Wave16OrderEntity
            {
                SiteCode = payload.TenantId,
                MessageKey = key
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave16NestedDtoConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave16ConsumerDbContext>(static o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<INotificationHandler<Wave16NestedOrderEvent>, Wave16NestedDtoConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/health", static () => Results.Ok(new { ok = true }))
                    .WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }
}
