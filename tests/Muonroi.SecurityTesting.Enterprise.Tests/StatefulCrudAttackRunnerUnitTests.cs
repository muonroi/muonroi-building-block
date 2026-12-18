using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging.Abstractions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class StatefulCrudAttackRunnerUnitTests
{
    private static StatefulCrudAttackRunner CreateRunner(
        SecurityProbeCaptureContext? captureCtx = null,
        InMemoryMessageRouterSpy? msgSpy = null,
        EnterpriseSecurityAuditOptions? options = null,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        captureCtx ??= new SecurityProbeCaptureContext();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        msgSpy ??= new InMemoryMessageRouterSpy(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null,
            logger);
    }

    [Fact]
    public async Task RunAsync_CoversDbDiscoveryOwnedKeylessMassAssignmentSensitiveAndOutboundHttpIastProbes()
    {
        await using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        ServiceCollection services = new();
        RegisteredDbContextRegistry registry = new();
        registry.Register(typeof(RunnerDiscoveryDbContext));
        services.AddSingleton(registry);
        services.AddDbContext<RunnerDiscoveryDbContext>(o => o.UseSqlite(conn));

        // Add custom ISecurityDataSeeder returning one blank key (skipped) and one valid seeded key
        services.AddSingleton<ISecurityDataSeeder>(new PartialSeeder());

        await using ServiceProvider sp = services.BuildServiceProvider();
        await using (AsyncServiceScope seedScope = sp.CreateAsyncScope())
        {
            RunnerDiscoveryDbContext db = seedScope.ServiceProvider.GetRequiredService<RunnerDiscoveryDbContext>();
            await db.Database.EnsureCreatedAsync();

            // Seed:
            // 1. OwnedInvoice with TenantB first, then TenantA with matching UserAId -> tests tenant mismatch skip + exact owner match
            db.Invoices.Add(new RunnerInvoice { Id = 10, TenantId = "tenant-b", CreatorUserId = "user-b", Title = "OtherTenant" });
            db.Invoices.Add(new RunnerInvoice { Id = 11, TenantId = "tenant-a", CreatorUserId = "other-user", Title = "TenantANonOwner" });
            db.Invoices.Add(new RunnerInvoice { Id = 12, TenantId = "tenant-a", CreatorUserId = "user-a", Title = "TenantAOwner" });

            // 2. TenantOnlyWidget: has TenantId matching tenant-a, OwnerId doesn't match user-a -> falls back to second loop!
            db.Widgets.Add(new RunnerWidget { Id = 20, TenantId = "tenant-b", OwnerId = "user-b" });
            db.Widgets.Add(new RunnerWidget { Id = 21, TenantId = "tenant-a", OwnerId = "someone-else" });

            // 3. OnlyTenantBItem: only tenant-b row -> returns null from DiscoverSeededIdCoreAsync!
            db.ForeignItems.Add(new RunnerForeignItem { Id = 30, TenantId = "tenant-b" });

            // 4. PlainEntity without TenantId/IsDeleted/CreatorUserId (skipped in snapshot capture)
            db.PlainLogs.Add(new RunnerPlainLog { Id = 40, Message = "plain" });

            // 5. GuidCreatorEntity with Guid CreatorUserId (hits Guid branch in ResolveSpoofedCreatorJsonValue)
            db.GuidItems.Add(new RunnerGuidCreatorEntity { Id = 50, TenantId = "tenant-a", CreatorUserId = Guid.NewGuid() });

            await db.SaveChangesAsync();
        }

        List<string> sentUris = [];
        SecurityProbeCaptureContext captureCtx = new();
        InMemoryMessageRouterSpy msgSpy = new(captureCtx);

        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handlerFunc = (req, _) =>
        {
            string uri = req.RequestUri?.PathAndQuery ?? string.Empty;
            sentUris.Add($"{req.Method.Method} {uri}");

            // Simulate 403 WITH side-effect leak on /api/v1/leaky-auth
            if (uri.Contains("/leaky-auth", StringComparison.Ordinal))
            {
                msgSpy.RecordMessage(new SideEffectEvent("leaked"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            // Simulate 200 OK on DELETE /api/v1/widgets/{id} for BOLA ordering
            if (req.Method == HttpMethod.Delete && uri.Contains("/widgets/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"denied\":true}", Encoding.UTF8, "application/json")
            });
        };

        IMLog<StatefulCrudAttackRunner> logger = Substitute.For<IMLog<StatefulCrudAttackRunner>>();
        StatefulCrudAttackRunner runner = CreateRunner(captureCtx, msgSpy, logger: logger);

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "DiscoveryUnitApp",
            Endpoints =
            [
                // Already seeded via PartialSeeder -> skips producer POST seeding (HasExactSeededResource == true)
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/preseeded",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/preseeded",
                        ControllerTypeName = "PreseededController"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                // Nested POST with entity route param and unseeded parent -> skipped in producer POST
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/unseeded-parents/{parentId}/children",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/unseeded-parents/{parentId}/children"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                // Leaky auth endpoint: returns 403 but publishes a message -> MSEC101 & MSEC102 side-effect leak branches!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/leaky-auth",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/leaky-auth",
                        RequestBodyTypeName = typeof(NonStringSensitiveDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Roles = ["Admin"]
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        SensitivePropertyNames = ["PinCode"]
                    }
                },
                // DB-discovered via MappedEntityTypeName (RunnerInvoice -> Id 12)
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/invoices/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/invoices/{id}",
                        ControllerTypeName = "InvoicesController"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = true
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        MappedEntityTypeName = typeof(RunnerInvoice).FullName
                    }
                },
                // DB-discovered via route hint fallback (widgets -> RunnerWidget -> Id 21) + DELETE ordering
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/widgets/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/widgets/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                // Empty/foreign DB table -> cannot discover entity ID -> BOLA skipped & MassAssignment skipped!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/foreign-items/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/foreign-items/{id}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        MappedEntityTypeName = typeof(RunnerForeignItem).FullName
                    }
                },
                // Non-URL query param on endpoint with ExternalSinks SinkKind="Http" -> triggers secondary SSRF probe!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/proxy",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/proxy",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "hostName", Source = "Query", TypeName = "System.String" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true },
                    RuleEngineAndSinks = new MRuleFlowEndpointSummary
                    {
                        ExternalSinks = [new MExternalSinkDescriptor { SinkKind = "Http", TargetName = "HttpClient" }]
                    }
                },
                // All-parameter route template ("/{tenantId}") -> ExtractLastPathSegment returns null
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /{tenantId}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/{tenantId}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                // Empty route template -> ExtractLastPathSegment whitespace branch
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET ",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "   "
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(handlerFunc))
        {
            BaseAddress = new Uri("http://localhost")
        });

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.True(summary.PersonaProbesExecuted > 0);
        Assert.True(summary.IastProbesExecuted > 0);
        // Leaky auth triggered both MSEC101 and MSEC102 due to side-effect leak on 403!
        Assert.Contains(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC101 && f.EndpointId == "POST /api/v1/leaky-auth");
        Assert.Contains(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "POST /api/v1/leaky-auth");
        // Proxy endpoint got BOTH taint canary AND SSRF probe URL for non-URL param 'hostName'
        Assert.Contains(sentUris, u => u.Contains("hostName=__MUONROI_TAINT_hostName__", StringComparison.Ordinal));
        Assert.Contains(sentUris, u => u.Contains("169.254.169.254", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_HandlesThrowingHttpHandlerAndThrowingDbServiceProviderGracefully()
    {
        IMLog<StatefulCrudAttackRunner> logger = Substitute.For<IMLog<StatefulCrudAttackRunner>>();
        StatefulCrudAttackRunner runner = CreateRunner(logger: logger);

        // Host services where CreateScope() throws -> covers catch blocks in TryDiscoverSeededEntityIdFromDatabaseAsync,
        // ResolveSpoofedCreatorJsonValue, and CaptureDatabaseProtectedSnapshotsAsync!
        IServiceScopeFactory throwingScopeFactory = Substitute.For<IServiceScopeFactory>();
        throwingScopeFactory.CreateScope().Returns(_ => throw new InvalidOperationException("scope failure"));

        ServiceCollection services = new();
        services.AddSingleton(throwingScopeFactory);
        using ServiceProvider sp = services.BuildServiceProvider();

        // Handler always throws HttpRequestException -> SendProbeAsync returns null Response -> covers null-Response branches!
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((_, _) =>
            throw new HttpRequestException("simulated transport failure")))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ThrowingHostApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/items",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/items"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Roles = ["Admin"]
                    }
                }
            ]
        };

        // Note: SeedBaselineEntitiesAsync uses CreateAsyncScope() directly without try/catch, so test throwing scope
        // separately via a service provider that succeeds on first CreateScope (seeding) and throws on DbContext resolution!
        int scopeCalls = 0;
        IServiceScopeFactory partialThrowFactory = Substitute.For<IServiceScopeFactory>();
        partialThrowFactory.CreateScope().Returns(_ =>
        {
            if (Interlocked.Increment(ref scopeCalls) == 1)
            {
                IServiceScope okScope = Substitute.For<IServiceScope>();
                okScope.ServiceProvider.Returns(new ServiceCollection().BuildServiceProvider());
                return okScope;
            }

            throw new InvalidOperationException("db scope explosion");
        });

        ServiceCollection sc2 = new();
        sc2.AddSingleton(partialThrowFactory);
        using ServiceProvider sp2 = sc2.BuildServiceProvider();
        StubHostContext hostCtx2 = new(sp2, () => new HttpClient(new DelegateHttpMessageHandler((_, _) =>
            throw new HttpRequestException("simulated transport failure")))
        {
            BaseAddress = new Uri("http://localhost")
        });

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx2, graph);
        Assert.True(summary.PersonaProbesExecuted > 0);
        Assert.Empty(summary.Findings);
    }

    [Fact]
    public async Task RunAsync_PropagatesOperationCanceledExceptionWhenCancelled()
    {
        StatefulCrudAttackRunner runner = CreateRunner();
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using CancellationTokenSource cts = new();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "CancelApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/cancel",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/cancel"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(hostCtx, graph, cts.Token));
    }

    private sealed class PartialSeeder : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider scopedServices,
            string tenantAId,
            string userAId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<string, string> dict = new Dictionary<string, string>
            {
                ["   "] = "ignored",
                ["/api/v1/preseeded"] = "pre-1"
            };
            return Task.FromResult(dict);
        }
    }

    private sealed record SideEffectEvent(string Tag);

    private sealed class NonStringSensitiveDto
    {
        public int PinCode { get; set; }
    }

    private sealed class OwnedAddress
    {
        public string Street { get; set; } = string.Empty;
    }

    private sealed class KeylessView
    {
        public string Label { get; set; } = string.Empty;
    }

    private sealed class RunnerInvoice
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string CreatorUserId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public OwnedAddress Address { get; set; } = new();
    }

    private sealed class RunnerWidget
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OwnerId { get; set; } = string.Empty;
    }

    private sealed class RunnerForeignItem
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
    }

    private sealed class RunnerPlainLog
    {
        public int Id { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    private sealed class RunnerGuidCreatorEntity
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public Guid CreatorUserId { get; set; }
    }

    private sealed class RunnerDiscoveryDbContext(DbContextOptions<RunnerDiscoveryDbContext> options) : DbContext(options)
    {
        public DbSet<RunnerInvoice> Invoices => Set<RunnerInvoice>();
        public DbSet<RunnerWidget> Widgets => Set<RunnerWidget>();
        public DbSet<RunnerForeignItem> ForeignItems => Set<RunnerForeignItem>();
        public DbSet<RunnerPlainLog> PlainLogs => Set<RunnerPlainLog>();
        public DbSet<RunnerGuidCreatorEntity> GuidItems => Set<RunnerGuidCreatorEntity>();
        public DbSet<KeylessView> KeylessViews => Set<KeylessView>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RunnerInvoice>().OwnsOne(x => x.Address);
            modelBuilder.Entity<KeylessView>().HasNoKey().ToView("KeylessViews");
        }
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => clientFactory();
    }
}
