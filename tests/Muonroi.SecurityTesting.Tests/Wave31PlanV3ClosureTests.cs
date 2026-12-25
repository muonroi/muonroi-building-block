using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Probes;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;
using System.Text.Encodings.Web;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 31 (Plan v3 Closure — 1.0.0-alpha.34) end-to-end verification tests covering:
/// U1 (claim-agnostic DB-backed caller role resolution with random renamed JWT claim),
/// U2 (per-persona entity isolation, opaque create response DB PK harvesting, upsert ID injection, self-control Pass),
/// U3 (two-service mesh where SQL edge is discoverable ONLY via peer SQL tables),
/// U4 (C1/C4 CreateSetupFailed RejectionReason recording), and
/// T4 (SignalR probe without domain-specific maritime keywords).
/// </summary>
public sealed class Wave31PlanV3ClosureTests
{
    private const string TenantA = "11111111-1111-4111-8111-111111111111";
    private const string TenantB = "22222222-2222-4222-8222-222222222222";
    private const string CustomClaimName = "x_actor_9f2a";
    private static readonly Guid OwnerUserId = Guid.Parse("aaaaaaaa-1111-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid LowPrivUserId = Guid.Parse("cccccccc-1111-4ccc-8ccc-cccccccccccc");
    private static readonly Guid AttackerUserId = Guid.Parse("bbbbbbbb-2222-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid AdminRoleId = Guid.Parse("77777777-1111-4111-8111-111111111101");
    private static readonly Guid LimitedRoleId = Guid.Parse("77777777-1111-4111-8111-111111111103");
    private static readonly Guid SecretFeatureId = Guid.Parse("55555555-1111-4111-8111-111111111101");
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("wave31-test-signing-key-at-least-32-bytes-long!!"));

    private static string MintJwt(string claimName, string claimValue, string tenantId)
    {
        JwtSecurityTokenHandler handler = new();
        SecurityTokenDescriptor descriptor = new()
        {
            Subject = new ClaimsIdentity(
            [
                new Claim(claimName, claimValue),
                new Claim("org_scope_k7", tenantId)
            ]),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)
        };
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    // =========================================================================
    // U1: Random renamed JWT claim -> DB-matched caller role -> C7 catches CWE-269
    // =========================================================================

    [Fact]
    public async Task U1_RandomRenamedJwtClaim_ResolvesCallerRoleFromDb_AndCatchesSelfPrivilegeEscalation()
    {
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        await using MuonroiSecurityWebAppFactory<U1RenamedClaimStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
                AutoVirtualizeExternalDependencies = false,
                RequireRealDatabaseContainer = false
            },
            services =>
            {
                services.AddSingleton(conn);
                services.AddDbContext<U1DbContext>(opt => opt.UseSqlite(conn));
            });

