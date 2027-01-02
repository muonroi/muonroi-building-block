using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 3 Wave 3.1b OSS regression tests covering:
/// 1. GAP 112-1 &amp; GAP 112-2: Per-(persona, resourceFamily) capability probing (never probing another family)
///    and explicit <c>NoPeerWithFunctionRight</c> sub-reason when same-family probe returns 403 while owner succeeded.
/// 2. GAP 113-1: C5 static fallback rejects bare <c>RevocationRegisteredInStore = true</c> without a valid
///    <see cref="SecurityTokenRevocationProof"/> and records <c>NotEvaluated: RevocationUnproven</c>.
/// 3. <c>MSEC302</c> nits: Representative endpoint prefers a matched graph API route over <c>/404</c> and
///    deduplicates <c>AffectedEndpointsCount</c> by route template rather than concrete URLs.
/// 4. Workstream A: Creation resource ID header harvesting (<c>Umb-Generated-Resource</c>, <c>X-Resource-Id</c>).
/// </summary>
[Collection("SqlDiagnosticListenerSequential")]
public sealed class Aspect3Wave31bReachAndProofTests
{
    // =========================================================================
    // GAP 112-1 & 112-2: Per-(persona, resourceFamily) capability + NoPeerWithFunctionRight
    // =========================================================================

    [Fact]
    public async Task Gap112_1_And_112_2_PerFamilyCapabilityProbing_NeverProbesCrossFamily_AndEmitsNoPeerWithFunctionRight()
    {
        TwoFamilyAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<TwoFamilyStartup> factory = CreateTwoFamilyFactory();
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x31B0_1121_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 150
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityPersonaResourceCapabilityRecord> capabilities =
        [
            .. result.PersonaResourceCapabilities ?? [],
            .. result.PersonaEndpointCapabilities ?? []
        ];

        // Family A ("tickets"): InsufficientPermissionOrRole is allowed -> Capable, probed strictly on tickets.
        capabilities.Should().Contain(
            static c => string.Equals(c.Persona, nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole), StringComparison.Ordinal)
                && c.ResourceFamily.Contains("ticket", StringComparison.OrdinalIgnoreCase)
                && c.IsCapable
                && (c.ProbeEndpoint ?? string.Empty).Contains("ticket", StringComparison.OrdinalIgnoreCase),
            "InsufficientPermissionOrRole must be proven capable on tickets using a tickets endpoint");

        // Family B ("opportunities"): InsufficientPermissionOrRole gets 403 while owner succeeded ->
        // MUST probe strictly within opportunities (never tickets!) and record NoPeerWithFunctionRight.
        SecurityPersonaResourceCapabilityRecord? oppCap = capabilities.FirstOrDefault(
            static c => string.Equals(c.Persona, nameof(SecurityPersonaDescriptor.InsufficientPermissionOrRole), StringComparison.Ordinal)
                && c.ResourceFamily.Contains("opportunit", StringComparison.OrdinalIgnoreCase));

        oppCap.Should().NotBeNull("opportunities family must be capability-probed independently of tickets");
        oppCap!.IsCapable.Should().BeFalse("persona receives 403 on opportunities");
        oppCap.Reason.Should().Be("NoPeerWithFunctionRight",
            "403 on same-family capability probe while owner succeeded in that family must report NoPeerWithFunctionRight");
        (oppCap.ProbeEndpoint ?? string.Empty).Should().ContainEquivalentOf("opportunit",
            "GAP 112-1: opportunities capability probe must NEVER use another resource family such as /api/v1/tickets");

        // Opportunities chains for IntraTenantNonOwner (403 on same family) must ALSO report NoPeerWithFunctionRight and NEVER Pass.
        result.OracleVerifications.Should().NotContain(
            static v => string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.Ordinal)
                && v.EndpointId.Contains("opportunit", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "GAP 112-2: unproven attacker with 403 on same family must never produce a Pass");

