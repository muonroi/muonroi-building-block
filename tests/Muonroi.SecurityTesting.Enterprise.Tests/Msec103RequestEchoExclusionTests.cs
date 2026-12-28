using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Regression tests verifying the <c>MSEC103</c> request-echo exclusion rule:
/// a victim column value counts as disclosed ONLY if it did NOT appear anywhere in the request
/// (route, query string, body, or headers).
/// </summary>
public sealed class Msec103RequestEchoExclusionTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static FlowEntityRowSnapshot CreateSeriesSnapshot(int id, string name, string coverImage) => new(
        Found: true,
        ObservationSource: "EfCoreSqlite",
        TableName: "Series",
        EntityTypeName: nameof(EchoSeries),
        KeyValue: id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ColumnValues: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Name"] = name,
            ["CoverImage"] = coverImage,
            ["SortOrder"] = "0",
            ["IsLocked"] = "false",
            ["AppUserId"] = "1"
        },
        TenantScopeEvaluatedFromModel: true);

    [Fact]
    public void ContainsVictimRowDisclosure_ExcludesValuesEchoedFromRequestBody_Query_Route_And_Headers()
    {
        FlowEntityRowSnapshot victim = CreateSeriesSnapshot(10, "Secret Victim Manga", "series_10_cover.png");
        HashSet<string> attackerOwn = new(StringComparer.OrdinalIgnoreCase) { "Attacker Manga", "series_20_cover.png" };

        // 1. Body echo (Kavita POST /api/Filter/encode/series shape: scanner sends CoverImage in DTO, server encodes it back).
        StatefulCrudAttackRunner.RequestEchoContext bodyEchoCtx = new(
            requestUri: "/api/Filter/encode/series",
            requestBody: """{"id":10,"name":"Secret Victim Manga","coverImage":"series_10_cover.png"}""",
            requestHeaderValues: ["Bearer attacker-token"]);

        StatefulCrudAttackRunner.ContainsVictimRowDisclosure(
            responseBody: "\"encoded:name=Secret%20Victim%20Manga&coverImage=series_10_cover.png\"",
            victimSnapshot: victim,
            pkColumn: "Id",
            pkValue: "10",
            attackerOwnValues: attackerOwn,
            out string proof1,
            bodyEchoCtx).Should().BeFalse("CoverImage was sent in the request body and merely echoed/encoded back");
        proof1.Should().BeEmpty();

        // 1b. JSON DTO echo with server-defaulted 0 / false fields must NOT trigger VictimJsonObjectMatched either.
        StatefulCrudAttackRunner.ContainsVictimRowDisclosure(
            responseBody: """{"id":10,"name":"Secret Victim Manga","coverImage":"series_10_cover.png","sortOrder":0,"isLocked":false}""",
            victimSnapshot: victim,
            pkColumn: "Id",
            pkValue: "10",
            attackerOwnValues: attackerOwn,
            out string proof1b,
            bodyEchoCtx).Should().BeFalse("all echoed properties came from the request body or default scalar bindings");
        proof1b.Should().BeEmpty();

        // 2. Query string echo (raw and URL-encoded).
        StatefulCrudAttackRunner.RequestEchoContext queryEchoCtx = new(
            requestUri: "/api/Filter/preview?cover=series_10_cover.png&q=Secret%20Victim%20Manga",
            requestBody: null,
            requestHeaderValues: null);

        StatefulCrudAttackRunner.ContainsVictimRowDisclosure(
            responseBody: """{"echoed":"series_10_cover.png","title":"Secret Victim Manga"}""",
            victimSnapshot: victim,
            pkColumn: "Id",
            pkValue: "10",
            attackerOwnValues: attackerOwn,
            out _,
            queryEchoCtx).Should().BeFalse("values supplied in query string (raw or URL-encoded) are request echoes");

        // 3. Route segment echo.
        StatefulCrudAttackRunner.RequestEchoContext routeEchoCtx = new(
            requestUri: "/api/Filter/encode/series_10_cover.png",
            requestBody: null,
            requestHeaderValues: null);

        StatefulCrudAttackRunner.ContainsVictimRowDisclosure(
            responseBody: "\"series_10_cover.png\"",
            victimSnapshot: victim,
            pkColumn: "Id",
            pkValue: "10",
            attackerOwnValues: attackerOwn,
            out _,
            routeEchoCtx).Should().BeFalse("values supplied in route segments are request echoes");

        // 4. Request header echo.
        StatefulCrudAttackRunner.RequestEchoContext headerEchoCtx = new(
            requestUri: "/api/Filter/echo-header",
            requestBody: null,
            requestHeaderValues: ["Bearer attacker-token", "series_10_cover.png"]);

        StatefulCrudAttackRunner.ContainsVictimRowDisclosure(
            responseBody: """{"headerEcho":"series_10_cover.png"}""",
            victimSnapshot: victim,
            pkColumn: "Id",
            pkValue: "10",
            attackerOwnValues: attackerOwn,
            out _,
            headerEchoCtx).Should().BeFalse("values supplied in request headers are request echoes");
    }

    [Fact]
    public void ContainsVictimRowDisclosure_StillDetectsTrueDisclosure_WhenValueWasNotInRequest()
    {
        FlowEntityRowSnapshot victim = CreateSeriesSnapshot(10, "Secret Victim Manga", "series_10_cover.png");
        HashSet<string> attackerOwn = new(StringComparer.OrdinalIgnoreCase) { "Attacker Manga", "series_20_cover.png" };

        // Request only sent the PK (10) in the route, NOT CoverImage or Name.
        StatefulCrudAttackRunner.RequestEchoContext getByIdCtx = new(
            requestUri: "/api/Series/10",
            requestBody: null,
            requestHeaderValues: ["Bearer attacker-token"]);

        StatefulCrudAttackRunner.ContainsVictimRowDisclosure(
            responseBody: """{"id":10,"name":"Secret Victim Manga","coverImage":"series_10_cover.png"}""",
            victimSnapshot: victim,
            pkColumn: "Id",
            pkValue: "10",
            attackerOwnValues: attackerOwn,
            out string proof,
            getByIdCtx).Should().BeTrue("victim CoverImage/Name were NOT in the request and prove true disclosure");
        proof.Should().StartWith("VictimColumnValueDisclosed(Series.");
    }

    [Fact]
    public async Task DirectOwnershipBola_DoesNotFlagRequestEchoEncodeEndpoint_WhileDetectingTrueReadDisclosure()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"msec_reqecho_{Guid.NewGuid():N}.db");
        string connStr = $"Data Source={dbPath};Pooling=False";
        try
        {
            EchoHeaderAuthAdapter adapter = new(victimUserId: "1", attackerUserId: "2");
            EnterpriseSecurityAuditOptions options = new()
            {
                AuthAdapter = adapter,
                AuditProfile = SecurityAuditProfile.SingleTenant,
                TenantAId = "default",
                TenantBId = "default",
                UserAId = "1",
                UserBId = "2",
                ExportComplianceEvidencePack = false
            };

            SecurityProbeCaptureContext captureCtx = new();
            DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
            SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);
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

            ServiceCollection services = new();
            services.AddDbContext<EchoFilterDbContext>(opt => opt.UseSqlite(connStr).AddInterceptors(dbInterceptor));
            await using ServiceProvider sp = services.BuildServiceProvider();

            await using (AsyncServiceScope initScope = sp.CreateAsyncScope())
            {
                EchoFilterDbContext db = initScope.ServiceProvider.GetRequiredService<EchoFilterDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.AppUsers.AddRange(
                    new EchoAppUser { Id = 1, UserName = "victim-owner", Email = "victim@example.test", PasswordHash = "hash-1" },
                    new EchoAppUser { Id = 2, UserName = "attacker-user", Email = "attacker@example.test", PasswordHash = "hash-2" });

                db.Series.AddRange(
                    new EchoSeries { Id = 10, Name = "Victim Private Series", CoverImage = "series_10_secret_cover.png", AppUserId = 1 },
                    new EchoSeries { Id = 20, Name = "Attacker Public Series", CoverImage = "series_20_attacker_cover.png", AppUserId = 2 });

                await db.SaveChangesAsync();
            }

            List<string> observedEncodeBodies = [];
            EchoHostContext host = new(sp, () => new HttpClient(new EchoDelegateHandler(async (req, ct) =>
            {
                if (!req.Headers.TryGetValues("X-Test-User-Id", out IEnumerable<string>? vals)
                    || !int.TryParse(vals.FirstOrDefault(), out _))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string method = req.Method.Method;
                string path = req.RequestUri?.AbsolutePath ?? "/";

                // 1. SAFE DTO encode/echo endpoint (mirrors Kavita POST /api/Filter/encode/series):
                //    zero DB access; simply encodes whatever DTO the caller submitted.
                if (method == "POST" && path.Equals("/api/Filter/encode/series", StringComparison.OrdinalIgnoreCase))
                {
                    string body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                    lock (observedEncodeBodies)
                    {
                        observedEncodeBodies.Add(body);
                    }

                    EncodeSeriesFilterDto? dto = string.IsNullOrWhiteSpace(body)
                        ? null
                        : JsonSerializer.Deserialize<EncodeSeriesFilterDto>(body, JsonOpts);
                    string encoded = $"filter=id:{dto?.Id};seriesId:{dto?.SeriesId};name:{dto?.Name};cover:{dto?.CoverImage}";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(encoded), Encoding.UTF8, "application/json")
                    };
                }

                // 2. VULNERABLE direct-ownership read endpoint: returns victim's Series row without checking caller.
                if (method == "GET" && path.StartsWith("/api/Series/", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(path["/api/Series/".Length..], out int seriesId))
                    {
                        await using AsyncServiceScope scope = sp.CreateAsyncScope();
                        EchoFilterDbContext db = scope.ServiceProvider.GetRequiredService<EchoFilterDbContext>();
                        EchoSeries? row = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
                        if (row is null)
                        {
                            return new HttpResponseMessage(HttpStatusCode.NotFound);
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                JsonSerializer.Serialize(new { row.Id, row.Name, row.CoverImage }),
                                Encoding.UTF8,
                                "application/json")
                        };
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            { BaseAddress = new Uri("http://localhost") });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "RequestEchoTestApp",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "POST /api/Filter/encode/series",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "POST",
                            RouteTemplate = "/api/Filter/encode/series",
                            ControllerTypeName = "FilterController",
                            ActionMethodName = "EncodeSeries",
                            RequestBodyTypeName = typeof(EncodeSeriesFilterDto).AssemblyQualifiedName,
                            ResponseTypeName = typeof(string).AssemblyQualifiedName
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                    },
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/Series/{seriesId}",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/Series/{seriesId}",
                            ControllerTypeName = "SeriesController",
                            ActionMethodName = "GetSeries",
                            Parameters =
                            [
                                new MApiParameterDescriptor
                                {
                                    Name = "seriesId",
                                    Source = "Route",
                                    TypeName = typeof(int).FullName!
                                }
                            ]
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                    }
                ]
            };

            StatefulCrudAttackRunSummary result = await runner.RunAsync(host, graph, CancellationToken.None);

            // 1. Confirm POST /api/Filter/encode/series actually received hydrated victim CoverImage in its request body
            //    AND still produced zero MSEC103 findings (request echo is NOT disclosure).
            observedEncodeBodies.Should().Contain(
                static b => b.Contains("series_10_secret_cover.png", StringComparison.OrdinalIgnoreCase),
                "the scanner hydrates POST /api/Filter/encode/series with victim CoverImage during direct-ownership probing");
            result.Findings
                .Where(static f => f.RuleId == MSecurityRuleIds.MSEC103
                    && string.Equals(f.EndpointId, "POST /api/Filter/encode/series", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty("request-echo endpoint encoding its own input DTO must never emit MSEC103");

            // 2. GET /api/Series/{seriesId} MUST STILL produce MSEC103 Critical (value was NOT in the request).
            MSecurityFinding trueReadFinding = result.Findings.Should()
                .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC103
                    && string.Equals(f.EndpointId, "GET /api/Series/{seriesId}", StringComparison.OrdinalIgnoreCase))
                .Subject;
            trueReadFinding.Severity.Should().Be(MSecuritySeverity.Critical);
            trueReadFinding.Evidence.Should().Contain("VictimColumnValueDisclosed(Series.");
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                try
                {
                    File.Delete(dbPath);
                }
                catch (IOException ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Msec103RequestEchoExclusionTests] Temp DB cleanup skipped: {ex.Message}");
                }
            }
        }
    }

    // =========================================================================
    // Test Models, DbContext, Auth Adapter & Host Stub
    // =========================================================================

    public sealed class EncodeSeriesFilterDto
    {
        public int Id { get; set; }
        public int SeriesId { get; set; }
        public string? Name { get; set; }
        public string? CoverImage { get; set; }
    }

    private sealed class EchoAppUser
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class EchoSeries
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? CoverImage { get; set; }
        public int AppUserId { get; set; }
        public EchoAppUser? AppUser { get; set; }
    }

    private sealed class EchoFilterDbContext(DbContextOptions<EchoFilterDbContext> options) : DbContext(options)
    {
        public DbSet<EchoAppUser> AppUsers => Set<EchoAppUser>();
        public DbSet<EchoSeries> Series => Set<EchoSeries>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<EchoAppUser>().ToTable("AspNetUsers").HasKey(static u => u.Id);
            modelBuilder.Entity<EchoSeries>().ToTable("Series").HasKey(static s => s.Id);
            modelBuilder.Entity<EchoSeries>()
                .HasOne(static s => s.AppUser)
                .WithMany()
                .HasForeignKey(static s => s.AppUserId);
        }
    }

    private sealed class EchoHeaderAuthAdapter(string victimUserId, string attackerUserId) : ISecurityAuthAdapter
    {
        public string SchemeName => "EchoTestHeaderAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.Anonymous;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(new SecurityAuthEnvelope { Persona = request.Persona, IsSupported = true });
            }

            string? userId = request.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => victimUserId,
                SecurityPersonaDescriptor.IntraTenantNonOwner or SecurityPersonaDescriptor.InsufficientPermissionOrRole => attackerUserId,
                _ => null
            };

            if (string.IsNullOrWhiteSpace(userId))
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Echo test adapter"));
            }

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = userId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-User-Id"] = userId
                }
            });
        }
    }

    private sealed class EchoDelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class EchoHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
