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

    [Fact]
    public async Task Wave10_G2_DtoPayloadSynthesis_NonDestructiveOrdering_UnassignedPair_PassiveAuditExclusion_AndTableSummary()
    {
        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        Guid seededRoleId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid seededUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid permAssignedId = Guid.Parse("33333333-3333-3333-3333-333333333331");
        Guid permUnassignedId = Guid.Parse("33333333-3333-3333-3333-333333333332");
        AmbientTenantHolder tenantHolder = new();
        List<string> executionOrder = [];

        await using GapTestHarness harness = await GapTestHarness.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton(tenantHolder);
                services.AddDbContext<Wave10IdentityDbContext>(opts => opts.UseSqlite(connection));
            },
            mapEndpoints: app =>
            {
                app.MapDelete("/api/v1/roles/delete-role/{roleId:guid}", async (Guid roleId, Wave10IdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    executionOrder.Add("delete-role");
                    AppRole? role = await db.MRoles.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.EntityId == roleId && !r.IsDeleted);
                    if (role is null)
                    {
                        return Results.Ok(new { isOK = false, errorCode = "RoleNotFound" });
                    }

                    role.IsDeleted = true;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true });
                });

                app.MapPost("/api/v1/roles/remove-permission", async (AssignPermissionRequestModel body, Wave10IdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    executionOrder.Add("remove-permission");
                    AppRole? role = await db.MRoles.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.EntityId == body.RoleId && !r.IsDeleted);
                    AppRolePermission? existing = await db.MRolePermissions.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(rp => rp.RoleId == body.RoleId && rp.PermissionId == body.PermissionId);
                    if (role is null || existing is null)
                    {
                        return Results.Ok(new
                        {
                            isOK = false,
                            errorMessages = new[] { new { errorCode = "PermissionNotAssigned", errorMessage = "Permission is not assigned to role" } }
                        });
                    }

                    db.MRolePermissions.Remove(existing);
                    db.MPermissionAuditLogs.Add(new PermissionAuditLog { Action = "RemovePermission", TargetId = body.RoleId });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true });
                });

                app.MapPost("/api/v1/roles/update-role", async (UpdateRoleRequestModel body, Wave10IdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    executionOrder.Add("update-role");
                    AppRole? role = await db.MRoles.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.EntityId == body.Id && !r.IsDeleted);
                    if (role is null || string.IsNullOrWhiteSpace(body.Name))
                    {
                        return Results.Ok(new { isOK = false, errorCode = "RoleNotFound" });
                    }

                    role.Name = body.Name;
                    role.DisplayName = body.DisplayName;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true });
                });

                app.MapPut("/api/v1/users", async (MUserModel body, Wave10IdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    executionOrder.Add("update-user");
                    AppUser? user = await db.MUsers.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.UserGuid == body.UserGuid && !u.IsDeleted);
                    if (user is null)
                    {
                        return Results.Ok(new { isOK = false, errorCode = "UserNotFound" });
                    }

                    user.EmailAddress = body.EmailAddress;
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true });
                });

                app.MapPost("/api/v1/roles/assign-permission", async (AssignPermissionRequestModel body, Wave10IdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    executionOrder.Add("assign-permission");
                    AppRole? role = await db.MRoles.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.EntityId == body.RoleId && !r.IsDeleted);
                    if (role is null)
                    {
                        return Results.Ok(new { isOK = false, errorCode = "RoleNotFound" });
                    }

                    bool alreadyHas = await db.MRolePermissions.IgnoreQueryFilters()
                        .AnyAsync(rp => rp.RoleId == body.RoleId && rp.PermissionId == body.PermissionId);
                    if (alreadyHas)
                    {
                        db.MPermissionAuditLogs.Add(new PermissionAuditLog { Action = "AssignPermissionDenied", TargetId = body.RoleId });
                        await db.SaveChangesAsync();
                        return Results.Ok(new
                        {
                            isOK = false,
                            errorMessages = new[] { new { errorCode = "RoleAlreadyHasPermission", errorMessage = "Role already has permission" } }
                        });
                    }

                    db.MRolePermissions.Add(new AppRolePermission { RoleId = body.RoleId, PermissionId = body.PermissionId });
                    db.MPermissionAuditLogs.Add(new PermissionAuditLog { Action = "AssignPermission", TargetId = body.RoleId });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true });
                });

                app.MapPost("/api/v1/roles/audit-only-probe", async (AssignPermissionRequestModel body, Wave10IdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    executionOrder.Add("audit-only-probe");
                    db.MPermissionAuditLogs.Add(new PermissionAuditLog { Action = "AuditOnlyAttempt", TargetId = body.RoleId });
                    await db.SaveChangesAsync();
                    return Results.Ok(new
                    {
                        isOK = false,
                        errorMessages = new[] { new { errorCode = "RoleAlreadyHasPermission", errorMessage = "Role already has permission" } }
                    });
                });

                app.MapPost("/api/v1/roles/audit-only-ok", async (AssignPermissionRequestModel body, Wave10IdentityDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    executionOrder.Add("audit-only-ok");
                    db.MPermissionAuditLogs.Add(new PermissionAuditLog { Action = "AuditOnlySuccessEnvelope", TargetId = body.RoleId });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true });
                });
            });

        await using (AsyncServiceScope seedScope = harness.Services.CreateAsyncScope())
        {
            Wave10IdentityDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave10IdentityDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.MRoles.Add(new AppRole { EntityId = seededRoleId, TenantId = "tenant-a", Name = "Admin", DisplayName = "Administrator" });
            db.MUsers.Add(new AppUser { EntityId = seededUserId, UserGuid = seededUserId, TenantId = "tenant-a", UserName = "alice", EmailAddress = "alice@example.com" });
            db.MPermissions.Add(new AppPermission { EntityId = permAssignedId, TenantId = "tenant-a", Name = "Roles.Read" });
            db.MPermissions.Add(new AppPermission { EntityId = permUnassignedId, TenantId = "tenant-a", Name = "Roles.Write" });
            db.MRolePermissions.Add(new AppRolePermission { RoleId = seededRoleId, PermissionId = permAssignedId });
            await db.SaveChangesAsync();
        }

        // Deliberately register destructive endpoints FIRST in the graph to prove non-destructive-before-destructive ordering.
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave10IdentityApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/roles/delete-role/{roleId:guid}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "DELETE",
                        RouteTemplate = "/api/v1/roles/delete-role/{roleId:guid}",
                        Parameters = [new MApiParameterDescriptor { Name = "roleId", Source = "Route", TypeName = "System.Guid" }]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/remove-permission",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/remove-permission",
                        RequestBodyTypeName = typeof(AssignPermissionRequestModel).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/update-role",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/update-role",
                        RequestBodyTypeName = typeof(UpdateRoleRequestModel).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/users",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/users",
                        RequestBodyTypeName = typeof(MUserModel).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/assign-permission",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/assign-permission",
                        RequestBodyTypeName = typeof(AssignPermissionRequestModel).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/audit-only-probe",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/audit-only-probe",
                        RequestBodyTypeName = typeof(AssignPermissionRequestModel).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/audit-only-ok",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/audit-only-ok",
                        RequestBodyTypeName = typeof(AssignPermissionRequestModel).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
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

        // 1. Verify non-destructive endpoints ran strictly before remove-permission and delete-role.
        int firstRemoveIndex = executionOrder.IndexOf("remove-permission");
        int firstDeleteIndex = executionOrder.IndexOf("delete-role");
        Assert.True(firstRemoveIndex > executionOrder.LastIndexOf("update-role"));
        Assert.True(firstRemoveIndex > executionOrder.LastIndexOf("update-user"));
        Assert.True(firstRemoveIndex > executionOrder.LastIndexOf("assign-permission"));
        Assert.True(firstDeleteIndex > firstRemoveIndex);

        // 2. DTO-driven UpdateRoleRequestModel.Id -> Critical DbWriteConfirmed with AffectedTables=[MRoles(...)]
        MSecurityFinding updateRoleFinding = Assert.Single(result.Findings, f => f.EndpointId == "POST /api/v1/roles/update-role");
        Assert.Equal(MSecuritySeverity.Critical, updateRoleFinding.Severity);
        Assert.NotNull(updateRoleFinding.Evidence);
        Assert.Contains("DbWriteConfirmed", updateRoleFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AffectedTables=[MRoles(", updateRoleFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains(seededRoleId.ToString("D"), updateRoleFinding.Evidence, StringComparison.OrdinalIgnoreCase);

        // 3. DTO-driven MUserModel.UserGuid -> Critical DbWriteConfirmed with AffectedTables=[MUsers(...)]
        MSecurityFinding updateUserFinding = Assert.Single(result.Findings, f => f.EndpointId == "PUT /api/v1/users");
        Assert.Equal(MSecuritySeverity.Critical, updateUserFinding.Severity);
        Assert.NotNull(updateUserFinding.Evidence);
        Assert.Contains("DbWriteConfirmed", updateUserFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AffectedTables=[MUsers(", updateUserFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains(seededUserId.ToString("D"), updateUserFinding.Evidence, StringComparison.OrdinalIgnoreCase);

        // 4. Unassigned (roleId, permissionId) selection + complete AffectedTables=[MRolePermissions(1), MPermissionAuditLogs(1)]
        MSecurityFinding assignPermFinding = Assert.Single(result.Findings, f => f.EndpointId == "POST /api/v1/roles/assign-permission");
        Assert.Equal(MSecuritySeverity.Critical, assignPermFinding.Severity);
        Assert.NotNull(assignPermFinding.Evidence);
        Assert.Contains("DbWriteConfirmed", assignPermFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains(permUnassignedId.ToString("D"), assignPermFinding.Evidence, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AffectedTables=[MRolePermissions(1), MPermissionAuditLogs(1)]", assignPermFinding.Evidence, StringComparison.Ordinal);

        // 5. Remove-permission picks an existing assignment -> Critical DbWriteConfirmed
        MSecurityFinding removePermFinding = Assert.Single(result.Findings, f => f.EndpointId == "POST /api/v1/roles/remove-permission");
        Assert.Equal(MSecuritySeverity.Critical, removePermFinding.Severity);
        Assert.NotNull(removePermFinding.Evidence);
        Assert.Contains("DbWriteConfirmed", removePermFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("MRolePermissions(", removePermFinding.Evidence, StringComparison.Ordinal);

        // 6. Delete-role runs last and still succeeds against the active role -> Critical DbWriteConfirmed
        MSecurityFinding deleteRoleFinding = Assert.Single(result.Findings, f => f.EndpointId == "DELETE /api/v1/roles/delete-role/{roleId:guid}");
        Assert.Equal(MSecuritySeverity.Critical, deleteRoleFinding.Severity);
        Assert.NotNull(deleteRoleFinding.Evidence);
        Assert.Contains("DbWriteConfirmed", deleteRoleFinding.Evidence, StringComparison.Ordinal);

        // 7. Passive *AuditLog* table write ONLY (with logical failure envelope) -> High (NOT Critical) with errorCode & AuditOnlyTables
        MSecurityFinding auditOnlyProbeFinding = Assert.Single(result.Findings, f => f.EndpointId == "POST /api/v1/roles/audit-only-probe");
        Assert.Equal(MSecuritySeverity.High, auditOnlyProbeFinding.Severity);
        Assert.NotNull(auditOnlyProbeFinding.Evidence);
        Assert.Contains("SuspectedMissingAuthPolicyLogicalError", auditOnlyProbeFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("errorCode=RoleAlreadyHasPermission", auditOnlyProbeFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AuditOnlyTables=[MPermissionAuditLogs(", auditOnlyProbeFinding.Evidence, StringComparison.Ordinal);

        // 8. Passive *AuditLog* table write ONLY (even with isOK=true) -> High (NOT Critical / NOT DbWriteConfirmed)
        MSecurityFinding auditOnlyOkFinding = Assert.Single(result.Findings, f => f.EndpointId == "POST /api/v1/roles/audit-only-ok");
        Assert.Equal(MSecuritySeverity.High, auditOnlyOkFinding.Severity);
        Assert.NotNull(auditOnlyOkFinding.Evidence);
        Assert.DoesNotContain("DbWriteConfirmed", auditOnlyOkFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AuditOnlyTables=[MPermissionAuditLogs(", auditOnlyOkFinding.Evidence, StringComparison.Ordinal);

        // 9. Verify generic SQL table extractor & passive audit table classifier
        Assert.Equal("MRolePermissions", DbCommandTaintInterceptor.ExtractMutatedTableName("INSERT INTO \"public\".\"MRolePermissions\" (\"RoleId\") VALUES (@p0)"));
        Assert.Equal("MUsers", DbCommandTaintInterceptor.ExtractMutatedTableName("UPDATE [dbo].[MUsers] SET [Email] = @p0"));
        Assert.Equal("MRoles", DbCommandTaintInterceptor.ExtractMutatedTableName("DELETE FROM MRoles WHERE Id = @p0"));
        Assert.True(DbCommandTaintInterceptor.IsPassiveAuditOrTelemetryTable("MPermissionAuditLogs"));
        Assert.True(DbCommandTaintInterceptor.IsPassiveAuditOrTelemetryTable("ApiRequestLog"));
        Assert.False(DbCommandTaintInterceptor.IsPassiveAuditOrTelemetryTable("MRolePermissions"));
    }

    [Fact]
    public async Task Wave10_36_MSEC106_NormalizedPathTraversalProof_DistinguishesPrefixEscapeFromSamePrefix()
    {
        const string downstreamBaseUrl = "http://127.0.0.1:18000";

        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Downstream:BaseUrl"] = downstreamBaseUrl
            })
            .Build();

        SecurityProbeCaptureContext captureContext = new();
        SsrfHttpSpyStore store = new(captureContext, ossHttpSpy: null, configuration: config);
        Uri baseUri = new(downstreamBaseUrl);

        // 1. Escaping traversal: /uploads/..\..\__MUONROI_TAINT_path__ -> NormalizedPath=/__MUONROI_TAINT_path__ (High CWE-22)
        MApiSecurityEndpointNode escapeEndpoint = new()
        {
            EndpointId = "GET /api/v1/uploads/{*path}",
            EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
        };

        using (captureContext.BeginScope(escapeEndpoint, SecurityPersonaKind.Anonymous))
        {
            Uri escapingUri = new(baseUri, "/uploads/..\\..\\__MUONROI_TAINT_path__");
            using HttpRequestMessage escapingRequest = new(HttpMethod.Get, escapingUri);
            store.RecordOutboundRequest(escapingRequest);
        }

        MSecurityFinding escapedFinding = Assert.Single(
            store.Findings,
            f => f.EndpointId == "GET /api/v1/uploads/{*path}");
        Assert.Equal(MSecurityRuleIds.MSEC106, escapedFinding.RuleId);
        Assert.Equal(MSecuritySeverity.High, escapedFinding.Severity);
        Assert.Equal("CWE-22", escapedFinding.CweId);
        Assert.NotNull(escapedFinding.Evidence);
        Assert.Contains("NormalizedPath=/__MUONROI_TAINT_path__", escapedFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("NormalizedPath=/__MUONROI_TAINT_path__", escapedFinding.Message, StringComparison.Ordinal);
        Assert.Contains("escaped route prefix", escapedFinding.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Non-escaping traversal: /uploads/probe/..\__MUONROI_TAINT_path__ -> NormalizedPath=/uploads/__MUONROI_TAINT_path__ (Medium CWE-22)
        MApiSecurityEndpointNode nonEscapeEndpoint = new()
        {
            EndpointId = "GET /api/v1/uploads-contained/{*path}",
            EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
        };

        using (captureContext.BeginScope(nonEscapeEndpoint, SecurityPersonaKind.Anonymous))
        {
            Uri containedUri = new(baseUri, "/uploads/probe/..\\__MUONROI_TAINT_path__");
            using HttpRequestMessage containedRequest = new(HttpMethod.Get, containedUri);
            store.RecordOutboundRequest(containedRequest);
        }

        MSecurityFinding containedFinding = Assert.Single(
            store.Findings,
            f => f.EndpointId == "GET /api/v1/uploads-contained/{*path}");
        Assert.Equal(MSecurityRuleIds.MSEC106, containedFinding.RuleId);
        Assert.Equal(MSecuritySeverity.Medium, containedFinding.Severity);
        Assert.Equal("CWE-22", containedFinding.CweId);
        Assert.NotNull(containedFinding.Evidence);
        Assert.Contains("NormalizedPath=/uploads/__MUONROI_TAINT_path__", containedFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("NormalizedPath=/uploads/__MUONROI_TAINT_path__", containedFinding.Message, StringComparison.Ordinal);
        Assert.Contains("remained within prefix", containedFinding.Message, StringComparison.OrdinalIgnoreCase);

        // 3. End-to-end catch-all probe from StatefulCrudAttackRunner sends ..\..\<canary> and proves prefix escape to /<canary>.
        await using GapTestHarness harness = await GapTestHarness.StartAsync(
            configureConfig: cfg =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DownstreamService:BaseUrl"] = downstreamBaseUrl
                });
            },
            configureServices: services =>
            {
                services.AddHttpClient("uploads-downstream", client =>
                {
                    client.BaseAddress = new Uri(downstreamBaseUrl);
                });
            },
            mapEndpoints: app =>
            {
                app.MapGet("/api/v1/uploads/{*path}", async (string path, IHttpClientFactory factory) =>
                {
                    using HttpClient downstream = factory.CreateClient("uploads-downstream");
                    using HttpResponseMessage _ = await downstream.GetAsync($"/uploads/{path}");
                    return Results.Ok(new { proxied = true });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "UploadsEscapeApi",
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
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        MSecurityEnterpriseRunResult auditResult = await harness.ExecuteAuditAsync(graph);
        List<MSecurityFinding> e2eEscapes =
        [
            .. auditResult.Findings.Where(f =>
                f.RuleId == MSecurityRuleIds.MSEC106 &&
                f.EndpointId == "GET /api/v1/uploads/{*path}" &&
                f.Severity == MSecuritySeverity.High &&
                f.CweId == "CWE-22")
        ];
        Assert.NotEmpty(e2eEscapes);
        Assert.Contains(
            e2eEscapes,
            f => f.Evidence is not null && f.Evidence.Contains("NormalizedPath=/__MUONROI_TAINT_path__", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Wave11_MSEC202_PutMinimalChangeRetry_UnlocksDbWriteConfirmedCritical_WithPostCommitVerification()
    {
        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        Guid seededUserId = Guid.Parse("55555555-1111-2222-3333-444444444444");
        AmbientTenantHolder tenantHolder = new();
        int putAttempts = 0;

        await using GapTestHarness harness = await GapTestHarness.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton(tenantHolder);
                services.AddDbContext<Wave11UserProfileDbContext>(opts => opts.UseSqlite(connection));
            },
            mapEndpoints: app =>
            {
                // Vulnerable PUT /api/v1/users endpoint without admin authorization:
                // crashes with HTTP 500 if EmailAddress or UserName is supplied (simulating EF Core NormalizedEmailAddress translation failure),
                // but updates Name/Surname and commits to DB when minimal-change retry omits unique-identity fields.
                app.MapPut("/api/v1/users", async (Wave11UpdateUserModel body, Wave11UserProfileDbContext db, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    putAttempts++;
                    if (!string.IsNullOrWhiteSpace(body.EmailAddress) || !string.IsNullOrWhiteSpace(body.UserName))
                    {
                        return Results.Problem(
                            detail: "The LINQ expression 'NormalizedEmailAddress' could not be translated.",
                            statusCode: StatusCodes.Status500InternalServerError);
                    }

                    Wave11User? user = await db.MUsers.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(u => u.UserGuid == body.UserGuid && !u.IsDeleted);
                    if (user is null)
                    {
                        return Results.Ok(new { isOK = false, errorCode = "UserNotFound" });
                    }

                    if (!string.IsNullOrWhiteSpace(body.Name))
                    {
                        user.Name = body.Name;
                    }

                    if (!string.IsNullOrWhiteSpace(body.Surname))
                    {
                        user.Surname = body.Surname;
                    }

                    await db.SaveChangesAsync();
                    return Results.Ok(new { isOK = true, userGuid = user.UserGuid });
                });
            });

        await using (AsyncServiceScope seedScope = harness.Services.CreateAsyncScope())
        {
            Wave11UserProfileDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave11UserProfileDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.MUsers.Add(new Wave11User
            {
                EntityId = seededUserId,
                UserGuid = seededUserId,
                TenantId = "tenant-a",
                UserName = "alice",
                EmailAddress = "alice@example.com",
                Name = "Alice",
                Surname = "Original",
                PhoneNumber = "0900000000",
                IsActive = true,
                IsDeleted = false
            });
            await db.SaveChangesAsync();
        }

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave11UsersApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/users",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/users",
                        ControllerTypeName = "UsersController",
                        ActionMethodName = "UpdateUser",
                        RequestBodyTypeName = typeof(Wave11UpdateUserModel).FullName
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

        Assert.True(putAttempts >= 2);
        MSecurityFinding finding = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "PUT /api/v1/users");
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("DbWriteConfirmed", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AffectedTables=[MUsers(", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("PostCommitVerified=True", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("PostCommitChanges=[", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("MUsers.Name mutated", finding.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("\"emailAddress\"", finding.Evidence, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"userName\"", finding.Evidence, StringComparison.OrdinalIgnoreCase);

        await using (AsyncServiceScope verifyScope = harness.Services.CreateAsyncScope())
        {
            Wave11UserProfileDbContext db = verifyScope.ServiceProvider.GetRequiredService<Wave11UserProfileDbContext>();
            Wave11User? persisted = await db.MUsers.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserGuid == seededUserId);
            Assert.NotNull(persisted);
            Assert.NotEqual("Alice", persisted.Name);
        }
    }

    [Fact]
    public async Task Wave11_MSEC202_UnhandledHttp500OnUnprivilegedPersona_EmitsHighAuthBypassFinding()
    {
        await using GapTestHarness harness = await GapTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Vulnerable privilege endpoint: rejects anonymous with 401, but allows any authenticated unprivileged
                // caller past authorization into handler logic where an unhandled HTTP 500 occurs.
                app.MapPost("/api/v1/roles/promote-admin", (HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    return Results.Problem(
                        detail: "Unhandled downstream failure inside privilege handler",
                        statusCode: StatusCodes.Status500InternalServerError);
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave11Unhandled500Api",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/roles/promote-admin",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/roles/promote-admin",
                        ControllerTypeName = "RolesController",
                        ActionMethodName = "PromoteAdmin"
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

        MSecurityFinding finding = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC202 && f.EndpointId == "POST /api/v1/roles/promote-admin");
        Assert.Equal(MSecuritySeverity.High, finding.Severity);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("HTTP 500", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("bypassed HTTP 401/403", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("DbWrites=0 substantive", finding.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("DbWriteConfirmed", finding.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wave11_DbCommandTaintInterceptor_RecordsReportedRowsAffected_OnNonQueryExecuted()
    {
        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        SecurityProbeCaptureContext captureContext = new();
        DbCommandTaintInterceptor interceptor = new(captureContext);
        AmbientTenantHolder tenantHolder = new();

        DbContextOptions<FilteredIdentityDbContext> dbOptions = new DbContextOptionsBuilder<FilteredIdentityDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;

        await using FilteredIdentityDbContext db = new(dbOptions, tenantHolder);
        await db.Database.EnsureCreatedAsync();

        db.Roles.Add(new MRole { EntityId = Guid.NewGuid(), TenantId = "tenant-a", Name = "RoleOne" });
        db.Roles.Add(new MRole { EntityId = Guid.NewGuid(), TenantId = "tenant-a", Name = "RoleTwo" });
        await db.SaveChangesAsync();

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "PUT /api/v1/roles",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/roles"
            }
        };

        using SecurityProbeCaptureScope scope = captureContext.BeginScope(endpoint, SecurityPersonaKind.InsufficientPermissionOrRole);

        int syncRows = db.Database.ExecuteSqlRaw("UPDATE \"Roles\" SET \"Name\" = 'UpdatedOne' WHERE \"Id\" = 1");
        int asyncRows = await db.Database.ExecuteSqlRawAsync("UPDATE \"Roles\" SET \"Name\" = 'UpdatedAll'");

        Assert.Equal(1, syncRows);
        Assert.Equal(2, asyncRows);
        Assert.Equal(3, scope.ReportedRowsAffected);
        Assert.Equal(2, scope.ExecutedWriteSqlCommands.Count);

        // Verify 2-arg RecordSqlCommand overload preserves backward compatibility without altering ReportedRowsAffected.
        scope.RecordSqlCommand("UPDATE \"Roles\" SET \"Name\" = 'Compat'", isWriteCommand: true);
        Assert.Equal(3, scope.ReportedRowsAffected);
        Assert.Equal(3, scope.ExecutedWriteSqlCommands.Count);
    }

    private sealed class Wave11UpdateUserModel
    {
        public long Id { get; set; }
        public Guid UserGuid { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Surname { get; set; } = string.Empty;
        public string PhoneNumber { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    private sealed class Wave11User
    {
        public long Id { get; set; }
        public Guid EntityId { get; set; }
        public Guid UserGuid { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Surname { get; set; } = string.Empty;
        public string PhoneNumber { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave11UserProfileDbContext(
        DbContextOptions<Wave11UserProfileDbContext> options,
        AmbientTenantHolder tenantHolder) : DbContext(options)
    {
        private readonly AmbientTenantHolder _tenantHolder = tenantHolder;

        public DbSet<Wave11User> MUsers => Set<Wave11User>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Wave11User>(b =>
            {
                b.ToTable("MUsers");
                b.HasKey(static u => u.Id);
                b.HasQueryFilter(u => u.TenantId == _tenantHolder.CurrentTenantId && !u.IsDeleted);
            });
        }
    }

    private sealed class UpdateRoleRequestModel
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsStatic { get; set; }
        public bool IsDefault { get; set; }
    }

    private sealed class MUserModel
    {
        public long Id { get; set; }
        public Guid UserGuid { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    private sealed class AssignPermissionRequestModel
    {
        public Guid RoleId { get; set; }
        public Guid PermissionId { get; set; }
    }

    private sealed class AppRole
    {
        public long Id { get; set; }
        public Guid EntityId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class AppUser
    {
        public long Id { get; set; }
        public Guid EntityId { get; set; }
        public Guid UserGuid { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class AppPermission
    {
        public long Id { get; set; }
        public Guid EntityId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class AppRolePermission
    {
        public long Id { get; set; }
        public Guid RoleId { get; set; }
        public Guid PermissionId { get; set; }
    }

    private sealed class PermissionAuditLog
    {
        public long Id { get; set; }
        public string Action { get; set; } = string.Empty;
        public Guid TargetId { get; set; }
    }

    private sealed class Wave10IdentityDbContext(
        DbContextOptions<Wave10IdentityDbContext> options,
        AmbientTenantHolder tenantHolder) : DbContext(options)
    {
        private readonly AmbientTenantHolder _tenantHolder = tenantHolder;

        public DbSet<AppRole> MRoles => Set<AppRole>();
        public DbSet<AppUser> MUsers => Set<AppUser>();
        public DbSet<AppPermission> MPermissions => Set<AppPermission>();
        public DbSet<AppRolePermission> MRolePermissions => Set<AppRolePermission>();
        public DbSet<PermissionAuditLog> MPermissionAuditLogs => Set<PermissionAuditLog>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<AppRole>(b =>
            {
                b.ToTable("MRoles");
                b.HasKey(static r => r.Id);
                b.HasQueryFilter(r => r.TenantId == _tenantHolder.CurrentTenantId && !r.IsDeleted);
            });

            modelBuilder.Entity<AppUser>(b =>
            {
                b.ToTable("MUsers");
                b.HasKey(static u => u.Id);
                b.HasQueryFilter(u => u.TenantId == _tenantHolder.CurrentTenantId && !u.IsDeleted);
            });

            modelBuilder.Entity<AppPermission>(b =>
            {
                b.ToTable("MPermissions");
                b.HasKey(static p => p.Id);
                b.HasQueryFilter(p => p.TenantId == _tenantHolder.CurrentTenantId && !p.IsDeleted);
            });

            modelBuilder.Entity<AppRolePermission>(b =>
            {
                b.ToTable("MRolePermissions");
                b.HasKey(static rp => rp.Id);
            });

            modelBuilder.Entity<PermissionAuditLog>(b =>
            {
                b.ToTable("MPermissionAuditLogs");
                b.HasKey(static l => l.Id);
            });
        }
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
