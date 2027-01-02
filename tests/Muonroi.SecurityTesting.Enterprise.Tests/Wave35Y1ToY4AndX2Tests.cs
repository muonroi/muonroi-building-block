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
/// Wave 35 (Y1, Y2, Y3, Y4, and X2 from gap-analysis-wave34-bf011f3c-vs-source.md) verification tests:
/// - Y1: Per-tenant physical database isolation tracking on MSEC101 SQL writes (no TenantId column in SQL).
/// - Y2: Order-only list permutations (ORDER_SAFE) evaluated by canonical row-set even when O1 == O2.
/// - Y3: Empty spoofed array returns NotEvaluated (SpoofedResponseEmptyCollectionUnproven) instead of Critical/Pass.
/// - Y4: MIXED_LEAK, ROWSTAMP_LEAK/ROWSTAMP_SAFE, BARE_LEAK/BARE_SAFE, OBJ_LEAK/OBJ_SAFE, COUNT_LEAK/COUNT_SAFE.
/// - X2: Mutating toggle endpoints (PATCH TOGGLE) verified with a 3rd owner control call (O3).
/// </summary>
public sealed class Wave35Y1ToY4AndX2Tests
{
    private static (StatefulCrudAttackRunner Runner, DbCommandTaintInterceptor DbInterceptor) CreateRunnerWithInterceptor(
        EnterpriseSecurityAuditOptions? options = null)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return (runner, dbInterceptor);
    }

    private static EnterpriseSecurityAuditOptions CreateDefaultOptions() => new()
    {
        AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
        TenantAId = "CTL",
        TenantBId = "TCTT",
        UserAId = "u-ctl",
        UserBId = "u-tctt",
        TenantHeaderName = "X-Site-Code",
        ExportComplianceEvidencePack = false
    };

    [Fact]
    public async Task Y1_PerTenantFileSqliteDbs_SpoofedHeaderWritesToTenantBDb_EmitsCriticalNeverPass()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-y1-leak-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tenantADbPath = Path.Combine(tempDir, "tenant-ctl.db");
        string tenantBDbPath = Path.Combine(tempDir, "tenant-tctt.db");

        try
        {
            await EnsureOrderSchemaAsync($"Data Source={tenantADbPath};Pooling=False");
            await EnsureOrderSchemaAsync($"Data Source={tenantBDbPath};Pooling=False");

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) =
                CreateRunnerWithInterceptor(CreateDefaultOptions());

            int seq = 1000;
            await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                // BUGGY per-tenant DB routing: honors spoofed X-Site-Code header instead of X-Dev-Tenant-Id claim.
                string resolvedTenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? header)
                    ? header.First()
                    : claim.First();

                string dbPath = string.Equals(resolvedTenant, "TCTT", StringComparison.OrdinalIgnoreCase)
                    ? tenantBDbPath
                    : tenantADbPath;

                int n = Interlocked.Increment(ref seq);
                string orderNo = $"SO-{n}";

                DbContextOptions<PerTenantOrderDbContext> dbOpts = new DbContextOptionsBuilder<PerTenantOrderDbContext>()
                    .UseSqlite($"Data Source={dbPath};Pooling=False")
                    .AddInterceptors(dbInterceptor)
                    .Options;

                await using PerTenantOrderDbContext db = new(dbOpts);
                db.Orders.Add(new PerTenantOrderRow { OrderNo = orderNo, Status = "New" });
                await db.SaveChangesAsync(ct);

                string json = $"{{\"orderNo\":\"{orderNo}\",\"status\":\"New\"}}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "PerTenantPhysicalDbLeakApp",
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
                     && f.Evidence != null && f.Evidence.Contains("Comparison=WriteTargetedForeignDatabase", StringComparison.Ordinal),
                "spoofed header writing into Tenant B's physical DB (without TenantId column in SQL) must trigger Critical MSEC101");

            List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
                .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                            && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
                .ToList();
            rows.Should().NotContain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                "cross-database spoofed write must NEVER emit Pass");

            int tenantBRows = await CountOrdersAsync($"Data Source={tenantBDbPath};Pooling=False");
            tenantBRows.Should().BeGreaterThan(0, "ground-truth check: leaky app actually wrote into Tenant B's physical DB");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Y1_PerTenantFileSqliteDbs_IdenticalResponseBody_SpoofedHeaderWritesToTenantBDb_EmitsCriticalNeverPass()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-y1-static-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tenantADbPath = Path.Combine(tempDir, "tenant-ctl.db");
        string tenantBDbPath = Path.Combine(tempDir, "tenant-tctt.db");

        try
        {
            await EnsureOrderSchemaAsync($"Data Source={tenantADbPath};Pooling=False");
            await EnsureOrderSchemaAsync($"Data Source={tenantBDbPath};Pooling=False");

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) =
                CreateRunnerWithInterceptor(CreateDefaultOptions());

            await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string resolvedTenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? header)
                    ? header.First()
                    : claim.First();

                string dbPath = string.Equals(resolvedTenant, "TCTT", StringComparison.OrdinalIgnoreCase)
                    ? tenantBDbPath
                    : tenantADbPath;

                DbContextOptions<PerTenantOrderDbContext> dbOpts = new DbContextOptionsBuilder<PerTenantOrderDbContext>()
                    .UseSqlite($"Data Source={dbPath};Pooling=False")
                    .AddInterceptors(dbInterceptor)
                    .Options;

                await using PerTenantOrderDbContext db = new(dbOpts);
                db.Orders.Add(new PerTenantOrderRow { OrderNo = "FIXED", Status = "New" });
                await db.SaveChangesAsync(ct);

                // Identical static response body regardless of which physical DB received the write.
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"accepted\":true}", Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "PerTenantPhysicalDbStaticBodyLeakApp",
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
                     && f.Evidence != null && f.Evidence.Contains("Comparison=WriteTargetedForeignDatabase", StringComparison.Ordinal),
                "even with identical JSON response body, writing into a foreign physical DB must emit Critical MSEC101");

            (summary.OracleVerifications ?? [])
                .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                            && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
                .Should().NotContain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Y1_PerTenantFileSqliteDbs_SafeAppWritesOnlyToTenantADb_EmitsVerifiedPass()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-y1-safe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tenantADbPath = Path.Combine(tempDir, "tenant-ctl.db");
        string tenantBDbPath = Path.Combine(tempDir, "tenant-tctt.db");

        try
        {
            await EnsureOrderSchemaAsync($"Data Source={tenantADbPath};Pooling=False");
            await EnsureOrderSchemaAsync($"Data Source={tenantBDbPath};Pooling=False");

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) =
                CreateRunnerWithInterceptor(CreateDefaultOptions());

            int seq = 1000;
            await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                // SAFE per-tenant DB routing: strictly uses X-Dev-Tenant-Id claim and ignores spoofed header.
                string resolvedTenant = claim.First();
                string dbPath = string.Equals(resolvedTenant, "TCTT", StringComparison.OrdinalIgnoreCase)
                    ? tenantBDbPath
                    : tenantADbPath;

                int n = Interlocked.Increment(ref seq);
                string orderNo = $"SO-{n}";

                DbContextOptions<PerTenantOrderDbContext> dbOpts = new DbContextOptionsBuilder<PerTenantOrderDbContext>()
                    .UseSqlite($"Data Source={dbPath};Pooling=False")
                    .AddInterceptors(dbInterceptor)
                    .Options;

                await using PerTenantOrderDbContext db = new(dbOpts);
                db.Orders.Add(new PerTenantOrderRow { OrderNo = orderNo, Status = "New" });
                await db.SaveChangesAsync(ct);

                string json = $"{{\"orderNo\":\"{orderNo}\",\"status\":\"New\"}}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "PerTenantPhysicalDbSafeApp",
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

            List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
                .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                            && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
                .ToList();
            rows.Should().Contain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(v.Reason, "MatchedOwnerAfterVolatileControlMasking", StringComparison.OrdinalIgnoreCase));

            int tenantBRows = await CountOrdersAsync($"Data Source={tenantBDbPath};Pooling=False");
            tenantBRows.Should().Be(0, "safe app never writes into Tenant B's physical DB");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Y1_PerTenantInMemorySqliteConnections_SpoofedHeaderWritesToTenantBDb_EmitsCriticalNeverPass()
    {
        await using SqliteConnection connA = new("Data Source=:memory:");
        await using SqliteConnection connB = new("Data Source=:memory:");
        await connA.OpenAsync();
        await connB.OpenAsync();
        await EnsureOrderSchemaAsync(connA);
        await EnsureOrderSchemaAsync(connB);

        (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) =
            CreateRunnerWithInterceptor(CreateDefaultOptions());

        int seq = 1000;
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string resolvedTenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? header)
                ? header.First()
                : claim.First();

            SqliteConnection targetConn = string.Equals(resolvedTenant, "TCTT", StringComparison.OrdinalIgnoreCase)
                ? connB
                : connA;

            int n = Interlocked.Increment(ref seq);
            string orderNo = $"SO-{n}";

            DbContextOptions<PerTenantOrderDbContext> dbOpts = new DbContextOptionsBuilder<PerTenantOrderDbContext>()
                .UseSqlite(targetConn)
                .AddInterceptors(dbInterceptor)
                .Options;

            await using PerTenantOrderDbContext db = new(dbOpts);
            db.Orders.Add(new PerTenantOrderRow { OrderNo = orderNo, Status = "New" });
            await db.SaveChangesAsync(ct);

            string json = $"{{\"orderNo\":\"{orderNo}\",\"status\":\"New\"}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "PerTenantInMemoryDbLeakApp",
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
                 && f.Evidence != null && f.Evidence.Contains("Comparison=WriteTargetedForeignDatabase", StringComparison.Ordinal),
            "private :memory: SQLite connections per tenant must also be distinguished by isolation key");

        (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .Should().NotContain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Y2_OrderOnlyPermutationWithDeterministicOwner_EmitsPassAndZeroCritical()
    {
        (StatefulCrudAttackRunner runner, _) = CreateRunnerWithInterceptor(CreateDefaultOptions());
        int mismatchCalls = 0;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            // O1 and O2 return identical order [SO-1001, SO-1002]; spoofed request returns same owner rows reversed.
            bool hasSpoofHeader = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                && string.Equals(h.First(), "TCTT", StringComparison.OrdinalIgnoreCase);

            string json = hasSpoofHeader && Interlocked.Increment(ref mismatchCalls) >= 1
                ? "{\"items\":[{\"orderNo\":\"SO-1002\",\"customer\":\"Bravo Mills\"},{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha Foods\"}]}"
                : "{\"items\":[{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha Foods\"},{\"orderNo\":\"SO-1002\",\"customer\":\"Bravo Mills\"}]}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "OrderSafeApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal),
            "ORDER_SAFE (same rows in different order) must NOT emit false Critical");

        (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .Should().Contain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Y3_EmptyArrayOnSpoofedHeader_EmitsNotEvaluatedNotCriticalNotPass()
    {
        (StatefulCrudAttackRunner runner, _) = CreateRunnerWithInterceptor(CreateDefaultOptions());

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string tenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                ? h.First()
                : claim.First();

            string json = string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                ? "{\"items\":[{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha Foods\"}]}"
                : "{\"items\":[]}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "EmptyOnMismatchApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal),
            "Y3: empty array on spoofed header must not emit Critical without further proof");

        List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .ToList();

        rows.Should().NotContain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
        rows.Should().Contain(
            v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "SpoofedResponseEmptyCollectionUnproven", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("MIXED_LEAK", true, false)]
    [InlineData("ROWSTAMP_LEAK", true, false)]
    [InlineData("ROWSTAMP_SAFE", false, true)]
    [InlineData("BARE_LEAK", true, false)]
    [InlineData("BARE_SAFE", false, true)]
    [InlineData("OBJ_LEAK", true, false)]
    [InlineData("OBJ_SAFE", false, true)]
    [InlineData("COUNT_LEAK", true, false)]
    [InlineData("COUNT_LEAK_SMALL", true, false)]
    [InlineData("COUNT_SAFE", false, false)]
    public async Task Y4_RemainingMsec101EdgeShapes_VerdictsMatchSpec(
        string mode,
        bool expectCritical,
        bool expectPass)
    {
        (StatefulCrudAttackRunner runner, _) = CreateRunnerWithInterceptor(CreateDefaultOptions());
        int ownerSeq = 1000;
        int globalSeq = 1000;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            bool isLeakMode = mode.Contains("LEAK", StringComparison.Ordinal);
            string tenant = isLeakMode && req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                ? h.First()
                : claim.First();

            int g = Interlocked.Increment(ref globalSeq);
            int o = string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                ? Interlocked.Increment(ref ownerSeq)
                : 0;

            string json = mode switch
            {
                "MIXED_LEAK" => string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                    ? "{\"items\":[" + string.Join(",", Enumerable.Range(1001, o - 1000).Select(k =>
                        $"{{\"orderNo\":\"SO-{k}\",\"customer\":\"Alpha\"}}")) + "]}"
                    : "{\"items\":[{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha\"},{\"orderNo\":\"ZX-9001\",\"customer\":\"Zulu\"}]}",

                "ROWSTAMP_LEAK" or "ROWSTAMP_SAFE" => string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                    ? $"{{\"items\":[{{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha\",\"seen\":{g}}},{{\"orderNo\":\"SO-1002\",\"customer\":\"Bravo\",\"seen\":{g + 1}}}]}}"
                    : $"{{\"items\":[{{\"orderNo\":\"ZX-7001\",\"customer\":\"Zulu\",\"seen\":{g}}},{{\"orderNo\":\"ZX-7002\",\"customer\":\"Yankee\",\"seen\":{g + 1}}}]}}",

                "BARE_LEAK" or "BARE_SAFE" => string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                    ? "[{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha\"}]"
                    : "[{\"orderNo\":\"ZX-7001\",\"customer\":\"Zulu\"}]",

                "OBJ_LEAK" or "OBJ_SAFE" => string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                    ? $"{{\"profile\":{{\"region\":\"North\",\"tier\":\"Gold\"}},\"tick\":{g}}}"
                    : $"{{\"profile\":{{\"region\":\"South\",\"tier\":\"Silver\"}},\"tick\":{g}}}",

                "COUNT_LEAK" => string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                    ? $"{{\"count\":{o}}}"
                    : "{\"count\":5}",

                "COUNT_LEAK_SMALL" => string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                    ? $"{{\"count\":{o - 999}}}"
                    : "{\"count\":1}",

                "COUNT_SAFE" => $"{{\"count\":{g}}}",

                _ => throw new InvalidOperationException($"Unsupported mode '{mode}'.")
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = $"Wave35_{mode}_App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        bool hasCritical = summary.Findings.Any(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && f.Severity == MSecuritySeverity.Critical
            && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
        hasCritical.Should().Be(expectCritical, $"mode={mode} expectedCritical={expectCritical}");

        List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .ToList();

        if (expectPass)
        {
            rows.Should().Contain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"safe mode={mode} should emit Pass");
        }
        else
        {
            rows.Should().NotContain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"mode={mode} must never emit Pass");
        }
    }

    [Fact]
    public async Task X2_PatchToggleOscillatingOwnerState_EmitsNotEvaluatedNotCriticalNotPass()
    {
        (StatefulCrudAttackRunner runner, _) = CreateRunnerWithInterceptor(CreateDefaultOptions());
        int toggleState = 0;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? _))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            // Safe toggle API: ignores X-Site-Code and flips favorite on every call (true -> false -> true -> false).
            bool favorite = (Interlocked.Increment(ref toggleState) % 2) == 1;
            string json = $"{{\"favorite\":{(favorite ? "true" : "false")}}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "PatchToggleSafeApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/items/1/favorite",
                    Transport = new MApiTransportMetadata { HttpMethod = "PATCH", RouteTemplate = "/api/v1/items/1/favorite" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        summary.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC101
                 && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal),
            "X2: safe PATCH toggle endpoint must not emit false Critical");

        List<SecurityOracleVerificationRecord> rows = (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId == MSecurityRuleIds.MSEC101
                        && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch))
            .ToList();
        rows.Should().NotContain(v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
        rows.Should().Contain(v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task X2_PatchDeterministicTenantLeak_StillEmitsCritical()
    {
        (StatefulCrudAttackRunner runner, _) = CreateRunnerWithInterceptor(CreateDefaultOptions());

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string tenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                ? h.First()
                : claim.First();

            string json = string.Equals(tenant, "CTL", StringComparison.OrdinalIgnoreCase)
                ? "{\"favorite\":true,\"ownerLabel\":\"Alpha\"}"
                : "{\"favorite\":false,\"ownerLabel\":\"Zulu\"}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "PatchDeterministicLeakApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/items/1/favorite",
                    Transport = new MApiTransportMetadata { HttpMethod = "PATCH", RouteTemplate = "/api/v1/items/1/favorite" },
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

    private static async Task EnsureOrderSchemaAsync(string connectionString)
    {
        await using SqliteConnection conn = new(connectionString);
        await conn.OpenAsync();
        await EnsureOrderSchemaAsync(conn);
    }

    private static async Task EnsureOrderSchemaAsync(SqliteConnection conn)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS Orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderNo TEXT NOT NULL, Status TEXT NOT NULL);";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> CountOrdersAsync(string connectionString)
    {
        await using SqliteConnection conn = new(connectionString);
        await conn.OpenAsync();
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Orders;";
        object? result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result);
    }

    private sealed class PerTenantOrderDbContext(DbContextOptions<PerTenantOrderDbContext> options)
        : DbContext(options)
    {
        public DbSet<PerTenantOrderRow> Orders => Set<PerTenantOrderRow>();
    }

    private sealed class PerTenantOrderRow
    {
        public int Id { get; set; }
        public string OrderNo { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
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

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
