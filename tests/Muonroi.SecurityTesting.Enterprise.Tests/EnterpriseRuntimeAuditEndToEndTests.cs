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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Auth.Jwt;
using Muonroi.BackgroundJobs.Abstractions;
using Muonroi.Core.Abstractions.Constants;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.Logging.Abstractions;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.Iast;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class EnterpriseRuntimeAuditEndToEndTests
{
    private const string JwtSigningSecret = "EnterpriseIntegrationTestJwtSigningSecretKey_2026!";
    private const string JwtIssuer = "muonroi-enterprise-test";
    private const string JwtAudience = "muonroi-enterprise-test";

    [Fact]
    public async Task WellSecuredCrudApplication_ProducesZeroFindings_AndExportsValidEvidencePack()
    {
        string evidenceDir = Path.Combine(Path.GetTempPath(), $"muonroi-e2e-clean-{Guid.NewGuid():N}");
        try
        {
            await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
                configureOptions: opts =>
                {
                    opts.ExportComplianceEvidencePack = true;
                    opts.EvidenceOutputDirectory = evidenceDir;
                },
                mapEndpoints: app =>
                {
                    app.MapPost("/api/v1/invoices", async (
                        HttpContext http,
                        CreateInvoiceSafeDto dto,
                        AuditTestDbContext db) =>
                    {
                        IResult? authFailure = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 1);
                        if (authFailure is not null)
                        {
                            return authFailure;
                        }

                        string tenantId = GetClaimTenant(http);
                        string userId = GetClaimUserId(http);

                        InvoiceEntity entity = new()
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            TenantId = tenantId,
                            CreatorUserId = userId,
                            Title = dto.Title,
                            ApiSecret = dto.ApiSecret,
                            IsDeleted = false
                        };

                        db.Invoices.Add(entity);
                        await db.SaveChangesAsync();

                        // Safe redacted response: never echoes [MTraceSensitive] ApiSecret.
                        return Results.Created($"/api/v1/invoices/{entity.Id}", new { id = entity.Id, title = entity.Title });
                    });

                    app.MapGet("/api/v1/invoices/{id}", async (
                        string id,
                        string? search,
                        HttpContext http,
                        AuditTestDbContext db) =>
                    {
                        IResult? authFailure = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 1);
                        if (authFailure is not null)
                        {
                            return authFailure;
                        }

                        string tenantId = GetClaimTenant(http);
                        string userId = GetClaimUserId(http);

                        // Parameterized query + strict tenant & owner isolation.
                        IQueryable<InvoiceEntity> query = db.Invoices
                            .AsNoTracking()
                            .Where(x => x.Id == id && x.TenantId == tenantId && x.CreatorUserId == userId && !x.IsDeleted);

                        if (!string.IsNullOrWhiteSpace(search))
                        {
                            query = query.Where(x => x.Title.Contains(search));
                        }

                        InvoiceEntity? found = await query.FirstOrDefaultAsync();
                        return found is null
                            ? Results.NotFound()
                            : Results.Ok(new { id = found.Id, title = found.Title, secretRedacted = "***" });
                    });
                });

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "SecureInvoicesApi",
                Endpoints =
                [
                    BuildPostInvoiceNode(requestType: typeof(CreateInvoiceSafeDto)),
                    BuildGetInvoiceNode(isOwnerScoped: true, includeSearchQuery: true)
                ]
            };

            MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

            Assert.Empty(result.Findings);
            Assert.True(result.PersonaProbesExecuted > 0);
            Assert.True(result.IastProbesExecuted > 0);
            Assert.NotNull(result.EvidencePackFilePath);
            Assert.True(SecurityComplianceEvidenceExporter.VerifyEvidencePack(result.EvidencePackFilePath, out string? error), error);
        }
        finally
        {
            if (Directory.Exists(evidenceDir))
            {
                Directory.Delete(evidenceDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BrokenAuthentication_AcceptingExpiredMismatchOrRevokedTokens_EmitsMSEC101()
    {
        await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
            allowExpiredTokens: true,
            mapEndpoints: app =>
            {
                // Vulnerable: accepts expired tokens (via JwtBearer ValidateLifetime=false), trusts spoofed X-Tenant-Id header over JWT claim, and ignores ITokenRevocationStore.
                app.MapGet("/api/v1/profile", (HttpContext http) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                    {
                        return Results.Unauthorized();
                    }

                    string resolvedTenant = http.Request.Headers["X-Tenant-Id"].FirstOrDefault() ?? GetClaimTenant(http);
                    return Results.Ok(new { sub = GetClaimUserId(http), tenant = resolvedTenant });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "WeakAuthApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/profile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/profile",
                        ControllerTypeName = "ProfileController",
                        ActionMethodName = "GetProfile"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        List<MSecurityFinding> msec101 = [.. result.Findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC101)];
        Assert.NotEmpty(msec101);
        Assert.Contains(msec101, f => f.Message.Contains("ExpiredToken", StringComparison.Ordinal));
        Assert.Contains(msec101, f => f.Message.Contains("RevokedToken", StringComparison.Ordinal));
        Assert.Contains(msec101, f => f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
        Assert.All(msec101, f =>
        {
            Assert.Equal(MSecuritySeverity.Critical, f.Severity);
            Assert.Equal("API2:2023", f.OwaspApiCategory);
            Assert.Equal("A07:2025", f.OwaspTop10Category);
            Assert.Equal("CWE-287", f.CweId);
        });
    }

    [Fact]
    public async Task Bfla_MissingPermissionCheckOrLeakingMessageAndJobBefore403_EmitsMSEC102()
    {
        await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Endpoint 1: Completely forgets to verify permission bit 4.
                app.MapPost("/api/v1/admin/approve", (HttpContext http) =>
                {
                    IResult? authFailure = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    return authFailure ?? Results.Ok(new { approved = true });
                });

                // Endpoint 2: Returns 403 Forbidden with muonroi-causal-chain header, AFTER publishing a message & scheduling a job!
                app.MapPost("/api/v1/admin/payout", async (
                    HttpContext http,
                    IEnumerable<IMessageRouter<PayoutTriggeredEvent>> routers,
                    IBackgroundJobScheduler jobScheduler) =>
                {
                    IResult? authFailure = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (authFailure is not null)
                    {
                        return authFailure;
                    }

                    // BUG: Publishes domain message and schedules background job BEFORE checking permission bit 8!
                    foreach (IMessageRouter<PayoutTriggeredEvent> router in routers)
                    {
                        await router.RouteAsync(new PayoutTriggeredEvent("acc-99", 5000m), null!);
                    }

                    jobScheduler.Enqueue<IPayoutWorker>(w => w.ExecutePayoutAsync("acc-99"));

                    if (!HasPermissionBit(http, 8))
                    {
                        MCausalChain chain = new()
                        {
                            OriginService = "AdminBflaApi",
                            OriginErrorCode = "AUTHZ_FORBIDDEN",
                            OriginLayer = MExceptionLayer.Application,
                            OriginMessage = "Missing Payout permission",
                            Timestamp = DateTimeOffset.UtcNow
                        };
                        http.Response.Headers["muonroi-causal-chain"] = MCausalChain.Serialize(chain);
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    return Results.Ok();
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "AdminBflaApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/admin/approve",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/admin/approve" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Permissions = [new MPermissionRequirementDescriptor { PermissionName = "Admin.Approve", BitmaskValue = 4 }]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/admin/payout",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/admin/payout" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Permissions = [new MPermissionRequirementDescriptor { PermissionName = "Admin.Payout", BitmaskValue = 8 }]
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        List<MSecurityFinding> msec102 = [.. result.Findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC102)];
        Assert.Equal(2, msec102.Count);
        Assert.Contains(msec102, f => f.EndpointId == "POST /api/v1/admin/approve");
        Assert.Contains(msec102, f =>
            f.EndpointId == "POST /api/v1/admin/payout" &&
            f.Evidence is not null &&
            f.Evidence.Contains("MessagesPublished=1", StringComparison.Ordinal) &&
            f.Evidence.Contains("JobsScheduled=1", StringComparison.Ordinal) &&
            f.Evidence.Contains("CausalLayer=Application", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Bola_DetectsCrossTenantAndOwnerScopedIntraTenant_WithZeroFalsePositiveOnTenantSharedEndpoint()
    {
        await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
            configureServices: services =>
            {
                services.AddScoped<ISecurityDataSeeder, CustomDocumentSeeder>();
            },
            mapEndpoints: app =>
            {
                // Producer POST for orders (no custom seeder -> exercises automatic POST entity harvesting).
                app.MapPost("/api/v1/orders", async (HttpContext http, CreateInvoiceSafeDto dto, AuditTestDbContext db) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    InvoiceEntity entity = new()
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        TenantId = GetClaimTenant(http),
                        CreatorUserId = GetClaimUserId(http),
                        Title = dto.Title
                    };
                    db.Invoices.Add(entity);
                    await db.SaveChangesAsync();
                    return Results.Ok(new { data = new { id = entity.Id } });
                });

                // 1. Cross-Tenant BOLA vulnerable endpoint: forgets TenantId filter!
                app.MapGet("/api/v1/orders/{id}", async (string id, HttpContext http, AuditTestDbContext db) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    InvoiceEntity? order = await db.Invoices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
                    return order is null ? Results.NotFound() : Results.Ok(new { id = order.Id, title = order.Title });
                });

                // 2. [MOwnerScoped] Intra-Tenant BOLA vulnerable endpoint: checks TenantId, but forgets CreatorUserId!
                app.MapGet("/api/v1/private-docs/{id}", async (string id, HttpContext http, AuditTestDbContext db) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    string tenantId = GetClaimTenant(http);
                    InvoiceEntity? doc = await db.Invoices.AsNoTracking()
                        .FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
                    return doc is null ? Results.NotFound() : Results.Ok(new { id = doc.Id, title = doc.Title });
                });

                // 3. Tenant-shared endpoint (NOT [MOwnerScoped]): checks TenantId, intentionally allows user-b in tenant-a!
                app.MapGet("/api/v1/shared-docs/{id}", async (string id, HttpContext http, AuditTestDbContext db) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    string tenantId = GetClaimTenant(http);
                    InvoiceEntity? doc = await db.Invoices.AsNoTracking()
                        .FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
                    return doc is null ? Results.NotFound() : Results.Ok(new { id = doc.Id, title = doc.Title });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "BolaMatrixApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/orders",
                        RequestBodyTypeName = typeof(CreateInvoiceSafeDto).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/orders/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = false
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/private-docs/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/private-docs/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = true,
                        OwnerPropertyName = "CreatorUserId",
                        OwnerRouteParameterName = "id"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/shared-docs/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/shared-docs/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        IsOwnerScoped = false
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        List<MSecurityFinding> msec103 = [.. result.Findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC103)];

        // Cross-tenant BOLA detected on /api/v1/orders/{id}.
        Assert.Contains(msec103, f =>
            f.EndpointId == "GET /api/v1/orders/{id}" &&
            f.Message.Contains("Cross-Tenant BOLA", StringComparison.Ordinal));

        // Intra-tenant BOLA detected on [MOwnerScoped] /api/v1/private-docs/{id}.
        Assert.Contains(msec103, f =>
            f.EndpointId == "GET /api/v1/private-docs/{id}" &&
            f.Message.Contains("Intra-Tenant Owner BOLA", StringComparison.Ordinal));

        // ZERO false positive on non-[MOwnerScoped] /api/v1/shared-docs/{id}!
        Assert.DoesNotContain(msec103, f => f.EndpointId == "GET /api/v1/shared-docs/{id}");
    }

    [Fact]
    public async Task MassAssignment_OverPostingProtectedEntityFieldsIntoSqliteDbContext_EmitsMSEC104()
    {
        await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Vulnerable: binds InvoiceEntity directly from request JSON and persists spoofed TenantId / CreatorUserId / IsDeleted!
                app.MapPost("/api/v1/vulnerable-entities", async (
                    HttpContext http,
                    InvoiceEntity boundEntity,
                    AuditTestDbContext db) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    boundEntity.Id = Guid.NewGuid().ToString("N");
                    db.Invoices.Add(boundEntity);
                    await db.SaveChangesAsync();
                    return Results.Created($"/api/v1/vulnerable-entities/{boundEntity.Id}", new { id = boundEntity.Id });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "MassAssignmentApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/vulnerable-entities",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/vulnerable-entities",
                        RequestBodyTypeName = typeof(InvoiceEntity).FullName,
                        BindsEntityDirectly = true
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        MappedEntityTypeName = typeof(InvoiceEntity).FullName,
                        EntityIsTenantScoped = true
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        MSecurityFinding msec104 = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC104);
        Assert.Equal("API3:2023", msec104.OwaspApiCategory);
        Assert.Equal("CWE-915", msec104.CweId);
        Assert.NotNull(msec104.Evidence);
        Assert.Contains("TenantId='tenant-hijack'", msec104.Evidence, StringComparison.Ordinal);
        Assert.Contains("IsDeleted=true", msec104.Evidence, StringComparison.Ordinal);
        Assert.Contains("CreatorUserId='spoofed-owner'", msec104.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlInjectionTaint_RawSqlInterpolationEmitsMSEC105_WhileParameterizedSqlPassesCleanly()
    {
        await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Vulnerable: string concatenation directly into SQL CommandText.
                app.MapGet("/api/v1/search/raw", async (string term, HttpContext http, AuditTestDbContext db) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    string rawSql = $"SELECT Id, TenantId, CreatorUserId, Title, ApiSecret, IsDeleted FROM Invoices WHERE Title = '{term}'";
                    List<InvoiceEntity> items = await db.Invoices.FromSqlRaw(rawSql).AsNoTracking().ToListAsync();
                    return Results.Ok(items.Select(x => new { x.Id, x.Title }));
                });

                // Safe: parameterized SQL keeps __MUONROI_TAINT_* inside DbParameter.Value.
                app.MapGet("/api/v1/search/safe", async (string term, HttpContext http, AuditTestDbContext db) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    List<InvoiceEntity> items = await db.Invoices
                        .FromSqlRaw("SELECT Id, TenantId, CreatorUserId, Title, ApiSecret, IsDeleted FROM Invoices WHERE Title = {0}", term)
                        .AsNoTracking()
                        .ToListAsync();
                    return Results.Ok(items.Select(x => new { x.Id, x.Title }));
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SqlTaintApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/search/raw",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/search/raw",
                        Parameters = [new MApiParameterDescriptor { Name = "term", Source = "Query", TypeName = typeof(string).FullName! }]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/search/safe",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/search/safe",
                        Parameters = [new MApiParameterDescriptor { Name = "term", Source = "Query", TypeName = typeof(string).FullName! }]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        MSecurityFinding msec105 = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC105);
        Assert.Equal("GET /api/v1/search/raw", msec105.EndpointId);
        Assert.Equal("CWE-89", msec105.CweId);
        Assert.Contains("__MUONROI_TAINT_term__", msec105.Evidence ?? string.Empty, StringComparison.Ordinal);

        Assert.DoesNotContain(result.Findings, f => f.EndpointId == "GET /api/v1/search/safe");
    }

    [Fact]
    public async Task SsrfSink_OutboundHttpClientWithTaintedOrMetadataUrl_BlockedInMemoryAndEmitsMSEC106()
    {
        HttpStatusCode? observedBlockedStatus = null;

        await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                app.MapPost("/api/v1/webhooks/test", async (
                    HttpContext http,
                    WebhookPreviewDto dto,
                    IHttpClientFactory httpClientFactory) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    HttpClient outbound = httpClientFactory.CreateClient("webhook-dispatcher");
                    using HttpResponseMessage outboundResp = await outbound.GetAsync(dto.CallbackUrl);
                    observedBlockedStatus = outboundResp.StatusCode;
                    return Results.Ok(new { upstreamStatus = (int)outboundResp.StatusCode });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "WebhookSsrfApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/webhooks/test",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/webhooks/test",
                        RequestBodyTypeName = typeof(WebhookPreviewDto).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        Assert.Equal(HttpStatusCode.Forbidden, observedBlockedStatus);
        MSecurityFinding msec106 = Assert.Single(result.Findings, f => f.RuleId == MSecurityRuleIds.MSEC106);
        Assert.Equal("POST /api/v1/webhooks/test", msec106.EndpointId);
        Assert.Equal("API7:2023", msec106.OwaspApiCategory);
        Assert.Equal("CWE-918", msec106.CweId);
        Assert.Contains("169.254.169.254", msec106.Evidence ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SensitiveLeak_DetectsUnredactedSecretInHttpResponseLogWriterAndTraceStore_EmitsMSEC107()
    {
        await using EnterpriseTestHarness harness = await EnterpriseTestHarness.StartAsync(
            mapEndpoints: app =>
            {
                // Endpoint 1: Echoes [MTraceSensitive] ApiSecret directly in HTTP response JSON.
                app.MapPost("/api/v1/secrets/echo", (HttpContext http, CreateInvoiceSafeDto dto) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    return Results.Ok(new { id = "sec-1", leakedSecret = dto.ApiSecret });
                });

                // Endpoint 2: Redacts HTTP response, but leaks [MTraceSensitive] ApiSecret to IInterceptedLogWriter & ITraceSessionStore!
                app.MapPost("/api/v1/secrets/log-leak", async (
                    HttpContext http,
                    CreateInvoiceSafeDto dto,
                    IInterceptedLogWriter logWriter,
                    ITraceSessionStore traceStore) =>
                {
                    IResult? err = EnforceAuthenticationAndTenant(http, requiredPermissionBit: 0);
                    if (err is not null)
                    {
                        return err;
                    }

                    logWriter.Write(
                        "SecretsController",
                        Microsoft.Extensions.Logging.LogLevel.Information,
                        NullLogger.Instance,
                        "Processing secret payload {ApiSecret}",
                        dto.ApiSecret);

                    await traceStore.SaveAsync(new MTraceSessionRecord
                    {
                        SessionId = Guid.NewGuid().ToString("N"),
                        TenantId = GetClaimTenant(http),
                        StartedAt = DateTime.UtcNow,
                        Nodes =
                        [
                            new MTraceNodeRecord
                            {
                                Name = "SecretsController.Create",
                                RequestJson = $"{{\"apiSecret\":\"{dto.ApiSecret}\"}}"
                            }
                        ]
                    });

                    return Results.Ok(new { id = "sec-2", apiSecret = "***REDACTED***" });
                });
            });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SensitiveLeakApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/secrets/echo",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/secrets/echo",
                        RequestBodyTypeName = typeof(CreateInvoiceSafeDto).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        SensitivePropertyNames = [nameof(CreateInvoiceSafeDto.ApiSecret)]
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/secrets/log-leak",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/secrets/log-leak",
                        RequestBodyTypeName = typeof(CreateInvoiceSafeDto).FullName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        SensitivePropertyNames = [nameof(CreateInvoiceSafeDto.ApiSecret)]
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await harness.ExecuteAuditAsync(graph);

        List<MSecurityFinding> msec107 = [.. result.Findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC107)];
        Assert.Contains(msec107, f =>
            f.EndpointId == "POST /api/v1/secrets/echo" &&
            f.Message.Contains("HttpResponse", StringComparison.Ordinal));
        Assert.Contains(msec107, f =>
            f.EndpointId == "POST /api/v1/secrets/log-leak" &&
            f.Message.Contains("IInterceptedLogWriter", StringComparison.Ordinal));
        Assert.Contains(msec107, f =>
            f.EndpointId == "POST /api/v1/secrets/log-leak" &&
            f.Message.Contains("ITraceSessionStore", StringComparison.Ordinal));
    }

    private static MApiSecurityEndpointNode BuildPostInvoiceNode(Type requestType) => new()
    {
        EndpointId = "POST /api/v1/invoices",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = "POST",
            RouteTemplate = "/api/v1/invoices",
            RequestBodyTypeName = requestType.FullName
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            RequiresTenantIsolation = true,
            Permissions = [new MPermissionRequirementDescriptor { PermissionName = "Invoices.Write", BitmaskValue = 1 }]
        },
        ValidationAndStorage = new MValidationAndStorageMetadata
        {
            MappedEntityTypeName = typeof(InvoiceEntity).FullName,
            EntityIsTenantScoped = true,
            SensitivePropertyNames = [nameof(CreateInvoiceSafeDto.ApiSecret)]
        }
    };

    private static MApiSecurityEndpointNode BuildGetInvoiceNode(bool isOwnerScoped, bool includeSearchQuery) => new()
    {
        EndpointId = "GET /api/v1/invoices/{id}",
        Transport = new MApiTransportMetadata
        {
            HttpMethod = "GET",
            RouteTemplate = "/api/v1/invoices/{id}",
            Parameters = includeSearchQuery
                ? [new MApiParameterDescriptor { Name = "search", Source = "Query", TypeName = typeof(string).FullName!, IsOptional = true }]
                : []
        },
        EndpointAuth = new MEndpointAuthMetadata
        {
            HasAuthorizeAttribute = true,
            RequiresTenantIsolation = true,
            IsOwnerScoped = isOwnerScoped,
            OwnerPropertyName = "CreatorUserId",
            OwnerRouteParameterName = "id",
            Permissions = [new MPermissionRequirementDescriptor { PermissionName = "Invoices.Read", BitmaskValue = 1 }]
        },
        ValidationAndStorage = new MValidationAndStorageMetadata
        {
            MappedEntityTypeName = typeof(InvoiceEntity).FullName,
            EntityIsTenantScoped = true,
            SensitivePropertyNames = [nameof(InvoiceEntity.ApiSecret)]
        }
    };

    private static IResult? EnforceAuthenticationAndTenant(HttpContext http, long requiredPermissionBit)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return Results.Unauthorized();
        }

        ITokenRevocationStore? revocationStore = http.RequestServices.GetService<ITokenRevocationStore>();
        string? jti = http.User.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;
        if (revocationStore is not null && !string.IsNullOrWhiteSpace(jti) && revocationStore.IsRevoked(jti))
        {
            return Results.Unauthorized();
        }

        string claimTenant = GetClaimTenant(http);
        if (string.IsNullOrWhiteSpace(claimTenant))
        {
            return Results.Unauthorized();
        }

        if (http.Request.Headers.TryGetValue("X-Tenant-Id", out var headerValues))
        {
            string? headerTenant = headerValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(headerTenant) &&
                !string.Equals(headerTenant, claimTenant, StringComparison.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
        }

        if (requiredPermissionBit > 0 && !HasPermissionBit(http, requiredPermissionBit))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return null;
    }

    private static bool HasPermissionBit(HttpContext http, long requiredBit)
    {
        string? rawPerm = http.User.FindFirst(ClaimConstants.Permission)?.Value;
        return long.TryParse(rawPerm, out long mask) && (mask & requiredBit) == requiredBit;
    }

    private static string GetClaimTenant(HttpContext http) =>
        http.User.FindFirst(ClaimConstants.TenantId)?.Value
        ?? http.User.FindFirst("tid")?.Value
        ?? string.Empty;

    private static string GetClaimUserId(HttpContext http) =>
        http.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
        ?? http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? string.Empty;

    public sealed class CreateInvoiceSafeDto
    {
        public string Title { get; set; } = string.Empty;

        [MTraceSensitive]
        public string ApiSecret { get; set; } = string.Empty;
    }

    public sealed class WebhookPreviewDto
    {
        public string CallbackUrl { get; set; } = string.Empty;
    }

    public sealed class InvoiceEntity
    {
        public string Id { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public string CreatorUserId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        [MTraceSensitive]
        public string ApiSecret { get; set; } = string.Empty;

        public bool IsDeleted { get; set; }
    }

    public sealed record PayoutTriggeredEvent(string AccountId, decimal Amount);

    public interface IPayoutWorker
    {
        Task ExecutePayoutAsync(string accountId);
    }

    public sealed class AuditTestDbContext(DbContextOptions<AuditTestDbContext> options) : DbContext(options)
    {
        public DbSet<InvoiceEntity> Invoices => Set<InvoiceEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<InvoiceEntity>(b =>
            {
                b.HasKey(x => x.Id);
                // Global soft-delete filter proves MSEC104 IgnoreQueryFilters() still catches IsDeleted=true!
                b.HasQueryFilter(x => !x.IsDeleted);
            });
        }
    }

    private sealed class CustomDocumentSeeder : ISecurityDataSeeder
    {
        public async Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default)
        {
            AuditTestDbContext db = serviceProvider.GetRequiredService<AuditTestDbContext>();
            string privateDocId = $"priv-{Guid.NewGuid():N}";
            string sharedDocId = $"shared-{Guid.NewGuid():N}";

            db.Invoices.AddRange(
                new InvoiceEntity
                {
                    Id = privateDocId,
                    TenantId = tenantId,
                    CreatorUserId = userId,
                    Title = "Private Doc"
                },
                new InvoiceEntity
                {
                    Id = sharedDocId,
                    TenantId = tenantId,
                    CreatorUserId = userId,
                    Title = "Shared Tenant Doc"
                });

            await db.SaveChangesAsync(cancellationToken);

            return new Dictionary<string, string>
            {
                ["/api/v1/private-docs"] = privateDocId,
                ["/api/v1/shared-docs"] = sharedDocId
            };
        }
    }

    private sealed class InMemoryRevocationStore : ITokenRevocationStore
    {
        private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);

        public void Revoke(string jti, DateTime expires) => _revoked.Add(jti);

        public bool IsRevoked(string jti) => _revoked.Contains(jti);
    }

    private sealed class EnterpriseTestHarness : IAsyncDisposable, ISecurityTestHostContext
    {
        private readonly WebApplication _app;
        private readonly SqliteConnection _sqliteConnection;

        private EnterpriseTestHarness(WebApplication app, SqliteConnection sqliteConnection)
        {
            _app = app;
            _sqliteConnection = sqliteConnection;
        }

        public IServiceProvider Services => _app.Services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public HttpClient CreateClient() => _app.GetTestClient();

        public static async Task<EnterpriseTestHarness> StartAsync(
            Action<WebApplication> mapEndpoints,
            Action<Options.EnterpriseSecurityAuditOptions>? configureOptions = null,
            Action<IServiceCollection>? configureServices = null,
            bool allowExpiredTokens = false)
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
                        ValidateLifetime = !allowExpiredTokens,
                        ClockSkew = TimeSpan.Zero
                    };
                });

            builder.Services.AddAuthorization();
            builder.Services.AddHttpClient();
            builder.Services.AddSingleton<ITokenRevocationStore, InMemoryRevocationStore>();
            builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
                LicenseTier.Enterprise,
                [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));

            builder.Services.AddDbContext<AuditTestDbContext>(opts => opts.UseSqlite(sqlite));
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
                AuditTestDbContext db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
                await db.Database.EnsureCreatedAsync();
            }

            return new EnterpriseTestHarness(app, sqlite);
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
            await _sqliteConnection.DisposeAsync();
        }
    }
}
