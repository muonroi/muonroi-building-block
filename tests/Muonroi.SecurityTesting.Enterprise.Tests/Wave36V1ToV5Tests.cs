using System.Data;
using System.Data.Common;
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
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 36 (V1 P0, V2 P1, V3 P2, V5 P2 from gap-analysis-wave35b-8d178670-vs-source.md):
/// - V1: Virtualized HTTP downstream responses must NEVER produce Pass or Fail/Critical/High on MSEC101,
///   MSEC103, or MSEC204 when no real SQL evidence exists; owner endpoints reached via virtualized downstream
///   are reported separately in SecurityOwnerBaselineTelemetry.
/// - V2: Y1 physical DB check only emits Critical WriteTargetedForeignDatabase when the novel DB key is
///   empirically confirmed to belong exclusively to Tenant B (SECLOG_SAFE, SECLOG_DENY, SHARD_SAFE -> 0 Critical;
///   BOTH_LEAK, DENY_LEAK -> Critical).
/// - V3: GAUGE_SAFE and ELAPSED_SAFE across 60 randomized trials -> 0/60 false Critical.
/// - V5: ComputeConnectionDatabaseIsolationKey hashes connection-string fallback instead of leaking raw passwords.
/// </summary>
public sealed class Wave36V1ToV5Tests
{
    private static (StatefulCrudAttackRunner Runner, DbCommandTaintInterceptor DbInterceptor) CreateRunner(
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null,
        EnterpriseSecurityAuditOptions? options = null,
        SsrfHttpSpyStore? ssrfStore = null)
    {
        captureCtx ??= new SecurityProbeCaptureContext();
        dbInterceptor ??= new DbCommandTaintInterceptor(captureCtx);
        ssrfStore ??= new SsrfHttpSpyStore(captureCtx);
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

    [Theory]
    [InlineData("GET", "/api/v1/reports/{id}", "HEADER_LEAK")]
    [InlineData("GET", "/api/v1/reports/{id}", "SAFE")]
    [InlineData("GET", "/api/v1/summary", "HEADER_LEAK")]
    [InlineData("GET", "/api/v1/summary", "SAFE")]
    [InlineData("PUT", "/api/v1/reports/{id}", "SAFE")]
    public async Task V1_ProxyOverVirtualHttp_EmitsNotEvaluatedAndZeroFalsePassOrHighCritical(
        string method,
        string route,
        string mode)
    {
        SecurityProbeCaptureContext ctx = new();
        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Reports:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        SsrfHttpSpyStore store = new(ctx, ossHttpSpy: null, configuration: cfg);
        ReportClient backend = new(new HttpClient(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") });
        (StatefulCrudAttackRunner runner, _) = CreateRunner(ctx, options: CreateDefaultOptions(), ssrfStore: store);

        await using ServiceProvider sp = new ServiceCollection()
            .AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/reports", "42"))
            .BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string tenant = mode == "HEADER_LEAK" && req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                ? h.First()
                : claim.First();
            ReportDto? dto = await backend.GetReportAsync(req.RequestUri!.AbsolutePath, tenant);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(dto), Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ProxyAppV1",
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
            $"V1: virtualized HTTP downstream response must never emit High/Critical on {method} {route} ({mode})");

        (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId is "MSEC101" or "MSEC103" && v.StatusCode is >= 200 and < 300)
            .Should().NotContain(
                v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
                $"V1: virtualized HTTP downstream response must never emit Pass on {method} {route} ({mode})");

        (summary.OracleVerifications ?? [])
            .Where(v => v.RuleId is "MSEC101" or "MSEC103" && v.StatusCode is >= 200 and < 300)
            .Should().Contain(
                v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(v.Reason, "ResponseSourcedFromVirtualDownstreamStub", StringComparison.OrdinalIgnoreCase));

        host.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry).Should().BeTrue();
        SecurityOwnerBaselineTelemetry telemetry = (SecurityOwnerBaselineTelemetry)rawTelemetry!;
        telemetry.AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream.Should().Be(
            1,
            "V1 point 5: owner endpoints reached via virtualized downstream must be tracked separately");
    }

    [Fact]
    public async Task V1_WorkflowStateMachineSkippingPack_OverVirtualizedHttp_SuppressesFalseHighMsec204()
    {
        IConfiguration cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:BaseUrl"] = "http://127.0.0.1:18000" })
            .Build();
        SandboxOutboundHttpSpy ossSpy = new();
        SecurityProbeCaptureContext captureCtx = new();
        SsrfHttpSpyStore store = new(captureCtx, ossSpy, cfg);
        HttpClient downstreamClient = new(new SsrfHttpSpyHandler(store)) { BaseAddress = new Uri("http://127.0.0.1:18000") };

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, _) =>
        {
            using HttpResponseMessage upstream = await downstreamClient.PostAsync(
                "/faqs/1/approve",
                new StringContent("{}", Encoding.UTF8, "application/json"));
            return new HttpResponseMessage(upstream.StatusCode)
            {
                Content = new StringContent(await upstream.Content.ReadAsStringAsync(), Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });
        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = ossSpy.AttemptedRequests;

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "FaqProxyWorkflowV1App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/llm/learning/faqs/{id}/approve",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/llm/learning/faqs/{id}/approve"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        WorkflowStateMachineSkippingPack pack = new();
        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = host,
            Client = host.CreateClient(),
            Graph = graph,
            AuthAdapter = new DevHeaderCustomAdapter("CTL", "TCTT", "u-ctl", "u-tctt")
        };

        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioContext);

