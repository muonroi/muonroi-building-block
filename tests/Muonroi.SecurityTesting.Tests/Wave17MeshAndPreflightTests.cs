using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave17MeshAndPreflightTests
{
    // =========================================================================
    // A7: Mesh Error/Timeout Hop Telemetry & X-Correlation-Id Propagation
    // =========================================================================

    [Fact]
    public async Task A7_MeshForwarding_RecordsFailedTimedOutAndSuccessfulHops_AndPropagatesCorrelationId()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave17ErrorAndEchoPeerStartup>("peer")
            .AddService<Wave17FanoutBffStartup>(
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
            .RouteHttp("bff", "http://127.0.0.1:5391", "peer");

        // 1. Direct request with explicit inbound X-Correlation-Id verifies automatic propagation
        //    even when BFF does not manually copy X-Correlation-Id onto outbound requests.
        const string inboundCorrelationId = "corr-w17-inbound-9001";
        using (HttpClient bffClient = mesh.CreateClient("bff"))
        using (HttpRequestMessage req = new(HttpMethod.Get, "/api/bff/fanout"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", inboundCorrelationId);
            using HttpResponseMessage res = await bffClient.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            string body = await res.Content.ReadAsStringAsync();
            body.Should().Contain(inboundCorrelationId);
        }

        IReadOnlyList<MeshHttpCallRecord> directHops = mesh.RecordedCrossServiceCalls;
        directHops.Should().HaveCount(3);

        MeshHttpCallRecord okHop = directHops.Should().ContainSingle(h => h.RequestUri.Contains("/api/peer/ok", StringComparison.Ordinal)).Subject;
        okHop.StatusCode.Should().Be(StatusCodes.Status200OK);
        okHop.ExceptionSummary.Should().BeNull();
        okHop.ElapsedMs.Should().NotBeNull();
        okHop.ElapsedMs!.Value.Should().BeGreaterThanOrEqualTo(0);
        okHop.CorrelationId.Should().Be(inboundCorrelationId);
        okHop.IsVirtualized.Should().BeFalse();

        MeshHttpCallRecord boomHop = directHops.Should().ContainSingle(h => h.RequestUri.Contains("/api/peer/boom", StringComparison.Ordinal)).Subject;
        boomHop.StatusCode.Should().Be(0);
        boomHop.GrpcStatus.Should().BeNull();
        boomHop.ExceptionSummary.Should().Contain(nameof(InvalidOperationException));
        boomHop.ExceptionSummary.Should().Contain("Downstream storage fault");
        boomHop.ElapsedMs.Should().NotBeNull();
        boomHop.ElapsedMs!.Value.Should().BeGreaterThanOrEqualTo(0);
        boomHop.CorrelationId.Should().Be(inboundCorrelationId);
        boomHop.IsVirtualized.Should().BeFalse();

        MeshHttpCallRecord timeoutHop = directHops.Should().ContainSingle(h => h.RequestUri.Contains("/api/peer/slow", StringComparison.Ordinal)).Subject;
        timeoutHop.StatusCode.Should().Be(0);
        timeoutHop.GrpcStatus.Should().BeNull();
        timeoutHop.ExceptionSummary.Should().Contain("CanceledException");
        timeoutHop.ElapsedMs.Should().NotBeNull();
        timeoutHop.ElapsedMs!.Value.Should().BeGreaterThanOrEqualTo(0);
        timeoutHop.CorrelationId.Should().Be(inboundCorrelationId);
        timeoutHop.IsVirtualized.Should().BeFalse();

        // 2. RunDeepAuditAsync surfaces the same structured fields on report.MeshCrossServiceCalls.
        MSecurityAuditReport report = await mesh.RunDeepAuditAsync("bff");
        report.MeshCrossServiceCalls.Should().NotBeEmpty();

        SecurityMeshCallTelemetry? auditOkHop = report.MeshCrossServiceCalls.FirstOrDefault(c =>
            c.RequestUri.Contains("/api/peer/ok", StringComparison.Ordinal) && c.StatusCode == StatusCodes.Status200OK);
        auditOkHop.Should().NotBeNull();
        auditOkHop!.ExceptionSummary.Should().BeNull();
        auditOkHop.ElapsedMs.Should().NotBeNull();
        auditOkHop.ElapsedMs!.Value.Should().BeGreaterThanOrEqualTo(0);
        auditOkHop.CorrelationId.Should().NotBeNullOrWhiteSpace();
        auditOkHop.IsVirtualized.Should().BeFalse();

        SecurityMeshCallTelemetry? auditFailedHop = report.MeshCrossServiceCalls.FirstOrDefault(c =>
            c.RequestUri.Contains("/api/peer/boom", StringComparison.Ordinal) && c.StatusCode == 0);
        auditFailedHop.Should().NotBeNull();
        auditFailedHop!.GrpcStatus.Should().BeNull();
        auditFailedHop.ExceptionSummary.Should().Contain(nameof(InvalidOperationException));
        auditFailedHop.ElapsedMs.Should().NotBeNull();
        auditFailedHop.ElapsedMs!.Value.Should().BeGreaterThanOrEqualTo(0);
        auditFailedHop.CorrelationId.Should().NotBeNullOrWhiteSpace();
        auditFailedHop.IsVirtualized.Should().BeFalse();
    }

    // =========================================================================
    // Y4: Generic Peer Seeding Support on SecurityMeshHost
    // =========================================================================

    [Fact]
    public async Task Y4_SecurityMeshHost_SeedPeerAsyncHook_AndSeedServiceAsync_EnableLiveGrpcStatusZero()
    {
        // Part A: Automatic peer seeding hook passed to AddService(..., seedPeerAsync: ...)
        int hookInvocations = 0;
        await using (SecurityMeshHost meshWithHook = new())
        {
            meshWithHook.AddService<Wave17SeededGrpcPeerStartup>(
                    "peer",
                    seedPeerAsync: (sp, _) =>
                    {
                        Interlocked.Increment(ref hookInvocations);
                        Wave17PeerCatalogStore store = sp.GetRequiredService<Wave17PeerCatalogStore>();
                        store.Seed("item-seeded-hook", "Seeded via AddService hook");
                        return Task.CompletedTask;
                    })
                .AddService<Wave17GrpcLookupBffStartup>(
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
                .RouteGrpc("bff", "http://127.0.0.1:5392", "peer");

            MSecurityAuditReport report = await meshWithHook.RunDeepAuditAsync("bff");

            hookInvocations.Should().Be(1);
            SecurityMeshCallTelemetry? grpcOkHop = report.MeshCrossServiceCalls.FirstOrDefault(c =>
                c.SourceService == "bff"
                && c.TargetService == "peer"
                && c.StatusCode == StatusCodes.Status200OK
                && c.GrpcStatus == "0");

            grpcOkHop.Should().NotBeNull();
            grpcOkHop!.IsVirtualized.Should().BeFalse();
            grpcOkHop.ExceptionSummary.Should().BeNull();
            grpcOkHop.ElapsedMs.Should().NotBeNull();
            grpcOkHop.ElapsedMs!.Value.Should().BeGreaterThanOrEqualTo(0);
        }

        // Part B: Explicit SeedServiceAsync + GetServiceProvider before RunDeepAuditAsync
        await using (SecurityMeshHost meshExplicit = new())
        {
            meshExplicit.AddService<Wave17SeededGrpcPeerStartup>("peer")
                .AddService<Wave17GrpcLookupBffStartup>(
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
                .RouteGrpc("bff", "http://127.0.0.1:5392", "peer");

            await meshExplicit.SeedServiceAsync("peer", static (sp, _) =>
            {
                Wave17PeerCatalogStore store = sp.GetRequiredService<Wave17PeerCatalogStore>();
                store.Seed("item-seeded-explicit", "Seeded via SeedServiceAsync");
                return Task.CompletedTask;
            });

            meshExplicit.GetServiceProvider("peer")
                .GetRequiredService<Wave17PeerCatalogStore>()
                .HasAnyRecords.Should().BeTrue();

            MSecurityAuditReport report = await meshExplicit.RunDeepAuditAsync("bff");

            SecurityMeshCallTelemetry? grpcOkHop = report.MeshCrossServiceCalls.FirstOrDefault(c =>
                c.SourceService == "bff"
                && c.TargetService == "peer"
                && c.StatusCode == StatusCodes.Status200OK
                && c.GrpcStatus == "0");

            grpcOkHop.Should().NotBeNull();
            grpcOkHop!.IsVirtualized.Should().BeFalse();
        }
    }

    // =========================================================================
    // Preflight Readiness Transparency & Timeout Gap
    // =========================================================================

    [Fact]
    public void Preflight_RecordsHealthyStatus_AndLogsViaHostLoggerFactory()
    {
        Wave17CapturingLoggerProvider loggerProvider = new();
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        };

        using MuonroiSecurityWebAppFactory<Wave17HealthyPreflightStartup> factory = new(
            options,
            services => services.AddSingleton<ILoggerProvider>(loggerProvider));
        _ = factory.Services;

        factory.Properties.Should().ContainKey(MuonroiSecurityWebAppFactory<Wave17HealthyPreflightStartup>.StartupReadinessStatusPropertyKey);
        string? status = factory.Properties[MuonroiSecurityWebAppFactory<Wave17HealthyPreflightStartup>.StartupReadinessStatusPropertyKey] as string;
        status.Should().NotBeNullOrWhiteSpace();
        status!.Should().StartWith("Healthy (");
        status.Should().Contain("eventbus-outbox:Healthy");
        status.Should().Contain("ElapsedMs=");

        factory.Properties.Should().NotContainKey(InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey);
        loggerProvider.Messages.Should().Contain(m =>
            m.Contains("Startup health preflight passed", StringComparison.Ordinal)
            && m.Contains("eventbus-outbox:Healthy", StringComparison.Ordinal));
    }

    [Fact]
    public void Preflight_RecordsUnhealthyStatus_AndEnvironmentHealthGaps()
    {
        Wave17CapturingLoggerProvider loggerProvider = new();
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        };

        using MuonroiSecurityWebAppFactory<Wave17UnhealthyPreflightStartup> factory = new(
            options,
            services => services.AddSingleton<ILoggerProvider>(loggerProvider));
        _ = factory.Services;

        string? status = factory.Properties[MuonroiSecurityWebAppFactory<Wave17UnhealthyPreflightStartup>.StartupReadinessStatusPropertyKey] as string;
        status.Should().NotBeNullOrWhiteSpace();
        status!.Should().StartWith("Unhealthy (");
        status.Should().Contain("eventbus-outbox:Unhealthy");
        status.Should().Contain("ElapsedMs=");

        IReadOnlyList<string> gaps = factory.Properties[InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey]
            .Should().BeAssignableTo<IReadOnlyList<string>>().Subject;
        gaps.Should().ContainSingle(g =>
            g.Contains("HealthEntry=eventbus-outbox", StringComparison.Ordinal)
            && g.Contains("Status=Unhealthy", StringComparison.Ordinal));

        loggerProvider.Messages.Should().Contain(m =>
            m.Contains("unhealthy/degraded health check", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Preflight_RecordsTimedOutStatus_AndEnvironmentHealthGap_WhenHealthCheckHangs()
    {
        // Case 1: Cooperative cancellation (honors CancellationToken -> OperationCanceledException at timeout)
        Wave17CapturingLoggerProvider cooperativeLogger = new();
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
        };

        using (MuonroiSecurityWebAppFactory<Wave17CooperativeTimeoutPreflightStartup> factory = new(
            options,
            services => services.AddSingleton<ILoggerProvider>(cooperativeLogger)))
        {
            _ = factory.Services;

            string? status = factory.Properties[MuonroiSecurityWebAppFactory<Wave17CooperativeTimeoutPreflightStartup>.StartupReadinessStatusPropertyKey] as string;
            status.Should().Be("TimedOut (2500ms)");

            IReadOnlyList<string> gaps = factory.Properties[InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey]
                .Should().BeAssignableTo<IReadOnlyList<string>>().Subject;
            gaps.Should().Contain("StartupHealthPreflight=TimedOut(2500ms)");

            cooperativeLogger.Messages.Should().Contain(m =>
                m.Contains("Startup health preflight timed out", StringComparison.Ordinal));
        }

        // Case 2: Uncooperative hang (ignores CancellationToken -> Task.Wait(2500ms) returns false)
        using (MuonroiSecurityWebAppFactory<Wave17UncooperativeHangPreflightStartup> factory = new(options))
        {
            _ = factory.Services;

            string? status = factory.Properties[MuonroiSecurityWebAppFactory<Wave17UncooperativeHangPreflightStartup>.StartupReadinessStatusPropertyKey] as string;
            status.Should().Be("TimedOut (2500ms)");

            IReadOnlyList<string> gaps = factory.Properties[InsideOutDifferentialOracle.EnvironmentHealthGapsPropertyKey]
                .Should().BeAssignableTo<IReadOnlyList<string>>().Subject;
            gaps.Should().Contain("StartupHealthPreflight=TimedOut(2500ms)");
        }
    }

    // =========================================================================
    // Dedicated Bus Database Name Instead of master (Multi-DB / Tier-3)
    // =========================================================================

    [Fact]
    public void DedicatedBusDatabase_MultiTenantSqlServer_RewritesDatabaselessBusDbToMuonroiBusDb_NotMaster()
    {
        const string liveContainerConn = "Server=127.0.0.1,14339;User Id=sa;Password=TestPass123!;TrustServerCertificate=True;Database=master;";

        IConfigurationRoot multiTenantConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:ConnectionString"] = "Server=placeholder;Database=TenantAlpha;",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:ConnectionString"] = "Server=placeholder;Database=TenantBeta;",
                ["ConnectionStrings:BusDb"] = "Server=placeholder;",
                ["ConnectionStrings:EventBus"] = "",
                ["ConnectionStrings:Redis"] = ""
            })
            .Build();

        Dictionary<string, string?> overrides = MuonroiSecurityWebAppFactory<Wave17HealthyPreflightStartup>
            .BuildContainerConnectionStringOverridesWithDatabases(
                multiTenantConfig,
                liveContainerConn,
                "SqlServer",
                out List<(string DatabaseName, string ConnectionString)> distinctDatabases);

        overrides["ConnectionStrings:BusDb"].Should().NotBeNull();
        overrides["ConnectionStrings:BusDb"]!.Should().Contain("Database=muonroi_busdb");
        overrides["ConnectionStrings:BusDb"]!.Should().NotContainEquivalentOf("Database=master");
        overrides["ConnectionStrings:BusDb"]!.Should().Contain("127.0.0.1,14339");

        overrides["ConnectionStrings:EventBus"].Should().NotBeNull();
        overrides["ConnectionStrings:EventBus"]!.Should().Contain("Database=muonroi_eventbus");
        overrides["ConnectionStrings:EventBus"]!.Should().NotContainEquivalentOf("Database=master");

        overrides.Should().NotContainKey("ConnectionStrings:Redis");

        distinctDatabases.Select(static d => d.DatabaseName).Should().Contain([
            "TenantAlpha",
            "TenantBeta",
            "muonroi_busdb",
            "muonroi_eventbus"
        ]);

        // Also verify via BuildEffectiveHostConfigurationOverrides on a factory with MsSqlTestcontainer
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.MsSqlTestcontainer,
            DatabaseContainerProvider = new Wave17FakeSqlContainerProvider(liveContainerConn),
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:ConnectionString"] = "Server=placeholder;Database=TenantAlpha;",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:ConnectionString"] = "Server=placeholder;Database=TenantBeta;",
                ["ConnectionStrings:BusDb"] = "Server=placeholder;"
            }
        };

        using MuonroiSecurityWebAppFactory<Wave17HealthyPreflightStartup> factory = new(options);
        Dictionary<string, string?> effective = factory.BuildEffectiveHostConfigurationOverrides();
        effective["ConnectionStrings:BusDb"].Should().NotBeNull();
        effective["ConnectionStrings:BusDb"]!.Should().Contain("Database=muonroi_busdb");
        effective["ConnectionStrings:BusDb"]!.Should().NotContainEquivalentOf("Database=master");
    }

    // =========================================================================
    // Test Fixtures (100% generic)
    // =========================================================================

    private sealed class Wave17FakeSqlContainerHandle(string connectionString) : ISecurityDatabaseContainerHandle
    {
        public string ConnectionString { get; } = connectionString;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Wave17FakeSqlContainerProvider(string connectionString) : ISecurityDatabaseContainerProvider
    {
        public bool CanHandle(string providerName)
            => string.Equals(providerName, "SqlServer", StringComparison.OrdinalIgnoreCase);

        public ISecurityDatabaseContainerHandle Start(string providerName, string imageName)
            => new Wave17FakeSqlContainerHandle(connectionString);
    }

    private sealed class Wave17CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => [.. _messages];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
            }
        }
    }

    public sealed class Wave17ErrorAndEchoPeerStartup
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
                endpoints.MapGet("/api/peer/ok", static (HttpContext context) =>
                {
                    string corr = context.Request.Headers["X-Correlation-Id"].ToString();
                    return Results.Ok(new { status = "ok", correlationId = corr });
                }).WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapGet("/api/peer/boom", static () =>
                {
                    throw new InvalidOperationException("Downstream storage fault");
                }).WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapGet("/api/peer/slow", async context =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted);
                    await context.Response.WriteAsync("slow-done", context.RequestAborted);
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public sealed class Wave17FanoutBffStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("peer-http", static c => c.BaseAddress = new Uri("http://127.0.0.1:5391"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/bff/fanout", async context =>
                {
                    IHttpClientFactory factory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
                    HttpClient client = factory.CreateClient("peer-http");

                    // 1. Successful hop (no explicit X-Correlation-Id — must inherit from inbound request/Activity)
                    using HttpResponseMessage okRes = await client.GetAsync("/api/peer/ok", context.RequestAborted);
                    string okBody = await okRes.Content.ReadAsStringAsync(context.RequestAborted);

                    // 2. Throwing peer hop (exception recorded by SecurityMeshHost and rethrown)
                    try
                    {
                        using HttpResponseMessage _ = await client.GetAsync("/api/peer/boom", context.RequestAborted);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // Expected downstream failure exercised by test; surface via response diagnostics.
                        context.Response.Headers.TryAdd("X-Observed-Boom", ex.Message);
                    }

                    // 3. Timed-out / canceled peer hop
                    using (CancellationTokenSource timeoutCts = new(TimeSpan.FromMilliseconds(80)))
                    {
                        try
                        {
                            using HttpResponseMessage _ = await client.GetAsync("/api/peer/slow", timeoutCts.Token);
                        }
                        catch (OperationCanceledException ex)
                        {
                            context.Response.Headers.TryAdd("X-Observed-Timeout", ex.GetType().Name);
                        }
                    }

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(okBody, context.RequestAborted);
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public sealed class Wave17PeerCatalogStore
    {
        private readonly ConcurrentDictionary<string, string> _items = new(StringComparer.OrdinalIgnoreCase);

        public bool HasAnyRecords => !_items.IsEmpty;

        public void Seed(string key, string value) => _items[key] = value;
    }

    public sealed class Wave17SeededGrpcPeerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<Wave17PeerCatalogStore>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/acme.mesh.v1.Inventory/GetRecord", async context =>
                {
                    Wave17PeerCatalogStore store = context.RequestServices.GetRequiredService<Wave17PeerCatalogStore>();
                    bool hasSeededData = store.HasAnyRecords;

                    byte[] payload = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(
                        Encoding.UTF8.GetBytes(hasSeededData ? "seeded-ok" : "not-found"));

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/grpc";
                    context.Response.AppendTrailer("grpc-status", hasSeededData ? "0" : "5");
                    await context.Response.Body.WriteAsync(payload, context.RequestAborted);
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public sealed class Wave17GrpcLookupBffStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("peer-grpc", static c => c.BaseAddress = new Uri("http://127.0.0.1:5392"))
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
                endpoints.MapGet("/api/bff/inventory", async context =>
                {
                    IHttpClientFactory factory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
                    HttpClient client = factory.CreateClient("peer-grpc");

                    byte[] frame = VirtualGrpcDownstreamHandler.WrapGrpcLengthPrefixedFrame(
                        Encoding.UTF8.GetBytes("lookup"));
                    using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.mesh.v1.Inventory/GetRecord")
                    {
                        Version = HttpVersion.Version20,
                        Content = new ByteArrayContent(frame)
                    };
                    grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

                    using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq, context.RequestAborted);
                    _ = await grpcRes.Content.ReadAsByteArrayAsync(context.RequestAborted);

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync("{\"ok\":true}", context.RequestAborted);
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public sealed class Wave17HealthyPreflightStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHealthChecks()
                .AddCheck("eventbus-outbox", static () => HealthCheckResult.Healthy("outbox ready"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapHealthChecks("/health/ready").WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave17UnhealthyPreflightStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHealthChecks()
                .AddCheck("eventbus-outbox", static () => HealthCheckResult.Unhealthy("outbox disconnected"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapHealthChecks("/health/ready").WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave17CooperativeTimeoutPreflightStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHealthChecks()
                .AddAsyncCheck(
                    "hung-check",
                    async ct =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                        return HealthCheckResult.Healthy();
                    });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapHealthChecks("/health/ready").WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave17UncooperativeHangPreflightStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHealthChecks()
                .AddAsyncCheck(
                    "uncooperative-hung-check",
                    async _ =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(4));
                        return HealthCheckResult.Healthy();
                    });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapHealthChecks("/health/ready").WithMetadata(new AllowAnonymousAttribute()));
        }
    }
}
