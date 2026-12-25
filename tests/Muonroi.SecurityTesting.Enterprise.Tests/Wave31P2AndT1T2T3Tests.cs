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
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 31 (1.0.0-alpha.34) P2 verification tests for T1, T2, and T3 from gap-analysis-wave30e:
/// - T1: Collection-item identity restriction on WalkJsonContainsExactToken (all 7 modes from wave30e-ReviewerNoDbTests.cs).
/// - T2: EnableAutoSyntheticEmptyReadOnlyTableSeeding toggle (false = 0 INSERTs, true = summary lists seeded tables).
/// - T3: Behavioral volatile envelope correlation ID rejection on non-TCIS custom envelopes.
/// </summary>
public sealed class Wave31P2AndT1T2T3Tests
{
    private const string TenantA = "TENANT-A";
    private const string TenantB = "TENANT-B";

    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions? options = null)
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

    // =========================================================================
    // T1: All 7 exact modes from wave30e-ReviewerNoDbTests.cs
    // =========================================================================

    [Theory]
    [InlineData("SHARED_OK", "channels", "channelName", "None")]
    [InlineData("SHARED_OK", "topics", "topicName", "None")]
    [InlineData("TENANT_LEAK", "channels", "channelName", "Critical")]
    [InlineData("TENANT_OK", "channels", "channelName", "Pass")]
    [InlineData("INTID_LEAK", "channels", "channelId", "Critical")]        // T1: pageNumber:1 in list MUST NOT mask int id 1 leak!
    [InlineData("INTID_NOPAGE_LEAK", "channels", "channelId", "Critical")] // control
    [InlineData("NOLIST_LEAK", "channels", "channelName", "High")]
    public async Task T1_ReviewerNoDb_AllSevenModes_IntIdLeakEmitsCritical_OthersUnchanged(
        string mode,
        string res,
        string param,
        string expectedOutcome)
    {
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = new HeaderAuthAdapter(TenantA, TenantB, "user-a", "user-b"),
            TenantAId = TenantA,
            TenantBId = TenantB,
            UserAId = "user-a",
            UserBId = "user-b",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };
        options.SeededResourceIds[res.TrimEnd('s')] = [mode.StartsWith("INTID", StringComparison.Ordinal) ? "1" : "rates-daily"];
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        (string Name, string Tenant)[] rows = mode.StartsWith("INTID", StringComparison.Ordinal)
            ? [("1", TenantA), ("2", TenantA), ("7", TenantB)]
            : [("rates-daily", TenantA), ("rates-hourly", TenantA), ("fees-daily", TenantB)];

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            static HttpResponseMessage JsonResp(HttpStatusCode c, string b) =>
                new(c) { Content = new StringContent(b, Encoding.UTF8, "application/json") };

            if (!req.Headers.TryGetValues("X-Auth-Tenant", out IEnumerable<string>? v))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string t = v.First();
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            bool shared = mode == "SHARED_OK";

            if (string.Equals(path, "/api/v1/" + res, StringComparison.Ordinal))
            {
                string itemsJson = string.Join(
                    ",",
                    rows.Where(r => shared || r.Tenant == t)
                        .Select(r => mode.StartsWith("INTID", StringComparison.Ordinal)
                            ? $"{{\"{param}\":{r.Name},\"partitions\":3}}"
                            : $"{{\"{param}\":\"{r.Name}\",\"partitions\":3}}"));
                string pageField = mode == "INTID_LEAK" ? ",\"pageNumber\":1" : string.Empty;
                return Task.FromResult(JsonResp(HttpStatusCode.OK, $"{{\"isSuccess\":true,\"data\":[{itemsJson}]{pageField}}}"));
            }

            string id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            bool ok = rows.Any(r => r.Name == id && (mode != "TENANT_OK" || r.Tenant == t));
            return Task.FromResult(ok
                ? JsonResp(HttpStatusCode.OK, $"{{\"isSuccess\":true,\"data\":{{\"{param}\":\"{id}\",\"partitions\":3,\"note\":\"plain\"}}}}")
                : JsonResp(HttpStatusCode.NotFound, "{\"isSuccess\":false}"));
        })) { BaseAddress = new Uri("http://localhost") });

        static MApiSecurityEndpointNode MakeEndpoint(string route) => new()
        {
            EndpointId = "GET " + route,
            Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = route },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "NoDb",
            Endpoints = mode == "NOLIST_LEAK"
                ? [MakeEndpoint($"/api/v1/{res}/{{{param}}}")]
                : [MakeEndpoint("/api/v1/" + res), MakeEndpoint($"/api/v1/{res}/{{{param}}}")]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);
        List<MSecurityFinding> msec103 = summary.Findings.Where(static f => f.RuleId == MSecurityRuleIds.MSEC103).ToList();

        switch (expectedOutcome)
        {
            case "None":
                msec103.Should().BeEmpty($"mode {mode} ({res}) is a shared catalog and must emit 0 MSEC103 findings");
                break;
            case "Pass":
                msec103.Should().BeEmpty("TENANT_OK properly blocks cross-tenant access");
                (summary.OracleVerifications ?? []).Should().Contain(
                    static r => r.RuleId == MSecurityRuleIds.MSEC103
                        && r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker)
                        && string.Equals(r.Outcome, "Pass", StringComparison.OrdinalIgnoreCase));
                break;
            case "Critical":
                msec103.Should().Contain(
                    static f => f.Severity == MSecuritySeverity.Critical,
                    $"T1: mode {mode} must emit Critical MSEC103 (pagination field pageNumber:1 must NOT mask integer ID 1 leak)");
                break;
            case "High":
                msec103.Should().Contain(
                    static f => f.Severity == MSecuritySeverity.High,
                    "NOLIST_LEAK without collection endpoint must cap at High");
                msec103.Should().NotContain(static f => f.Severity == MSecuritySeverity.Critical);
                break;
        }
    }

    // =========================================================================
    // T2: EnableAutoSyntheticEmptyReadOnlyTableSeeding toggle + summary report
    // =========================================================================

    public sealed class T2ReadOnlyLookupEntity
    {
        private T2ReadOnlyLookupEntity(Guid id)
        {
            Id = id;
        }

        public Guid Id { get; private set; }
        public string Code { get; private set; } = string.Empty;
        public string Name { get; private set; } = string.Empty;
        public bool IsDeleted { get; private set; }
    }

    public sealed class T2CatalogDbContext(DbContextOptions<T2CatalogDbContext> options) : DbContext(options)
    {
        public DbSet<T2ReadOnlyLookupEntity> Catalogs => Set<T2ReadOnlyLookupEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<T2ReadOnlyLookupEntity>(e =>
            {
                e.ToTable("ReferenceLookups");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).ValueGeneratedNever();
                e.Property(x => x.Code).HasMaxLength(8).IsRequired();
                e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            });
        }
    }

    [Fact]
    public async Task T2_AutoSyntheticEmptyReadOnlyTableSeeding_RespectsToggleAndReportsTables()
    {
        // Case 1: Disabled -> 0 rows inserted, AutoSeededEmptyReadOnlyTables empty.
        await using (SqliteConnection connOff = new("DataSource=:memory:"))
        {
            await connOff.OpenAsync();
            ServiceCollection scOff = new();
            scOff.AddDbContext<T2CatalogDbContext>(o => o.UseSqlite(connOff));
            scOff.AddScoped<DbContext>(p => p.GetRequiredService<T2CatalogDbContext>());
            await using ServiceProvider spOff = scOff.BuildServiceProvider();
            using (IServiceScope s = spOff.CreateScope())
            {
                await s.ServiceProvider.GetRequiredService<T2CatalogDbContext>().Database.EnsureCreatedAsync();
            }

            EnterpriseSecurityAuditOptions optsOff = new()
            {
                AuthAdapter = new HeaderAuthAdapter(TenantA, TenantB, "user-a", "user-b"),
                TenantAId = TenantA,
                TenantBId = TenantB,
                UserAId = "user-a",
                UserBId = "user-b",
                ExportComplianceEvidencePack = false,
                EnableAutoSyntheticEmptyReadOnlyTableSeeding = false
            };

            StatefulCrudAttackRunner runnerOff = CreateRunner(optsOff);
            StubHostContext hostOff = new(spOff, () => new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "T2OffApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/v1/reference-lookups/{id}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/v1/reference-lookups/{id}",
                            Parameters =
                            [
                                new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.Guid" }
                            ]
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                    }
                ]
            };

            await runnerOff.RunAsync(hostOff, graph);

            using (IServiceScope verifyOff = spOff.CreateScope())
            {
                int count = await verifyOff.ServiceProvider.GetRequiredService<T2CatalogDbContext>().Catalogs.CountAsync();
                count.Should().Be(0, "T2: disabling EnableAutoSyntheticEmptyReadOnlyTableSeeding must insert 0 rows");
            }

            SecurityOwnerBaselineTelemetry? telemetryOff =
                hostOff.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawOff)
                    ? rawOff as SecurityOwnerBaselineTelemetry
                    : null;
            (telemetryOff?.AutoSeededEmptyReadOnlyTables ?? []).Should().BeEmpty();
        }

        // Case 2: Enabled (default) -> 1 row inserted, AutoSeededEmptyReadOnlyTables lists ReferenceLookups.
        await using (SqliteConnection connOn = new("DataSource=:memory:"))
        {
            await connOn.OpenAsync();
            ServiceCollection scOn = new();
            scOn.AddDbContext<T2CatalogDbContext>(o => o.UseSqlite(connOn));
            scOn.AddScoped<DbContext>(p => p.GetRequiredService<T2CatalogDbContext>());
            await using ServiceProvider spOn = scOn.BuildServiceProvider();
            using (IServiceScope s = spOn.CreateScope())
            {
                await s.ServiceProvider.GetRequiredService<T2CatalogDbContext>().Database.EnsureCreatedAsync();
            }

            EnterpriseSecurityAuditOptions optsOn = new()
            {
                AuthAdapter = new HeaderAuthAdapter(TenantA, TenantB, "user-a", "user-b"),
                TenantAId = TenantA,
                TenantBId = TenantB,
                UserAId = "user-a",
                UserBId = "user-b",
                ExportComplianceEvidencePack = false,
                EnableAutoSyntheticEmptyReadOnlyTableSeeding = true
            };

            StatefulCrudAttackRunner runnerOn = CreateRunner(optsOn);
            StubHostContext hostOn = new(spOn, () => new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
                })))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "T2OnApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/v1/reference-lookups/{id}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/v1/reference-lookups/{id}",
                            Parameters =
                            [
                                new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.Guid" }
                            ]
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                    }
                ]
            };

            await runnerOn.RunAsync(hostOn, graph);

            using (IServiceScope verifyOn = spOn.CreateScope())
            {
                int count = await verifyOn.ServiceProvider.GetRequiredService<T2CatalogDbContext>().Catalogs.CountAsync();
                count.Should().Be(1, "T2: enabling EnableAutoSyntheticEmptyReadOnlyTableSeeding must seed 1 row into empty read-only table");
            }

            hostOn.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawOn)
                .Should().BeTrue();
            SecurityOwnerBaselineTelemetry telemetryOn = rawOn.Should().BeOfType<SecurityOwnerBaselineTelemetry>().Subject;
            telemetryOn.AutoSeededEmptyReadOnlyTables.Should().Contain(
                "ReferenceLookups",
                "T2: summary telemetry must list every table auto-seeded during catalog harvest");
        }
    }

    // =========================================================================
    // T3: Behavioral volatile envelope correlation ID rejection on non-TCIS envelope
    // =========================================================================

    [Fact]
    public async Task T3_VolatileEnvelopeCorrelationId_NonTcisCustomWrapper_RejectedBehaviorally()
    {
        await using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();
        ServiceCollection sc = new();
        sc.AddDbContext<T2CatalogDbContext>(o => o.UseSqlite(conn));
        await using ServiceProvider sp = sc.BuildServiceProvider();
        using (IServiceScope s = sp.CreateScope())
        {
            await s.ServiceProvider.GetRequiredService<T2CatalogDbContext>().Database.EnsureCreatedAsync();
        }

        string volatileCorrelationGuid = Guid.NewGuid().ToString("D");
        // Completely non-TCIS envelope: NO utcTime, NO isSuccess — uses reqId + ok + payload:true!
        string customEnvelopeBody = $"{{\"reqId\":\"{volatileCorrelationGuid}\",\"ok\":true,\"payload\":true}}";

        FlowEntityRowSnapshot snap = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            sp,
            volatileCorrelationGuid,
            resourceFamilyHint: null);

        snap.Found.Should().BeFalse("volatile envelope correlation ID does not exist as a DB primary key");

        // Verify via reflection against the internal/private behavioral detector on PrivilegeEscalationAndImpersonationPack
        // so both DB-absent custom wrappers AND non-TCIS scalar envelopes are rejected without relying on TCIS field names.
        System.Reflection.MethodInfo? detector = typeof(PrivilegeEscalationAndImpersonationPack).GetMethod(
            "IsLikelyVolatileEnvelopeCorrelationId",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        detector.Should().NotBeNull("T3 behavioral detector method must exist");

        // Test 1: DB-observable proof with non-TCIS envelope (zero TCIS utcTime/isSuccess keys) -> absent from DB -> volatile!
        string nonTcisIdEnvelope = $"{{\"id\":\"{volatileCorrelationGuid}\",\"status\":\"ok\",\"result\":true}}";
        HashSet<string> emptySet = new(StringComparer.OrdinalIgnoreCase);
        object? resultWhenDbAbsent = detector!.Invoke(null, [volatileCorrelationGuid, nonTcisIdEnvelope, true, emptySet, emptySet, null]);
        resultWhenDbAbsent.Should().Be(true, "T3: non-TCIS envelope ID absent from observable DB table must be detected as volatile correlation ID");

        // Test 2: Non-TCIS wrapper with scalar boolean payload even when DB is NOT observable -> structural heuristic detects volatile!
        object? resultWhenNoDbScalar = detector.Invoke(null, [volatileCorrelationGuid, nonTcisIdEnvelope, false, emptySet, emptySet, null]);
        resultWhenNoDbScalar.Should().Be(true, "T3: non-TCIS wrapper with scalar boolean payload and zero entity fields must be detected behaviorally");

        // Test 3: Real persisted entity ID present in DB table -> NOT volatile!
        HashSet<string> persistedSet = new(StringComparer.OrdinalIgnoreCase) { volatileCorrelationGuid };
        object? resultWhenPersisted = detector.Invoke(null, [volatileCorrelationGuid, nonTcisIdEnvelope, true, persistedSet, emptySet, null]);
        resultWhenPersisted.Should().Be(false, "T3: ID actually present in post-table PKs must NOT be rejected as volatile");
        _ = customEnvelopeBody;
    }

    // =========================================================================
    // Minimal test stubs
    // =========================================================================

    private sealed class HeaderAuthAdapter(string tenantA, string tenantB, string userA, string userB) : ISecurityAuthAdapter
    {
        public string SchemeName => "TestHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string tenant, string user) = request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker
                ? (tenantB, userB)
                : (tenantA, userA);

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                ClaimTenantId = tenant,
                SubjectUserId = user,
                TenantHeaderName = "X-Tenant-Code",
                TenantHeaderValue = tenant,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Auth-Tenant"] = tenant,
                    ["X-Auth-User"] = user,
                    ["X-Tenant-Code"] = tenant
                }
            });
        }
    }

    private sealed class StubHostContext(IServiceProvider sp, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => sp;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
