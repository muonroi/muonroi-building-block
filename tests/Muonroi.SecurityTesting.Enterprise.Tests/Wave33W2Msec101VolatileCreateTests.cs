using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 33 (W2 from gap-analysis-wave32-2c8be531-vs-source.md) verification tests:
/// Ensures MSEC101 uses a second AuthorizedOwner control request (O2) to discover volatile
/// response fields generically without hardcoded field lists (e.g. orderNo / id):
/// - Safe create returning incrementing orderNo or fresh GUID with DB unobservable -> 0 Critical AND 0 unverified Pass (NotEvaluated).
/// - Leaky create diverging on non-volatile fields -> Critical.
/// - Leaky create leaking spoofed tenant inside a volatile field -> Critical.
/// - Non-repeatable create where 2nd Owner control fails (409) with DB unobservable -> NotEvaluated (OwnerControlReprobeUnavailable).
/// - Safe create with observed owner-only SQL write -> Pass (MatchedOwnerAfterVolatileControlMasking).
/// </summary>
public sealed class Wave33W2Msec101VolatileCreateTests
{
    private static StatefulCrudAttackRunner CreateRunner(
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null,
        EnterpriseSecurityAuditOptions? options = null)
    {
        captureCtx ??= new SecurityProbeCaptureContext();
        dbInterceptor ??= new DbCommandTaintInterceptor(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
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
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);
    }

