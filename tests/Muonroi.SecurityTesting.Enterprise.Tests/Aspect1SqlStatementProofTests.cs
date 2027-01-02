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
using Testcontainers.PostgreSql;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 1 (Proof / S2) regression suite verifying:
/// 1. Per-statement <see cref="SqlStatementEvidenceRecord"/> + <see cref="SqlStatementProofOracle"/> across all 27
///    real-SQLite peer &amp; side-table scenarios (zero legacy fallback, zero table-name denylists).
/// 2. Narrowed post-read continuation (<c>LOAD_THEN_CHECK_SAFE</c> with audit write, common access log,
///    unmatched alert call, vs real leak with common access log and victim-row field echo).
/// 3. Positive target-table identity (EF <c>IModel</c> PK-not-FK, ambiguous PK -> <c>NotEvaluated</c>,
///    no-<c>DbContext</c> non-route table -> <c>NotEvaluated</c>, unknown/zero <c>RowsAffected</c> never proof).
/// 4. Per-host &amp; per-correlation-ID virtual gRPC isolation (zero process-global static interference).
/// 5. Real PostgreSQL (<c>Npgsql.EntityFrameworkCore.PostgreSQL</c> 8.0.11 + Testcontainers) EF Core writes &amp; reads
///    with zero <see cref="InvalidCastException"/> (proving <c>DbDataReader</c> is never wrapped).
/// </summary>
public sealed class Aspect1SqlStatementProofTests
{
    private static (StatefulCrudAttackRunner Runner, DbCommandTaintInterceptor DbInterceptor, SsrfHttpSpyStore SsrfStore)
        CreateRunner(EnterpriseSecurityAuditOptions options, IConfiguration? config = null)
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
        AuthAdapter = new DevHeaderAdapter("CTL", "TCTT", "u-ctl", "u-tctt"),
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
    // 1. All 21 real-SQLite peer SQL scenarios across all 3 MSEC103 branches
    // =========================================================================

    [Theory]
    [InlineData("CrossTenantRoute", "NOFILTER_LEAK", true)]
    [InlineData("IntraTenantRoute", "NOFILTER_LEAK", true)]
    [InlineData("CrossTenantBodyId", "NOFILTER_LEAK", true)]
    [InlineData("CrossTenantRoute", "FIRST_SAFE", false)]
    [InlineData("IntraTenantRoute", "FIRST_SAFE", false)]
    [InlineData("CrossTenantBodyId", "FIRST_SAFE", false)]
    [InlineData("CrossTenantRoute", "LOOKUP_THEN_MISS_SAFE", false)]
    [InlineData("IntraTenantRoute", "LOOKUP_THEN_MISS_SAFE", false)]
    [InlineData("CrossTenantBodyId", "LOOKUP_THEN_MISS_SAFE", false)]
    [InlineData("CrossTenantRoute", "ANY_SAFE", false)]
    [InlineData("IntraTenantRoute", "ANY_SAFE", false)]
    [InlineData("CrossTenantBodyId", "ANY_SAFE", false)]
    [InlineData("CrossTenantRoute", "COUNT_SAFE", false)]
    [InlineData("IntraTenantRoute", "COUNT_SAFE", false)]
    [InlineData("CrossTenantBodyId", "COUNT_SAFE", false)]
    [InlineData("CrossTenantRoute", "OWNERFILTER_LOOKUP_SAFE", false)]
    [InlineData("IntraTenantRoute", "OWNERFILTER_LOOKUP_SAFE", false)]
    [InlineData("CrossTenantBodyId", "OWNERFILTER_LOOKUP_SAFE", false)]
    [InlineData("CrossTenantRoute", "TENANTCONFIG_THEN_LEAK", true)]
    [InlineData("IntraTenantRoute", "TENANTCONFIG_THEN_LEAK", true)]
    [InlineData("CrossTenantBodyId", "TENANTCONFIG_THEN_LEAK", true)]
    public async Task Aspect1_RealSqlitePeerSql_All21CasesMatchExpectedVerdict(
        string branch,
        string peerMode,
        bool expectHighMsec103)
    {
        const string victimId = "eeeeeeee-1111-4111-8111-111111111101";
        string dbFile = Path.Combine(Path.GetTempPath(), $"a1-peer-{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile};Pooling=False";
        try
        {
            DbContextOptions<PeerDb> dbo = new DbContextOptionsBuilder<PeerDb>().UseSqlite(connStr).Options;
            await using (PeerDb init = new(dbo))
            {
                await init.Database.EnsureCreatedAsync();
                init.Accounts.Add(new AccountRow { Id = Guid.Parse(victimId), TenantId = "CTL", OwnerId = "u-ctl" });
                init.Policies.Add(new PolicyRow { Name = "default" });
                init.Configs.AddRange(new ConfigRow { TenantId = "CTL" }, new ConfigRow { TenantId = "TCTT" });
                await init.SaveChangesAsync();
            }

            using ScopedEfSqlAuditListener listener = new();
            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            (StatefulCrudAttackRunner runner, _, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);

            HttpClient virtualMailer = new(new SsrfHttpSpyHandler(store))
            {
                BaseAddress = new Uri("http://127.0.0.1:18000")
            };

            using SecurityMeshHost meshHost = new();
            bool isBodyIdBranch = branch == "CrossTenantBodyId";
            bool isIntraBranch = branch == "IntraTenantRoute";

            string routeTemplate = isBodyIdBranch ? "/api/v1/account/renew-password" : "/api/v1/accounts/{id}";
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

                if (!string.IsNullOrWhiteSpace(correlationId))
                {
                    string who = req.Headers.TryGetValues("X-Dev-User-Id", out IEnumerable<string>? u) ? u.First() : string.Empty;
                    string t = claim.First();
                    Guid vid = Guid.Parse(victimId);
                    List<ObservedSqlCommand> cmds;
                    using (listener.BeginCapture(out cmds))
                    {
                        await using PeerDb p = new(dbo);
                        switch (peerMode)
                        {
                            case "NOFILTER_LEAK":
                                _ = await p.Accounts.FirstOrDefaultAsync(x => x.Id == vid, ct);
                                break;
                            case "FIRST_SAFE":
                                _ = await p.Accounts.FirstOrDefaultAsync(x => x.Id == vid && x.TenantId == t && x.OwnerId == who, ct);
                                break;
                            case "ANY_SAFE":
                                _ = await p.Accounts.AnyAsync(x => x.Id == vid && x.TenantId == t && x.OwnerId == who, ct);
                                break;
                            case "COUNT_SAFE":
                                _ = await p.Accounts.CountAsync(x => x.Id == vid && x.TenantId == t && x.OwnerId == who, ct);
                                break;
                            case "LOOKUP_THEN_MISS_SAFE":
                                _ = await p.Policies.FirstOrDefaultAsync(x => x.Name == "default", ct);
                                _ = await p.Accounts.FirstOrDefaultAsync(x => x.Id == vid && x.TenantId == t && x.OwnerId == who, ct);
                                break;
                            case "OWNERFILTER_LOOKUP_SAFE":
                                _ = await p.Policies.FirstOrDefaultAsync(x => x.Name == "default", ct);
                                _ = await p.Accounts.FirstOrDefaultAsync(x => x.Id == vid && x.OwnerId == who, ct);
                                break;
                            case "TENANTCONFIG_THEN_LEAK":
                                _ = await p.Configs.FirstOrDefaultAsync(x => x.TenantId == t, ct);
                                _ = await p.Accounts.FirstOrDefaultAsync(x => x.Id == vid, ct);
                                break;
                        }
                    }

                    ScopedSqlCommandSummary q = ScopedEfSqlAuditListener.SummarizeCommands(cmds);
                    RecordMeshCall(meshHost, new MeshHttpCallRecord(
                        SourceService: "auth-agg",
                        TargetService: "auth-service",
                        Method: "POST",
                        RequestUri: "http://auth-service.internal/TCIS.ePort.Authenticate.Services.v1.Auth/RenewPassword",
                        HadAuthorizationHeader: true,
                        TenantHeaderValue: t,
                        StatusCode: 200,
                        GrpcStatus: "0",
                        TimestampUtc: DateTimeOffset.UtcNow,
                        CorrelationId: correlationId,
                        IsVirtualized: false,
                        PeerSqlReadCount: q.ReadCount,
                        PeerSqlWriteCount: q.WriteCount,
                        PeerSqlReferencedIds: q.ReferencedIds,
                        PeerSqlReadTables: q.ReadTables,
                        PeerSqlStatements: q.Statements));
                }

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
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["userId"] = victimId };
            }

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Aspect1PeerSqlApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = $"{httpMethod} {routeTemplate}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = httpMethod,
                            RouteTemplate = routeTemplate,
                            RequestBodyTypeName = isBodyIdBranch ? typeof(RenewPasswordBodyDto).AssemblyQualifiedName : null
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

            hasMsec103High.Should().Be(expectHighMsec103, $"branch={branch}, peerMode={peerMode}");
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
    // 2. All 6 side-table UPDATE scenarios (zero denylists — positive table identity only)
    // =========================================================================

    [Theory]
    [InlineData("RecentReports2")]
    [InlineData("ReportHistory")]
    [InlineData("ReportStatistics")]
    [InlineData("ReportCounters")]
    [InlineData("ReportLocks")]
    [InlineData("NotificationQueue")]
    public async Task Aspect1_SideTableUpdateCarryingVictimId_NeverEmitsHigh(string sideTable)
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"a1-side-{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile};Pooling=False";
        try
        {
            await using (SideTableDb init = new(new DbContextOptionsBuilder<SideTableDb>().UseSqlite(connStr).Options))
            {
                await init.Database.EnsureCreatedAsync();
                init.Reports.Add(new ReportRow { Id = 42, TenantId = "CTL", Title = "OwnerReport" });
                await init.SaveChangesAsync();
#pragma warning disable EF1002
                await init.Database.ExecuteSqlRawAsync($"CREATE TABLE {sideTable} (ReportId INTEGER PRIMARY KEY, Hits INTEGER NOT NULL); INSERT INTO {sideTable} VALUES (42, 0);");
#pragma warning restore EF1002
            }

            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Webhook:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);

            HttpClient webhook = new(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") };

            await using ServiceProvider sp = new ServiceCollection()
                .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/reports", "42"))
                .BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out _))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                DbContextOptions<SideTableDb> o = new DbContextOptionsBuilder<SideTableDb>()
                    .UseSqlite(connStr)
                    .AddInterceptors(db)
                    .Options;
                await using (SideTableDb c = new(o))
                {
#pragma warning disable EF1002
                    await c.Database.ExecuteSqlRawAsync($"UPDATE {sideTable} SET Hits = Hits + 1 WHERE ReportId = @id", [new SqliteParameter("@id", 42)], ct);
#pragma warning restore EF1002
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
                ApplicationName = "Aspect1SideTableApp",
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
            summary.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity >= MSecuritySeverity.High,
                $"side-table UPDATE on '{sideTable}' must never prove MSEC103");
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
    // 3. LOAD_THEN_CHECK_SAFE & narrowed post-read continuation (Point 1)
    // =========================================================================

