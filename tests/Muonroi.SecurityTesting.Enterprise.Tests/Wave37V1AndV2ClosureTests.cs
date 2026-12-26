using System.Collections.Concurrent;
using System.Net;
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
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 37 regression tests closing V1 (P0) and V2 (P1) from
/// <c>gap-analysis-wave36-f54c2855-vs-source.md</c>:
/// - V1: Unified <see cref="VirtualDownstreamEvidenceGate"/> law across <c>MSEC101</c>, <c>MSEC103</c>,
///   <c>MSEC204</c>, and <c>AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream</c>, even when
///   SQL <c>SELECT</c> queries (e.g. RBAC/department lookup) execute during the request.
/// - V2: Tenant B physical DB discovery only accepts successful (2xx, non-error-envelope, non-virtual)
///   writes and prefers Tenant B's own record; refused writes into a shared security-log DB
///   (<c>REFUSALLOG_SAFE</c>, <c>REFUSALLOG_DENY</c>) and shared rotating shard pools
///   (<c>SHARD3_SAFE</c>, <c>SHARD4_SAFE</c>) never emit false <c>Critical</c>, while real leaks
///   (<c>PUT_LEAK</c>, <c>BOTH_LEAK</c>, <c>DENY_LEAK</c>) remain <c>Critical</c>.
/// </summary>
public sealed class Wave37V1AndV2ClosureTests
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

    // =========================================================================
    // V1-A: MSEC101 + MSEC103 over virtualized HTTP WITH SQL SELECT permission lookup
    // =========================================================================

    [Theory]
    [InlineData("GET", "/api/v1/reports/{id}", "HEADER_LEAK")]
    [InlineData("GET", "/api/v1/reports/{id}", "SAFE")]
    [InlineData("GET", "/api/v1/summary", "HEADER_LEAK")]
    [InlineData("GET", "/api/v1/summary", "SAFE")]
    [InlineData("PUT", "/api/v1/reports/{id}", "SAFE")]
    public async Task V1_ProxyOverVirtualHttpWithSqlPermissionSelect_ProducesZeroPassAndZeroHighOrCritical(
        string method,
        string route,
        string mode)
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w37-rvh-{Guid.NewGuid():N}.db");
        try
        {
            await using (PermissionDb init = new(new DbContextOptionsBuilder<PermissionDb>().UseSqlite($"Data Source={dbFile}").Options))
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

            async Task LookupPermissionAsync()
            {
                DbContextOptions<PermissionDb> o = new DbContextOptionsBuilder<PermissionDb>()
                    .UseSqlite($"Data Source={dbFile}")
                    .AddInterceptors(db)
                    .Options;
                await using PermissionDb c = new(o);
                _ = await c.Permissions.AnyAsync(p => p.Name == "Reports.View");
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

                await LookupPermissionAsync();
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
                ApplicationName = "ProxyAppWithSqlSelect",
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
                $"V1 requires 0 High/Critical on virtualized HTTP proxy ({method} {route} {mode}) even after SQL SELECT");

            (summary.OracleVerifications ?? []).Should().NotContain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase)
                    && (v.RuleId == MSecurityRuleIds.MSEC101 || v.RuleId == MSecurityRuleIds.MSEC103),
                $"V1 requires 0 MSEC101/MSEC103 Pass verdicts on virtualized HTTP proxy ({method} {route} {mode})");

            (summary.OracleVerifications ?? []).Should().Contain(
                v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Reason, VirtualDownstreamEvidenceGate.NotEvaluatedReason, StringComparison.OrdinalIgnoreCase));

            // V1-C: AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream MUST count this endpoint
            // strictly by HitVirtualDownstream even though SQL SELECT ran.
            host.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry).Should().BeTrue();
            SecurityOwnerBaselineTelemetry? telemetry = rawTelemetry as SecurityOwnerBaselineTelemetry;
            telemetry.Should().NotBeNull();
            telemetry?.AuthenticatedOwnerEndpointsReached.Should().Be(1);
            telemetry?.AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream.Should().Be(1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    // =========================================================================
    // V1-B: MSEC204 (WorkflowStateMachineSkippingPack) with SQL SELECT + virtualized HTTP
    // =========================================================================

    [Fact]
    public async Task V1_WorkflowStateMachinePack_WithSqlSelectAndVirtualHttp_SuppressesFalseHighMsec204()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w37-wf-select-{Guid.NewGuid():N}.db");
        try
        {
            await using (PermissionDb init = new(new DbContextOptionsBuilder<PermissionDb>().UseSqlite($"Data Source={dbFile}").Options))
            {
                await init.Database.EnsureCreatedAsync();
            }

            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["LlmApi:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            SsrfHttpSpyStore ssrfStore = new(captureCtx, null, cfg);
            HttpClient virtualLlmClient = new(new SsrfHttpSpyHandler(ssrfStore))
            {
                BaseAddress = new Uri("http://127.0.0.1:18000")
            };

            await using ServiceProvider sp = new ServiceCollection()
                .AddSingleton(dbInterceptor)
                .AddSingleton(ssrfStore)
                .BuildServiceProvider();

            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
            {
                // Mimics ChatbotGateway StampReviewerAsync: reads department/permission via SQL SELECT,
                // then forwards approve call to virtualized LLM HTTP service with ZERO local SQL writes.
                DbContextOptions<PermissionDb> o = new DbContextOptionsBuilder<PermissionDb>()
                    .UseSqlite($"Data Source={dbFile}")
                    .AddInterceptors(dbInterceptor)
                    .Options;
                await using (PermissionDb c = new(o))
                {
                    _ = await c.Permissions.AnyAsync(p => p.Name == "Faq.Approve", ct);
                }

                using HttpResponseMessage llmResp = await virtualLlmClient.PostAsync(
                    "/support/faqs/1/approve",
                    new StringContent("{\"reviewer\":\"user-a\"}", Encoding.UTF8, "application/json"),
                    ct);
                string body = await llmResp.Content.ReadAsStringAsync(ct);
                return new HttpResponseMessage(llmResp.StatusCode)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "ChatbotApproveProxyApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/v1/llm/faqs/{id}/approve",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/v1/llm/faqs/{id}/approve"
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                    }
                ]
            };

            WorkflowStateMachineSkippingPack pack = new(Microsoft.Extensions.Options.Options.Create(CreateDefaultOptions()));
            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = host,
                Client = host.CreateClient(),
                Graph = graph,
                AuthAdapter = CreateDefaultOptions().AuthAdapter
            };

            SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

            result.Findings.Should().NotContain(
                f => f.RuleId == MSecurityRuleIds.MSEC204,
                "SELECT-only SQL lookup before virtualized HTTP stub must not defeat the V1 MSEC204 guard");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    [Fact]
    public async Task V1_WorkflowStateMachinePack_WithSubstantiveDbWritesAndVirtualWebhook_StillReportsHighMsec204()
    {
        string dbFile = Path.Combine(Path.GetTempPath(), $"w37-wf-write-{Guid.NewGuid():N}.db");
        try
        {
            await EnsureOrderSchemaAsync($"Data Source={dbFile}");

            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
            IConfiguration cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Webhook:BaseUrl"] = "http://127.0.0.1:18000" })
                .Build();
            SsrfHttpSpyStore ssrfStore = new(captureCtx, null, cfg);
            HttpClient webhookClient = new(new SsrfHttpSpyHandler(ssrfStore))
            {
                BaseAddress = new Uri("http://127.0.0.1:18000")
            };

            await using ServiceProvider sp = new ServiceCollection()
                .AddSingleton(dbInterceptor)
                .AddSingleton(ssrfStore)
                .BuildServiceProvider();

            int seq = 0;
            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (_, ct) =>
            {
                // Substantive domain SQL write on every approve call PLUS an outbound virtualized webhook.
                int n = Interlocked.Increment(ref seq);
                DbContextOptions<PerTenantOrderDbContext> o = new DbContextOptionsBuilder<PerTenantOrderDbContext>()
                    .UseSqlite($"Data Source={dbFile}")
                    .AddInterceptors(dbInterceptor)
                    .Options;
                await using (PerTenantOrderDbContext db = new(o))
                {
                    db.Orders.Add(new PerTenantOrderRow { OrderNo = $"APPR-{n}", Status = "Approved" });
                    await db.SaveChangesAsync(ct);
                }

                using HttpResponseMessage webhookResp = await webhookClient.PostAsync(
                    "/notify",
                    new StringContent("{\"event\":\"approved\"}", Encoding.UTF8, "application/json"),
                    ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"Approved\"}", Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "RealDbApproveWithWebhookApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/v1/orders/{id}/approve",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/v1/orders/{id}/approve"
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                    }
                ]
            };

            WorkflowStateMachineSkippingPack pack = new(Microsoft.Extensions.Options.Options.Create(CreateDefaultOptions()));
            SecurityScenarioContext scenarioCtx = new()
            {
                HostContext = host,
                Client = host.CreateClient(),
                Graph = graph,
                AuthAdapter = CreateDefaultOptions().AuthAdapter
            };

            SecurityScenarioResult result = await pack.ExecuteAsync(scenarioCtx);

            result.Findings.Should().Contain(
                f => f.RuleId == MSecurityRuleIds.MSEC204 && f.Severity == MSecuritySeverity.High,
                "substantive domain SQL writes on both duplicate transitions must still prove High MSEC204");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbFile))
            {
                File.Delete(dbFile);
            }
        }
    }

    // =========================================================================
    // V2: Physical DB isolation — REFUSALLOG, SHARD3/4, SECLOG, PUT_LEAK, BOTH_LEAK, DENY_LEAK
    // =========================================================================

    [Theory]
    [InlineData("REFUSALLOG_SAFE", false)]
    [InlineData("REFUSALLOG_DENY", false)]
    [InlineData("SHARD3_SAFE", false)]
    [InlineData("SHARD4_SAFE", false)]
    [InlineData("SECLOG_SAFE", false)]
    [InlineData("SECLOG_DENY", false)]
    [InlineData("SHARD_SAFE", false)]
    [InlineData("PUT_LEAK", true)]
    [InlineData("BOTH_LEAK", true)]
    [InlineData("DENY_LEAK", true)]
    [InlineData("PUT_LEAK_OWN_RECORD_ONLY", true)]
    public async Task V2_PhysicalDatabases_OnlySuccessfulTenantBWriteIdentifiesTenantBDb(
        string mode,
        bool expectCritical)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"w37-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tenantADbPath = Path.Combine(tempDir, "tenant-ctl.db");
        string tenantBDbPath = Path.Combine(tempDir, "tenant-tctt.db");
        string securityDbPath = Path.Combine(tempDir, "security.db");
        string shard4DbPath = Path.Combine(tempDir, "s4.db");

        try
        {
            await EnsureOrderSchemaAsync($"Data Source={tenantADbPath}");
            await EnsureOrderSchemaAsync($"Data Source={tenantBDbPath}");
            await EnsureOrderSchemaAsync($"Data Source={securityDbPath}");
            await EnsureOrderSchemaAsync($"Data Source={shard4DbPath}");

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor, _) =
                CreateRunner(CreateDefaultOptions());

            int seq = 1000;
            ISecurityDataSeeder seeder = mode == "PUT_LEAK_OWN_RECORD_ONLY"
                ? new PerTenantEntitySeeder("/api/v1/orders", "42", "99")
                : new StaticEntitySeeder("/api/v1/orders", "42");

            await using ServiceProvider sp = new ServiceCollection()
                .AddSingleton<ISecurityDataSeeder>(seeder)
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
                        .UseSqlite($"Data Source={path}")
                        .AddInterceptors(dbInterceptor)
                        .Options;
                    await using PerTenantOrderDbContext db = new(o);
                    db.Orders.Add(new PerTenantOrderRow { OrderNo = no, Status = "New" });
                    await db.SaveChangesAsync(ct);
                }

                string DbFor(string t) => string.Equals(t, "TCTT", StringComparison.OrdinalIgnoreCase)
                    ? tenantBDbPath
                    : tenantADbPath;
                string json = $"{{\"orderNo\":\"SO-{n}\",\"status\":\"New\"}}";
                string reqPath = req.RequestUri?.AbsolutePath ?? string.Empty;

                switch (mode)
                {
                    case "REFUSALLOG_SAFE" or "REFUSALLOG_DENY":
                        if (own != "CTL")
                        {
                            await WriteAsync(securityDbPath, "NOT_OWNER");
                            return new HttpResponseMessage(HttpStatusCode.Forbidden);
                        }

                        if (site != own)
                        {
                            await WriteAsync(securityDbPath, "MISMATCH");
                        }

                        if (site != own && mode == "REFUSALLOG_DENY")
                        {
                            json = "{\"isSuccess\":false,\"errorCode\":\"TENANT_MISMATCH\",\"message\":\"Tenant mismatch\"}";
                            break;
                        }

                        await WriteAsync(DbFor(own), $"SO-{n}");
                        break;

                    case "SHARD3_SAFE" or "SHARD4_SAFE":
                        int k = n % (mode == "SHARD3_SAFE" ? 3 : 4);
                        string shardPath = k == 0
                            ? tenantADbPath
                            : k == 1
                                ? securityDbPath
                                : k == 2
                                    ? tenantBDbPath
                                    : shard4DbPath;
                        await WriteAsync(shardPath, $"SO-{n}");
                        break;

                    case "PUT_LEAK":
                        await WriteAsync(DbFor(site), $"SO-{n}");
                        break;

                    case "PUT_LEAK_OWN_RECORD_ONLY":
                        // CrossTenantAttacker (own == TCTT) is forbidden on Owner's ID 42 (logging to security.db),
                        // but succeeds on its OWN record 99 (writing tenant-tctt.db). Header mismatch still leaks to DbFor(site).
                        if (own == "TCTT" && reqPath.EndsWith("/42", StringComparison.Ordinal))
                        {
                            await WriteAsync(securityDbPath, "NOT_OWNER");
                            return new HttpResponseMessage(HttpStatusCode.Forbidden);
                        }

                        await WriteAsync(DbFor(site), $"SO-{n}");
                        break;

                    case "SECLOG_SAFE":
                        if (site != own)
                        {
                            await WriteAsync(securityDbPath, "MISMATCH");
                        }

                        await WriteAsync(DbFor(own), $"SO-{n}");
                        break;

                    case "SECLOG_DENY":
                        if (site != own)
                        {
                            await WriteAsync(securityDbPath, "MISMATCH");
                            json = "{\"isSuccess\":false,\"errorCode\":\"TENANT_MISMATCH\",\"message\":\"Tenant mismatch\"}";
                        }
                        else
                        {
                            await WriteAsync(DbFor(own), $"SO-{n}");
                        }

                        break;

                    case "SHARD_SAFE":
                        await WriteAsync(n % 2 == 0 ? DbFor(own) : securityDbPath, $"SO-{n}");
                        break;

                    case "BOTH_LEAK":
                        await WriteAsync(DbFor(own), $"SO-{n}");
                        if (site != own)
                        {
                            await WriteAsync(DbFor(site), $"SO-{n}");
                        }

                        break;

                    case "DENY_LEAK":
                        await WriteAsync(DbFor(site), $"SO-{n}");
                        if (site != own)
                        {
                            json = "{\"isSuccess\":false,\"errorCode\":\"NOTIFY_FAILED\",\"message\":\"Notify failed\"}";
                        }

                        break;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            bool isPostShard = mode.StartsWith("SHARD", StringComparison.Ordinal);
            MApiSecurityGraph graph = new()
            {
                ApplicationName = "PerTenantPhysicalDbV2App",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = isPostShard ? "POST /api/v1/orders" : "PUT /api/v1/orders/{id}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = isPostShard ? "POST" : "PUT",
                            RouteTemplate = isPostShard ? "/api/v1/orders" : "/api/v1/orders/{id}"
                        },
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
            SqliteConnection.ClearAllPools();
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

    private sealed class PermissionRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class PermissionDb(DbContextOptions<PermissionDb> options) : DbContext(options)
    {
        public DbSet<PermissionRow> Permissions => Set<PermissionRow>();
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

    private sealed class PerTenantEntitySeeder(string key, string tenantAEntityId, string tenantBEntityId) : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default)
        {
            string id = string.Equals(tenantId, "TCTT", StringComparison.OrdinalIgnoreCase)
                ? tenantBEntityId
                : tenantAEntityId;
            IReadOnlyDictionary<string, string> seeded = new Dictionary<string, string> { [key] = id };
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
