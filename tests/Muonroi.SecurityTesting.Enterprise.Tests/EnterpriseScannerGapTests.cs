using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class EnterpriseScannerGapTests
{
    private const string JwtSigningSecret = "EnterpriseScannerGapTestsSigningSecretKey_2026!!";
    private const string JwtIssuer = "muonroi-gap-tests";
    private const string JwtAudience = "muonroi-gap-tests";

    [Fact]
    public async Task G2_PrivilegeEscalationPack_IgnoresEfQueryFilters_FindsRealIds_ProducesDbConfirmedCritical_AndSkipsSelfService()
    {
        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        Guid seededRoleId = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
        Guid seededUserId = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");
        AmbientTenantHolder tenantHolder = new(); // CurrentTenantId is null in request-less DI scopes

        await using GapTestHarness harness = await GapTestHarness.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton(tenantHolder);
                services.AddDbContext<FilteredIdentityDbContext>(opts => opts.UseSqlite(connection));
            },
            mapEndpoints: app =>
            {
                // Vulnerable assign-role endpoint: accepts any authenticated caller without admin role check.
                // Only writes to DB if the caller supplies a REAL seeded roleId & userId!
                app.MapPost("/api/v1/roles/assign-role", async (AssignRoleBody body, FilteredIdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    MRole? role = await db.Roles.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(r => r.EntityId == body.RoleId);
                    MUser? user = await db.Users.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(u => u.EntityId == body.UserId);
                    if (role is null || user is null)
                    {
                        return Results.Ok(new { isOK = false, error = "RoleNotFound" });
                    }

                    role.Name = $"Assigned-{Guid.NewGuid():N}"[..20];
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true, roleId = role.EntityId });
                });

                // Vulnerable DELETE role endpoint with {roleId} route parameter.
                app.MapDelete("/api/v1/roles/delete-role/{roleId:guid}", async (Guid roleId, FilteredIdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    MRole? role = await db.Roles.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(r => r.EntityId == roleId);
                    if (role is null)
                    {
                        return Results.Ok(new { isOK = false, error = "RoleNotFound" });
                    }

                    role.Name = $"Deleted-{Guid.NewGuid():N}"[..20];
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true, deletedRoleId = roleId });
                });

                // Self-service route MUST be skipped by PrivilegeEscalationAndImpersonationPack.
                app.MapPut("/api/v1/users/profile", (HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    return Results.Ok(new { isOK = true, updatedSelf = true });
                });
            });

        // Seed rows under TenantA while tenantHolder.CurrentTenantId remains null.
        await using (AsyncServiceScope seedScope = harness.Services.CreateAsyncScope())
        {
            FilteredIdentityDbContext db = seedScope.ServiceProvider.GetRequiredService<FilteredIdentityDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.Roles.Add(new MRole { EntityId = seededRoleId, TenantId = "tenant-a", Name = "Admin" });
            db.Users.Add(new MUser { EntityId = seededUserId, TenantId = "tenant-a", UserName = "alice" });
            await db.SaveChangesAsync();

            // Confirm global query filter hides the rows when IgnoreQueryFilters() is NOT used.
            Assert.Empty(await db.Roles.ToListAsync());
            Assert.Empty(await db.Users.ToListAsync());
        }

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "FilteredIdentityApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/assign-role",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/assign-role",
                        ControllerTypeName = "RolesController",
                        ActionMethodName = "AssignRole"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/roles/delete-role/{roleId:guid}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/roles/delete-role/{roleId:guid}",
                        ControllerTypeName = "RolesController",
                        ActionMethodName = "DeleteRole",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "roleId", Source = "Route", TypeName = "System.Guid" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/users/profile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/users/profile",
                        ControllerTypeName = "UsersController",
                        ActionMethodName = "UpdateProfile"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        using HttpClient client = harness.CreateClient();
        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = harness,
            Graph = graph,
            Client = client,
            AuthAdapter = harness.Services.GetRequiredService<ISecurityAuthAdapter>()
        };

        PrivilegeEscalationAndImpersonationPack pack = harness.Services.GetRequiredService<PrivilegeEscalationAndImpersonationPack>();
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioContext);

        // Assign-role must find the real roleId/userId past EF query filters and produce DB-confirmed Critical MSEC202.
        MSecurityFinding assignFinding = Assert.Single(
            result.Findings,
            f => f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "POST /api/v1/roles/assign-role");
        Assert.Equal(MSecuritySeverity.Critical, assignFinding.Severity);
        Assert.NotNull(assignFinding.Evidence);
        Assert.Contains("DbWriteConfirmed", assignFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("DbWrites=", assignFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains(seededRoleId.ToString("D"), assignFinding.Evidence, StringComparison.OrdinalIgnoreCase);

        // DELETE role must substitute the real roleId into {roleId} and produce DB-confirmed Critical MSEC202.
        MSecurityFinding deleteFinding = Assert.Single(
            result.Findings,
            f => f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "DELETE /api/v1/roles/delete-role/{roleId:guid}");
        Assert.Equal(MSecuritySeverity.Critical, deleteFinding.Severity);
        Assert.NotNull(deleteFinding.Evidence);
        Assert.Contains("DbWriteConfirmed", deleteFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains(seededRoleId.ToString("D"), deleteFinding.Evidence, StringComparison.OrdinalIgnoreCase);

        // Self-service /users/profile must NOT be flagged.
        Assert.DoesNotContain(result.Findings, f => f.EndpointId == "PUT /api/v1/users/profile");
    }

    [Fact]
    public void Bit63_PersonaTokenMinter_PreservesLongMinValueBitmaskAndStripsCleanlyWithoutOverflow()
    {
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        PersonaTokenMinter minter = new();

        long bit63 = 1L << 63; // long.MinValue == -9223372036854775808
        Assert.Equal(long.MinValue, bit63);

        MApiSecurityEndpointNode singleBit63Endpoint = new()
        {
            EndpointId = "POST /api/v1/super-admin",
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                Permissions =
                [
                    new MPermissionRequirementDescriptor
                    {
                        PermissionName = "SuperAdmin.Bit63",
                        BitmaskValue = bit63,
                        SourceAttribute = "PermissionAttribute"
                    }
                ]
            }
        };

        PersonaAuthMaterial owner = minter.Mint(SecurityPersonaKind.AuthorizedOwner, singleBit63Endpoint, sp);
        PersonaAuthMaterial insufficient = minter.Mint(SecurityPersonaKind.InsufficientPermissionOrRole, singleBit63Endpoint, sp);

        Assert.NotNull(owner.BearerToken);
        Assert.NotNull(insufficient.BearerToken);

        JwtSecurityToken ownerJwt = new JwtSecurityTokenHandler().ReadJwtToken(owner.BearerToken);
        JwtSecurityToken insufficientJwt = new JwtSecurityTokenHandler().ReadJwtToken(insufficient.BearerToken);

        string ownerPermClaim = ownerJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value;
        string insufficientPermClaim = insufficientJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value;

        Assert.Equal(long.MinValue.ToString(CultureInfo.InvariantCulture), ownerPermClaim);
        Assert.Equal("0", insufficientPermClaim);

        // Also verify combined mask (bit 63 | bit 2): strips lowest set bit (4L), retaining bit 63.
        long combinedMask = bit63 | 4L;
        MApiSecurityEndpointNode combinedEndpoint = new()
        {
            EndpointId = "POST /api/v1/super-admin-combined",
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                Permissions =
                [
                    new MPermissionRequirementDescriptor
                    {
                        PermissionName = "SuperAdmin.Combined",
                        BitmaskValue = combinedMask,
                        SourceAttribute = "PermissionAttribute"
                    }
                ]
            }
        };

        PersonaAuthMaterial combinedOwner = minter.Mint(SecurityPersonaKind.AuthorizedOwner, combinedEndpoint, sp);
        PersonaAuthMaterial combinedInsufficient = minter.Mint(SecurityPersonaKind.InsufficientPermissionOrRole, combinedEndpoint, sp);

        Assert.NotNull(combinedOwner.BearerToken);
        Assert.NotNull(combinedInsufficient.BearerToken);

        JwtSecurityToken combinedOwnerJwt = new JwtSecurityTokenHandler().ReadJwtToken(combinedOwner.BearerToken);
        JwtSecurityToken combinedInsufficientJwt = new JwtSecurityTokenHandler().ReadJwtToken(combinedInsufficient.BearerToken);

        Assert.Equal(
            combinedMask.ToString(CultureInfo.InvariantCulture),
            combinedOwnerJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value);
        Assert.Equal(
            bit63.ToString(CultureInfo.InvariantCulture),
            combinedInsufficientJwt.Claims.First(c => c.Type == ClaimConstants.Permission).Value);
    }

    [Fact]
    public async Task G5_CatchAllAndSessionRouteParameters_TriggerMSEC106_OnConfiguredDownstreamHost()
    {
        const string downstreamBaseUrl = "http://downstream.internal:8090";

        await using GapTestHarness harness = await GapTestHarness.StartAsync(
            configureConfig: config =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DownstreamService:BaseUrl"] = downstreamBaseUrl
                });
            },
            configureServices: services =>
            {
                services.AddHttpClient("downstream", client =>
                {
                    client.BaseAddress = new Uri(downstreamBaseUrl);
                });
            },
            mapEndpoints: app =>
            {
                // Vulnerable catch-all proxy forwarding raw {path} without Uri.EscapeDataString.
                app.MapGet("/api/v1/uploads/{*path}", async (string path, IHttpClientFactory factory) =>
                {
                    using HttpClient downstream = factory.CreateClient("downstream");
                    using HttpResponseMessage _ = await downstream.GetAsync($"/uploads/{path}");
                    return Results.Ok(new { proxied = true });
                });

                // Vulnerable session route forwarding raw {sessionId} with ?since={since} query string.
                app.MapGet("/api/v1/sessions/{sessionId}/events", async (string sessionId, string? since, IHttpClientFactory factory) =>
                {
                    using HttpClient downstream = factory.CreateClient("downstream");
                    using HttpResponseMessage _ = await downstream.GetAsync($"/sessions/{sessionId}/events?since={since ?? "0"}");
                    return Results.Ok(new { proxied = true });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "DownstreamProxyApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/uploads/{*path}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/uploads/{*path}",
                        ControllerTypeName = "UploadsController",
                        ActionMethodName = "GetUpload"
                        // Intentionally omit 'path' from Parameters to prove catch-all discovery from RouteTemplate!
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAllowAnonymous = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/sessions/{sessionId}/events",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/sessions/{sessionId}/events",
                        ControllerTypeName = "SessionsController",
                        ActionMethodName = "GetEvents",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "sessionId", Source = "Route", TypeName = "System.String" },
                            new MApiParameterDescriptor { Name = "since", Source = "Query", TypeName = "System.String", IsOptional = true }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAllowAnonymous = true
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        List<MSecurityFinding> uploadFindings =
        [
            .. result.Findings.Where(f =>
                f.RuleId == MSecurityRuleIds.MSEC106 &&
                f.EndpointId == "GET /api/v1/uploads/{*path}")
        ];
        Assert.NotEmpty(uploadFindings);
        Assert.Contains(uploadFindings, f => f.CweId == "CWE-22" && f.Severity == MSecuritySeverity.High);

        List<MSecurityFinding> sessionFindings =
        [
            .. result.Findings.Where(f =>
                f.RuleId == MSecurityRuleIds.MSEC106 &&
                f.EndpointId == "GET /api/v1/sessions/{sessionId}/events")
        ];
        Assert.NotEmpty(sessionFindings);
        Assert.Contains(sessionFindings, f => f.CweId == "CWE-74");
    }

    [Fact]
    public void G6_SsrfHttpSpyStore_EscalatesAnonymousPrivilegedHeaderToHighCwe74_WithoutLeakingHeaderValue()
    {
        const string secretHeaderValue = "super-secret-admin-key-value-do-not-log-999";

        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Downstream:BaseUrl"] = "http://downstream.internal:8090"
            })
            .Build();

        SecurityProbeCaptureContext captureContext = new();
        SsrfHttpSpyStore store = new(captureContext, ossHttpSpy: null, configuration: config);

        // 1. Anonymous endpoint + X-Admin-Key outbound header -> escalates Medium -> High (CWE-74) without exposing value.
        MApiSecurityEndpointNode anonymousEndpoint = new()
        {
            EndpointId = "GET /api/v1/public-sessions/{sessionId}/events",
            EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
        };

        using (captureContext.BeginScope(anonymousEndpoint, SecurityPersonaKind.Anonymous))
        {
            using HttpRequestMessage anonOutbound = new(
                HttpMethod.Get,
                "http://downstream.internal:8090/sessions/__MUONROI_TAINT_sessionId__?__msec_inj=1/events?since=0");
            anonOutbound.Headers.TryAddWithoutValidation("X-Admin-Key", secretHeaderValue);

            store.RecordOutboundRequest(anonOutbound);
        }

        MSecurityFinding escalated = Assert.Single(
            store.Findings,
            f => f.EndpointId == "GET /api/v1/public-sessions/{sessionId}/events");
        Assert.Equal(MSecurityRuleIds.MSEC106, escalated.RuleId);
        Assert.Equal(MSecuritySeverity.High, escalated.Severity);
        Assert.Equal("CWE-74", escalated.CweId);
        Assert.Contains("X-Admin-Key", escalated.Message, StringComparison.Ordinal);
        Assert.NotNull(escalated.Evidence);
        Assert.Contains("InboundAllowAnonymous=True", escalated.Evidence, StringComparison.Ordinal);
        Assert.Contains("OutboundPrivilegedHeader=X-Admin-Key", escalated.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain(secretHeaderValue, escalated.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretHeaderValue, escalated.Evidence, StringComparison.Ordinal);

        // 2. Authenticated endpoint (HasAllowAnonymous = false) + X-Admin-Key -> remains Medium (CWE-74).
        MApiSecurityEndpointNode authEndpoint = new()
        {
            EndpointId = "GET /api/v1/private-sessions/{sessionId}/events",
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                HasAllowAnonymous = false
            }
        };

        using (captureContext.BeginScope(authEndpoint, SecurityPersonaKind.AuthorizedOwner))
        {
            using HttpRequestMessage authOutbound = new(
                HttpMethod.Get,
                "http://downstream.internal:8090/sessions/__MUONROI_TAINT_sessionId__?__msec_inj=1/events?since=0");
            authOutbound.Headers.TryAddWithoutValidation("X-Admin-Key", secretHeaderValue);

            store.RecordOutboundRequest(authOutbound);
        }

        MSecurityFinding nonEscalated = Assert.Single(
            store.Findings,
            f => f.EndpointId == "GET /api/v1/private-sessions/{sessionId}/events");
        Assert.Equal(MSecurityRuleIds.MSEC106, nonEscalated.RuleId);
        Assert.Equal(MSecuritySeverity.Medium, nonEscalated.Severity);
        Assert.Equal("CWE-74", nonEscalated.CweId);
        Assert.NotNull(nonEscalated.Evidence);
        Assert.Contains("OutboundPrivilegedHeader=X-Admin-Key", nonEscalated.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("InboundAllowAnonymous=True", nonEscalated.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain(secretHeaderValue, nonEscalated.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretHeaderValue, nonEscalated.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G8_FileUploadPathTraversalProbe_SandboxBlockedDownstream500_EmitsInfoMSEC306()
    {
        SandboxOutboundHttpSpy ossHttpSpy = new();

        await using GapTestHarness harness = await GapTestHarness.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton(ossHttpSpy);
                services.AddHttpClient("storage", client =>
                {
                    client.BaseAddress = new Uri("http://storage.internal:9000");
                });
            },
            mapEndpoints: app =>
            {
                app.MapPost("/api/files/upload", async (HttpContext http, IHttpClientFactory httpClientFactory) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    IFormCollection form = await http.Request.ReadFormAsync();
                    IFormFile? file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                    if (file is null)
                    {
                        return Results.BadRequest();
                    }

                    string safeFileName = Path.GetFileName(file.FileName);
                    string ext = Path.GetExtension(safeFileName);
                    if (!string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.BadRequest(new { error = "Unsupported file type" });
                    }

                    using HttpClient storageClient = httpClientFactory.CreateClient("storage");
                    using HttpResponseMessage upstream = await storageClient.PostAsync(
                        $"/bucket/{Uri.EscapeDataString(safeFileName)}",
                        new StringContent("payload"));

                    if (!upstream.IsSuccessStatusCode)
                    {
                        return Results.StatusCode(StatusCodes.Status500InternalServerError);
                    }

                    return Results.Ok(new { savedAs = safeFileName });
                });
            });

        harness.Properties[SandboxPropertyKeys.OutboundHttpRequests] = ossHttpSpy.AttemptedRequests;

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "UploadSandboxApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/files/upload",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/files/upload",
                        ControllerTypeName = "FilesController",
                        ActionMethodName = "Upload",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "file",
                                Source = "Form",
                                TypeName = typeof(IFormFile).FullName ?? "Microsoft.AspNetCore.Http.IFormFile"
                            }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        using HttpClient client = harness.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = harness,
            Graph = graph,
            Client = client,
            AuthAdapter = harness.Services.GetRequiredService<ISecurityAuthAdapter>()
        };

        FileUploadPathTraversalProbe probe = harness.Services.GetRequiredService<FileUploadPathTraversalProbe>();
        SecurityIastProbeResult probeResult = await probe.ProbeAsync(context);

        MSecurityFinding finding = Assert.Single(probeResult.Findings, f => f.RuleId == MSecurityRuleIds.MSEC306);
        Assert.Equal(MSecuritySeverity.Info, finding.Severity);
        Assert.Equal("CWE-755", finding.CweId);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("Cause=DownstreamHttpBlockedInSandbox", finding.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain(probeResult.Findings, f => f.RuleId == MSecurityRuleIds.MSEC109);
    }

    private sealed class AmbientTenantHolder
    {
        public string? CurrentTenantId { get; set; }
    }

    private sealed class MRole
    {
        public long Id { get; set; }
        public Guid EntityId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class MUser
    {
        public long Id { get; set; }
        public Guid EntityId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
    }

    private sealed class AssignRoleBody
    {
        public Guid UserId { get; set; }
        public Guid RoleId { get; set; }
    }

    private sealed class FilteredIdentityDbContext(
        DbContextOptions<FilteredIdentityDbContext> options,
        AmbientTenantHolder tenantHolder) : DbContext(options)
    {
        private readonly AmbientTenantHolder _tenantHolder = tenantHolder;

        public DbSet<MRole> Roles => Set<MRole>();
        public DbSet<MUser> Users => Set<MUser>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<MRole>(b =>
            {
                b.HasKey(static r => r.Id);
                b.HasQueryFilter(r => r.TenantId == _tenantHolder.CurrentTenantId);
            });

            modelBuilder.Entity<MUser>(b =>
            {
                b.HasKey(static u => u.Id);
                b.HasQueryFilter(u => u.TenantId == _tenantHolder.CurrentTenantId);
            });
        }
    }

    private sealed class GapTestHarness : IAsyncDisposable, ISecurityTestHostContext
    {
        private readonly WebApplication _app;

        private GapTestHarness(WebApplication app)
        {
            _app = app;
        }

        public IServiceProvider Services => _app.Services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<GapTestHarness> StartAsync(
            Action<WebApplication> mapEndpoints,
            Action<IConfigurationBuilder>? configureConfig = null,
            Action<IServiceCollection>? configureServices = null,
            Action<EnterpriseSecurityAuditOptions>? configureOptions = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();

            configureConfig?.Invoke(builder.Configuration);

            SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes(JwtSigningSecret));
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(jwt =>
                {
                    jwt.MapInboundClaims = false;
                    jwt.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = JwtIssuer,
                        ValidateAudience = true,
                        ValidAudience = JwtAudience,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = signingKey,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero,
                        RoleClaimType = ClaimTypes.Role
                    };
                });

            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
                LicenseTier.Enterprise,
                [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));

            configureServices?.Invoke(builder.Services);

            builder.Services.AddMuonroiSecurityTestingEnterprise(opts =>
            {
                opts.ExportComplianceEvidencePack = false;
                configureOptions?.Invoke(opts);
            });

            WebApplication app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            mapEndpoints(app);

            await app.StartAsync();
            return new GapTestHarness(app);
        }

        public Task<MSecurityEnterpriseRunResult> ExecuteAuditAsync(MApiSecurityGraph graph)
        {
            ISecuritySuiteEnterprisePlugin plugin = _app.Services.GetRequiredService<ISecuritySuiteEnterprisePlugin>();
            return plugin.ExecuteEnterpriseAuditAsync(this, graph);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