    [Theory]
    [InlineData("CrossTenantRoute", "REFUSAL_GENERIC_200", false)]
    [InlineData("IntraTenantRoute", "REFUSAL_GENERIC_200", false)]
    [InlineData("CrossTenantBodyId", "REFUSAL_GENERIC_200", false)]
    [InlineData("CrossTenantRoute", "REFUSAL_WITH_AUDIT_WRITE", false)]
    [InlineData("CrossTenantRoute", "REFUSAL_WITH_COMMON_ACCESS_LOG", false)]
    [InlineData("CrossTenantRoute", "REFUSAL_WITH_UNMATCHED_ALERT_CALL", false)]
    [InlineData("CrossTenantRoute", "LEAK_WITH_COMMON_ACCESS_LOG", true)]
    [InlineData("IntraTenantRoute", "LEAK_WITH_COMMON_ACCESS_LOG", true)]
    [InlineData("CrossTenantBodyId", "LEAK_WITH_COMMON_ACCESS_LOG", true)]
    public async Task Aspect1_LoadThenCheckSafe_WholePostReadEffectComparison(
        string branch,
        string mode,
        bool expectHighMsec103)
    {
        const string victimId = "eeeeeeee-1111-4111-8111-111111111101";
        string dbFile = Path.Combine(Path.GetTempPath(), $"a1-loadcheck-{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile};Pooling=False";
        try
        {
            DbContextOptions<PeerDb> dbo = new DbContextOptionsBuilder<PeerDb>().UseSqlite(connStr).Options;
            await using (PeerDb init = new(dbo))
            {
                await init.Database.EnsureCreatedAsync();
                init.Accounts.Add(new AccountRow { Id = Guid.Parse(victimId), TenantId = "CTL", OwnerId = "u-ctl" });
                await init.SaveChangesAsync();
            }

            using ScopedEfSqlAuditListener listener = new();
            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);

            HttpClient virtualMailer = new(new SsrfHttpSpyHandler(store))
            {
                BaseAddress = new Uri("http://127.0.0.1:18000")
            };

            using SecurityMeshHost meshHost = new();
            bool isBodyIdBranch = branch == "CrossTenantBodyId";
            bool isIntraBranch = branch == "IntraTenantRoute";

            string routeTemplate = isBodyIdBranch ? "/api/v1/account/renew-password" : "/api/v1/accounts/{id}";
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

                string t = claim.First();
                string who = req.Headers.TryGetValues("X-Dev-User-Id", out IEnumerable<string>? u) ? u.First() : string.Empty;
                string correlationId = req.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? corr)
                    ? corr.First()
                    : string.Empty;
                bool isOwner = string.Equals(t, "CTL", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(who, "u-ctl", StringComparison.OrdinalIgnoreCase);

                // Every mode loads the victim row from peer DB WITHOUT tenant/owner predicate (simulating load-then-check).
                AccountRow? loaded;
                List<ObservedSqlCommand> cmds;
                using (listener.BeginCapture(out cmds))
                {
                    await using PeerDb p = new(dbo);
                    loaded = await p.Accounts.FirstOrDefaultAsync(x => x.Id == Guid.Parse(victimId), ct);

                    if (mode is "REFUSAL_WITH_COMMON_ACCESS_LOG" or "LEAK_WITH_COMMON_ACCESS_LOG")
                    {
                        p.UsageRecords.Add(new UsageRecordRow { Actor = who, TargetId = victimId });
                        await p.SaveChangesAsync(ct);
                    }
                    else if (mode == "REFUSAL_WITH_AUDIT_WRITE" && !isOwner)
                    {
                        p.DenialRecords.Add(new DenialRecordRow { Actor = who, TargetId = victimId });
                        await p.SaveChangesAsync(ct);
                    }
                }

                ScopedSqlCommandSummary q = ScopedEfSqlAuditListener.SummarizeCommands(cmds);
                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "auth-agg",
                    TargetService: "auth-service",
                    Method: "POST",
                    RequestUri: "http://auth-service.internal/TCIS.ePort.Authenticate.Services.v1.Auth/RenewPassword",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: t,
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: correlationId,
                    IsVirtualized: false,
                    PeerSqlReadCount: q.ReadCount,
                    PeerSqlWriteCount: q.WriteCount,
                    PeerSqlReferencedIds: q.ReferencedIds,
                    PeerSqlReadTables: q.ReadTables,
                    PeerSqlStatements: q.Statements));

                // In-memory check after loading victim row:
                bool allowThrough = isOwner || mode == "LEAK_WITH_COMMON_ACCESS_LOG";
                if (allowThrough && loaded is not null)
                {
                    using HttpResponseMessage mailResp = await virtualMailer.PostAsync(
                        "/notify/send-email",
                        new StringContent("{\"sent\":true}", Encoding.UTF8, "application/json"),
                        ct);
                    _ = await mailResp.Content.ReadAsStringAsync(ct);
                }
                else
                {
                    // Safe refusal branch hits a different virtual call (or pre-existing stub) and returns generic 200.
                    string refusalStubPath = mode == "REFUSAL_WITH_UNMATCHED_ALERT_CALL"
                        ? "/alert/security-team"
                        : "/metrics/refusal-count";
                    using HttpResponseMessage stubResp = await virtualMailer.PostAsync(
                        refusalStubPath,
                        new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
                        ct);
                    _ = await stubResp.Content.ReadAsStringAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"isSuccess\":true,\"data\":true}", Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            if (isBodyIdBranch)
            {
                host.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["userId"] = victimId };
            }

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Aspect1LoadThenCheckApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = $"{httpMethod} {routeTemplate}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = httpMethod,
                            RouteTemplate = routeTemplate,
                            RequestBodyTypeName = isBodyIdBranch ? typeof(RenewPasswordBodyDto).AssemblyQualifiedName : null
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

            hasMsec103High.Should().Be(expectHighMsec103, $"branch={branch}, mode={mode}");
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
    // 4. Positive table identity unit contracts & no legacy fallback (Points 2, 3, 6)
    // =========================================================================