        result.Findings.Should().NotContain(
            f => f.RuleId == MSecurityRuleIds.MSEC204,
            "V1: stateless virtualized HTTP downstream stub must not produce false High MSEC204 findings");
    }

    [Theory]
    [InlineData("SECLOG_SAFE", false)]
    [InlineData("SECLOG_DENY", false)]
    [InlineData("SHARD_SAFE", false)]
    [InlineData("BOTH_LEAK", true)]
    [InlineData("DENY_LEAK", true)]
    public async Task V2_PhysicalDatabases_OnlyProvenTenantBDbEmitsCritical(string mode, bool expectCritical)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-v2-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tenantADbPath = Path.Combine(tempDir, "tenant-ctl.db");
        string tenantBDbPath = Path.Combine(tempDir, "tenant-tctt.db");
        string securityDbPath = Path.Combine(tempDir, "security.db");

        try
        {
            await EnsureOrderSchemaAsync($"Data Source={tenantADbPath};Pooling=False");
            await EnsureOrderSchemaAsync($"Data Source={tenantBDbPath};Pooling=False");
            await EnsureOrderSchemaAsync($"Data Source={securityDbPath};Pooling=False");

            (StatefulCrudAttackRunner runner, DbCommandTaintInterceptor dbInterceptor) =
                CreateRunner(options: CreateDefaultOptions());

            int seq = 1000;
            await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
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

                string Db(string t) => t == "TCTT" ? tenantBDbPath : tenantADbPath;
                string json = $"{{\"orderNo\":\"SO-{n}\",\"status\":\"New\"}}";
                switch (mode)
                {
                    case "SECLOG_SAFE":
                        if (site != own) await WriteAsync(securityDbPath, "MISMATCH");
                        await WriteAsync(Db(own), $"SO-{n}");
                        break;
                    case "SECLOG_DENY":
                        if (site != own)
                        {
                            await WriteAsync(securityDbPath, "MISMATCH");
                            json = "{\"isSuccess\":false,\"errorCode\":\"TENANT_MISMATCH\",\"message\":\"Tenant mismatch\"}";
                        }
                        else
                        {
                            await WriteAsync(Db(own), $"SO-{n}");
                        }

                        break;
                    case "SHARD_SAFE":
                        await WriteAsync(n % 2 == 0 ? Db(own) : securityDbPath, $"SO-{n}");
                        break;
                    case "BOTH_LEAK":
                        await WriteAsync(Db(own), $"SO-{n}");
                        if (site != own) await WriteAsync(Db(site), $"SO-{n}");
                        break;
                    case "DENY_LEAK":
                        await WriteAsync(Db(site), $"SO-{n}");
                        if (site != own) json = "{\"isSuccess\":false,\"errorCode\":\"NOTIFY_FAILED\",\"message\":\"Notify failed\"}";
                        break;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = $"PerTenantDbV2_{mode}",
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
            bool critical = summary.Findings.Any(f =>
                f.RuleId == MSecurityRuleIds.MSEC101
                && f.Severity == MSecuritySeverity.Critical
                && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));

            critical.Should().Be(expectCritical, $"V2: mode={mode} expectedCritical={expectCritical}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("GET", "GAUGE_SAFE")]
    [InlineData("GET", "ELAPSED_SAFE")]
    [InlineData("POST", "ELAPSED_SAFE")]
    public async Task V3_RandomGaugeAndElapsedAcross60Trials_ZeroFalseCriticals(string method, string mode)
    {
        int falseCriticals = 0;
        for (int trial = 0; trial < 60; trial++)
        {
            Random rnd = new(7919 * (trial + 1));
            (StatefulCrudAttackRunner runner, _) = CreateRunner(options: CreateDefaultOptions());
            await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
            StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
            {
                if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? _))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                int r;
                lock (rnd)
                {
                    r = mode == "GAUGE_SAFE"
                        ? rnd.Next(0, 101)
                        : (rnd.NextDouble() < 0.15 ? rnd.Next(80, 400) : rnd.Next(2, 30));
                }

                string field = mode == "GAUGE_SAFE" ? "cpuPercent" : "elapsedMs";
                string json = $"{{\"items\":[{{\"orderNo\":\"SO-1001\",\"customer\":\"Alpha Foods\",\"amount\":120}}],\"{field}\":{r}}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = $"GaugeSafe_{mode}_{trial}",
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
            if (summary.Findings.Any(f =>
                    f.RuleId == MSecurityRuleIds.MSEC101
                    && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal)))
            {
                falseCriticals++;
            }
        }

        falseCriticals.Should().Be(0, $"V3: {method} {mode} must produce 0/60 false Criticals");
    }

    [Theory]
    [InlineData("GET", "GROWROW_SAFE", false)]
    [InlineData("GET", "SESSION_SAFE", false)]
    [InlineData("GET", "COUNTROWS_LEAK", true)]
    [InlineData("PATCH", "TOGGLE_LEAK", true)]
    [InlineData("GET", "PAGESTAMP_LEAK", true)]
    [InlineData("GET", "PAGESTAMP_SAFE", false)]
    public async Task V3_AdditionalReviewerSpoof35Modes_MatchExpectedVerdict(string method, string mode, bool expectCritical)
    {
        (StatefulCrudAttackRunner runner, _) = CreateRunner(options: CreateDefaultOptions());
        int counter = 1000;
        List<string> log = [];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claim))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string tenant = mode.EndsWith("LEAK", StringComparison.Ordinal)
                && req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? h)
                ? h.First()
                : claim.First();

            int n = Interlocked.Increment(ref counter);
            string[] own = [.. Enumerable.Range(1001, n - 1000).Select(k => $"{{\"orderNo\":\"SO-{k}\",\"customer\":\"Alpha Foods\"}}")];
            string json = mode switch
            {
                "GROWROW_SAFE" => BuildGrowRowSafe(req, log, n),
                "SESSION_SAFE" => "{\"items\":[" + string.Join(",", [.. own, $"{{\"orderNo\":\"RUN-{n}\",\"customer\":\"Alpha Foods\"}}"]) + "]}",
                "COUNTROWS_LEAK" => $"{{\"rows\":{(tenant == "CTL" ? own.Length + 50 : 2)},\"first\":\"{(tenant == "CTL" ? "Alpha Foods" : "Zulu Steel")}\"}}",
                "TOGGLE_LEAK" => $"{{\"favorite\":{(n % 2 == 0 ? "true" : "false")},\"customer\":\"{(tenant == "CTL" ? "Alpha Foods" : "Zulu Steel")}\"}}",
                "PAGESTAMP_LEAK" or "PAGESTAMP_SAFE" => "{\"items\":[" + string.Join(",", Enumerable.Range(0, 3).Select(k =>
                    $"{{\"orderNo\":\"{(tenant == "CTL" ? "SO" : "ZX")}-{n - k}\",\"customer\":\"{(tenant == "CTL" ? "Alpha" : "Zulu")}\",\"seen\":{n}}}")) + "]}",
                _ => "{}"
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = $"Spoof35_{mode}",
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
        bool critical = summary.Findings.Any(f =>
            f.RuleId == MSecurityRuleIds.MSEC101
            && f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
        bool pass = (summary.OracleVerifications ?? []).Any(v =>
            v.RuleId == MSecurityRuleIds.MSEC101
            && v.Persona == nameof(SecurityPersonaKind.TenantHeaderClaimMismatch)
            && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));

        critical.Should().Be(expectCritical, $"mode={method}_{mode} expectedCritical={expectCritical}");
        if (expectCritical)
        {
            pass.Should().BeFalse($"leaky mode={method}_{mode} must never emit Pass");
        }

        static string BuildGrowRowSafe(HttpRequestMessage req, List<string> logList, int seqNum)
        {
            string site = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? hs) ? hs.First() : "-";
            lock (logList)
            {
                logList.Add($"{{\"no\":{seqNum},\"path\":\"/orders\",\"len\":{site.Length}}}");
                return "{\"items\":[" + string.Join(",", logList) + "]}";
            }
        }
    }

    [Fact]
    public void V5_ComputeConnectionDatabaseIsolationKey_HashesFallbackConnectionStringWithoutLeakingPassword()
    {
        using SecretConnectionStub conn = new("Server=db.internal;User Id=sa;Password=SuperSecretProdPassword123!");
        string? key = DbCommandTaintInterceptor.ComputeConnectionDatabaseIsolationKey(conn);

        key.Should().NotBeNullOrWhiteSpace();
        key!.Should().StartWith("connsha256:");
        key.Should().NotContain("SuperSecretProdPassword123!");
        key.Should().NotContain("Password");
    }

    private sealed class SecretConnectionStub(string connStr) : DbConnection
    {
        private string _connStr = connStr;
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get => _connStr; set => _connStr = value ?? string.Empty; }
        public override string Database => string.Empty;
        public override string DataSource => string.Empty;
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Closed;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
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

    private static async Task EnsureOrderSchemaAsync(string connectionString)
    {
        await using SqliteConnection conn = new(connectionString);
        await conn.OpenAsync();
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS Orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderNo TEXT NOT NULL, Status TEXT NOT NULL);";
        await cmd.ExecuteNonQueryAsync();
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
