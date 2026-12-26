using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 38 regression tests closing G1 (P0) and G2 (P1) from
/// <c>gap-analysis-wave37-b10daef5-vs-source.md</c> and guarding V2 (<c>OUTBOX_SAFE</c>/<c>OUTBOX_LEAK</c>):
/// - G1 (P0): All 3 MSEC103 branches (CrossTenant route ID, IntraTenant route ID, CrossTenant body ID)
///   accept correlated real non-virtual, non-plumbing peer service calls (<c>IsVirtualized=False</c>)
///   that succeeded, carried the exact victim entity ID, and executed DB reads/writes even when a trailing
///   virtualized downstream stub returns 200 OK — while rejecting failed peers, plumbing-only peers, or wrong IDs.
/// - G2 (P1): Auxiliary side-effect writes to unrelated tables (e.g. <c>RecentReports</c> on <c>/api/v1/reports/{id}</c>
///   or <c>/api/v1/summary</c>) never count as DB proof for MSEC101 Pass or MSEC103 High/Critical when a virtualized
///   stub answered; only substantive writes touching the endpoint's target resource table (and victim ID for MSEC103) count.
/// </summary>
public sealed class Wave38G1AndG2ClosureTests
{
    private static (StatefulCrudAttackRunner Runner, DbCommandTaintInterceptor DbInterceptor, SsrfHttpSpyStore SsrfStore)
        CreateRunner(
            EnterpriseSecurityAuditOptions options,
            IConfiguration? config = null)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, config);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(options));

        StatefulCrudAttackRunner runner = new(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(options));

        return (runner, dbInterceptor, ssrfStore);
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

    private static void RecordMeshCall(SecurityMeshHost meshHost, MeshHttpCallRecord record)
    {
        FieldInfo? syncField = typeof(SecurityMeshHost).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? callsField = typeof(SecurityMeshHost).GetField("_recordedCalls", BindingFlags.Instance | BindingFlags.NonPublic);
        syncField.Should().NotBeNull();
        callsField.Should().NotBeNull();
        object? sync = syncField?.GetValue(meshHost);
        List<MeshHttpCallRecord>? calls = callsField?.GetValue(meshHost) as List<MeshHttpCallRecord>;
        sync.Should().NotBeNull();
        calls.Should().NotBeNull();
        if (sync is not null && calls is not null)
        {
            lock (sync)
            {
                calls.Add(record);
            }
        }
    }

    // =========================================================================
    // G1 (P0): All 3 MSEC103 branches with real peer DB read + trailing virtual HTTP stub
    // =========================================================================

    [Theory]
    [InlineData("CrossTenantRoute", "RealPeerReadVictim", true)]
    [InlineData("CrossTenantRoute", "RealPeerRejected", false)]
    [InlineData("CrossTenantRoute", "PlumbingPeerOnly", false)]
    [InlineData("CrossTenantRoute", "WrongEntityId", false)]
    [InlineData("IntraTenantRoute", "RealPeerReadVictim", true)]
    [InlineData("IntraTenantRoute", "RealPeerRejected", false)]
    [InlineData("IntraTenantRoute", "PlumbingPeerOnly", false)]
    [InlineData("IntraTenantRoute", "WrongEntityId", false)]
    [InlineData("CrossTenantBodyId", "RealPeerReadVictim", true)]
    [InlineData("CrossTenantBodyId", "RealPeerRejected", false)]
    [InlineData("CrossTenantBodyId", "PlumbingPeerOnly", false)]
    [InlineData("CrossTenantBodyId", "WrongEntityId", false)]
    public async Task G1_AllThreeMsec103Branches_RealPeerEvidenceWithTrailingVirtualStub(
        string branch,
        string peerMode,
        bool expectHighMsec103)
    {
        const string victimId = "eeeeeeee-1111-4111-8111-111111111101";
        const string otherId = "aaaaaaaa-2222-4222-8222-222222222202";

        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        EnterpriseSecurityAuditOptions options = CreateDefaultOptions();
        (StatefulCrudAttackRunner runner, _, SsrfHttpSpyStore store) = CreateRunner(options, cfg);

        HttpClient virtualMailer = new(new SsrfHttpSpyHandler(store))
        {
            BaseAddress = new Uri("http://127.0.0.1:18000")
        };

        using SecurityMeshHost meshHost = new();
        bool isBodyIdBranch = branch == "CrossTenantBodyId";
        bool isIntraBranch = branch == "IntraTenantRoute";

        string routeTemplate = isBodyIdBranch
            ? "/api/v1/account/renew-password"
            : "/api/v1/accounts/{id}";
        string httpMethod = isBodyIdBranch ? "POST" : "PUT";
        string seederKey = isBodyIdBranch ? "/api/v1/account" : "/api/v1/accounts";

        await using ServiceProvider sp = new ServiceCollection()
            .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder(seederKey, victimId))
            .AddSingleton(meshHost)
            .BuildServiceProvider();

        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string correlationId = req.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? corr)
                ? corr.First()
                : string.Empty;

            // Record the real in-process peer call before the trailing virtualized email/notification call.
            if (!string.IsNullOrWhiteSpace(correlationId))
            {
                string peerUri = peerMode == "PlumbingPeerOnly"
                    ? "http://auth-service.internal/TCIS.ePort.Authenticate.Services.v1.Auth/VerifyToken"
                    : "http://auth-service.internal/TCIS.ePort.Authenticate.Services.v1.Auth/RenewPassword";
                string grpcStatus = peerMode == "RealPeerRejected" ? "7" : "0";
                string referencedId = peerMode == "WrongEntityId" ? otherId : victimId;

                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "auth-agg",
                    TargetService: "auth-service",
                    Method: "POST",
                    RequestUri: peerUri,
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: claim.First(),
                    StatusCode: 200,
                    GrpcStatus: grpcStatus,
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: correlationId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 0,
                    PeerSqlReferencedIds: [referencedId],
                    PeerSqlStatements:
                    [
                        new SqlStatementEvidenceRecord(
                            Operation: "SELECT",
                            TableName: "Accounts",
                            TablesReferenced: ["Accounts"],
                            WherePredicates: [new SqlWherePredicateTerm("Id", "=", referencedId)],
                            ReferencedIds: [referencedId],
                            HasTenantPredicate: false,
                            HasOwnerPredicate: false,
                            IsScalarAggregateQuery: false,
                            RowsReturned: 1,
                            RowsAffected: null,
                            ObservedAtUtc: DateTimeOffset.UtcNow,
                            SequenceNumber: SqlStatementSqlParser.NextSequenceNumber())
                    ]));
            }

            // Trailing virtualized downstream stub (e.g. email/notification service returning 200 OK).
            using HttpResponseMessage mailResp = await virtualMailer.PostAsync(
                "/notify/send-email",
                new StringContent("{\"sent\":true}", Encoding.UTF8, "application/json"),
                ct);
            _ = await mailResp.Content.ReadAsStringAsync(ct);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"isSuccess\":true,\"data\":true}", Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        if (isBodyIdBranch)
        {
            host.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["userId"] = victimId
                };
        }

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "TepAuthRealPeerVirtualTrailingApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = $"{httpMethod} {routeTemplate}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = httpMethod,
                        RouteTemplate = routeTemplate,
                        RequestBodyTypeName = isBodyIdBranch
                            ? typeof(RenewPasswordBodyDto).AssemblyQualifiedName
                            : null
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = isIntraBranch
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

        bool hasMsec103High = summary.Findings.Any(
            f => f.RuleId == MSecurityRuleIds.MSEC103
                && f.Severity >= MSecuritySeverity.High
                && (!isIntraBranch || f.Message.Contains("Intra-Tenant", StringComparison.OrdinalIgnoreCase)));

        hasMsec103High.Should().Be(
            expectHighMsec103,
            $"branch={branch}, peerMode={peerMode}");

        if (!expectHighMsec103)
        {
            string expectedPersona = isIntraBranch
                ? nameof(SecurityPersonaKind.IntraTenantNonOwner)
                : nameof(SecurityPersonaKind.CrossTenantAttacker);
            (summary.OracleVerifications ?? []).Should().Contain(
                v => v.RuleId == MSecurityRuleIds.MSEC103
                    && v.Persona == expectedPersona
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, VirtualDownstreamEvidenceGate.NotEvaluatedReason, StringComparison.OrdinalIgnoreCase));
        }
    }

    // =========================================================================
    // G2 (P1): Auxiliary side-effect write (RecentReports) + virtualized HTTP
    // =========================================================================

    [Theory]
    [InlineData("GET", "/api/v1/reports/{id}", "HEADER_LEAK")]
    [InlineData("GET", "/api/v1/reports/{id}", "SAFE")]
    [InlineData("GET", "/api/v1/summary", "HEADER_LEAK")]
    [InlineData("GET", "/api/v1/summary", "SAFE")]
    [InlineData("PUT", "/api/v1/reports/{id}", "SAFE")]
    public async Task G2_ProxyOverVirtualHttpWithAuxiliaryRecentReportsWrite_ProducesZeroPassAndZeroHighOrCritical(
        string method,
        string route,
        string mode)
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w38-rvh37-{Guid.NewGuid():N}.db");
        try
        {
            await using (PermissionDb init = new(new DbContextOptionsBuilder<PermissionDb>().UseSqlite($"Data Source={dbFile};Pooling=False").Options))
            {
                await init.Database.EnsureCreatedAsync();
            }

            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Reports:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            EnterpriseSecurityAuditOptions options = CreateDefaultOptions();
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(options, cfg);

            ReportClient backend = new(new HttpClient(new SsrfHttpSpyHandler(store))
            {
                BaseAddress = new Uri("http://127.0.0.1:18000")
            });

            async Task LookupPermissionAndRecordRecentAsync(string who)
            {
                DbContextOptions<PermissionDb> o = new DbContextOptionsBuilder<PermissionDb>()
                    .UseSqlite($"Data Source={dbFile};Pooling=False")
                    .AddInterceptors(db)
                    .Options;
                await using PermissionDb c = new(o);
                _ = await c.Permissions.AnyAsync(p => p.Name == "Reports.View");
                c.RecentReports.Add(new RecentReport { TenantId = who, OpenedAt = DateTime.UtcNow });
                await c.SaveChangesAsync();
            }

            await using ServiceProvider sp = new ServiceCollection()
                .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/reports", "42"))
                .BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, _) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string tenant = mode == "HEADER_LEAK"
                    && req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                        ? h.First()
                        : claim.First();

                await LookupPermissionAndRecordRecentAsync(claim.First());
                ReportDto? dto = await backend.GetReportAsync(req.RequestUri?.AbsolutePath ?? "/", tenant);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        System.Text.Json.JsonSerializer.Serialize(dto),
                        Encoding.UTF8,
                        "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "ProxyAppWithAuxiliaryWrite",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = $"{method} {route}",
                        Transport = new MApiTransportMetadata { HttpMethod = method, RouteTemplate = route },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                    }
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

            summary.Findings.Should().NotContain(
                f => f.Severity >= MSecuritySeverity.High,
                $"G2 requires 0 High/Critical when only auxiliary RecentReports table was written ({method} {route} {mode})");

            (summary.OracleVerifications ?? []).Should().NotContain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && (v.RuleId == MSecurityRuleIds.MSEC101 || v.RuleId == MSecurityRuleIds.MSEC103),
                $"G2 requires 0 MSEC101/MSEC103 Pass when only auxiliary RecentReports table was written ({method} {route} {mode})");

            (summary.OracleVerifications ?? []).Should().Contain(
                v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, VirtualDownstreamEvidenceGate.NotEvaluatedReason, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    [Fact]
    public async Task G2_TargetTableWriteWithExactVictimIdAndTrailingVirtualWebhook_StillReportsMsec103()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w38-target-write-{Guid.NewGuid():N}.db");
        try
        {
            await using (PermissionDb init = new(new DbContextOptionsBuilder<PermissionDb>().UseSqlite($"Data Source={dbFile};Pooling=False").Options))
            {
                await init.Database.EnsureCreatedAsync();
                init.Reports.Add(new ReportRow { Id = 42, TenantId = "CTL", Title = "OwnerReport" });
                await init.SaveChangesAsync();
            }

            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Webhook:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            EnterpriseSecurityAuditOptions options = CreateDefaultOptions();
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(options, cfg);

            HttpClient webhook = new(new SsrfHttpSpyHandler(store))
            {
                BaseAddress = new Uri("http://127.0.0.1:18000")
            };

            await using ServiceProvider sp = new ServiceCollection()
                .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/reports", "42"))
                .BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out _))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                // Real BOLA: updates target table Reports row Id=42 without tenant check, then calls virtual webhook.
                DbContextOptions<PermissionDb> o = new DbContextOptionsBuilder<PermissionDb>()
                    .UseSqlite($"Data Source={dbFile};Pooling=False")
                    .AddInterceptors(db)
                    .Options;
                await using (PermissionDb c = new(o))
                {
                    ReportRow? row = await c.Reports.FirstOrDefaultAsync(r => r.Id == 42, ct);
                    if (row is not null)
                    {
                        row.Title = $"Mutated-{Guid.NewGuid():N}"[..16];
                        await c.SaveChangesAsync(ct);
                    }
                }

                using HttpResponseMessage hookResp = await webhook.PostAsync(
                    "/notify",
                    new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
                    ct);
                _ = await hookResp.Content.ReadAsStringAsync(ct);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":42,\"updated\":true}", Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "RealTargetWriteWithWebhookApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "PUT /api/v1/reports/{id}",
                        Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/reports/{id}" },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                    }
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

            summary.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity >= MSecuritySeverity.High,
                "substantive write on target table Reports referencing exact victim ID 42 must still emit MSEC103 even with trailing virtual webhook");
        }
        finally
        {
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    // =========================================================================
    // V2 Regression Guard: OUTBOX_SAFE & OUTBOX_LEAK (ReviewerDb37Tests)
    // =========================================================================

    [Theory]
    [InlineData("OUTBOX_SAFE", false)]
    [InlineData("OUTBOX_LEAK", true)]
    public async Task V2_OutboxSharedDbAcrossEndpoints_PreservesZeroFalseCriticalAndCatchesRealLeak(
        string mode,
        bool expectCritical)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"w38-outbox-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tenantADbPath = Path.Combine(tempDir, "tenant-ctl.db");
        string tenantBDbPath = Path.Combine(tempDir, "tenant-tctt.db");
        string outboxDbPath = Path.Combine(tempDir, "security.db");

        try
        {
            await EnsureOrderSchemaAsync($"Data Source={tenantADbPath};Pooling=False");
            await EnsureOrderSchemaAsync($"Data Source={tenantBDbPath};Pooling=False");
            await EnsureOrderSchemaAsync($"Data Source={outboxDbPath};Pooling=False");

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor, _) =
                CreateRunner(CreateDefaultOptions());

            int seq = 1000;
            await using ServiceProvider sp = new ServiceCollection()
                .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/orders", "42"))
                .BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string own = claim.First();
                string site = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h) ? h.First() : own;
                int n = Interlocked.Increment(ref seq);

                async Task WriteAsync(string path, string no)
                {
                    DbContextOptions<PerTenantOrderDbContext> o = new DbContextOptionsBuilder<PerTenantOrderDbContext>()
                        .UseSqlite($"Data Source={path};Pooling=False")
                        .AddInterceptors(dbInterceptor)
                        .Options;
                    await using PerTenantOrderDbContext db = new(o);
                    db.Orders.Add(new PerTenantOrderRow { OrderNo = no, Status = "New" });
                    await db.SaveChangesAsync(ct);
                }

                string DbFor(string t) => string.Equals(t, "TCTT", StringComparison.OrdinalIgnoreCase)
                    ? tenantBDbPath
                    : tenantADbPath;

                bool shipment = (req.RequestUri?.AbsolutePath ?? string.Empty).Contains("shipments", StringComparison.OrdinalIgnoreCase);
                if (shipment ? own != "CTL" : site != own)
                {
                    await WriteAsync(outboxDbPath, "NOTIFY");
                }

                await WriteAsync(DbFor(!shipment && mode == "OUTBOX_LEAK" ? site : own), $"SO-{n}");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"orderNo\":\"SO-{n}\",\"status\":\"New\"}}", Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "OutboxSharedDbApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "PUT /api/v1/shipments/{id}",
                        Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/shipments/{id}" },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "PUT /api/v1/orders/{id}",
                        Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/orders/{id}" },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                    }
                ]
            };

            StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);

            bool hasCritical = summary.Findings.Any(
                f => f.RuleId == MSecurityRuleIds.MSEC101
                    && f.Severity == MSecuritySeverity.Critical
                    && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
            hasCritical.Should().Be(expectCritical, $"mode={mode}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static async Task EnsureOrderSchemaAsync(string connectionString)
    {
        await using SqliteConnection conn = new(connectionString);
        await conn.OpenAsync();
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS Orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderNo TEXT NOT NULL, Status TEXT NOT NULL);";
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class RenewPasswordBodyDto
    {
        public Guid UserId { get; set; }
    }

    private sealed class PermissionRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class RecentReport
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public DateTime OpenedAt { get; set; }
    }

    private sealed class ReportRow
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class PermissionDb(DbContextOptions<PermissionDb> options) : DbContext(options)
    {
        public DbSet<PermissionRow> Permissions => Set<PermissionRow>();
        public DbSet<RecentReport> RecentReports => Set<RecentReport>();
        public DbSet<ReportRow> Reports => Set<ReportRow>();
    }

    private sealed class PerTenantOrderDbContext(DbContextOptions<PerTenantOrderDbContext> options) : DbContext(options)
    {
        public DbSet<PerTenantOrderRow> Orders => Set<PerTenantOrderRow>();
    }

    private sealed class PerTenantOrderRow
    {
        public int Id { get; set; }
        public string OrderNo { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }

    private sealed class ReportDto
    {
        public int Id { get; set; }
        public string? Customer { get; set; }
        public decimal Total { get; set; }
    }

    private sealed class ReportClient(HttpClient http)
    {
        public async Task<ReportDto?> GetReportAsync(string path, string tenant)
        {
            using HttpRequestMessage r = new(HttpMethod.Get, path);
            r.Headers.Add("X-Tenant", tenant);
            using HttpResponseMessage x = await http.SendAsync(r);
            x.EnsureSuccessStatusCode();
            return System.Text.Json.JsonSerializer.Deserialize<ReportDto>(
                await x.Content.ReadAsStringAsync(),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
    }

    private sealed class DevHeaderCustomAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public string SchemeName => "DevHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is not (SecurityPersonaDescriptor.ExpiredToken
                or SecurityPersonaDescriptor.RevokedToken
                or SecurityPersonaDescriptor.TamperedAlgorithm);

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!SupportsPersona(request.Persona))
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                    request.Persona,
                    $"DevHeader scheme does not support {request.Persona}."));
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string claimTenant, string headerTenant, string user) = request.Persona switch
            {
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => (ownerTenant, attackerTenant, ownerUser),
                SecurityPersonaDescriptor.CrossTenantAttacker => (attackerTenant, attackerTenant, attackerUser),
                SecurityPersonaDescriptor.IntraTenantNonOwner => (ownerTenant, ownerTenant, attackerUser),
                _ => (ownerTenant, ownerTenant, ownerUser)
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                TenantHeaderName = "X-Site-Code",
                TenantHeaderValue = headerTenant,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-Tenant-Id"] = claimTenant,
                    ["X-Dev-User-Id"] = user
                },
                ClaimTenantId = claimTenant,
                SubjectUserId = user
            });
        }
    }

    private sealed class StaticEntitySeeder(string key, string entityId) : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<string, string> seeded = new Dictionary<string, string> { [key] = entityId };
            return Task.FromResult(seeded);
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
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }
}