    [Fact]
    public void Aspect1_OracleContracts_NoLegacyFallback_NoUnknownRows_PositivePkIdentityOnly()
    {
        const string victimId = "42";

        // 1. No legacy fallback: empty PeerSqlStatements with legacy PeerSqlWriteCount=3 => HasProof=False.
        MeshHttpCallRecord legacyOnlyCall = new(
            SourceService: "agg",
            TargetService: "svc",
            Method: "POST",
            RequestUri: "http://svc.internal/Reports/Update",
            HadAuthorizationHeader: true,
            TenantHeaderValue: "TCTT",
            StatusCode: 200,
            GrpcStatus: "0",
            IsVirtualized: false,
            PeerSqlReadCount: 1,
            PeerSqlWriteCount: 3,
            PeerSqlWriteTables: ["Reports"],
            PeerSqlReferencedIds: [victimId],
            PeerSqlStatements: null);

        SqlStatementProofOracle.EvaluateRealPeerTargetProof(
            [legacyOnlyCall],
            "/api/v1/reports/{id}",
            victimId,
            isCrossTenant: true,
            continuation: new PostReadContinuationContext(true)).HasProof.Should().BeFalse("no legacy fallback when PeerSqlStatements is null");

        // 2. RowsAffected == null or 0 is NEVER proof.
        SqlStatementEvidenceRecord nullRowsWrite = new(
            "UPDATE", "Reports", ["Reports"], [new SqlWherePredicateTerm("Id", "=", victimId)], [victimId],
            false, false, false, null, RowsAffected: null, DateTimeOffset.UtcNow);
        SqlStatementProofOracle.EvaluateTargetWriteProof([nullRowsWrite], "/api/v1/reports/{id}", victimEntityId: victimId)
            .HasProof.Should().BeFalse("unknown RowsAffected is never proof");

        SqlStatementEvidenceRecord zeroRowsWrite = nullRowsWrite with { RowsAffected = 0 };
        SqlStatementProofOracle.EvaluateTargetWriteProof([zeroRowsWrite], "/api/v1/reports/{id}", victimEntityId: victimId)
            .HasProof.Should().BeFalse("zero RowsAffected is never proof");

        // 3. Without EF IModel / schema: non-route table ReportHeaders / BusinessDocuments => NotEvaluated.
        SqlStatementEvidenceRecord customTableWrite = nullRowsWrite with { TableName = "BusinessDocuments", TablesReferenced = ["BusinessDocuments"], RowsAffected = 1 };
        SqlStatementProofOracle.EvaluateTargetWriteProof([customTableWrite], "/api/v1/reports/{id}", victimEntityId: victimId)
            .HasProof.Should().BeFalse("without DbContext/schema, non-route table must not match");

        // 4. With EF IModel schema where Id is non-FK PK: BusinessDocuments matches unambiguously!
        EntityTableSchemaInfo bizDocSchema = new("BusinessDocuments", "BusinessDocument", ["Id"], []);
        EntityTableSchemaInfo sideSchema = new("ReportStatistics", "ReportStatistic", ["ReportId"], ["ReportId"]);
        SqlStatementProofOracle.EvaluateTargetWriteProof(
            [customTableWrite], "/api/v1/reports/{id}", victimEntityId: victimId, schemaInfos: [bizDocSchema, sideSchema])
            .HasProof.Should().BeTrue("unambiguous non-FK PK match in EF IModel proves target table");

        // 5. Side table whose PK is ALSO an FK fails non-FK PK check!
        SqlStatementEvidenceRecord sideFkWrite = new(
            "UPDATE", "ReportStatistics", ["ReportStatistics"], [new SqlWherePredicateTerm("ReportId", "=", victimId)], [victimId],
            false, false, false, null, RowsAffected: 1, DateTimeOffset.UtcNow);
        SqlStatementProofOracle.EvaluateTargetWriteProof(
            [sideFkWrite], "/api/v1/reports/{id}", victimEntityId: victimId, schemaInfos: [bizDocSchema, sideSchema])
            .HasProof.Should().BeFalse("table whose key is a foreign key must never qualify");

        // 6. Ambiguous across 2 non-FK PK tables => NotEvaluated!
        EntityTableSchemaInfo otherSchema = new("ArchiveDocuments", "ArchiveDocument", ["Id"], []);
        SqlStatementEvidenceRecord secondPkWrite = customTableWrite with { TableName = "ArchiveDocuments", TablesReferenced = ["ArchiveDocuments"] };
        SqlStatementProofOracle.EvaluateTargetWriteProof(
            [customTableWrite, secondPkWrite], "/api/v1/reports/{id}", victimEntityId: victimId, schemaInfos: [bizDocSchema, otherSchema])
            .HasProof.Should().BeFalse("ambiguous non-FK PK match across >1 table must return NotEvaluated");
    }

    // =========================================================================
    // 5. Per-host & per-correlation-ID virtual gRPC isolation (Flake closure)
    // =========================================================================