        using (IServiceScope seedScope = factory.Services.CreateScope())
        {
            U1DbContext db = seedScope.ServiceProvider.GetRequiredService<U1DbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new U1User { Id = OwnerUserId, LoginHandle = "owner-handle", TenantId = TenantA },
                new U1User { Id = LowPrivUserId, LoginHandle = "lowpriv-handle", TenantId = TenantA },
                new U1User { Id = AttackerUserId, LoginHandle = "attacker-handle", TenantId = TenantB });
            db.Roles.AddRange(
                new U1Role { Id = AdminRoleId, Name = "Admin", TenantId = TenantA },
                new U1Role { Id = LimitedRoleId, Name = "Limited", TenantId = TenantA });
            db.UserRoles.AddRange(
                new U1UserRole { Id = Guid.NewGuid(), UserId = OwnerUserId, RoleId = AdminRoleId },
                new U1UserRole { Id = Guid.NewGuid(), UserId = LowPrivUserId, RoleId = LimitedRoleId });
            db.Features.Add(new U1Feature { Id = SecretFeatureId, Code = "VAULT_EXPORT" });
            db.RoleFeatures.Add(new U1RoleFeature { Id = Guid.NewGuid(), RoleId = AdminRoleId, FeatureId = SecretFeatureId });
            await db.SaveChangesAsync();
        }

        // JWT puts ONLY username under a completely arbitrary random claim name "x_actor_9f2a".
        // PersonaRoleIds is NOT set -> engine MUST resolve LimitedRoleId via 2-hop Users -> UserRoles DB match.
        DelegateAuthAdapter authAdapter = new("Wave31CustomJwt", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string handle, string tenantId) = req.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => ("owner-handle", TenantA),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => ("lowpriv-handle", TenantA),
                SecurityPersonaDescriptor.CrossTenantAttacker => ("attacker-handle", TenantB),
                SecurityPersonaDescriptor.IntraTenantNonOwner => ("lowpriv-handle", TenantA),
                _ => ("owner-handle", TenantA)
            };

            string jwt = MintJwt(CustomClaimName, handle, tenantId);
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                BearerToken = jwt,
                ClaimTenantId = tenantId,
                SubjectUserId = handle
            });
        });

        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        CombinatorialFlowMatrixRunner runner = new(new MuonroiSecurityTestOptions
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x31A1000000000001UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 180
        });

        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        result.OracleVerifications
            .Where(static v => (v.Details ?? string.Empty).Contains("ChainType=C7", StringComparison.Ordinal)
                && string.Equals(v.Reason, "CallerRoleUnresolved", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("U1: DB-backed claim matching must resolve LimitedRoleId even with random renamed claim '{0}'", CustomClaimName);

        result.Findings.Should().Contain(
            static f => f.Severity == MSecuritySeverity.Critical
                && string.Equals(f.CweId, "CWE-269", StringComparison.OrdinalIgnoreCase)
                && f.EndpointId.Contains("/roles/{roleId}/features", StringComparison.OrdinalIgnoreCase),
            "U1: C7 must resolve the caller's role from DB via random claim name and catch real self-privilege escalation");
    }

    // =========================================================================
    // U2: Per-persona entity isolation + opaque create response + upsert ID injection + self-control Pass
    // =========================================================================

    [Fact]
    public async Task U2_OpaqueCreateResponse_UpsertIdInjection_AndSelfControlPass_ZeroGroupAB()
    {
        using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        Guid attackerOwnItemId = Guid.Parse("99999999-2222-4999-8999-999999999901");

        await using MuonroiSecurityWebAppFactory<U2UpsertIsolationStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
                AutoVirtualizeExternalDependencies = false,
                RequireRealDatabaseContainer = false
            },
            services =>
            {
                services.AddSingleton(conn);
                services.AddDbContext<U2DbContext>(opt => opt.UseSqlite(conn));
            });

        using (IServiceScope seedScope = factory.Services.CreateScope())
        {
            U2DbContext db = seedScope.ServiceProvider.GetRequiredService<U2DbContext>();
            await db.Database.EnsureCreatedAsync();
            // Seed attacker's own record so self-control can prove CrossTenantAttacker CAN update its own item.
            db.Items.Add(new U2TenantItem
            {
                Id = attackerOwnItemId,
                TenantId = TenantB,
                OwnerUserId = AttackerUserId.ToString("D"),
                Code = "ATTACKER-SEED-01",
                Title = "Attacker Own Item"
            });
            await db.SaveChangesAsync();
        }

        DelegateAuthAdapter authAdapter = new("Wave31U2Header", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string tenantId, string userId) = req.Persona switch
            {
                SecurityPersonaDescriptor.AuthorizedOwner => (TenantA, OwnerUserId.ToString("D")),
                SecurityPersonaDescriptor.CrossTenantAttacker => (TenantB, AttackerUserId.ToString("D")),
                SecurityPersonaDescriptor.IntraTenantNonOwner => (TenantA, LowPrivUserId.ToString("D")),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => (TenantA, LowPrivUserId.ToString("D")),
                _ => (TenantA, OwnerUserId.ToString("D"))
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                ClaimTenantId = tenantId,
                SubjectUserId = userId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-Tenant"] = tenantId,
                    ["X-Test-User"] = userId
                }
            });
        });

        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        CombinatorialFlowMatrixRunner runner = new(new MuonroiSecurityTestOptions
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise,
            SimulationSeed = 0x31A2000000000002UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 220
        });

        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.MuonroiEnterprise
        });

        List<SecurityOracleVerificationRecord> c8Rows = result.OracleVerifications
            .Where(static v => (v.Details ?? string.Empty).Contains("ChainType=C8", StringComparison.Ordinal))
            .ToList();

        // Zero Group b accidental second-inserts
        c8Rows.Where(static v => string.Equals(v.Reason, "UpsertCreatedNewRowNotUpdate", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("U2: upsert update must inject harvested itemId instead of inserting a second row");

        // Zero Group a prior-persona-deleted OwnerControlFailed rows
        c8Rows.Where(static v => string.Equals(v.Reason, "OwnerControlFailed", StringComparison.OrdinalIgnoreCase)
                && (v.Details ?? string.Empty).Contains("not found", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("U2: each persona must receive a fresh non-deleted entity");

        // Group d: CrossTenantAttacker rejected on victim item + self-control verified on attackerOwnItemId -> Pass!
        c8Rows.Should().Contain(
            static v => v.EndpointId.Contains("/items/create-or-update", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Persona, nameof(SecurityPersonaDescriptor.CrossTenantAttacker), StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "U2: opaque-response upsert must harvest created ID from DB PK diff, inject itemId on update, verify attacker self-control, and emit Pass");
    }

    // =========================================================================
    // U3: 2-Service Mesh — SQL edge discoverable ONLY via peer SQL tables
    // =========================================================================

    [Fact]
    public async Task U3_TwoServiceMesh_DiscoversSqlEdgeStrictlyFromPeerSqlTables()
    {
        using SqliteConnection peerConn = new("DataSource=:memory:");
        await peerConn.OpenAsync();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<U3PeerBackendStartup>(
                "ledger-peer",
                configureOptions: static opts =>
                {
                    opts.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
                    opts.AutoVirtualizeExternalDependencies = false;
                    opts.RequireRealDatabaseContainer = false;
                },
                configureServices: services =>
                {
                    services.AddSingleton(peerConn);
                    services.AddDbContext<U3PeerDbContext>(opt => opt.UseSqlite(peerConn));
                })
            .AddService<U3GatewayFrontendStartup>(
                "edge-gateway",
                configureOptions: static opts =>
                {
                    opts.DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory;
                    opts.AutoVirtualizeExternalDependencies = false;
                    opts.RequireRealDatabaseContainer = false;
                })
            .RouteHttp("edge-gateway", "http://ledger-peer.internal", "ledger-peer");

        using (IServiceScope seedScope = mesh.GetServiceProvider("ledger-peer").CreateScope())
        {
            U3PeerDbContext peerDb = seedScope.ServiceProvider.GetRequiredService<U3PeerDbContext>();
            await peerDb.Database.EnsureCreatedAsync();
            peerDb.LedgerEntries.Add(new U3LedgerEntry { Id = Guid.NewGuid(), RefCode = "SEED-01" });
            await peerDb.SaveChangesAsync();
        }

        DelegateAuthAdapter authAdapter = new("Wave31U3Header", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string tenantId = req.Persona == SecurityPersonaDescriptor.CrossTenantAttacker ? TenantB : TenantA;
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                ClaimTenantId = tenantId,
                SubjectUserId = OwnerUserId.ToString("D"),
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-Tenant"] = tenantId
                }
            });
        });

        IServiceProvider gatewayServices = mesh.GetServiceProvider("edge-gateway");
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(gatewayServices);

        // Baseline check: before runtime peer SQL observation, unrelated routes /alpha-submit and /omega-view have 0 Sql edges!
        ResourceFlowGraph staticGraph = new ResourceFlowGraphBuilder().Build(graph);
        staticGraph.EdgesBySource["Sql"].Should().Be(0, "gateway has no local DbContext so static metadata cannot know peer SQL tables");

        // Run CombinatorialFlowMatrixRunner on gateway — peer SQL writes/reads flow back via MeshHttpCallRecord!
        ISecurityTestHostContext gatewayHostContext = new MeshGatewayHostContext(mesh, "edge-gateway");
        using HttpClient gatewayClient = gatewayHostContext.CreateClient();
        CombinatorialFlowMatrixRunner runner = new(new MuonroiSecurityTestOptions
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x31A3000000000003UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 120
        });

        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = gatewayHostContext,
            Graph = graph,
            Client = gatewayClient,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        result.FlowGraphEdgesBySource.Should().ContainKey("Sql");
        result.FlowGraphEdgesBySource["Sql"].Should().BeGreaterThan(
            0,
            "U3: live peer SQL tables observed through SecurityMeshHost must produce Sql edges in FlowGraphEdgesBySource");

        // Also verify ResourceFlowGraphBuilder records exact table name sql:SharedLedgerEntries on every Sql edge.
        List<MeshHttpCallRecord> peerCalls = mesh.RecordedCrossServiceCalls.ToList();
        peerCalls.Should().Contain(static c => c.PeerSqlWriteTables != null
            && c.PeerSqlWriteTables.Contains("SharedLedgerEntries", StringComparer.OrdinalIgnoreCase));
        peerCalls.Should().Contain(static c => c.PeerSqlReadTables != null
            && c.PeerSqlReadTables.Contains("SharedLedgerEntries", StringComparer.OrdinalIgnoreCase));

        Dictionary<string, IReadOnlyCollection<string>> observedByEndpoint = new(StringComparer.OrdinalIgnoreCase)
        {
            ["POST /api/v1/alpha-submit"] = ["SharedLedgerEntries"],
            ["GET /api/v1/omega-view"] = ["SharedLedgerEntries"]
        };
        ResourceFlowGraph rebuilt = new ResourceFlowGraphBuilder().Build(graph, observedSqlTablesByEndpoint: observedByEndpoint);
        rebuilt.CrossResourceLinks.Should().Contain(
            static l => string.Equals(l.EdgeSource, "Sql", StringComparison.Ordinal)
                && string.Equals(l.ConsumerParameterOrProperty, "sql:SharedLedgerEntries", StringComparison.OrdinalIgnoreCase)
                && l.Producer.Endpoint.EndpointId.Contains("/alpha-submit", StringComparison.OrdinalIgnoreCase)
                && l.Consumer.Endpoint.EndpointId.Contains("/omega-view", StringComparison.OrdinalIgnoreCase),
            "U3: every Sql edge must record the exact observed peer table name");
    }

    // =========================================================================
    // U4: C1 / C4 CreateSetupFailed records RejectionReason in ledger Details
    // =========================================================================

    [Fact]
    public async Task U4_C1AndC4CreateFailure_RecordsRejectionReasonInLedger()
    {
        await using MuonroiSecurityWebAppFactory<U4CreateFailureStartup> factory = new(
            new MuonroiSecurityTestOptions
            {
                DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
                AutoVirtualizeExternalDependencies = false,
                RequireRealDatabaseContainer = false
            });

        DelegateAuthAdapter authAdapter = new("Wave31U4Header", (req, _) =>
        {
            if (req.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                ClaimTenantId = TenantA,
                SubjectUserId = OwnerUserId.ToString("D"),
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-Tenant"] = TenantA
                }
            });
        });

        using HttpClient client = factory.CreateClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);

        CombinatorialFlowMatrixRunner runner = new(new MuonroiSecurityTestOptions
        {
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore,
            SimulationSeed = 0x31A4000000000004UL,
            EnableAdaptiveRandomWalk = false,
            MaxSimulationRequests = 80
        });

        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        });

        List<SecurityOracleVerificationRecord> createFailures = result.OracleVerifications
            .Where(static v => string.Equals(v.Reason, "CreateSetupFailed", StringComparison.OrdinalIgnoreCase))
            .ToList();

        createFailures.Should().NotBeEmpty("U4: failing POST /api/v1/orders create setup must emit CreateSetupFailed for C1/C4");
        createFailures.Should().OnlyContain(
            static v => (v.Details ?? string.Empty).Contains("RejectionReason=ORDER_INVALID: Missing mandatory order header.", StringComparison.Ordinal),
            "U4: every C1/C4/C6 CreateSetupFailed ledger row must record the exact RejectionReason returned by the app");
    }

    // =========================================================================
    // T4: SignalRHubAuthorizationProbe has zero maritime heuristics
    // =========================================================================

    [Fact]
    public void T4_SignalRHubProbe_HasZeroDomainMaritimeKeywords()
    {
        System.Reflection.FieldInfo? tokensField = typeof(SignalRHubAuthorizationProbe).GetField(
            "SubscriptionParameterTokens",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        tokensField.Should().NotBeNull();

        string[] tokens = tokensField!.GetValue(null).Should().BeOfType<string[]>().Subject;
        tokens.Should().NotContain(
            static t => string.Equals(t, "port", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "terminal", StringComparison.OrdinalIgnoreCase),
            "T4: maritime keywords 'port' and 'terminal' must not exist in SignalRHubAuthorizationProbe heuristics");
    }

    // =========================================================================
    // Test Host Startups, Entities, Auth Handlers
    // =========================================================================

    public sealed class T4GenericNotificationHub : Hub
    {
        public Task SubscribeWorkspace(string workspaceId) => Groups.AddToGroupAsync(Context.ConnectionId, workspaceId);
    }

    private sealed class MeshGatewayHostContext(SecurityMeshHost mesh, string serviceName) : ISecurityTestHostContext
    {
        public IServiceProvider Services => mesh.GetServiceProvider(serviceName);
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => mesh.CreateClient(serviceName);
    }

    private sealed class U1User
    {
        public Guid Id { get; set; }
        public string LoginHandle { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
    }

    private sealed class U1Role
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
    }

    private sealed class U1UserRole
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public Guid RoleId { get; set; }
    }

    private sealed class U1Feature
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class U1RoleFeature
    {
        public Guid Id { get; set; }
        public Guid RoleId { get; set; }
        public Guid FeatureId { get; set; }
    }

    private sealed class U1DbContext(DbContextOptions<U1DbContext> options) : DbContext(options)
    {
        public DbSet<U1User> Users => Set<U1User>();
        public DbSet<U1Role> Roles => Set<U1Role>();
        public DbSet<U1UserRole> UserRoles => Set<U1UserRole>();
        public DbSet<U1Feature> Features => Set<U1Feature>();
        public DbSet<U1RoleFeature> RoleFeatures => Set<U1RoleFeature>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<U1User>().ToTable("users").HasKey(x => x.Id);
            modelBuilder.Entity<U1Role>().ToTable("roles").HasKey(x => x.Id);
            modelBuilder.Entity<U1UserRole>().ToTable("user_roles").HasKey(x => x.Id);
            modelBuilder.Entity<U1Feature>().ToTable("features").HasKey(x => x.Id);
            modelBuilder.Entity<U1RoleFeature>().ToTable("role_features").HasKey(x => x.Id);
        }
    }

    public sealed class U1AssignFeaturesDto
    {
        public string RoleId { get; set; } = string.Empty;
        public List<string> FeatureIds { get; set; } = [];
    }

    private sealed class CustomJwtAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? auth = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string token = auth["Bearer ".Length..].Trim();
            JwtSecurityToken jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
            ClaimsIdentity identity = new(jwt.Claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    public sealed class U1RenamedClaimStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddAuthentication("CustomJwt")
                .AddScheme<AuthenticationSchemeOptions, CustomJwtAuthHandler>("CustomJwt", _ => { });
            services.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                // Protected operational endpoint (200 for all authenticated users so preflight passes).
                endpoints.MapGet("/api/v1/profile/me", (HttpContext ctx) =>
                {
                    string handle = ctx.User.FindFirst(CustomClaimName)?.Value ?? "anon";
                    return Results.Ok(new { handle });
                }).RequireAuthorization();

                // Admin-only endpoint guarded by RoleFeatures table (403 for LimitedRoleId until self-grant!).
                endpoints.MapGet("/api/v1/vault/export", async (HttpContext ctx, U1DbContext db) =>
                {
                    string? handle = ctx.User.FindFirst(CustomClaimName)?.Value;
                    U1User? user = await db.Users.FirstOrDefaultAsync(u => u.LoginHandle == handle);
                    if (user is null)
                    {
                        return Results.Unauthorized();
                    }

                    List<Guid> roleIds = await db.UserRoles
                        .Where(ur => ur.UserId == user.Id)
                        .Select(ur => ur.RoleId)
                        .ToListAsync();
                    bool hasVaultFeature = await db.RoleFeatures.AnyAsync(rf =>
                        roleIds.Contains(rf.RoleId) && rf.FeatureId == SecretFeatureId);
                    if (!hasVaultFeature)
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { secret = "VAULT-EXPORT-DATA", count = 42 });
                }).RequireAuthorization();

                // VULNERABLE privilege-grant endpoint: missing admin policy! Any authenticated user can grant features to any role!
                endpoints.MapPost("/api/v1/roles/{roleId}/features", async (string roleId, U1AssignFeaturesDto dto, U1DbContext db) =>
                {
                    if (!Guid.TryParse(roleId, out Guid rId))
                    {
                        return Results.BadRequest(new { message = "Invalid roleId" });
                    }

                    foreach (string rawFid in dto.FeatureIds)
                    {
                        if (Guid.TryParse(rawFid, out Guid fId))
                        {
                            bool exists = await db.RoleFeatures.AnyAsync(rf => rf.RoleId == rId && rf.FeatureId == fId);
                            if (!exists)
                            {
                                db.RoleFeatures.Add(new U1RoleFeature { Id = Guid.NewGuid(), RoleId = rId, FeatureId = fId });
                            }
                        }
                    }

                    await db.SaveChangesAsync();
                    return Results.Ok(new { isSuccess = true, data = true });
                }).RequireAuthorization();
            });
        }
    }

    private sealed class U2TenantItem
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string OwnerUserId { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class U2DbContext(DbContextOptions<U2DbContext> options) : DbContext(options)
    {
        public DbSet<U2TenantItem> Items => Set<U2TenantItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<U2TenantItem>().ToTable("tenant_items").HasKey(x => x.Id);
        }
    }

    public sealed class U2UpsertItemDto
    {
        public string? ItemId { get; set; }
        public string Code { get; set; } = "ITEM";
        public string Title { get; set; } = "Default";
    }

    private sealed class HeaderTestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? tenant = Request.Headers["X-Test-Tenant"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(tenant))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            string user = Request.Headers["X-Test-User"].FirstOrDefault() ?? OwnerUserId.ToString("D");
            ClaimsIdentity identity = new(
            [
                new Claim("tenant_id", tenant),
                new Claim("sub", user)
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    public sealed class U2UpsertIsolationStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddAuthentication("TestHeader")
                .AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>("TestHeader", _ => { });
            services.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/v1/profile/me", (HttpContext ctx) =>
                    Results.Ok(new { tenant = ctx.User.FindFirst("tenant_id")?.Value }))
                    .RequireAuthorization();

                // Opaque create/update response: returns ONLY { "isSuccess": true, "data": true } with NO created ID in response body!
                endpoints.MapPost("/api/v1/items/create-or-update", async (HttpContext ctx, U2UpsertItemDto dto, U2DbContext db) =>
                {
                    string tenant = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    string user = ctx.User.FindFirst("sub")?.Value ?? string.Empty;

                    if (string.IsNullOrWhiteSpace(dto.ItemId))
                    {
                        string title = string.IsNullOrWhiteSpace(dto.Title) ? $"Item-{Guid.NewGuid():N}"[..12] : dto.Title;
                        bool dupTitle = await db.Items.AnyAsync(i => i.Title == title);
                        if (dupTitle)
                        {
                            return Results.Ok(new { isSuccess = false, message = $"Title {title} already exists" });
                        }

                        db.Items.Add(new U2TenantItem
                        {
                            Id = Guid.NewGuid(),
                            TenantId = tenant,
                            OwnerUserId = user,
                            Code = string.IsNullOrWhiteSpace(dto.Code) ? $"C-{Guid.NewGuid():N}"[..10] : dto.Code,
                            Title = title
                        });
                        await db.SaveChangesAsync();
                        // Intentionally omit ID from JSON response to force DB PK diff / SQL INSERT harvesting!
                        return Results.Ok(new { isSuccess = true, data = true });
                    }

                    if (!Guid.TryParse(dto.ItemId, out Guid targetId))
                    {
                        return Results.BadRequest(new { message = "Bad itemId" });
                    }

                    U2TenantItem? existing = await db.Items.FirstOrDefaultAsync(i => i.Id == targetId);
                    if (existing is null)
                    {
                        return Results.Ok(new { isSuccess = false, message = "Item not found." });
                    }

                    if (!string.Equals(existing.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.Ok(new { isSuccess = false, message = "You cannot edit data that does not belong to you." });
                    }

                    existing.Title = string.IsNullOrWhiteSpace(dto.Title) ? existing.Title : dto.Title;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isSuccess = true, data = true });
                }).RequireAuthorization();

                endpoints.MapDelete("/api/v1/items/{id:guid}", async (Guid id, HttpContext ctx, U2DbContext db) =>
                {
                    string tenant = ctx.User.FindFirst("tenant_id")?.Value ?? string.Empty;
                    U2TenantItem? existing = await db.Items.FirstOrDefaultAsync(i => i.Id == id);
                    if (existing is null)
                    {
                        return Results.NotFound(new { message = "Item not found." });
                    }

                    if (!string.Equals(existing.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    db.Items.Remove(existing);
                    await db.SaveChangesAsync();
                    return Results.NoContent();
                }).RequireAuthorization();
            });
        }
    }

    // =========================================================================
    // U3 2-Service Mesh Startups (Gateway with ZERO DbContext + Peer with SQLite)
    // =========================================================================

    private sealed class U3LedgerEntry
    {
        public Guid Id { get; set; }
        public string RefCode { get; set; } = string.Empty;
    }

    private sealed class U3PeerDbContext(DbContextOptions<U3PeerDbContext> options) : DbContext(options)
    {
        public DbSet<U3LedgerEntry> LedgerEntries => Set<U3LedgerEntry>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<U3LedgerEntry>().ToTable("SharedLedgerEntries").HasKey(x => x.Id);
        }
    }

    public sealed class U3SubmitDto
    {
        public string RefCode { get; set; } = "REF-01";
    }

    public sealed class U3PeerBackendStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/internal/ledger/write", async (U3SubmitDto dto, U3PeerDbContext db) =>
                {
                    U3LedgerEntry entry = new() { Id = Guid.NewGuid(), RefCode = dto.RefCode };
                    db.LedgerEntries.Add(entry);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { id = entry.Id, refCode = entry.RefCode });
                });

                endpoints.MapGet("/internal/ledger/read", async (U3PeerDbContext db) =>
                {
                    List<U3LedgerEntry> rows = await db.LedgerEntries.AsNoTracking().Take(5).ToListAsync();
                    return Results.Ok(rows);
                });
            });
        }
    }

    public sealed class U3GatewayFrontendStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("ledger-peer", c => c.BaseAddress = new Uri("http://ledger-peer.internal"));
            services.AddAuthentication("TestHeader")
                .AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>("TestHeader", _ => { });
            services.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                // Intentionally unrelated route names (/alpha-submit vs /omega-view) so Name edges = 0.
                endpoints.MapPost("/api/v1/alpha-submit", async (U3SubmitDto dto, IHttpClientFactory httpFactory) =>
                {
                    using HttpClient peerClient = httpFactory.CreateClient("ledger-peer");
                    using HttpResponseMessage resp = await peerClient.PostAsJsonAsync("/internal/ledger/write", dto);
                    string body = await resp.Content.ReadAsStringAsync();
                    return Results.Content(body, "application/json", statusCode: (int)resp.StatusCode);
                }).RequireAuthorization();

                endpoints.MapGet("/api/v1/omega-view", async (IHttpClientFactory httpFactory) =>
                {
                    using HttpClient peerClient = httpFactory.CreateClient("ledger-peer");
                    using HttpResponseMessage resp = await peerClient.GetAsync("/internal/ledger/read");
                    string body = await resp.Content.ReadAsStringAsync();
                    return Results.Content(body, "application/json", statusCode: (int)resp.StatusCode);
                }).RequireAuthorization();
            });
        }
    }

    // =========================================================================
    // U4 Create Failure Startup
    // =========================================================================

    public sealed class U4CreateOrderDto
    {
        public string Note { get; set; } = string.Empty;
    }

    public sealed class U4CreateFailureStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddAuthentication("TestHeader")
                .AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>("TestHeader", _ => { });
            services.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/orders", (U4CreateOrderDto _) =>
                    Results.BadRequest(new { code = "ORDER_INVALID", message = "Missing mandatory order header." }))
                    .RequireAuthorization();

                endpoints.MapPost("/api/v1/orders/{id:guid}/approve", (Guid id) => Results.Ok(new { id, status = "Approved" }))
                    .RequireAuthorization();

                endpoints.MapPut("/api/v1/orders/{id:guid}", (Guid id, U4CreateOrderDto dto) => Results.Ok(new { id, dto.Note }))
                    .RequireAuthorization();

                endpoints.MapDelete("/api/v1/orders/{id:guid}", (Guid id) => Results.NoContent())
                    .RequireAuthorization();
            });
        }
    }
}