        capabilities.Should().Contain(
            static c => string.Equals(c.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.Ordinal)
                && c.ResourceFamily.Contains("opportunit", StringComparison.OrdinalIgnoreCase)
                && !c.IsCapable
                && c.Reason == "NoPeerWithFunctionRight",
            "GAP 112-2: IntraTenantNonOwner getting 403 on opportunities must record NoPeerWithFunctionRight");
    }

    // =========================================================================
    // GAP 113-1: C5 Static Fallback Rejects Bare RevocationRegisteredInStore=true
    // =========================================================================

    [Fact]
    public async Task Gap113_1_C5StaticFallback_BareRevocationFlagWithoutProof_EmitsZeroCritical_AndRecordsRevocationUnproven()
    {
        BareFlagRevokedAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<TwoFamilyStartup> factory = CreateTwoFamilyFactory();
        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x31B0_1131_0000_0001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        };

        CombinatorialFlowMatrixRunner runner = new(opts);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        result.Findings.Should().NotContain(
            static f => f.Severity == MSecuritySeverity.Critical || string.Equals(f.CweId, "CWE-613", StringComparison.OrdinalIgnoreCase),
            "GAP 113-1: bare RevocationRegisteredInStore=true without SecurityTokenRevocationProof.IsValid must NEVER emit Critical CWE-613");

        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && (v.Reason == "RevocationUnproven" || v.Reason == "RevocationNotProven"),
            "GAP 113-1: unproven static revocation must record NotEvaluated (RevocationUnproven / RevocationNotProven)");
    }

    // =========================================================================
    // MSEC302 Nits: Prefer Real Matched Graph Route Over /404 & Deduplicate by Route Template
    // =========================================================================

    [Fact]
    public async Task Msec302_PrefersMatchedGraphRouteOverFallback404_AndDeduplicatesAffectedEndpointsByRouteTemplate()
    {
        ThreadSafeSandboxList<MiddlewareLifecycleObservation> observations = new();
        const string swallowSite = "Oqtane.Server.Infrastructure.ExceptionMiddleware#9";
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);

        // Synthetic /404 fallback observed FIRST (would previously win representative selection!)
        observations.Add(new MiddlewareLifecycleObservation(
            Method: "GET",
            Path: "/404",
            StatusCode: 200,
            DownstreamExceptionType: "System.InvalidOperationException",
            DownstreamExceptionMessage: "Route failed",
            ExceptionEscaped: false,
            ExceptionSwallowedToOk: true,
            ResponseHeaders: headers,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            ResponseBodySnippet: "<!doctype html><html><body>Error</body></html>",
            SwallowSite: swallowSite));

        // Multiple concrete IDs hitting the SAME route template GET /api/HtmlText/{id}
        observations.Add(new MiddlewareLifecycleObservation(
            Method: "GET",
            Path: "/api/HtmlText/-1",
            StatusCode: 200,
            DownstreamExceptionType: "System.InvalidOperationException",
            DownstreamExceptionMessage: "Missing entity",
            ExceptionEscaped: false,
            ExceptionSwallowedToOk: true,
            ResponseHeaders: headers,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            ResponseBodySnippet: "<!doctype html><html><body>Error</body></html>",
            SwallowSite: swallowSite));

        observations.Add(new MiddlewareLifecycleObservation(
            Method: "GET",
            Path: "/api/HtmlText/0",
            StatusCode: 200,
            DownstreamExceptionType: "System.InvalidOperationException",
            DownstreamExceptionMessage: "Missing entity",
            ExceptionEscaped: false,
            ExceptionSwallowedToOk: true,
            ResponseHeaders: headers,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            ResponseBodySnippet: "<!doctype html><html><body>Error</body></html>",
            SwallowSite: swallowSite));

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Msec302NitApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/HtmlText/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/HtmlText/{id}",
                        ControllerTypeName = "HtmlTextController",
                        ActionMethodName = "Get"
                    }
                }
            ]
        };

        StubHostContext host = new();
        host.Properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] = observations;

        using HttpClient client = new(new StaticOkHandler()) { BaseAddress = new Uri("http://localhost") };
        MiddlewareLifecycleProbe probe = new();

        SecurityDeepSimulationModuleResult result = await probe.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = host,
            Graph = graph,
            Client = client,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        MSecurityFinding finding = result.Findings.Should()
            .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC302)
            .Subject;

        finding.EndpointId.Should().Be("GET /api/HtmlText/{id}",
            "MSEC302 representative endpoint must prefer a real matched graph API route over synthetic /404");
        finding.Evidence.Should().Contain("AffectedEndpointsCount=2",
            "concrete URLs /api/HtmlText/-1 and /api/HtmlText/0 must deduplicate into one route template GET /api/HtmlText/{id} (plus /404 = 2 distinct templates, not 3)");
        finding.Evidence.Should().Contain("GET /api/HtmlText/{id}");
    }

    // =========================================================================
    // Workstream A: Creation Resource ID Header Harvesting (Umb-Generated-Resource, X-Resource-Id)
    // =========================================================================

    [Theory]
    [InlineData("Umb-Generated-Resource", "11111111-2222-3333-4444-555555555555")]
    [InlineData("X-Resource-Id", "42")]
    [InlineData("X-Entity-Id", "99")]
    public void WorkstreamA_TryHarvestEntityId_ExtractsCreationResourceIdHeadersWhenBodyAndLocationAreAbsent(
        string headerName,
        string expectedId)
    {
        using HttpResponseMessage response = new(HttpStatusCode.Created)
        {
            Content = new StringContent(string.Empty, Encoding.UTF8, "application/json")
        };
        response.Headers.TryAddWithoutValidation(headerName, expectedId);

        string? harvested = ResponseEnvelopeInspector.TryHarvestEntityId(response, string.Empty);
        harvested.Should().Be(expectedId);
    }

    // =========================================================================
    // Test App & Helpers
    // =========================================================================

    private static MuonroiSecurityWebAppFactory<TwoFamilyStartup> CreateTwoFamilyFactory()
    {
        return new MuonroiSecurityWebAppFactory<TwoFamilyStartup>(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["TwoFamily:DbName"] = $"wave31b_twofam_{Guid.NewGuid():N}"
                }
            });
    }

    private sealed class TicketEntity
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OwnerUserId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class OpportunityEntity
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OwnerUserId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class TwoFamilyDbContext(DbContextOptions<TwoFamilyDbContext> options) : DbContext(options)
    {
        public DbSet<TicketEntity> Tickets => Set<TicketEntity>();
        public DbSet<OpportunityEntity> Opportunities => Set<OpportunityEntity>();
    }

    private sealed class TwoFamilyAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-User-Id", out Microsoft.Extensions.Primitives.StringValues userVals)
                || string.IsNullOrWhiteSpace(userVals.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string userId = userVals.ToString().Trim();
            string tenantId = Request.Headers.TryGetValue("X-Tenant-Id", out Microsoft.Extensions.Primitives.StringValues tVals)
                ? tVals.ToString().Trim()
                : "tenant-a";
            string role = Request.Headers.TryGetValue("X-Role", out Microsoft.Extensions.Primitives.StringValues rVals)
                ? rVals.ToString().Trim()
                : "Member";

            Claim[] claims =
            [
                new(ClaimTypes.NameIdentifier, userId),
                new("tenant_id", tenantId),
                new(ClaimTypes.Role, role)
            ];
            ClaimsPrincipal principal = new(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class TwoFamilyStartup(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        public void ConfigureServices(IServiceCollection services)
        {
            string dbName = configuration["TwoFamily:DbName"] ?? $"wave31b_twofam_{Guid.NewGuid():N}";
            SqliteConnection keepAlive = new($"Data Source={dbName};Mode=Memory;Cache=Shared");
            keepAlive.Open();
            services.AddSingleton(keepAlive);
            services.AddDbContext<TwoFamilyDbContext>(o => o.UseSqlite(keepAlive));

            services.AddAuthentication("TestHeader")
                .AddScheme<AuthenticationSchemeOptions, TwoFamilyAuthHandler>("TestHeader", _ => { });
            services.AddAuthorizationBuilder()
                .AddPolicy("OpportunitiesAccess", p => p.RequireRole("OwnerAdmin"));
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                TwoFamilyDbContext db = scope.ServiceProvider.GetRequiredService<TwoFamilyDbContext>();
                db.Database.EnsureCreated();
                if (!db.Tickets.Any())
                {
                    db.Tickets.Add(new TicketEntity
                    {
                        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                        TenantId = "tenant-a",
                        OwnerUserId = "owner-a",
                        Title = "Seeded Ticket"
                    });
                    db.Opportunities.Add(new OpportunityEntity
                    {
                        Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                        TenantId = "tenant-a",
                        OwnerUserId = "owner-a",
                        Name = "Seeded Opportunity"
                    });
                    db.SaveChanges();
                }
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/tickets", async (HttpContext ctx, TwoFamilyDbContext db, TicketCreateDto dto) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    TicketEntity entity = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        OwnerUserId = userId,
                        Title = string.IsNullOrWhiteSpace(dto.Title) ? "Ticket" : dto.Title
                    };
                    db.Tickets.Add(entity);
                    await db.SaveChangesAsync();
                    return Results.Created($"/api/v1/tickets/{entity.Id}", entity);
                }).RequireAuthorization();

                endpoints.MapGet("/api/v1/tickets", async (HttpContext ctx, TwoFamilyDbContext db) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    List<TicketEntity> rows = await db.Tickets
                        .Where(t => t.TenantId == tenantId)
                        .ToListAsync();
                    return Results.Ok(rows);
                }).RequireAuthorization();

                endpoints.MapGet("/api/v1/tickets/{id:guid}", async (Guid id, HttpContext ctx, TwoFamilyDbContext db) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    TicketEntity? row = await db.Tickets
                        .FirstOrDefaultAsync(t => t.Id == id && t.TenantId == tenantId && t.OwnerUserId == userId);
                    return row is null ? Results.NotFound() : Results.Ok(row);
                }).RequireAuthorization();

                endpoints.MapPut("/api/v1/tickets/{id:guid}", async (Guid id, HttpContext ctx, TwoFamilyDbContext db, TicketCreateDto dto) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    TicketEntity? row = await db.Tickets
                        .FirstOrDefaultAsync(t => t.Id == id && t.TenantId == tenantId && t.OwnerUserId == userId);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    row.Title = string.IsNullOrWhiteSpace(dto.Title) ? row.Title : dto.Title;
                    await db.SaveChangesAsync();
                    return Results.Ok(row);
                }).RequireAuthorization();

                endpoints.MapPost("/api/v1/opportunities", async (HttpContext ctx, TwoFamilyDbContext db, OpportunityCreateDto dto) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    OpportunityEntity entity = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        OwnerUserId = userId,
                        Name = string.IsNullOrWhiteSpace(dto.Name) ? "Opp" : dto.Name
                    };
                    db.Opportunities.Add(entity);
                    await db.SaveChangesAsync();
                    return Results.Created($"/api/v1/opportunities/{entity.Id}", entity);
                }).RequireAuthorization("OpportunitiesAccess");

                endpoints.MapGet("/api/v1/opportunities", async (HttpContext ctx, TwoFamilyDbContext db) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    List<OpportunityEntity> rows = await db.Opportunities
                        .Where(o => o.TenantId == tenantId)
                        .ToListAsync();
                    return Results.Ok(rows);
                }).RequireAuthorization("OpportunitiesAccess");

                endpoints.MapGet("/api/v1/opportunities/{id:guid}", async (Guid id, HttpContext ctx, TwoFamilyDbContext db) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    OpportunityEntity? row = await db.Opportunities
                        .FirstOrDefaultAsync(o => o.Id == id && o.TenantId == tenantId && o.OwnerUserId == userId);
                    return row is null ? Results.NotFound() : Results.Ok(row);
                }).RequireAuthorization("OpportunitiesAccess");

                endpoints.MapPut("/api/v1/opportunities/{id:guid}", async (Guid id, HttpContext ctx, TwoFamilyDbContext db, OpportunityCreateDto dto) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    OpportunityEntity? row = await db.Opportunities
                        .FirstOrDefaultAsync(o => o.Id == id && o.TenantId == tenantId && o.OwnerUserId == userId);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    row.Name = string.IsNullOrWhiteSpace(dto.Name) ? row.Name : dto.Name;
                    await db.SaveChangesAsync();
                    return Results.Ok(row);
                }).RequireAuthorization("OpportunitiesAccess");
            });
        }
    }

    private sealed record TicketCreateDto(string Title);
    private sealed record OpportunityCreateDto(string Name);

    private sealed class TwoFamilyAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestHeader";
        public string TenantHeaderName => "X-Tenant-Id";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    SubjectUserId = "owner-a",
                    ClaimTenantId = "tenant-a",
                    TenantHeaderName = "X-Tenant-Id",
                    TenantHeaderValue = "tenant-a",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-User-Id"] = "owner-a",
                        ["X-Role"] = "OwnerAdmin"
                    },
                    GrantedRoles = ["OwnerAdmin"]
                }),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    SubjectUserId = "lowpriv-c",
                    ClaimTenantId = "tenant-a",
                    TenantHeaderName = "X-Tenant-Id",
                    TenantHeaderValue = "tenant-a",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-User-Id"] = "lowpriv-c",
                        ["X-Role"] = "TicketOnlyUser"
                    },
                    GrantedRoles = ["TicketOnlyUser"]
                }),
                SecurityPersonaDescriptor.IntraTenantNonOwner => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    SubjectUserId = "peer-b",
                    ClaimTenantId = "tenant-a",
                    TenantHeaderName = "X-Tenant-Id",
                    TenantHeaderValue = "tenant-a",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-User-Id"] = "peer-b",
                        ["X-Role"] = "TicketOnlyUser"
                    },
                    GrantedRoles = ["TicketOnlyUser"]
                }),
                SecurityPersonaDescriptor.CrossTenantAttacker => Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    SubjectUserId = "attacker-b",
                    ClaimTenantId = "tenant-b",
                    TenantHeaderName = "X-Tenant-Id",
                    TenantHeaderValue = "tenant-b",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-User-Id"] = "attacker-b",
                        ["X-Role"] = "OwnerAdmin"
                    },
                    GrantedRoles = ["OwnerAdmin"]
                }),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "NotUsedInTest"))
            };
        }
    }

    private sealed class BareFlagRevokedAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestHeader";
        public string TenantHeaderName => "X-Tenant-Id";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.RevokedToken;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            if (request.Persona is SecurityPersonaDescriptor.AuthorizedOwner or SecurityPersonaDescriptor.RevokedToken)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    SubjectUserId = "owner-a",
                    ClaimTenantId = "tenant-a",
                    TokenIdentifier = "tok-bare-flag-1",
                    BearerToken = "fake-bearer-tok-1",
                    TenantHeaderName = "X-Tenant-Id",
                    TenantHeaderValue = "tenant-a",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-User-Id"] = "owner-a",
                        ["X-Role"] = "OwnerAdmin"
                    },
                    // Bare flag WITHOUT RevocationProof!
                    RevocationRegisteredInStore = request.Persona == SecurityPersonaDescriptor.RevokedToken,
                    RevocationProof = null
                });
            }

            return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "NotUsedInTest"));
        }
    }

    private sealed class StubHostContext : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => new(new StaticOkHandler()) { BaseAddress = new Uri("http://localhost") };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StaticOkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