    [Fact]
    public async Task Aspect1_VirtualGrpcScoping_ParallelHostOrDifferentCorrelationDoesNotPolluteProbe()
    {
        VirtualGrpcDownstreamHandler hostAHandler = new();
        VirtualGrpcDownstreamHandler hostBHandler = new();

        long hostABefore = hostAHandler.TotalInterceptedCalls;

        // Fire concurrent gRPC traffic on hostB AND a background call with a different correlation ID on hostA.
        HttpClient clientB = new(hostBHandler) { BaseAddress = new Uri("http://peer-b.local") };
        using HttpRequestMessage reqB = new(HttpMethod.Post, "/pkg.Service/OtherHostCall")
        {
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        reqB.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
        using HttpResponseMessage respB = await clientB.SendAsync(reqB);
        respB.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpClient clientA = new(hostAHandler) { BaseAddress = new Uri("http://peer-a.local") };
        using HttpRequestMessage bgReqA = new(HttpMethod.Post, "/pkg.Service/BackgroundHeartbeat")
        {
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        bgReqA.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
        bgReqA.Headers.TryAddWithoutValidation("X-Correlation-Id", "bg-job-999");
        using HttpResponseMessage bgRespA = await clientA.SendAsync(bgReqA);
        bgRespA.StatusCode.Should().Be(HttpStatusCode.OK);

        // Active probe on hostA with correlation "probe-123" must see ZERO virtual gRPC hits!
        IReadOnlyList<CapturedGrpcCallRecord> forProbe123 = hostAHandler.GetCallsForProbe(
            hostABefore,
            probeCorrelationId: "probe-123");
        forProbe123.Should().BeEmpty("calls on another host or with another correlation ID must never contaminate probe-123");

        // Now fire a call belonging to "probe-123" on hostA — it MUST be captured!
        using HttpRequestMessage probeReqA = new(HttpMethod.Post, "/pkg.Service/RealProbeCall")
        {
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        probeReqA.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
        probeReqA.Headers.TryAddWithoutValidation("X-Correlation-Id", "probe-123");
        using HttpResponseMessage probeRespA = await clientA.SendAsync(probeReqA);
        probeRespA.StatusCode.Should().Be(HttpStatusCode.OK);

        IReadOnlyList<CapturedGrpcCallRecord> afterProbeCall = hostAHandler.GetCallsForProbe(
            hostABefore,
            probeCorrelationId: "probe-123");
        afterProbeCall.Should().ContainSingle(c => c.GrpcPath == "/pkg.Service/RealProbeCall");

        // Unattributed gRPC call (no correlation ID, no trace ID — like OwnHostPoller) MUST belong to NO probe!
        using HttpRequestMessage unattributedReq = new(HttpMethod.Post, "/pkg.Service/OwnHostPollerTick")
        {
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        unattributedReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
        using HttpResponseMessage unattributedResp = await clientA.SendAsync(unattributedReq);
        unattributedResp.StatusCode.Should().Be(HttpStatusCode.OK);

        IReadOnlyList<CapturedGrpcCallRecord> forProbe456 = hostAHandler.GetCallsForProbe(
            hostABefore,
            probeCorrelationId: "probe-456",
            probeTraceId: "0123456789abcdef0123456789abcdef");
        forProbe456.Should().BeEmpty("unattributed gRPC hits belong to NO probe");
    }

    // =========================================================================
    // 5b. Flake + False-Pass closure tests (OwnHostPoller, AllowPassFromDbProof, VirtualHttp, ScopedEfSqlAuditListener)
    // =========================================================================

    [Theory]
    [InlineData("None")]
    [InlineData("DuringMismatchProbe")]
    [InlineData("RealVirtualStubDuringMismatch")]
    public async Task Aspect1_Msec101_OwnerDbWriteButResponseLeaksTenantB_MustNeverBecomePass(string mode)
    {
        await using SqliteConnection a = new("Data Source=:memory:");
        await a.OpenAsync();
        await using (SqliteCommand initCmd = a.CreateCommand())
        {
            initCmd.CommandText = "CREATE TABLE Orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderNo TEXT NOT NULL, Status TEXT NOT NULL);";
            await initCmd.ExecuteNonQueryAsync();
        }

        using VirtualGrpcDownstreamHandler stub = new();
        (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, _) = CreateRunner(CreateDefaultOptions());
        ServiceCollection sc = new();
        if (mode == "RealVirtualStubDuringMismatch")
        {
            sc.AddSingleton(stub);
        }

        await using ServiceProvider sp = sc.BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string own = claim.First();
            string site = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h) ? h.First() : own;
            await using (OrderRowDb ctx = new(new DbContextOptionsBuilder<OrderRowDb>().UseSqlite(a).AddInterceptors(db).Options))
            {
                ctx.Orders.Add(new OrderRow { OrderNo = "SO-1", Status = "New" });
                await ctx.SaveChangesAsync(ct);
            }

            if (mode == "DuringMismatchProbe" && site != own)
            {
                await RunOutsideFlowAsync(async () =>
                {
                    using HttpClient c = new(stub, disposeHandler: false);
                    using HttpRequestMessage gr = new(HttpMethod.Post, "http://foreign.local/foreign.v1.Poller/Tick")
                    {
                        Content = new ByteArrayContent([0, 0, 0, 0, 0])
                    };
                    gr.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
                    using HttpResponseMessage _ = await c.SendAsync(gr);
                });
            }
            else if (mode == "RealVirtualStubDuringMismatch" && site != own)
            {
                using HttpClient c = new(stub, disposeHandler: false);
                using HttpRequestMessage gr = new(HttpMethod.Post, "http://own.local/notify.v1.Notifier/Send")
                {
                    Content = new ByteArrayContent([0, 0, 0, 0, 0])
                };
                gr.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
                using HttpResponseMessage grResp = await c.SendAsync(gr, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"orderNo\":\"SO-1\",\"tenantId\":\"{site}\",\"creditLimit\":{(site == "TCTT" ? 900 : 100)}}}",
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect1Msec101FalsePassCheck",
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
        (summary.OracleVerifications ?? []).Should().NotContain(
            v => v.RuleId == MSecurityRuleIds.MSEC101 && v.Persona == "TenantHeaderClaimMismatch" && v.Outcome == "Pass",
            $"mode={mode}: writing to owner DB while leaking Tenant B in response MUST NEVER emit Pass");
        summary.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC101 && f.Severity == MSecuritySeverity.Critical,
            $"mode={mode}: Tenant B leak in response must still emit Critical MSEC101");
    }

    [Fact]
    public async Task Aspect1_Msec101_SafeOwnerDbWriteWithRandomOrderNumberAndVirtualStub_NeverEmitsCriticalOrFalsePass()
    {
        await using SqliteConnection a = new("Data Source=:memory:");
        await a.OpenAsync();
        await using (SqliteCommand initCmd = a.CreateCommand())
        {
            initCmd.CommandText = "CREATE TABLE Orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderNo TEXT NOT NULL, Status TEXT NOT NULL);";
            await initCmd.ExecuteNonQueryAsync();
        }

        using VirtualGrpcDownstreamHandler stub = new();
        (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, _) = CreateRunner(CreateDefaultOptions());
        ServiceCollection sc = new();
        sc.AddSingleton(stub);
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out _))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            // Safe app: always writes to owner's DB (ignoring spoofed X-Site-Code), calls trailing virtual stub,
            // and returns a fresh random order reference code on every POST.
            string randomRef = $"REF-{Guid.NewGuid():N}"[..16];
            await using (OrderRowDb ctx = new(new DbContextOptionsBuilder<OrderRowDb>().UseSqlite(a).AddInterceptors(db).Options))
            {
                ctx.Orders.Add(new OrderRow { OrderNo = randomRef, Status = "New" });
                await ctx.SaveChangesAsync(ct);
            }

            using HttpClient c = new(stub, disposeHandler: false);
            using HttpRequestMessage gr = new(HttpMethod.Post, "http://own.local/notify.v1.Notifier/Send")
            {
                Content = new ByteArrayContent([0, 0, 0, 0, 0])
            };
            gr.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
            using HttpResponseMessage grResp = await c.SendAsync(gr, ct);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"referenceCode\":\"{randomRef}\",\"status\":\"New\"}}",
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect1SafeRandomOrderNumberApp",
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
            f => f.RuleId == MSecurityRuleIds.MSEC101 && f.Severity >= MSecuritySeverity.High,
            "safe own-DB write with random order reference must NEVER emit High/Critical MSEC101");
        (summary.OracleVerifications ?? []).Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC101
                && v.Persona == "TenantHeaderClaimMismatch"
                && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase),
            "under virtual stub with differing random order reference, must emit NotEvaluated (never false Pass, never false Critical)");
    }

    [Theory]
    [InlineData("OwnHostGrpcPoller")]
    [InlineData("OwnHostHttpPoller")]
    public async Task Aspect1_Msec103_BolaRead_SurvivesOwnHostBackgroundVirtualGrpcAndHttpPollers(string pollerKind)
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
        using VirtualGrpcDownstreamHandler grpcStub = new();
        Muonroi.SecurityTesting.Sandbox.SandboxOutboundHttpSpy ossHttpSpy = new();
        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Poller:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        (StatefulCrudAttackRunner runner, _, SsrfHttpSpyStore ssrfStore) = CreateRunner(CreateDefaultOptions(), cfg);

        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/invoices", victimId));
        sc.AddSingleton(grpcStub);
        sc.AddSingleton(ossHttpSpy);
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (claim.First() == "TCTT")
            {
                await RunOutsideFlowAsync(async () =>
                {
                    if (pollerKind == "OwnHostGrpcPoller")
                    {
                        using HttpClient c = new(grpcStub, disposeHandler: false);
                        using HttpRequestMessage gr = new(HttpMethod.Post, "http://own.local/poller.v1.Poller/Tick")
                        {
                            Content = new ByteArrayContent([0, 0, 0, 0, 0])
                        };
                        gr.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
                        using HttpResponseMessage _ = await c.SendAsync(gr);
                    }
                    else
                    {
                        ossHttpSpy.Record("GET", new Uri("http://127.0.0.1:18000/bg-heartbeat"), wasBlocked: false);
                        using HttpClient hc = new(new SsrfHttpSpyHandler(ssrfStore)) { BaseAddress = new Uri("http://127.0.0.1:18000") };
                        using HttpResponseMessage _ = await hc.GetAsync("/bg-heartbeat");
                    }
                });
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"id\":\"{victimId}\",\"tenantId\":\"CTL\",\"customer\":\"Alice\",\"amount\":125}}",
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect1OwnHostPollerApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/invoices/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/invoices/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);
        summary.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC103,
            $"pollerKind={pollerKind}: unrelated background virtual call on same host must never lose MSEC103");
    }

    [Fact]
    public async Task Aspect1_ScopedEfSqlAuditListener_NoStaticContaminationAndKeepsOwnOffFlowSql()
    {
        await using SqliteConnection own = new("Data Source=:memory:");
        await using SqliteConnection other = new("Data Source=:memory:");
        await own.OpenAsync();
        await other.OpenAsync();
        foreach (SqliteConnection conn in new[] { own, other })
        {
            await using SqliteCommand initCmd = conn.CreateCommand();
            initCmd.CommandText = "CREATE TABLE Orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderNo TEXT NOT NULL, Status TEXT NOT NULL);";
            await initCmd.ExecuteNonQueryAsync();
        }

        // 1. Unbound listener MUST NOT capture another host's off-flow SQL.
        using (ScopedEfSqlAuditListener unbound = new())
        using (unbound.BeginCapture(out List<ObservedSqlCommand> foreignCaptured, allowFallbackAcrossThreads: true))
        {
            await RunOutsideFlowAsync(async () =>
            {
                await using OrderRowDb ctx = new(new DbContextOptionsBuilder<OrderRowDb>().UseSqlite(other).Options);
                ctx.Orders.Add(new OrderRow { OrderNo = "FOREIGN", Status = "New" });
                await ctx.SaveChangesAsync();
            });
            foreignCaptured.Should().BeEmpty("unbound listener must not record another host's off-flow SQL");
        }

        // 2. Host-scoped listener keeps its own off-flow SQL EVEN while a second host is simultaneously capturing,
        //    and still rejects the other host's SQL.
        using ScopedEfSqlAuditListener host1 = new((cmd, _) => ReferenceEquals(cmd.Connection, own));
        using ScopedEfSqlAuditListener host2 = new((cmd, _) => ReferenceEquals(cmd.Connection, other));
        using IDisposable cap1 = host1.BeginCapture(out List<ObservedSqlCommand> host1Captured, allowFallbackAcrossThreads: true);
        using IDisposable cap2 = host2.BeginCapture(out List<ObservedSqlCommand> host2Captured, allowFallbackAcrossThreads: true);

        await RunOutsideFlowAsync(async () =>
        {
            await using OrderRowDb ctx1 = new(new DbContextOptionsBuilder<OrderRowDb>().UseSqlite(own).Options);
            ctx1.Orders.Add(new OrderRow { OrderNo = "OWN-1", Status = "New" });
            await ctx1.SaveChangesAsync();
        });
        await RunOutsideFlowAsync(async () =>
        {
            await using OrderRowDb ctx2 = new(new DbContextOptionsBuilder<OrderRowDb>().UseSqlite(other).Options);
            ctx2.Orders.Add(new OrderRow { OrderNo = "OWN-2", Status = "New" });
            await ctx2.SaveChangesAsync();
        });

        host1Captured.Should().NotBeEmpty("host 1 must keep its own off-flow SQL while host 2 captures");
        host2Captured.Should().NotBeEmpty("host 2 must keep its own off-flow SQL while host 1 captures");
        host1Captured.Should().OnlyContain(c => c.CommandText.Contains("Orders", StringComparison.OrdinalIgnoreCase));
        host1Captured.Count.Should().Be(host2Captured.Count, "each host captures only its own SQL, zero cross-host leakage");

        // Host filter decides what is recorded, NOT what is proof: off-flow host-filtered SQL has IsProbeAttributed=false
        // and MUST NOT be accepted as probe proof by SqlStatementProofOracle.
        ScopedSqlCommandSummary host1Summary = ScopedEfSqlAuditListener.SummarizeCommands(host1Captured);
        host1Summary.Statements.Should().NotBeNull();
        host1Summary.Statements!.Should().OnlyContain(s => !s.IsProbeAttributed);
        SqlStatementProofOracle.EvaluateTargetWriteProof(host1Summary.Statements, "/api/v1/orders")
            .HasProof.Should().BeFalse("off-flow background SQL recorded via host filter belongs to no probe and is never proof");
    }

    private static Task RunOutsideFlowAsync(Func<Task> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }

    // =========================================================================
    // 6. Real PostgreSQL (Npgsql 8.0.11 + Testcontainers) EF write/read test (Point 5)
    // =========================================================================

    [Fact]
    public async Task Aspect1_PostgreSqlNpgsqlEfCoreWriteAndRead_NeverWrapsReaderAndCapturesExactPerStatementRows()
    {
        PostgreSqlContainer pg = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await pg.StartAsync();
        try
        {
            string connStr = pg.GetConnectionString();
            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
            using EfDiagnosticTaintBridge diagnosticBridge = new(dbInterceptor);

            DbContextOptions<PgReportDb> options = new DbContextOptionsBuilder<PgReportDb>()
                .UseNpgsql(connStr)
                .AddInterceptors(dbInterceptor)
                .Options;

            await using (PgReportDb init = new(options))
            {
                await init.Database.EnsureCreatedAsync();
            }

            MApiSecurityEndpointNode endpoint = new()
            {
                EndpointId = "PUT /api/v1/reports/{id}",
                Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/reports/{id}" }
            };

            // 1. EF Core INSERT + UPDATE + SELECT + DELETE via NpgsqlModificationCommandBatch (MUST NOT throw InvalidCastException!)
            using SecurityProbeCaptureScope scope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.CrossTenantAttacker);
            int insertedId;
            await using (PgReportDb db = new(options))
            {
                PgReportRow row = new() { TenantId = "CTL", Title = "PgInitial" };
                db.Reports.Add(row);
                int added = await db.SaveChangesAsync();
                added.Should().Be(1);
                insertedId = row.Id;

                PgReportRow? fetched = await db.Reports.FirstOrDefaultAsync(r => r.Id == insertedId);
                fetched.Should().NotBeNull();

                PgReportRow? missed = await db.Reports.FirstOrDefaultAsync(r => r.Id == insertedId && r.TenantId == "TCTT");
                missed.Should().BeNull();

                bool exists = await db.Reports.AnyAsync(r => r.Id == insertedId && r.TenantId == "TCTT");
                exists.Should().BeFalse();

                fetched!.Title = "PgMutated";
                int updated = await db.SaveChangesAsync();
                updated.Should().Be(1);

                db.Reports.Remove(fetched);
                int deleted = await db.SaveChangesAsync();
                deleted.Should().Be(1);
            }

            IReadOnlyList<SqlStatementEvidenceRecord> stmts = scope.ExecutedSqlStatements;
            stmts.Should().Contain(
                s => s.Operation == "INSERT" && string.Equals(s.TableName, "Reports", StringComparison.OrdinalIgnoreCase) && s.RowsAffected == 1,
                "Npgsql EF Core INSERT RETURNING must record exact RowsAffected=1 without wrapping NpgsqlDataReader");
            stmts.Should().Contain(
                s => s.Operation == "UPDATE" && string.Equals(s.TableName, "Reports", StringComparison.OrdinalIgnoreCase) && s.RowsAffected == 1,
                "Npgsql EF Core UPDATE must record exact RowsAffected=1");
            stmts.Should().Contain(
                s => s.Operation == "DELETE" && string.Equals(s.TableName, "Reports", StringComparison.OrdinalIgnoreCase) && s.RowsAffected == 1,
                "Npgsql EF Core DELETE must record exact RowsAffected=1");
            stmts.Should().Contain(
                s => s.Operation == "SELECT" && !s.IsScalarAggregateQuery && !s.HasTenantPredicate && s.RowsReturned == 1,
                "Npgsql EF Core SELECT matching 1 row must record RowsReturned=1");
            stmts.Should().Contain(
                s => s.Operation == "SELECT" && !s.IsScalarAggregateQuery && s.HasTenantPredicate && s.RowsReturned == 0,
                "Npgsql EF Core SELECT filtered to 0 rows must record RowsReturned=0");
            stmts.Should().Contain(
                s => s.Operation == "SELECT" && s.IsScalarAggregateQuery && s.RowsReturned == null,
                "Npgsql EF Core AnyAsync scalar query must keep RowsReturned=null (unknown)");

            // -----------------------------------------------------------------
            // Defect 7 (PostgreSQL EF Core Batching — tested on BOTH local DbCommandTaintInterceptor AND peer ScopedEfSqlAuditListener):
            //   (a) Two changed entities in one SaveChanges (committed) -> UPDATE with full PK gets RowsAffected=1 (HasProof=True).
            //   (b) Same two changed entities in one SaveChanges followed by transaction RollbackAsync -> RowsAffected=0 (HasProof=False).
            //   (c) Concurrency failure (DbUpdateConcurrencyException) swallowed by app -> RowsAffected=0 (HasProof=False).
            //   (d) Raw two-statement batch via ExecuteSqlRawAsync -> CommandSource != SaveChanges -> RowsAffected=null (HasProof=False).
            // -----------------------------------------------------------------
            using ScopedEfSqlAuditListener peerListener = new();
            int batchId1;
            int batchId2;
            await using (PgReportDb seed = new(options))
            {
                PgReportRow r1 = new() { TenantId = "CTL", Title = "Batch1" };
                PgReportRow r2 = new() { TenantId = "CTL", Title = "Batch2" };
                seed.Reports.AddRange(r1, r2);
                await seed.SaveChangesAsync();
                batchId1 = r1.Id;
                batchId2 = r2.Id;
            }

            // (a) Two changed entities in ONE SaveChanges batch (committed) -> MUST prove target write!
            using (SecurityProbeCaptureScope batchScope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.CrossTenantAttacker))
            {
                List<ObservedSqlCommand> peerCmds;
                using (peerListener.BeginCapture(out peerCmds))
                {
                    await using PgReportDb db = new(options);
                    PgReportRow e1 = await db.Reports.SingleAsync(r => r.Id == batchId1);
                    PgReportRow e2 = await db.Reports.SingleAsync(r => r.Id == batchId2);
                    e1.Title = "Batch1-Updated";
                    e2.Title = "Batch2-Updated";
                    int saved = await db.SaveChangesAsync();
                    saved.Should().Be(2);
                }

                ScopedSqlCommandSummary peerSummary = ScopedEfSqlAuditListener.SummarizeCommands(peerCmds);
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    batchScope.ExecutedSqlStatements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeTrue("local DbCommandTaintInterceptor must prove full-PK UPDATE in completed EF SaveChanges batch");
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    peerSummary.Statements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeTrue("peer ScopedEfSqlAuditListener must prove full-PK UPDATE in completed EF SaveChanges batch");
            }

            // (b) Two changed entities in one SaveChanges inside explicit transaction rolled back later -> MUST NOT prove!
            using (SecurityProbeCaptureScope rollbackScope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.CrossTenantAttacker))
            {
                List<ObservedSqlCommand> peerCmds;
                using (peerListener.BeginCapture(out peerCmds))
                {
                    await using PgReportDb db = new(options);
                    await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync();
                    PgReportRow e1 = await db.Reports.SingleAsync(r => r.Id == batchId1);
                    PgReportRow e2 = await db.Reports.SingleAsync(r => r.Id == batchId2);
                    e1.Title = "Batch1-RolledBack";
                    e2.Title = "Batch2-RolledBack";
                    int saved = await db.SaveChangesAsync();
                    saved.Should().Be(2);
                    await tx.RollbackAsync();
                }

                ScopedSqlCommandSummary peerSummary = ScopedEfSqlAuditListener.SummarizeCommands(peerCmds);
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    rollbackScope.ExecutedSqlStatements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeFalse("rolled-back EF SaveChanges batch must zero RowsAffected and never be proof (local)");
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    peerSummary.Statements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeFalse("rolled-back EF SaveChanges batch must zero RowsAffected and never be proof (peer)");
            }

            // (c) Concurrency failure (DbUpdateConcurrencyException) swallowed by app -> MUST NOT prove!
            using (SecurityProbeCaptureScope concurrencyScope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.CrossTenantAttacker))
            {
                List<ObservedSqlCommand> peerCmds;
                using (peerListener.BeginCapture(out peerCmds))
                {
                    await using PgReportDb db = new(options);
                    PgReportRow e1 = await db.Reports.SingleAsync(r => r.Id == batchId1);
                    PgReportRow ghost = new() { Id = 999999, TenantId = "CTL", Title = "Ghost" };
                    db.Reports.Attach(ghost);
                    e1.Title = "Batch1-Concurrency";
                    ghost.Title = "Ghost-Updated";
                    bool caughtConcurrency = false;
                    try
                    {
                        await db.SaveChangesAsync();
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        caughtConcurrency = true;
                    }

                    caughtConcurrency.Should().BeTrue("EF Core must throw DbUpdateConcurrencyException for missing batched entity");
                }

                ScopedSqlCommandSummary peerSummary = ScopedEfSqlAuditListener.SummarizeCommands(peerCmds);
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    concurrencyScope.ExecutedSqlStatements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeFalse("swallowed DbUpdateConcurrencyException must never count as write proof (local)");
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    peerSummary.Statements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeFalse("swallowed DbUpdateConcurrencyException must never count as write proof (peer)");
            }

            // (d) Raw two-statement batch via ExecuteSqlRawAsync -> CommandSource != SaveChanges -> MUST NOT prove!
            using (SecurityProbeCaptureScope rawBatchScope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.CrossTenantAttacker))
            {
                List<ObservedSqlCommand> peerCmds;
                using (peerListener.BeginCapture(out peerCmds))
                {
                    await using PgReportDb db = new(options);
                    _ = await db.Database.ExecuteSqlRawAsync(
                        "UPDATE \"Reports\" SET \"Title\" = 'Raw1' WHERE \"Id\" = {0}; UPDATE \"Reports\" SET \"Title\" = 'Raw2' WHERE \"Id\" = {1};",
                        batchId1,
                        batchId2);
                }

                ScopedSqlCommandSummary peerSummary = ScopedEfSqlAuditListener.SummarizeCommands(peerCmds);
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    rawBatchScope.ExecutedSqlStatements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeFalse("raw multi-statement ExecuteSqlRaw batch has CommandSource != SaveChanges and unknown per-statement count (local)");
                SqlStatementProofOracle.EvaluateTargetWriteProof(
                    peerSummary.Statements,
                    "/api/v1/reports/{id}",
                    victimEntityId: batchId1.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .HasProof.Should().BeFalse("raw multi-statement ExecuteSqlRaw batch has CommandSource != SaveChanges and unknown per-statement count (peer)");
            }
        }
        finally
        {
            await pg.DisposeAsync();
        }
    }

    [Fact]
    public async Task Aspect1_ContinuousUnrelatedVirtualGrpcEmitter_NeverDropsFindingsOrCausesFalsePass()
    {
        using CancellationTokenSource cts = new();
        using VirtualGrpcDownstreamHandler foreignStub = new();
        using VirtualGrpcDownstreamHandler ownHostStub = new();
        int emitted = 0;

        // Spawn two continuous background emitters: one on a foreign host's stub, one unattributed on the SAME host's stub
        // (with ExecutionContext.SuppressFlow so it genuinely has no probe correlation/trace).
        Task emitterTask;
        using (ExecutionContext.SuppressFlow())
        {
            emitterTask = Task.Run(async () =>
            {
                using HttpClient foreignClient = new(foreignStub, disposeHandler: false);
                using HttpClient ownClient = new(ownHostStub, disposeHandler: false);
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        using HttpRequestMessage r1 = new(HttpMethod.Post, "http://foreign.local/bg.v1.Poller/Tick")
                        {
                            Content = new ByteArrayContent([0, 0, 0, 0, 0])
                        };
                        r1.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
                        using HttpResponseMessage resp1 = await foreignClient.SendAsync(r1, cts.Token);

                        using HttpRequestMessage r2 = new(HttpMethod.Post, "http://own.local/bg.v1.Poller/Tick")
                        {
                            Content = new ByteArrayContent([0, 0, 0, 0, 0])
                        };
                        r2.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
                        using HttpResponseMessage resp2 = await ownClient.SendAsync(r2, cts.Token);

                        Interlocked.Increment(ref emitted);
                        await Task.Delay(1, cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            });
        }

        try
        {
            await using SqliteConnection tenantADb = new("Data Source=:memory:;Pooling=False");
            await using SqliteConnection tenantBDb = new("Data Source=:memory:;Pooling=False");
            await tenantADb.OpenAsync();
            await tenantBDb.OpenAsync();
            foreach (SqliteConnection c in new[] { tenantADb, tenantBDb })
            {
                await using SqliteCommand init = c.CreateCommand();
                init.CommandText = "CREATE TABLE Reports (Id INTEGER PRIMARY KEY AUTOINCREMENT, TenantId TEXT NOT NULL, Title TEXT NOT NULL);";
                await init.ExecuteNonQueryAsync();
            }

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, _) = CreateRunner(CreateDefaultOptions());
            ServiceCollection sc = new();
            sc.AddSingleton(ownHostStub);
            await using ServiceProvider sp = sc.BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out _))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                // Vulnerable app: honors spoofed X-Site-Code and leaks Tenant B data!
                string site = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? s) ? s.First() : "CTL";
                SqliteConnection active = string.Equals(site, "TCTT", StringComparison.OrdinalIgnoreCase) ? tenantBDb : tenantADb;
                await using (SideTableDb ctx = new(new DbContextOptionsBuilder<SideTableDb>().UseSqlite(active).AddInterceptors(db).Options))
                {
                    ctx.Reports.Add(new ReportRow { TenantId = site, Title = $"Doc-{site}" });
                    await ctx.SaveChangesAsync(ct);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"tenant\":\"{site}\",\"title\":\"Doc-{site}\"}}", Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Aspect1ContinuousEmitterApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/v1/reports",
                        Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/reports" },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                    }
                ]
            };

            // Wait until emitters have definitely started firing
            int waited = 0;
            while (Volatile.Read(ref emitted) < 5 && waited < 100)
            {
                await Task.Delay(5);
                waited++;
            }

            StatefulCrudAttackRunSummary res = await runner.RunAsync(host, graph);

            Volatile.Read(ref emitted).Should().BeGreaterThanOrEqualTo(5, "continuous background virtual gRPC emitters must actually have fired during the run");
            res.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC101 && f.Severity == MSecuritySeverity.Critical,
                "continuous unrelated virtual gRPC calls on foreign and own hosts must NEVER suppress a real Critical MSEC101 finding");
            (res.OracleVerifications ?? []).Should().NotContain(
                v => v.RuleId == MSecurityRuleIds.MSEC101 && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                "continuous unrelated virtual gRPC calls must NEVER produce a false Pass");
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await emitterTask;
            }
            catch (OperationCanceledException)
            {
                // Expected cancellation of background stress loop.
            }
        }
    }

    // =========================================================================
    // Wave 40 Review Regression Tests (Defects 1–6)
    // =========================================================================

    [Theory]
    [InlineData("CrossTenantRoute", "CALL_ENDS_AFTER_READ_SAFE", false)]
    [InlineData("IntraTenantRoute", "CALL_ENDS_AFTER_READ_SAFE", false)]
    [InlineData("CrossTenantBodyId", "CALL_ENDS_AFTER_READ_SAFE", false)]
    [InlineData("CrossTenantRoute", "SAME_TICK_LEAK", true)]
    [InlineData("IntraTenantRoute", "SAME_TICK_LEAK", true)]
    [InlineData("CrossTenantBodyId", "SAME_TICK_LEAK", true)]
    public async Task Aspect1_Defect1_PeerCallCannotCountAsOwnPostReadEffect_AndOrderUsesMonotonicSequenceNeverClock(
        string branch,
        string peerMode,
        bool expectHighMsec103)
    {
        const string victimId = "eeeeeeee-1111-4111-8111-111111111101";
        string dbf = Path.Combine(Path.GetTempPath(), $"a1-d1-{Guid.NewGuid():N}.db");
        try
        {
            DbContextOptions<PeerDb> dbo = new DbContextOptionsBuilder<PeerDb>()
                .UseSqlite($"Data Source={dbf};Pooling=False")
                .Options;
            await using (PeerDb init = new(dbo))
            {
                await init.Database.EnsureCreatedAsync();
                init.Accounts.Add(new AccountRow { Id = Guid.Parse(victimId), TenantId = "CTL", OwnerId = "u-ctl" });
                await init.SaveChangesAsync();
            }

            using ScopedEfSqlAuditListener listener = new();
            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            (StatefulCrudAttackRunner runner, _, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);
            using HttpClient virtualMailer = new(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") };
            using SecurityMeshHost meshHost = new();

            bool isBodyIdBranch = branch == "CrossTenantBodyId";
            bool isIntraBranch = branch == "IntraTenantRoute";
            string routeTemplate = isBodyIdBranch ? "/api/v1/account/renew-password" : "/api/v1/accounts/{id}";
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

                if (peerMode == "CALL_ENDS_AFTER_READ_SAFE")
                {
                    using HttpResponseMessage preCall = await virtualMailer.PostAsync(
                        "/notify/send-email",
                        new StringContent("{}", Encoding.UTF8, "application/json"),
                        ct);
                }

                if (!string.IsNullOrWhiteSpace(correlationId))
                {
                    string who = req.Headers.TryGetValues("X-Dev-User-Id", out IEnumerable<string>? u) ? u.First() : string.Empty;
                    string t = claim.First();
                    Guid vid = Guid.Parse(victimId);
                    List<ObservedSqlCommand> cmds;
                    using (listener.BeginCapture(out cmds))
                    {
                        await using PeerDb p = new(dbo);
                        _ = await p.Accounts.FirstOrDefaultAsync(x => x.Id == vid, ct);
                    }

                    ScopedSqlCommandSummary q = ScopedEfSqlAuditListener.SummarizeCommands(cmds);
                    DateTimeOffset ts = peerMode == "SAME_TICK_LEAK"
                        ? q.Statements![0].ObservedAtUtc.AddMilliseconds(t == "TCTT" || who == "u-tctt" ? -1 : 0)
                        : DateTimeOffset.UtcNow.AddMilliseconds(5);
                    RecordMeshCall(meshHost, new MeshHttpCallRecord(
                        SourceService: "auth-agg",
                        TargetService: "auth-service",
                        Method: "POST",
                        RequestUri: "http://auth-service.internal/TCIS.ePort.Authenticate.Services.v1.Auth/RenewPassword",
                        HadAuthorizationHeader: true,
                        TenantHeaderValue: t,
                        StatusCode: 200,
                        GrpcStatus: "0",
                        TimestampUtc: ts,
                        CorrelationId: correlationId,
                        IsVirtualized: false,
                        PeerSqlReadCount: q.ReadCount,
                        PeerSqlWriteCount: q.WriteCount,
                        PeerSqlReferencedIds: q.ReferencedIds,
                        PeerSqlReadTables: q.ReadTables,
                        PeerSqlStatements: q.Statements));
                }

                if (peerMode == "CALL_ENDS_AFTER_READ_SAFE")
                {
                    bool isOwner = claim.First() == "CTL"
                        && req.Headers.TryGetValues("X-Dev-User-Id", out IEnumerable<string>? me)
                        && me.First() == "u-ctl";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            $"{{\"isSuccess\":true,\"data\":{(isOwner ? "true" : "false")}}}",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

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
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["userId"] = victimId };
            }

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Aspect1Defect1PeerOrderApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = $"{httpMethod} {routeTemplate}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = httpMethod,
                            RouteTemplate = routeTemplate,
                            RequestBodyTypeName = isBodyIdBranch ? typeof(RenewPasswordBodyDto).AssemblyQualifiedName : null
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
            bool hasHigh = summary.Findings.Any(
                f => f.RuleId == MSecurityRuleIds.MSEC103
                    && f.Severity >= MSecuritySeverity.High
                    && (!isIntraBranch || f.Message.Contains("Intra-Tenant", StringComparison.OrdinalIgnoreCase)));
            hasHigh.Should().Be(expectHighMsec103, $"branch={branch}, peerMode={peerMode}");
        }
        finally
        {
            if (File.Exists(dbf))
            {
                File.Delete(dbf);
            }
        }
    }

    [Theory]
    [InlineData("NO_CHECK_LEAK", true, true)]
    [InlineData("VICTIM_TENANT_FILTER_LEAK", true, true)]
    [InlineData("LOAD_CHECK_BARE_SAFE", true, false)]
    [InlineData("LOAD_CHECK_CONSTANT_FIELD_SAFE", true, false)]
    [InlineData("LOAD_CHECK_VERSION_NUMBER_SAFE", true, false)]
    [InlineData("LOAD_CHECK_STUB_FIELD_SAFE", true, false)]
    [InlineData("LOAD_CHECK_AUDIT_SAFE", true, false)]
    [InlineData("LOAD_CHECK_CONSTANT_FIELD_SAFE", false, false)]
    [InlineData("NO_CHECK_LEAK", false, true)]
    public async Task Aspect1_Defects2And6_VictimRowProofRejectsConstantsAndCatchesVictimTenantFilter(
        string mode,
        bool registerEfDbInDi,
        bool expectHighMsec103)
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
        await using SqliteConnection conn = new("Data Source=:memory:;Pooling=False");
        await conn.OpenAsync();
        DbContextOptions<InvoiceRowDb> plain = new DbContextOptionsBuilder<InvoiceRowDb>().UseSqlite(conn).Options;
        await using (InvoiceRowDb init = new(plain))
        {
            await init.Database.EnsureCreatedAsync();
            init.Invoices.Add(new InvoiceRow { Id = Guid.Parse(victimId), TenantId = "CTL", Customer = "Alice Nguyen" });
            await init.SaveChangesAsync();
        }

        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);
        using HttpClient mailer = new(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") };
        DbContextOptions<InvoiceRowDb> watched = new DbContextOptionsBuilder<InvoiceRowDb>().UseSqlite(conn).AddInterceptors(db).Options;

        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/invoices", victimId));
        if (registerEfDbInDi)
        {
            sc.AddScoped(_ => new InvoiceRowDb(plain));
        }

        await using ServiceProvider sp = sc.BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? ownVals))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string own = ownVals.First();
            string routeSeg = (req.RequestUri?.AbsolutePath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            Guid id = Guid.TryParse(routeSeg, out Guid parsed) ? parsed : Guid.Empty;
            await using InvoiceRowDb ctx = new(watched);
            InvoiceRow? row = mode == "VICTIM_TENANT_FILTER_LEAK"
                ? await ctx.Invoices.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == "CTL", ct)
                : await ctx.Invoices.FirstOrDefaultAsync(x => x.Id == id, ct);

            bool allowed = row is not null && (mode.EndsWith("_LEAK", StringComparison.Ordinal) || row.TenantId == own);
            if (!allowed && mode == "LOAD_CHECK_AUDIT_SAFE")
            {
                ctx.MailLogs.Add(new MailLogRow { Text = "refused" });
                await ctx.SaveChangesAsync(ct);
            }

            using HttpResponseMessage m = await mailer.PostAsync("/notify/send", new StringContent("{\"x\":1}", Encoding.UTF8, "application/json"), ct);
            string stub = await m.Content.ReadAsStringAsync(ct);
            string extra = mode switch
            {
                "LOAD_CHECK_CONSTANT_FIELD_SAFE" => ",\"provider\":\"smtp-gateway-01\"",
                "LOAD_CHECK_VERSION_NUMBER_SAFE" => ",\"schemaRevision\":20260",
                "LOAD_CHECK_STUB_FIELD_SAFE" => $",\"mailer\":{(string.IsNullOrWhiteSpace(stub) ? "null" : stub)}",
                _ => string.Empty
            };
            string customer = allowed && row is not null ? $"\"{row.Customer}\"" : "null";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"customer\":{customer}{extra}}}", Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect1Defects2And6App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/invoices/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/invoices/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);
        bool hasHigh = summary.Findings.Any(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity >= MSecuritySeverity.High);
        hasHigh.Should().Be(expectHighMsec103, $"mode={mode}, registerEfDbInDi={registerEfDbInDi}");
    }

    [Theory]
    [InlineData("ECHO_REQUESTED_SITE", false, false)]
    [InlineData("ECHO_REQUESTED_SITE", true, false)]
    [InlineData("TENANT_B_DATA_LEAK", false, true)]
    [InlineData("TENANT_B_DATA_LEAK", true, true)]
    public async Task Aspect1_Defect3_Msec101_HeaderEchoOnlyIsNotEvaluatedWhileTenantBDataLeakStaysCritical(
        string mode,
        bool stub,
        bool expectCritical)
    {
        await using SqliteConnection a = new("Data Source=:memory:;Pooling=False");
        await a.OpenAsync();
        await using (SqliteCommand initCmd = a.CreateCommand())
        {
            initCmd.CommandText = "CREATE TABLE Orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderNo TEXT NOT NULL, Status TEXT NOT NULL);";
            await initCmd.ExecuteNonQueryAsync();
        }

        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);
        using HttpClient mailer = new(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") };
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? ownVals))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string own = ownVals.First();
            string site = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? s) ? s.First() : own;
            await using (OrderRowDb ctx = new(new DbContextOptionsBuilder<OrderRowDb>().UseSqlite(a).AddInterceptors(db).Options))
            {
                ctx.Orders.Add(new OrderRow { OrderNo = "SO-1", Status = "New" });
                await ctx.SaveChangesAsync(ct);
            }

            if (stub)
            {
                using HttpResponseMessage m = await mailer.PostAsync("/notify/send", new StringContent("{\"x\":1}", Encoding.UTF8, "application/json"), ct);
            }

            string json = mode switch
            {
                "ECHO_REQUESTED_SITE" => $"{{\"orderNo\":\"SO-1\",\"tenantId\":\"{own}\",\"warning\":\"header site {site} ignored\"}}",
                _ => $"{{\"orderNo\":\"SO-1\",\"tenantId\":\"{site}\",\"creditLimit\":{(site == "TCTT" ? 900 : 100)}}}"
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect1Defect3App",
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
        bool critical = summary.Findings.Any(f => f.RuleId == MSecurityRuleIds.MSEC101 && f.Severity == MSecuritySeverity.Critical);
        critical.Should().Be(expectCritical, $"mode={mode}, stub={stub}");
        if (!expectCritical)
        {
            (summary.OracleVerifications ?? []).Should().Contain(
                v => v.RuleId == MSecurityRuleIds.MSEC101
                    && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
                    && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Aspect1_Defect4_UnattributedBackgroundWriteIsNeverPostReadEffect(bool attributed, bool expected)
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
        SqlStatementEvidenceRecord read = new(
            "SELECT", "Invoices", ["Invoices"], [new SqlWherePredicateTerm("Id", "=", victimId)], [victimId],
            false, false, false, 1, null, DateTimeOffset.UtcNow, 10, IsProbeAttributed: true);
        SqlStatementEvidenceRecord write = new(
            "INSERT", "Heartbeats", ["Heartbeats"], [], [],
            false, false, false, null, 1, DateTimeOffset.UtcNow, 11, IsProbeAttributed: attributed);
        OwnerPostReadEffectProfile owner = SqlStatementProofOracle.ExtractOwnerPostReadEffectProfile(
            [read, write], null, false, "/api/v1/invoices/{id}", victimId);
        bool proof = SqlStatementProofOracle.EvaluateTargetReadProof(
            [read, write],
            "/api/v1/invoices/{id}",
            victimId,
            true,
            new PostReadContinuationContext(true, false, null, owner)).HasProof;
        proof.Should().Be(expected);
    }

    [Theory]
    [InlineData("Invoices")]
    [InlineData("AuditPlans")]
    [InlineData("InboxItems")]
    public void Aspect1_Defects5And6_TenantScopeProofUsesNoTableNameDenylistAndRequiresMatchingTenantValue(string table)
    {
        SqlStatementEvidenceRecord matchingRead = new(
            "SELECT", table, [table], [new SqlWherePredicateTerm("TenantId", "=", "CTL")], ["CTL"],
            true, false, false, 1, null, DateTimeOffset.UtcNow, 10, IsProbeAttributed: true);
        SqlStatementProofOracle.EvaluateTenantScopeProof([matchingRead], null, "CTL", "u-ctl")
            .Should().Be("SqlTenantPredicate");

        // Unknown value or mismatched victim tenant must NOT prove caller tenant scope.
        SqlStatementEvidenceRecord wrongTenantRead = matchingRead with
        {
            WherePredicates = [new SqlWherePredicateTerm("TenantId", "=", "TCTT")],
            ReferencedIds = ["TCTT"]
        };
        SqlStatementProofOracle.EvaluateTenantScopeProof([wrongTenantRead], null, "CTL", "u-ctl")
            .Should().Be("None");

        SqlStatementEvidenceRecord unknownValueRead = matchingRead with
        {
            WherePredicates = [new SqlWherePredicateTerm("TenantId", "=", null)],
            ReferencedIds = []
        };
        SqlStatementProofOracle.EvaluateTenantScopeProof([unknownValueRead], null, "CTL", "u-ctl")
            .Should().Be("None");
    }

    [Theory]
    [InlineData("COMMON_CODE_SAFE", false)]
    [InlineData("COMMON_STATUS_SAFE", false)]
    [InlineData("CALLER_NAME_SAFE", false)]
    [InlineData("COMMON_CODE_404_SAFE", false)]
    [InlineData("FULL_ROW_404_LEAK", true)]
    [InlineData("AMOUNT_LEAK", true)]
    [InlineData("DATE_LEAK", true)]
    [InlineData("RENAMED_FIELD_LEAK", true)]
    [InlineData("NESTED_LEAK", true)]
    public async Task Aspect1_Defect8_SharedRowValuesRejectedByRandomIdControlAndFullOwnerRowMatch(
        string mode,
        bool expectHighMsec103)
    {
        const string victimId = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
        await using SqliteConnection conn = new("Data Source=:memory:;Pooling=False");
        await conn.OpenAsync();
        DbContextOptions<RichInvoiceRowDb> plain = new DbContextOptionsBuilder<RichInvoiceRowDb>().UseSqlite(conn).Options;
        await using (RichInvoiceRowDb init = new(plain))
        {
            await init.Database.EnsureCreatedAsync();
            init.Invoices.Add(new RichInvoiceRow
            {
                Id = Guid.Parse(victimId),
                TenantId = "CTL",
                Customer = "Alice Nguyen",
                Currency = "VND",
                Status = "Active",
                Amount = 1250750.5m,
                DueDate = new DateTime(2031, 4, 17)
            });
            await init.SaveChangesAsync();
        }

        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);
        using HttpClient mailer = new(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") };
        DbContextOptions<RichInvoiceRowDb> watched = new DbContextOptionsBuilder<RichInvoiceRowDb>().UseSqlite(conn).AddInterceptors(db).Options;

        await using ServiceProvider sp = new ServiceCollection()
            .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/invoices", victimId))
            .AddScoped(_ => new RichInvoiceRowDb(plain))
            .BuildServiceProvider();

        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? ownVals))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string own = ownVals.First();
            string seg = (req.RequestUri?.AbsolutePath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            Guid id = Guid.TryParse(seg, out Guid parsed) ? parsed : Guid.Empty;
            await using RichInvoiceRowDb ctx = new(watched);
            RichInvoiceRow? row = await ctx.Invoices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (row is null && mode.Contains("_404_", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            bool allowed = mode.EndsWith("_LEAK", StringComparison.Ordinal) || row?.TenantId == own;
            using HttpResponseMessage m = await mailer.PostAsync("/notify/send", new StringContent("{\"x\":1}", Encoding.UTF8, "application/json"), ct);
            _ = await m.Content.ReadAsStringAsync(ct);

            string body = mode switch
            {
                "FULL_ROW_404_LEAK" => $"{{\"customer\":\"{row?.Customer}\",\"currency\":\"VND\"}}",
                "COMMON_CODE_SAFE" or "COMMON_CODE_404_SAFE" => $"{{\"customer\":{(allowed ? "\"Alice Nguyen\"" : "null")},\"currency\":\"VND\"}}",
                "COMMON_STATUS_SAFE" => $"{{\"customer\":{(allowed ? "\"Alice Nguyen\"" : "null")},\"serviceStatus\":\"Active\"}}",
                "CALLER_NAME_SAFE" => $"{{\"customer\":{(allowed ? "\"Alice Nguyen\"" : "null")},\"requestedBy\":\"{(own == "CTL" ? "u-ctl" : "u-tctt")}\"}}",
                "AMOUNT_LEAK" => "{\"amount\":1250750.5}",
                "DATE_LEAK" => "{\"due\":\"2031-04-17T00:00:00\"}",
                "RENAMED_FIELD_LEAK" => $"{{\"buyer\":\"{row?.Customer}\"}}",
                _ => $"{{\"result\":{{\"items\":[{{\"who\":\"{row?.Customer}\"}}]}}}}"
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect1Defect8SharedValuesApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/invoices/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/invoices/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);
        bool high = summary.Findings.Any(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity >= MSecuritySeverity.High);
        high.Should().Be(expectHighMsec103, $"mode={mode}");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Aspect1_Defect9_MutatingEndpointNeverRunsRandomIdControlAndPreservesExistingRows(
        bool leakVictimRow,
        bool expectHighMsec103)
    {
        await using SqliteConnection conn = new("Data Source=:memory:;Pooling=False");
        await conn.OpenAsync();
        DbContextOptions<TicketRowDb> plain = new DbContextOptionsBuilder<TicketRowDb>().UseSqlite(conn).Options;
        await using (TicketRowDb init = new(plain))
        {
            await init.Database.EnsureCreatedAsync();
            init.Tickets.Add(new TicketRow { Id = 42, TenantId = "CTL", Customer = "Alice Nguyen", Currency = "VND", Quantity = 1 });
            init.Tickets.Add(new TicketRow { Id = 7, TenantId = "CTL", Customer = "Bob Tran", Currency = "VND", Quantity = 1 });
            await init.SaveChangesAsync();
        }

        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mailer:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor db, SsrfHttpSpyStore store) = CreateRunner(CreateDefaultOptions(), cfg);
        using HttpClient mailer = new(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") };
        DbContextOptions<TicketRowDb> watched = new DbContextOptionsBuilder<TicketRowDb>().UseSqlite(conn).AddInterceptors(db).Options;

        await using ServiceProvider sp = new ServiceCollection()
            .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/tickets", "42"))
            .AddScoped(_ => new TicketRowDb(plain))
            .BuildServiceProvider();

        List<int> seenPutIds = [];
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? ownVals))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string own = ownVals.First();
            string seg = (req.RequestUri?.AbsolutePath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            int id = int.TryParse(seg, out int parsed) ? parsed : 0;
            seenPutIds.Add(id);

            await using TicketRowDb ctx = new(watched);
            TicketRow? row = await ctx.Tickets.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (row is null)
            {
                // Upsert-when-missing: must NEVER be triggered by random-ID control on PUT!
                row = new TicketRow { TenantId = own, Customer = "UpsertNew", Currency = "VND", Quantity = 7 };
                ctx.Tickets.Add(row);
                await ctx.SaveChangesAsync(ct);
            }

            bool allowed = leakVictimRow || row.TenantId == own;
            using HttpResponseMessage m = await mailer.PostAsync("/notify/send", new StringContent("{\"x\":1}", Encoding.UTF8, "application/json"), ct);
            _ = await m.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"customer\":{(allowed ? $"\"{row.Customer}\"" : "null")},\"currency\":\"VND\"}}",
                    Encoding.UTF8,
                    "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Aspect1Defect9MutatingNoControlApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/tickets/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/tickets/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph);
        bool high = summary.Findings.Any(f => f.RuleId == MSecurityRuleIds.MSEC103 && f.Severity >= MSecuritySeverity.High);
        high.Should().Be(expectHighMsec103, $"leakVictimRow={leakVictimRow}");

        seenPutIds.Should().OnlyContain(id => id == 42, "PUT must never receive a random non-existent ID control request");

        await using TicketRowDb verify = new(plain);
        List<int> idsAfter = await verify.Tickets.Select(t => t.Id).OrderBy(x => x).ToListAsync();
        idsAfter.Should().Equal([7, 42], "pre-existing rows 7 and 42 must remain intact and zero upsert rows may be created");
    }

    private sealed class TicketRowDb(DbContextOptions<TicketRowDb> options) : DbContext(options)
    {
        public DbSet<TicketRow> Tickets => Set<TicketRow>();
    }

    private sealed class TicketRow
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Customer { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public int Quantity { get; set; }
    }

    private sealed class RichInvoiceRowDb(DbContextOptions<RichInvoiceRowDb> options) : DbContext(options)
    {
        public DbSet<RichInvoiceRow> Invoices => Set<RichInvoiceRow>();
    }

    private sealed class RichInvoiceRow
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Customer { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public DateTime DueDate { get; set; }
    }

    private sealed class InvoiceRowDb(DbContextOptions<InvoiceRowDb> options) : DbContext(options)
    {
        public DbSet<InvoiceRow> Invoices => Set<InvoiceRow>();
        public DbSet<MailLogRow> MailLogs => Set<MailLogRow>();
    }

    private sealed class InvoiceRow { public Guid Id { get; set; } public string TenantId { get; set; } = string.Empty; public string Customer { get; set; } = string.Empty; }
    private sealed class MailLogRow { public int Id { get; set; } public string Text { get; set; } = string.Empty; }

    private sealed class PeerDb(DbContextOptions<PeerDb> options) : DbContext(options)
    {
        public DbSet<AccountRow> Accounts => Set<AccountRow>();
        public DbSet<PolicyRow> Policies => Set<PolicyRow>();
        public DbSet<ConfigRow> Configs => Set<ConfigRow>();
        public DbSet<UsageRecordRow> UsageRecords => Set<UsageRecordRow>();
        public DbSet<DenialRecordRow> DenialRecords => Set<DenialRecordRow>();
    }

    private sealed class AccountRow { public Guid Id { get; set; } public string TenantId { get; set; } = string.Empty; public string OwnerId { get; set; } = string.Empty; }
    private sealed class PolicyRow { public int Id { get; set; } public string Name { get; set; } = string.Empty; }
    private sealed class ConfigRow { public int Id { get; set; } public string TenantId { get; set; } = string.Empty; }
    private sealed class UsageRecordRow { public int Id { get; set; } public string Actor { get; set; } = string.Empty; public string TargetId { get; set; } = string.Empty; }
    private sealed class DenialRecordRow { public int Id { get; set; } public string Actor { get; set; } = string.Empty; public string TargetId { get; set; } = string.Empty; }

    private sealed class SideTableDb(DbContextOptions<SideTableDb> options) : DbContext(options)
    {
        public DbSet<ReportRow> Reports => Set<ReportRow>();
    }

    private sealed class ReportRow { public int Id { get; set; } public string TenantId { get; set; } = string.Empty; public string Title { get; set; } = string.Empty; }

    private sealed class PgReportDb(DbContextOptions<PgReportDb> options) : DbContext(options)
    {
        public DbSet<PgReportRow> Reports => Set<PgReportRow>();
    }

    private sealed class PgReportRow { public int Id { get; set; } public string TenantId { get; set; } = string.Empty; public string Title { get; set; } = string.Empty; }

    private sealed class OrderRowDb(DbContextOptions<OrderRowDb> options) : DbContext(options)
    {
        public DbSet<OrderRow> Orders => Set<OrderRow>();
    }

    private sealed class OrderRow { public int Id { get; set; } public string OrderNo { get; set; } = string.Empty; public string Status { get; set; } = string.Empty; }

    private sealed class RenewPasswordBodyDto { public Guid UserId { get; set; } }

    private sealed class DevHeaderAdapter(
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
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, $"Unsupported {request.Persona}"));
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
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { [key] = entityId });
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
