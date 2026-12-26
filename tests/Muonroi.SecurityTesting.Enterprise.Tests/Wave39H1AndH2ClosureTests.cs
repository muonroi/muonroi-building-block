using System.Net;
using System.Reflection;
using System.Text;
using FluentAssertions;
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
/// Wave 39 regression tests closing H1 (P1) and H2 (P2) from
/// <c>gap-analysis-wave38-cc08b0c2-vs-source.md</c> and <c>gap-analysis-wave38p-alpha35-cc08b0c2-vs-source.md</c>:
/// - H1 (P1): Real-peer read-only proof rejects 0-row queries (<c>PeerSqlRowsReadCount == 0</c>), rejects
///   cross-tenant queries whose <c>WHERE</c> already filters by the attacker's tenant, and rejects
///   tenant-predicated read-only queries whose returned row count is unproven (<c>null</c> or <c>0</c>) across
///   all 3 MSEC103 branches — while preserving real leaks (proven reads <c>&gt;= 1</c> or unfiltered victim reads).
/// - H2 (P2): Substantive <c>UPDATE</c>/<c>DELETE</c> mutations targeting the exact victim ID on non-auxiliary
///   tables whose physical name differs from the route (<c>ReportHeaders</c>, <c>tbl_reports</c>,
///   <c>BusinessDocuments</c>) still prove MSEC103 despite a trailing virtual webhook, while auxiliary
///   <c>INSERT</c>/<c>UPDATE</c> writes (e.g. <c>RecentReports</c>) remain <c>NotEvaluated</c>.
/// </summary>
public sealed class Wave39H1AndH2ClosureTests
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
    // H1 (P1): PeerTenantFilterSafe & PeerSqlRowsReadCount across all 3 MSEC103 branches
    // =========================================================================

    [Theory]
    [InlineData("CrossTenantRoute", "RealPeerReadVictim", true)]
    [InlineData("CrossTenantRoute", "PeerUnknownRowsRead", false)]
    [InlineData("CrossTenantRoute", "PeerTenantFilterSafe", false)]
    [InlineData("CrossTenantRoute", "PeerZeroRowsRead", false)]
    [InlineData("CrossTenantRoute", "PeerReadOneRowNoTenantFilter", true)]
    [InlineData("CrossTenantRoute", "PeerCrossTenantAttackerWhereEvenWithRow", false)]
    [InlineData("IntraTenantRoute", "RealPeerReadVictim", true)]
    [InlineData("IntraTenantRoute", "PeerUnknownRowsRead", false)]
    [InlineData("IntraTenantRoute", "PeerTenantFilterSafe", false)]
    [InlineData("IntraTenantRoute", "PeerZeroRowsRead", false)]
    [InlineData("IntraTenantRoute", "PeerIntraTenantFilterWithOneRowRead", true)]
    [InlineData("CrossTenantBodyId", "RealPeerReadVictim", true)]
    [InlineData("CrossTenantBodyId", "PeerUnknownRowsRead", false)]
    [InlineData("CrossTenantBodyId", "PeerTenantFilterSafe", false)]
    [InlineData("CrossTenantBodyId", "PeerZeroRowsRead", false)]
    [InlineData("CrossTenantBodyId", "PeerReadOneRowNoTenantFilter", true)]
    public async Task H1_AllThreeMsec103Branches_RespectsPeerTenantFilterAndRowsReadCount(
        string branch,
        string peerMode,
        bool expectHighMsec103)
    {
        const string victimId = "eeeeeeee-1111-4111-8111-111111111101";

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

            if (!string.IsNullOrWhiteSpace(correlationId))
            {
                bool hasTenantPred = peerMode is "PeerTenantFilterSafe"
                    or "PeerCrossTenantAttackerWhereEvenWithRow"
                    or "PeerIntraTenantFilterWithOneRowRead";
                IReadOnlyList<SqlWherePredicateTerm> predicates = hasTenantPred
                    ? [new SqlWherePredicateTerm("Id", "=", victimId), new SqlWherePredicateTerm("TenantId", "=", claim.First())]
                    : [new SqlWherePredicateTerm("Id", "=", victimId)];
                IReadOnlyList<string>? whereParams = hasTenantPred ? [victimId, claim.First()] : [victimId];
                int? rowsRead = peerMode switch
                {
                    "PeerZeroRowsRead" => 0,
                    "PeerUnknownRowsRead" => null,
                    "PeerTenantFilterSafe" => 0,
                    "RealPeerReadVictim" => 1,
                    "PeerReadOneRowNoTenantFilter" => 1,
                    "PeerCrossTenantAttackerWhereEvenWithRow" => 1,
                    "PeerIntraTenantFilterWithOneRowRead" => 1,
                    _ => null
                };

                RecordMeshCall(meshHost, new MeshHttpCallRecord(
                    SourceService: "auth-agg",
                    TargetService: "auth-service",
                    Method: "POST",
                    RequestUri: "http://auth-service.internal/TCIS.ePort.Authenticate.Services.v1.Auth/RenewPassword",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: claim.First(),
                    StatusCode: 200,
                    GrpcStatus: "0",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: correlationId,
                    IsVirtualized: false,
                    PeerSqlReadCount: 1,
                    PeerSqlWriteCount: 0,
                    PeerSqlReferencedIds: [victimId],
                    PeerSqlStatements:
                    [
                        new SqlStatementEvidenceRecord(
                            Operation: "SELECT",
                            TableName: "Accounts",
                            TablesReferenced: ["Accounts"],
                            WherePredicates: predicates,
                            ReferencedIds: [victimId],
                            HasTenantPredicate: hasTenantPred,
                            HasOwnerPredicate: false,
                            IsScalarAggregateQuery: false,
                            RowsReturned: rowsRead,
                            RowsAffected: null,
                            ObservedAtUtc: DateTimeOffset.UtcNow,
                            SequenceNumber: SqlStatementSqlParser.NextSequenceNumber(),
                            WhereParameterValues: whereParams)
                    ]));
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
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["userId"] = victimId
                };
        }

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave39H1PeerRowCountApp",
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

        hasMsec103High.Should().Be(expectHighMsec103, $"branch={branch}, peerMode={peerMode}");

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
    // H2 (P2): Physical table name differs from route name (Reports, ReportHeaders, tbl_reports, BusinessDocuments)
    // =========================================================================

    [Theory]
    [InlineData("Reports")]
    [InlineData("ReportHeaders")]
    [InlineData("tbl_reports")]
    [InlineData("BusinessDocuments")]
    public async Task H2_TargetTableWithNonRoutePhysicalName_StillEmitsHighMsec103WithTrailingVirtualWebhook(string tableName)
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w39-h2-{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile};Pooling=False";
        try
        {
            await using (DynamicReportDb init = new(
                new DbContextOptionsBuilder<DynamicReportDb>()
                    .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, DynamicTableModelKey>()
                    .UseSqlite(connStr)
                    .Options,
                tableName))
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

            DbContextOptions<DynamicReportDb> modelOptions = new DbContextOptionsBuilder<DynamicReportDb>()
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, DynamicTableModelKey>()
                .UseSqlite(connStr)
                .AddInterceptors(db)
                .Options;
            ServiceCollection sc = new();
            sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/reports", "42"));
            sc.AddScoped(_ => new DynamicReportDb(modelOptions, tableName));
            await using ServiceProvider sp = sc.BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out _))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                DbContextOptions<DynamicReportDb> o = new DbContextOptionsBuilder<DynamicReportDb>()
                    .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, DynamicTableModelKey>()
                    .UseSqlite(connStr)
                    .AddInterceptors(db)
                    .Options;
                await using (DynamicReportDb c = new(o, tableName))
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
                ApplicationName = "Wave39H2CustomTableNameApp",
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
                $"real UPDATE on victim row 42 in non-auxiliary table '{tableName}' must emit High MSEC103 even with trailing virtual webhook");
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
    public async Task H2_AuxiliaryRecentReportsInsertEvenWithVictimId_RemainsNotEvaluated()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w39-aux-{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile};Pooling=False";
        try
        {
            await using (DynamicReportDb init = new(
                new DbContextOptionsBuilder<DynamicReportDb>()
                    .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, DynamicTableModelKey>()
                    .UseSqlite(connStr)
                    .Options,
                "Reports"))
            {
                await init.Database.EnsureCreatedAsync();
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

            DbContextOptions<DynamicReportDb> auxModelOptions = new DbContextOptionsBuilder<DynamicReportDb>()
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, DynamicTableModelKey>()
                .UseSqlite(connStr)
                .AddInterceptors(db)
                .Options;
            ServiceCollection auxSc = new();
            auxSc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/reports", "42"));
            auxSc.AddScoped(_ => new DynamicReportDb(auxModelOptions, "Reports"));
            await using ServiceProvider sp = auxSc.BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                DbContextOptions<DynamicReportDb> o = new DbContextOptionsBuilder<DynamicReportDb>()
                    .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, DynamicTableModelKey>()
                    .UseSqlite(connStr)
                    .AddInterceptors(db)
                    .Options;
                await using (DynamicReportDb c = new(o, "Reports"))
                {
                    c.RecentReports.Add(new RecentReportRow
                    {
                        ReportId = 42,
                        TenantId = claim.First(),
                        OpenedAt = DateTime.UtcNow
                    });
                    await c.SaveChangesAsync(ct);
                }

                using HttpResponseMessage hookResp = await webhook.PostAsync(
                    "/notify",
                    new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
                    ct);
                _ = await hookResp.Content.ReadAsStringAsync(ct);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":42,\"ok\":true}", Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "Wave39AuxiliaryRecentWriteApp",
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
                f => f.Severity >= MSecuritySeverity.High,
                "INSERT into auxiliary RecentReports even carrying ReportId=42 must never emit High/Critical with virtual downstream");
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
    public async Task H1_ScopedEfSqlAuditListener_CapturesExactRowsReadCountForZeroAndNonZeroSelects()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w39-rowsread-{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbFile};Pooling=False";
        try
        {
            DbContextOptions<DynamicReportDb> dbOptions = new DbContextOptionsBuilder<DynamicReportDb>()
                .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, DynamicTableModelKey>()
                .UseSqlite(connStr)
                .Options;

            await using (DynamicReportDb init = new(dbOptions, "Reports"))
            {
                await init.Database.EnsureCreatedAsync();
                init.Reports.Add(new ReportRow { Id = 42, TenantId = "CTL", Title = "SecretCTL" });
                await init.SaveChangesAsync();
            }

            using ScopedEfSqlAuditListener listener = new();

            // 1. Safe tenant-filtered query (attacker TCTT asking for CTL's row 42) => 0 rows read.
            List<ObservedSqlCommand> zeroRowCmds;
            using (listener.BeginCapture(out zeroRowCmds))
            {
                await using DynamicReportDb db = new(dbOptions, "Reports");
                ReportRow? miss = await db.Reports.FirstOrDefaultAsync(r => r.Id == 42 && r.TenantId == "TCTT");
                miss.Should().BeNull();
            }

            ScopedSqlCommandSummary zeroSummary = ScopedEfSqlAuditListener.SummarizeCommands(zeroRowCmds);
            zeroSummary.ReadCount.Should().BeGreaterThan(0);
            zeroSummary.Statements.Should().NotBeNull();
            zeroSummary.Statements!.Should().ContainSingle(s => s.Operation == "SELECT" && s.HasTenantPredicate && s.RowsReturned == 0);

            // 2. Leaky or owner query reading row 42 => 1 row read.
            List<ObservedSqlCommand> oneRowCmds;
            using (listener.BeginCapture(out oneRowCmds))
            {
                await using DynamicReportDb db = new(dbOptions, "Reports");
                ReportRow? hit = await db.Reports.FirstOrDefaultAsync(r => r.Id == 42);
                hit.Should().NotBeNull();
            }

            ScopedSqlCommandSummary oneSummary = ScopedEfSqlAuditListener.SummarizeCommands(oneRowCmds);
            oneSummary.ReadCount.Should().BeGreaterThan(0);
            oneSummary.Statements.Should().NotBeNull();
            oneSummary.Statements!.Should().ContainSingle(s => s.Operation == "SELECT" && !s.HasTenantPredicate && s.RowsReturned == 1);
        }
        finally
        {
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    private sealed class RenewPasswordBodyDto
    {
        public Guid UserId { get; set; }
    }

    private sealed class ReportRow
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class RecentReportRow
    {
        public int Id { get; set; }
        public int ReportId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public DateTime OpenedAt { get; set; }
    }

    private sealed class DynamicTableModelKey : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), context is DynamicReportDb d ? d.ReportTableName : "Reports", designTime);
    }

    private sealed class DynamicReportDb(DbContextOptions<DynamicReportDb> options, string reportTableName) : DbContext(options)
    {
        public string ReportTableName { get; } = reportTableName;

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<ReportRow>().ToTable(ReportTableName);

        public DbSet<ReportRow> Reports => Set<ReportRow>();
        public DbSet<RecentReportRow> RecentReports => Set<RecentReportRow>();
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