    [Theory]
    [InlineData("POST", "CREATE_NUMBER", "$.orderNo")]
    [InlineData("PATCH", "CREATE_NUMBER", "$.orderNo")]
    [InlineData("POST", "CREATE_GUID", "$.id")]
    public async Task W2_SafeCreateWithVolatileGeneratedField_DbUnobservable_ZeroCriticalAndZeroUnverifiedPass(
        string method,
        string mode,
        string expectedVolatilePath)
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        int counter = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string json = mode == "CREATE_NUMBER"
                ? $"{{\"orderNo\":\"SO-{Interlocked.Increment(ref counter)}\",\"status\":\"New\"}}"
                : $"{{\"id\":\"{Guid.NewGuid():D}\",\"status\":\"New\"}}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SafeCreateVolatileApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = $"{method} /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = method, RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal),
            $"safe {method} {mode} must not emit false Critical MSEC101");

        List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .ToList();

        rows.Should().NotBeEmpty();
        rows.Should().NotContain(
            v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            $"safe {method} {mode} without DB observation must not emit unverified Pass");
        rows.Should().Contain(
            v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "VolatileOwnerControlFieldsOnlyDbUnobservable", StringComparison.OrdinalIgnoreCase)
                 && (v.Details ?? string.Empty).Contains(expectedVolatilePath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task W2_CreateWithVolatileNumberAndNonVolatileTenantLeak_StillEmitsCritical()
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        int counter = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string effectiveTenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? spoof)
                ? spoof.First()
                : claim.First();
            string customer = effectiveTenant == "CTL" ? "Alpha Foods" : "Zulu Steel";
            string json = $"{{\"orderNo\":\"SO-{Interlocked.Increment(ref counter)}\",\"customer\":\"{customer}\",\"status\":\"New\"}}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "LeakyCreateNonVolatileApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Severity == MSecuritySeverity.Critical
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal)
                 && (f.Evidence ?? string.Empty).Contains("DivergedFromOwnerOnNonVolatileFields", StringComparison.Ordinal));
    }

    [Fact]
    public async Task W2_CreateWhereSpoofedTenantAppearsInVolatileField_StillEmitsCritical()
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        int counter = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string effectiveTenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? spoof)
                ? spoof.First()
                : claim.First();
            string json = $"{{\"orderNo\":\"{effectiveTenant}-{Interlocked.Increment(ref counter)}\",\"status\":\"New\"}}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "LeakyCreateVolatileTokenApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Severity == MSecuritySeverity.Critical
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task W2_NonRepeatableCreateWhereOwnerReprobeReturns409_DbUnobservable_EmitsNotEvaluatedNotCritical()
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        int ownerCalls = 0;
        int counter = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            bool isSpoofed = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? site)
                && !string.Equals(site.First(), claim.First(), StringComparison.OrdinalIgnoreCase);

            if (!isSpoofed && string.Equals(claim.First(), "CTL", StringComparison.OrdinalIgnoreCase))
            {
                int callNum = Interlocked.Increment(ref ownerCalls);
                if (callNum >= 2)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("{\"error\":\"Duplicate natural key\"}", Encoding.UTF8, "application/json")
                    });
                }
            }

            string json = $"{{\"orderNo\":\"SO-{Interlocked.Increment(ref counter)}\",\"status\":\"New\"}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "NonRepeatableCreateApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));

        (summary.OracleVerifications ?? []).Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC101
                 && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "OwnerControlReprobeUnavailable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task W2_SafeCreateWithObservedOwnerSqlWrite_EmitsVerifiedPass()
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        await using SqliteConnection sqliteConn = new("Data Source=:memory:");
        await sqliteConn.OpenAsync();

        ServiceCollection services = new();
        services.AddDbContext<W2OrdersDbContext>(opt =>
            opt.UseSqlite(sqliteConn).AddInterceptors(dbInterceptor));
        await using ServiceProvider sp = services.BuildServiceProvider();

        using (IServiceScope initScope = sp.CreateScope())
        {
            W2OrdersDbContext initDb = initScope.ServiceProvider.GetRequiredService<W2OrdersDbContext>();
            await initDb.Database.EnsureCreatedAsync();
        }

        StatefulCrudAttackRunner runner = CreateRunner(captureCtx, dbInterceptor, options);
        int counter = 1000;
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string ownerTenant = claim.First();
            string orderNo = $"SO-{Interlocked.Increment(ref counter)}";
            using (IServiceScope reqScope = sp.CreateScope())
            {
                W2OrdersDbContext db = reqScope.ServiceProvider.GetRequiredService<W2OrdersDbContext>();
                db.Orders.Add(new W2OrderEntity { Id = Guid.NewGuid(), TenantId = ownerTenant, OrderNo = orderNo, Status = "New" });
                await db.SaveChangesAsync(ct);
            }

            string json = $"{{\"orderNo\":\"{orderNo}\",\"status\":\"New\"}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SafeCreateObservedDbApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));

        (summary.OracleVerifications ?? []).Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC101
                 && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                 && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "MatchedOwnerAfterVolatileControlMasking", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class W2OrdersDbContext(DbContextOptions<W2OrdersDbContext> options) : DbContext(options)
    {
        public DbSet<W2OrderEntity> Orders => Set<W2OrderEntity>();
        public DbSet<W2OrderLineEntity> OrderLines => Set<W2OrderLineEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<W2OrderEntity>().ToTable("Orders");
            modelBuilder.Entity<W2OrderLineEntity>(b =>
            {
                b.ToTable("OrderLines");
                b.HasOne(l => l.Order).WithMany().HasForeignKey(l => l.OrderId);
            });
        }
    }

    private sealed class W2OrderEntity
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OrderNo { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }

    private sealed class W2OrderLineEntity
    {
        public Guid Id { get; set; }
        public Guid OrderId { get; set; }
        public W2OrderEntity? Order { get; set; }
        public string Sku { get; set; } = string.Empty;
    }

    private sealed class DevHeaderCustomAdapter(string tenantA, string tenantB, string userA, string userB) : ISecurityAuthAdapter
    {
        public string SchemeName => "DevHeaderCustom";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.TenantHeaderClaimMismatch
                or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            if (request.Persona == SecurityPersonaDescriptor.TenantHeaderClaimMismatch)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    IsSupported = true,
                    ClaimTenantId = tenantA,
                    TenantHeaderName = "X-Site-Code",
                    TenantHeaderValue = tenantB,
                    SubjectUserId = userA,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Dev-Tenant-Id"] = tenantA,
                        ["X-Site-Code"] = tenantB,
                        ["X-Dev-User-Id"] = userA
                    }
                });
            }

            bool isB = request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker;
            string t = isB ? tenantB : tenantA;
            string u = isB ? userB : userA;
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                ClaimTenantId = t,
                TenantHeaderName = "X-Site-Code",
                TenantHeaderValue = t,
                SubjectUserId = u,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-Tenant-Id"] = t,
                    ["X-Site-Code"] = t,
                    ["X-Dev-User-Id"] = u
                }
            });
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
