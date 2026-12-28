using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 3 Wave 3.2 OSS regression tests covering:
/// 1. GAP 112-2: Deriving a distinct same-tenant peer user holding the owner's / endpoint's function right
///    from the EF Core role catalog when default <c>IntraTenantNonOwner</c> receives HTTP 403.
/// 2. Workstream B: Extracting <see cref="MFieldConstraintDescriptor.AllowedValues"/> from CLR enums and
///    <c>[EnumDataType]</c> attributes during <see cref="ApiAnatomyScanner"/> discovery.
/// </summary>
[Collection("SqlDiagnosticListenerSequential")]
public sealed class Aspect3Wave32ReachAndProofTests
{
    [Fact]
    public async Task Gap112_2_DerivesSameTenantPeerWithFunctionRightFromDbCatalog_WhenDefaultPeerGets403()
    {
        PeerCatalogAuthAdapter authAdapter = new();
        await using MuonroiSecurityWebAppFactory<PeerCatalogStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                HostConfigurationOverrides =
                {
                    ["PeerCatalog:DbName"] = $"wave32_peercat_{Guid.NewGuid():N}"
                }
            });

        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        MuonroiSecurityTestOptions opts = new()
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x32B0_1122_0000_0001UL,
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
            Profile = SecurityAuditProfile.StandardAspNetCore,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "owner-a",
            UserBId = "peer-no-crm"
        });

        List<SecurityPersonaResourceCapabilityRecord> capabilities =
        [
            .. result.PersonaResourceCapabilities ?? [],
            .. result.PersonaEndpointCapabilities ?? []
        ];

        capabilities.Should().Contain(
            static c => string.Equals(c.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.Ordinal)
                && c.ResourceFamily.Contains("opportunit", StringComparison.OrdinalIgnoreCase)
                && c.IsCapable
                && (c.Reason ?? string.Empty).Contains("DerivedSameTenantPeerWithFunctionRight:peer-crm-holder", StringComparison.Ordinal),
            "GAP 112-2: when default IntraTenantNonOwner gets 403 on opportunities, runner must derive distinct same-tenant peer 'peer-crm-holder' from UserRoles and prove capability");

        result.OracleVerifications.Should().Contain(
            static v => string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.IntraTenantNonOwner), StringComparison.Ordinal)
                && v.EndpointId.Contains("opportunit", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "GAP 112-2: once a peer with the function right is derived from the catalog, the hardened same-tenant non-owner IDOR check must execute and Pass");
    }

    [Fact]
    public async Task WorkstreamB_ApiAnatomyScanner_ExtractsAllowedValuesFromClrEnumAndEnumDataTypeAttribute()
    {
        await using MuonroiSecurityWebAppFactory<EnumScanStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault
            });

        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
        MApiSecurityEndpointNode endpoint = graph.Endpoints.Should()
            .ContainSingle(static e => e.Transport.RouteTemplate.Contains("workstream-b-enum", StringComparison.OrdinalIgnoreCase))
            .Subject;

        MFieldConstraintDescriptor? historyConstraint = endpoint.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(static c => string.Equals(c.FieldPath, nameof(EnumScanDto.HistoryType), StringComparison.OrdinalIgnoreCase));
        historyConstraint.Should().NotBeNull();
        historyConstraint!.AllowedValues.Should().Contain(["Created", "Updated", "Archived"]);

        MFieldConstraintDescriptor? roleConstraint = endpoint.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(static c => string.Equals(c.FieldPath, nameof(EnumScanDto.Role), StringComparison.OrdinalIgnoreCase));
        roleConstraint.Should().NotBeNull();
        roleConstraint!.AllowedValues.Should().Contain(["Driver", "Dispatcher", "Admin"]);
    }

    // =========================================================================
    // Test Apps & Helpers
    // =========================================================================

    private enum SampleHistoryType
    {
        Created = 1,
        Updated = 2,
        Archived = 3
    }

    private enum SampleGateRole
    {
        Driver = 1,
        Dispatcher = 2,
        Admin = 3
    }

    private sealed class EnumScanDto
    {
        public SampleHistoryType HistoryType { get; set; }

        [EnumDataType(typeof(SampleGateRole))]
        public string Role { get; set; } = string.Empty;
    }

    private sealed class EnumScanStartup
    {
        public void ConfigureServices(IServiceCollection services) => services.AddRouting();

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/workstream-b-enum", (EnumScanDto dto) => Results.Ok(dto));
            });
        }
    }

    private sealed class CatalogUserRole
    {
        public int Id { get; set; }
        public string UserId { get; set; } = string.Empty;
        public string RoleId { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
    }

    private sealed class CatalogRole
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class CatalogOpportunity
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OwnerUserId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class PeerCatalogDbContext(DbContextOptions<PeerCatalogDbContext> options) : DbContext(options)
    {
        public DbSet<CatalogRole> Roles => Set<CatalogRole>();
        public DbSet<CatalogUserRole> UserRoles => Set<CatalogUserRole>();
        public DbSet<CatalogOpportunity> Opportunities => Set<CatalogOpportunity>();
    }

    private sealed class PeerCatalogAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-User-Id", out Microsoft.Extensions.Primitives.StringValues uVals)
                || string.IsNullOrWhiteSpace(uVals.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string userId = uVals.ToString().Trim();
            string tenantId = Request.Headers.TryGetValue("X-Tenant-Id", out Microsoft.Extensions.Primitives.StringValues tVals)
                ? tVals.ToString().Trim()
                : "tenant-a";
            string role = Request.Headers.TryGetValue("X-Role", out Microsoft.Extensions.Primitives.StringValues rVals)
                ? rVals.ToString().Trim()
                : "Basic";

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

    private sealed class PeerCatalogStartup(IConfiguration configuration)
    {
        public void ConfigureServices(IServiceCollection services)
        {
            string dbName = configuration["PeerCatalog:DbName"] ?? $"wave32_peercat_{Guid.NewGuid():N}";
            SqliteConnection keepAlive = new($"Data Source={dbName};Mode=Memory;Cache=Shared");
            keepAlive.Open();
            services.AddSingleton(keepAlive);
            services.AddDbContext<PeerCatalogDbContext>(o => o.UseSqlite(keepAlive));

            services.AddAuthentication("PeerHeader")
                .AddScheme<AuthenticationSchemeOptions, PeerCatalogAuthHandler>("PeerHeader", _ => { });
            services.AddAuthorizationBuilder()
                .AddPolicy("CrmAccess", p => p.RequireRole("CrmAgent"));
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            using (IServiceScope scope = app.ApplicationServices.CreateScope())
            {
                PeerCatalogDbContext db = scope.ServiceProvider.GetRequiredService<PeerCatalogDbContext>();
                db.Database.EnsureCreated();
                if (!db.Roles.Any())
                {
                    db.Roles.AddRange(
                        new CatalogRole { Id = "role-crm", Name = "CrmAgent" },
                        new CatalogRole { Id = "role-basic", Name = "Basic" });
                    db.UserRoles.AddRange(
                        new CatalogUserRole { UserId = "owner-a", RoleId = "role-crm", TenantId = "tenant-a" },
                        new CatalogUserRole { UserId = "peer-no-crm", RoleId = "role-basic", TenantId = "tenant-a" },
                        new CatalogUserRole { UserId = "peer-crm-holder", RoleId = "role-crm", TenantId = "tenant-a" });
                    db.Opportunities.Add(new CatalogOpportunity
                    {
                        Id = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444"),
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
                endpoints.MapGet("/api/v1/health-me", (HttpContext ctx) =>
                    Results.Ok(new { user = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) }))
                    .RequireAuthorization();

                endpoints.MapPost("/api/v1/opportunities", async (HttpContext ctx, PeerCatalogDbContext db, OppDto dto) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    CatalogOpportunity entity = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        OwnerUserId = userId,
                        Name = string.IsNullOrWhiteSpace(dto.Name) ? "Opp" : dto.Name
                    };
                    db.Opportunities.Add(entity);
                    await db.SaveChangesAsync();
                    return Results.Created($"/api/v1/opportunities/{entity.Id}", entity);
                }).RequireAuthorization("CrmAccess");

                endpoints.MapGet("/api/v1/opportunities", async (HttpContext ctx, PeerCatalogDbContext db) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    List<CatalogOpportunity> rows = await db.Opportunities
                        .Where(o => o.TenantId == tenantId)
                        .ToListAsync();
                    return Results.Ok(rows);
                }).RequireAuthorization("CrmAccess");

                endpoints.MapPut("/api/v1/opportunities/{id:guid}", async (Guid id, HttpContext ctx, PeerCatalogDbContext db, OppDto dto) =>
                {
                    string tenantId = ctx.User.FindFirstValue("tenant_id") ?? string.Empty;
                    string userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
                    CatalogOpportunity? row = await db.Opportunities
                        .FirstOrDefaultAsync(o => o.Id == id && o.TenantId == tenantId && o.OwnerUserId == userId);
                    if (row is null)
                    {
                        return Results.NotFound();
                    }

                    row.Name = string.IsNullOrWhiteSpace(dto.Name) ? row.Name : dto.Name;
                    await db.SaveChangesAsync();
                    return Results.Ok(row);
                }).RequireAuthorization("CrmAccess");
            });
        }
    }

    private sealed record OppDto(string Name);

    private sealed class PeerCatalogAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "PeerHeader";
        public string TenantHeaderName => "X-Tenant-Id";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.IntraTenantNonOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string userId = request.UserId;
            string role = string.Equals(userId, "owner-a", StringComparison.OrdinalIgnoreCase)
                || string.Equals(userId, "peer-crm-holder", StringComparison.OrdinalIgnoreCase)
                    ? "CrmAgent"
                    : "Basic";

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                SubjectUserId = userId,
                ClaimTenantId = request.TenantId,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = request.TenantId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-User-Id"] = userId,
                    ["X-Role"] = role
                },
                GrantedRoles = [role]
            });
        }
    }
}
