using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class CustomAuthAdapterEnterpriseTests
{
    private const string JwtSigningSecret = "SingleTenantCustomAdapterJwtSigningSecretKey_2026!";
    private const string JwtIssuer = "custom-adapter-test-issuer";
    private const string JwtAudience = "custom-adapter-test-audience";

    [Fact]
    public async Task CookieSessionHost_Vulnerable_SkipsInapplicablePersonas_AndDetectsBflaIntraTenantBolaAndInsecureCookie()
    {
        InMemoryCookieSessionStore sessionStore = new();
        CookieSessionAuthAdapter adapter = new(sessionStore);

        await using CookieSessionTestHarness harness = await CookieSessionTestHarness.StartAsync(
            sessionStore: sessionStore,
            adapter: adapter,
            mapEndpoints: app =>
            {
                // Public login endpoint sets session cookie WITHOUT HttpOnly -> MSEC101 (CWE-1004).
                app.MapPost("/api/login", (HttpContext http) =>
                {
                    string sid = sessionStore.CreateSession("user-a", ["Admin"]);
                    http.Response.Headers.Append("Set-Cookie", $"sid={sid}; Path=/; SameSite=Lax");
                    return Results.Ok(new { authenticated = true });
                });

                // Authenticated producer POST creates an owner-scoped note.
                app.MapPost("/api/notes", async (HttpContext http, CreateNoteDto dto, CookieHostDbContext db) =>
                {
                    if (!TryAuthenticateCookie(http, sessionStore, out CookieSession session))
                    {
                        return Results.Unauthorized();
                    }

                    NoteEntity note = new()
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        CreatorUserId = session.UserId,
                        Title = dto.Title,
                        IsDeleted = false
                    };
                    db.Notes.Add(note);
                    await db.SaveChangesAsync();
                    return Results.Created($"/api/notes/{note.Id}", new { id = note.Id, title = note.Title });
                });

                // Vulnerable to Intra-Tenant BOLA: checks cookie auth, forgets CreatorUserId ownership check -> MSEC103.
                app.MapGet("/api/notes/{id}", async (string id, HttpContext http, CookieHostDbContext db) =>
                {
                    if (!TryAuthenticateCookie(http, sessionStore, out _))
                    {
                        return Results.Unauthorized();
                    }

                    NoteEntity? note = await db.Notes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted);
                    return note is null
                        ? Results.NotFound()
                        : Results.Ok(new { id = note.Id, title = note.Title, owner = note.CreatorUserId });
                });

                // Vulnerable to BFLA: checks cookie auth, forgets Admin role check -> MSEC102.
                app.MapPost("/api/admin/rotate-keys", (HttpContext http) =>
                {
                    if (!TryAuthenticateCookie(http, sessionStore, out _))
                    {
                        return Results.Unauthorized();
                    }

                    return Results.Ok(new { rotated = true });
                });
            });

        MApiSecurityGraph graph = BuildCookieSessionGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        // Inapplicable JWT alg:none and TenantHeaderClaimMismatch personas are cleanly skipped (never sent, 0 false positives).
        Assert.DoesNotContain(SecurityPersonaDescriptor.TamperedAlgorithm, adapter.AuthenticatedPersonas);
        Assert.DoesNotContain(SecurityPersonaDescriptor.TenantHeaderClaimMismatch, adapter.AuthenticatedPersonas);
        Assert.DoesNotContain(SecurityPersonaDescriptor.CrossTenantAttacker, adapter.AuthenticatedPersonas);
        Assert.DoesNotContain(result.Findings, f => f.Message.Contains("TamperedAlgorithm", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Findings, f => f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Findings, f => f.Message.Contains("ExpiredToken", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Findings, f => f.Message.Contains("RevokedToken", StringComparison.Ordinal));

        // Real BFLA (MSEC102) detected.
        Assert.Contains(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC102 &&
            f.EndpointId == "POST /api/admin/rotate-keys" &&
            f.IsRuntimeFinding);

        // Real Intra-Tenant Owner BOLA (MSEC103) detected.
        Assert.Contains(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC103 &&
            f.EndpointId == "GET /api/notes/{id}" &&
            f.IsRuntimeFinding);

        // Missing HttpOnly cookie flag (MSEC101 / CWE-1004 / High) detected.
        MSecurityFinding cookieFinding = Assert.Single(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC101 &&
            f.CweId == "CWE-1004");
        Assert.Equal(MSecuritySeverity.High, cookieFinding.Severity);
        Assert.True(cookieFinding.IsRuntimeFinding);
        Assert.Equal("POST /api/login", cookieFinding.EndpointId);
    }

    [Fact]
    public async Task CookieSessionHost_Hardened_ProducesZeroBlockingFindings()
    {
        InMemoryCookieSessionStore sessionStore = new();
        CookieSessionAuthAdapter adapter = new(sessionStore);

        await using CookieSessionTestHarness harness = await CookieSessionTestHarness.StartAsync(
            sessionStore: sessionStore,
            adapter: adapter,
            mapEndpoints: app =>
            {
                // Hardened login cookie includes HttpOnly, Secure, and SameSite=Strict.
                app.MapPost("/api/login", (HttpContext http) =>
                {
                    string sid = sessionStore.CreateSession("user-a", ["Admin"]);
                    http.Response.Headers.Append("Set-Cookie", $"sid={sid}; Path=/; HttpOnly; Secure; SameSite=Strict");
                    return Results.Ok(new { authenticated = true });
                });

                app.MapPost("/api/notes", async (HttpContext http, CreateNoteDto dto, CookieHostDbContext db) =>
                {
                    if (!TryAuthenticateCookie(http, sessionStore, out CookieSession session))
                    {
                        return Results.Unauthorized();
                    }

                    NoteEntity note = new()
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        CreatorUserId = session.UserId,
                        Title = dto.Title,
                        IsDeleted = false
                    };
                    db.Notes.Add(note);
                    await db.SaveChangesAsync();
                    return Results.Created($"/api/notes/{note.Id}", new { id = note.Id, title = note.Title });
                });

                // Hardened: enforces strict CreatorUserId ownership check.
                app.MapGet("/api/notes/{id}", async (string id, HttpContext http, CookieHostDbContext db) =>
                {
                    if (!TryAuthenticateCookie(http, sessionStore, out CookieSession session))
                    {
                        return Results.Unauthorized();
                    }

                    NoteEntity? note = await db.Notes
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x => x.Id == id && x.CreatorUserId == session.UserId && !x.IsDeleted);
                    return note is null
                        ? Results.NotFound()
                        : Results.Ok(new { id = note.Id, title = note.Title });
                });

                // Hardened: enforces Admin role check.
                app.MapPost("/api/admin/rotate-keys", (HttpContext http) =>
                {
                    if (!TryAuthenticateCookie(http, sessionStore, out CookieSession session))
                    {
                        return Results.Unauthorized();
                    }

                    if (!session.Roles.Contains("Admin", StringComparer.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { rotated = true });
                });
            });

        MApiSecurityGraph graph = BuildCookieSessionGraph();
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.Empty(result.Findings);
        Assert.True(result.PersonaProbesExecuted > 0);
        Assert.DoesNotContain(SecurityPersonaDescriptor.TamperedAlgorithm, adapter.AuthenticatedPersonas);
        Assert.DoesNotContain(SecurityPersonaDescriptor.TenantHeaderClaimMismatch, adapter.AuthenticatedPersonas);
    }

    [Fact]
    public async Task SingleTenantProfile_SkipsTenantMismatchAndCrossTenant_WhileRetainingBrokenAuthBflaOwnerBolaMassAssignmentAndIast()
    {
        ConcurrentBag<string> observedTenantHeaders = [];

        await using SingleTenantJwtTestHarness harness = await SingleTenantJwtTestHarness.StartAsync(
            configureOptions: opts =>
            {
                opts.AuditProfile = SecurityAuditProfile.SingleTenant;
                opts.EmitMuonroiPermissionBitmask = false;
            },
            mapEndpoints: app =>
            {
                // Deliberately ignores X-Tenant-Id completely (standard single-tenant app).
                // 1. Broken Auth endpoint: forgets authentication check -> MSEC101 (Anonymous/Expired/Tampered, NOT TenantHeaderClaimMismatch).
                app.MapGet("/api/single/broken-auth", (HttpContext http) =>
                {
                    if (http.Request.Headers.TryGetValue("X-Tenant-Id", out var tenantValues))
                    {
                        string? headerTenant = tenantValues.FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(headerTenant))
                        {
                            observedTenantHeaders.Add(headerTenant);
                        }
                    }

                    return Results.Ok(new { open = true });
                });

                // 2. BFLA endpoint: requires auth, forgets Admin role check -> MSEC102.
                app.MapPost("/api/single/admin/action", (HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    return Results.Ok(new { executed = true });
                });

                // 3. Mass Assignment endpoint: binds NoteEntity directly so IsDeleted/CreatorUserId persist -> MSEC104.
                app.MapPost("/api/single/notes", async (HttpContext http, NoteEntity boundNote, CookieHostDbContext db) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    boundNote.Id = Guid.NewGuid().ToString("N");
                    if (string.IsNullOrWhiteSpace(boundNote.CreatorUserId))
                    {
                        boundNote.CreatorUserId = http.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value ?? "user-a";
                    }

                    db.Notes.Add(boundNote);
                    await db.SaveChangesAsync();
                    return Results.Created($"/api/single/notes/{boundNote.Id}", new { id = boundNote.Id });
                });

                // 4. Owner-scoped GET vulnerable to Intra-Tenant BOLA (MSEC103) + raw SQL IAST taint (MSEC105).
                app.MapGet("/api/single/notes/{id}", async (string id, string? filter, HttpContext http, CookieHostDbContext db) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    if (!string.IsNullOrWhiteSpace(filter))
                    {
                        string rawSql = $"SELECT Id, CreatorUserId, Title, IsDeleted FROM Notes WHERE Title = '{filter}'";
                        List<NoteEntity> matched = await db.Notes.FromSqlRaw(rawSql).AsNoTracking().ToListAsync();
                        return Results.Ok(matched.Select(static x => new { x.Id, x.Title }));
                    }

                    NoteEntity? note = await db.Notes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted);
                    return note is null
                        ? Results.NotFound()
                        : Results.Ok(new { id = note.Id, title = note.Title });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SingleTenantVulnerableApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/single/broken-auth",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/single/broken-auth" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/single/admin/action",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/single/admin/action" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, Roles = ["Admin"], RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/single/notes",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/single/notes",
                        RequestBodyTypeName = typeof(NoteEntity).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        MappedEntityTypeName = typeof(NoteEntity).FullName
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/single/notes/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/single/notes/{id}",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "filter",
                                Source = "Query",
                                TypeName = typeof(string).FullName ?? "System.String",
                                IsOptional = true
                            }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = true,
                        OwnerPropertyName = "CreatorUserId",
                        OwnerRouteParameterName = "id"
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        MappedEntityTypeName = typeof(NoteEntity).FullName
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        // Multi-tenant personas were skipped cleanly.
        Assert.DoesNotContain("tenant-b", observedTenantHeaders);
        Assert.DoesNotContain(result.Findings, f => f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Findings, f => f.Message.Contains("Cross-Tenant BOLA", StringComparison.Ordinal));

        // All 5 single-tenant checks still ran and detected real defects.
        Assert.Contains(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC101 &&
            f.EndpointId == "GET /api/single/broken-auth" &&
            f.Message.Contains("Anonymous", StringComparison.Ordinal));
        Assert.Contains(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC102 &&
            f.EndpointId == "POST /api/single/admin/action");
        Assert.Contains(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC103 &&
            f.EndpointId == "GET /api/single/notes/{id}" &&
            f.Message.Contains("Intra-Tenant Owner BOLA", StringComparison.Ordinal));
        Assert.Contains(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC104 &&
            f.EndpointId == "POST /api/single/notes");
        Assert.Contains(result.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC105 &&
            f.EndpointId == "GET /api/single/notes/{id}");
    }

    [Fact]
    public async Task SingleTenantProfile_HardenedHostIgnoringTenantHeader_PassesWithZeroFindings()
    {
        await using SingleTenantJwtTestHarness harness = await SingleTenantJwtTestHarness.StartAsync(
            configureOptions: opts =>
            {
                opts.AuditProfile = SecurityAuditProfile.SingleTenant;
                opts.EmitMuonroiPermissionBitmask = false;
            },
            mapEndpoints: app =>
            {
                // Completely ignores X-Tenant-Id header — valid in SingleTenant mode!
                app.MapGet("/api/single/secure/{id}", (string id, HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    string? sub = http.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
                    if (!string.Equals(sub, "user-a", StringComparison.Ordinal))
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok(new { id, owner = sub });
                });
            },
            configureServices: services =>
            {
                services.AddSingleton<ISecurityDataSeeder>(new StaticSeeder("/api/single/secure", "item-1"));
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SingleTenantHardenedApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/single/secure/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/single/secure/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = true
                    }
                }
            ]
        };

        // Also exercise resolving AuditProfile via hostContext.Properties when options remain default or explicit.
        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);
        Assert.Empty(result.Findings);
        Assert.True(result.PersonaProbesExecuted > 0);
    }

    [Fact]
    public async Task CustomJwtClaimMapping_EmitsConfiguredTenantRolePermissionClaims_AndSuppressesBitmaskWhenDisabled()
    {
        ServiceCollection services = new();
        SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes(JwtSigningSecret));
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = JwtIssuer,
                    ValidateAudience = true,
                    ValidAudience = JwtAudience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = key,
                    ValidateLifetime = true
                };
            });

        await using ServiceProvider sp = services.BuildServiceProvider();

        EnterpriseSecurityAuditOptions customOptions = new()
        {
            TenantHeaderName = "X-Org-Id",
            CustomTenantClaimType = "org_id",
            CustomRoleClaimType = "groups",
            CustomPermissionClaimType = "scope",
            EmitMuonroiPermissionBitmask = false,
            AuditProfile = SecurityAuditProfile.StandardAspNetCore
        };

        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(customOptions));
        Assert.Equal("MuonroiJwtBearer", minter.SchemeName);

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/billing/invoices",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/billing/invoices"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                Roles = ["PlatformAdmin"],
                Permissions =
                [
                    new MPermissionRequirementDescriptor
                    {
                        PermissionName = "Billing.Write",
                        BitmaskValue = 4
                    }
                ]
            }
        };

        SecurityAuthEnvelope ownerEnvelope = await minter.AuthenticateAsync(new SecurityPersonaAuthRequest
        {
            Persona = SecurityPersonaDescriptor.AuthorizedOwner,
            Endpoint = endpoint,
            HostServices = sp,
            TenantId = "tenant-a",
            HeaderTenantId = "tenant-a",
            UserId = "user-a"
        });

        Assert.True(ownerEnvelope.IsSupported);
        Assert.Equal("X-Org-Id", ownerEnvelope.TenantHeaderName);
        Assert.Equal("tenant-a", ownerEnvelope.TenantHeaderValue);
        Assert.NotNull(ownerEnvelope.BearerToken);

        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/billing/invoices");
        ownerEnvelope.ApplyTo(req);
        Assert.True(req.Headers.TryGetValues("X-Org-Id", out IEnumerable<string>? orgHeaderValues));
        Assert.Equal("tenant-a", Assert.Single(orgHeaderValues));
        Assert.False(req.Headers.Contains("X-Tenant-Id"));

        JwtSecurityToken ownerJwt = new JwtSecurityTokenHandler().ReadJwtToken(ownerEnvelope.BearerToken);
        Assert.Contains(ownerJwt.Claims, c => c.Type == "org_id" && c.Value == "tenant-a");
        Assert.Contains(ownerJwt.Claims, c => c.Type == "groups" && c.Value == "PlatformAdmin");
        Assert.Contains(ownerJwt.Claims, c => c.Type == "scope" && c.Value == "Billing.Write");
        Assert.DoesNotContain(ownerJwt.Claims, c => c.Type == ClaimConstants.Permission);

        // Verify PersonaAuthMaterial.ApplyTo also honors TenantHeaderName directly for backward compatibility.
        PersonaAuthMaterial directMaterial = minter.Mint(SecurityPersonaKind.AuthorizedOwner, endpoint, sp);
        using HttpRequestMessage directReq = new(HttpMethod.Post, "/api/v1/billing/invoices");
        directMaterial.ApplyTo(directReq);
        Assert.True(directReq.Headers.TryGetValues("X-Org-Id", out IEnumerable<string>? directOrgValues));
        Assert.Equal("tenant-a", Assert.Single(directOrgValues));
        Assert.False(directReq.Headers.Contains("X-Tenant-Id"));

        // Verify SingleTenant profile disables TenantHeaderClaimMismatch and CrossTenantAttacker on PersonaTokenMinter.
        PersonaTokenMinter singleTenantMinter = new(Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
        {
            AuditProfile = SecurityAuditProfile.SingleTenant
        }));

        Assert.False(singleTenantMinter.SupportsPersona(SecurityPersonaDescriptor.TenantHeaderClaimMismatch));
        Assert.False(singleTenantMinter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker));
        Assert.True(singleTenantMinter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner));

        SecurityAuthEnvelope unsupportedEnvelope = await singleTenantMinter.AuthenticateAsync(new SecurityPersonaAuthRequest
        {
            Persona = SecurityPersonaDescriptor.CrossTenantAttacker,
            Endpoint = endpoint,
            HostServices = sp,
            TenantId = "tenant-b",
            HeaderTenantId = "tenant-b",
            UserId = "user-b"
        });
        Assert.False(unsupportedEnvelope.IsSupported);
        Assert.False(string.IsNullOrWhiteSpace(unsupportedEnvelope.UnsupportedReason));
    }

    private static MApiSecurityGraph BuildCookieSessionGraph() => new()
    {
        ApplicationName = "CookieSessionApi",
        Endpoints =
        [
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/login",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/login"
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAllowAnonymous = true,
                    RequiresTenantIsolation = false
                }
            },
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/notes",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/notes",
                    RequestBodyTypeName = typeof(CreateNoteDto).FullName
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true
                },
                ValidationAndStorage = new MValidationAndStorageMetadata
                {
                    MappedEntityTypeName = typeof(NoteEntity).FullName
                }
            },
            new MApiSecurityEndpointNode
            {
                EndpointId = "GET /api/notes/{id}",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "GET",
                    RouteTemplate = "/api/notes/{id}"
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    RequiresTenantIsolation = true,
                    IsOwnerScoped = true,
                    OwnerPropertyName = "CreatorUserId",
                    OwnerRouteParameterName = "id"
                },
                ValidationAndStorage = new MValidationAndStorageMetadata
                {
                    MappedEntityTypeName = typeof(NoteEntity).FullName
                }
            },
            new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/admin/rotate-keys",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/admin/rotate-keys"
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    Roles = ["Admin"],
                    RequiresTenantIsolation = true
                }
            }
        ]
    };

    private static bool TryAuthenticateCookie(
        HttpContext http,
        InMemoryCookieSessionStore sessionStore,
        out CookieSession session)
    {
        if (http.Request.Cookies.TryGetValue("sid", out string? sid) &&
            !string.IsNullOrWhiteSpace(sid) &&
            sessionStore.TryValidate(sid, out CookieSession? found) &&
            found is not null)
        {
            session = found;
            return true;
        }

        session = new CookieSession(string.Empty, [], IsExpired: true, IsRevoked: true);
        return false;
    }

    public sealed class CreateNoteDto
    {
        public string Title { get; set; } = string.Empty;
    }

    public sealed class NoteEntity
    {
        public string Id { get; set; } = string.Empty;

        public string CreatorUserId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public bool IsDeleted { get; set; }
    }

    public sealed class CookieHostDbContext(DbContextOptions<CookieHostDbContext> options) : DbContext(options)
    {
        public DbSet<NoteEntity> Notes => Set<NoteEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<NoteEntity>(b =>
            {
                b.HasKey(x => x.Id);
                b.HasQueryFilter(x => !x.IsDeleted);
            });
        }
    }

    private sealed record CookieSession(
        string UserId,
        IReadOnlyList<string> Roles,
        bool IsExpired,
        bool IsRevoked);

    private sealed class InMemoryCookieSessionStore
    {
        private readonly ConcurrentDictionary<string, CookieSession> _sessions = new(StringComparer.Ordinal);

        public string CreateSession(string userId, IReadOnlyList<string> roles, bool isExpired = false, bool isRevoked = false)
        {
            string sid = Guid.NewGuid().ToString("N");
            _sessions[sid] = new CookieSession(userId, roles, isExpired, isRevoked);
            return sid;
        }

        public bool TryValidate(string sid, out CookieSession? session)
        {
            if (_sessions.TryGetValue(sid, out CookieSession? found) && !found.IsExpired && !found.IsRevoked)
            {
                session = found;
                return true;
            }

            session = null;
            return false;
        }
    }

    private sealed class CookieSessionAuthAdapter(InMemoryCookieSessionStore sessionStore) : ISecurityAuthAdapter
    {
        public ConcurrentBag<SecurityPersonaDescriptor> AuthenticatedPersonas { get; } = [];

        public string SchemeName => "CookieSession";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is not (SecurityPersonaDescriptor.TamperedAlgorithm
                or SecurityPersonaDescriptor.TenantHeaderClaimMismatch
                or SecurityPersonaDescriptor.CrossTenantAttacker);

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            AuthenticatedPersonas.Add(request.Persona);

            if (!SupportsPersona(request.Persona))
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                    request.Persona,
                    $"CookieSession does not support {request.Persona}."));
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            string sid = request.Persona switch
            {
                SecurityPersonaDescriptor.ExpiredToken => sessionStore.CreateSession(request.UserId, ["Admin"], isExpired: true),
                SecurityPersonaDescriptor.RevokedToken => sessionStore.CreateSession(request.UserId, ["Admin"], isRevoked: true),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => sessionStore.CreateSession(request.UserId, ["Member"]),
                SecurityPersonaDescriptor.IntraTenantNonOwner => sessionStore.CreateSession(request.UserId, ["Admin"]),
                _ => sessionStore.CreateSession(request.UserId, ["Admin"])
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                Cookies = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sid"] = sid
                },
                TokenIdentifier = sid,
                SubjectUserId = request.UserId,
                RevocationRegisteredInStore = request.Persona == SecurityPersonaDescriptor.RevokedToken
            });
        }
    }

    private sealed class StaticSeeder(string key, string entityId) : ISecurityDataSeeder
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

    private sealed class CookieSessionTestHarness : IAsyncDisposable, ISecurityTestHostContext
    {
        private readonly WebApplication _app;
        private readonly SqliteConnection _sqlite;

        private CookieSessionTestHarness(WebApplication app, SqliteConnection sqlite)
        {
            _app = app;
            _sqlite = sqlite;
        }

        public IServiceProvider Services => _app.Services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<CookieSessionTestHarness> StartAsync(
            InMemoryCookieSessionStore sessionStore,
            ISecurityAuthAdapter adapter,
            Action<WebApplication> mapEndpoints)
        {
            SqliteConnection sqlite = new("DataSource=:memory:");
            await sqlite.OpenAsync();

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();

            builder.Services.AddSingleton(sessionStore);
            builder.Services.AddSingleton<ISecurityAuthAdapter>(adapter);
            builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
                LicenseTier.Enterprise,
                [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));
            builder.Services.AddDbContext<CookieHostDbContext>(o => o.UseSqlite(sqlite));

            // Registered AFTER custom ISecurityAuthAdapter so TryAddSingleton preserves the host adapter.
            builder.Services.AddMuonroiSecurityTestingEnterprise(opts =>
            {
                opts.ExportComplianceEvidencePack = false;
                opts.AuditProfile = SecurityAuditProfile.StandardAspNetCore;
            });

            WebApplication app = builder.Build();
            mapEndpoints(app);
            await app.StartAsync();

            await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
            {
                CookieHostDbContext db = scope.ServiceProvider.GetRequiredService<CookieHostDbContext>();
                await db.Database.EnsureCreatedAsync();
            }

            return new CookieSessionTestHarness(app, sqlite);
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
            await _sqlite.DisposeAsync();
        }
    }

    private sealed class SingleTenantJwtTestHarness : IAsyncDisposable, ISecurityTestHostContext
    {
        private readonly WebApplication _app;
        private readonly SqliteConnection _sqlite;

        private SingleTenantJwtTestHarness(WebApplication app, SqliteConnection sqlite)
        {
            _app = app;
            _sqlite = sqlite;
        }

        public IServiceProvider Services => _app.Services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<SingleTenantJwtTestHarness> StartAsync(
            Action<WebApplication> mapEndpoints,
            Action<EnterpriseSecurityAuditOptions>? configureOptions = null,
            Action<IServiceCollection>? configureServices = null)
        {
            SqliteConnection sqlite = new("DataSource=:memory:");
            await sqlite.OpenAsync();

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();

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
                        ClockSkew = TimeSpan.Zero
                    };
                });

            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
                LicenseTier.Enterprise,
                [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));
            builder.Services.AddDbContext<CookieHostDbContext>(o => o.UseSqlite(sqlite));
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

            await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
            {
                CookieHostDbContext db = scope.ServiceProvider.GetRequiredService<CookieHostDbContext>();
                await db.Database.EnsureCreatedAsync();
            }

            return new SingleTenantJwtTestHarness(app, sqlite);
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
            await _sqlite.DisposeAsync();
        }
    }
}
