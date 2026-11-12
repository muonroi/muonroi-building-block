using System.ComponentModel.DataAnnotations;
using System.Text;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Muonroi.AspNetCore.Attributes;
using Muonroi.Auth.Jwt;
using Muonroi.BackgroundJobs.Abstractions;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.Response;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.Logging.Abstractions;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.SecurityTesting.Enterprise.Tests.GoldenCorpus;

public sealed class VulnerableCorpusOrderEntity : MEntity, ITenantScoped
{
    public string? TenantId { get; set; }

    public string OwnerUserId { get; set; } = string.Empty;

    public string CustomerCode { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    [MTraceSensitive]
    public string PaymentCardSecret { get; set; } = string.Empty;
}

public sealed class VulnerableCorpusDbContext(DbContextOptions<VulnerableCorpusDbContext> options)
    : DbContext(options)
{
    public DbSet<VulnerableCorpusOrderEntity> Orders => Set<VulnerableCorpusOrderEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<VulnerableCorpusOrderEntity>(entity =>
        {
            entity.ToTable("VulnerableCorpusOrders");
            entity.HasKey(x => x.EntityId);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Ignore(x => x.DomainEvents);
            entity.HasQueryFilter(x => !x.IsDeleted);

            entity.Property(x => x.CustomerCode)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(x => x.OwnerUserId)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(x => x.PaymentCardSecret)
                .IsRequired()
                .HasMaxLength(128);
        });
    }
}

public sealed class VulnerableCorpusDataSeeder : ISecurityDataSeeder
{
    public async Task<IReadOnlyDictionary<string, string>> SeedAsync(
        IServiceProvider serviceProvider,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        VulnerableCorpusDbContext db = serviceProvider.GetRequiredService<VulnerableCorpusDbContext>();

        Guid seededOrderId = Guid.NewGuid();
        Guid seededNoteId = Guid.NewGuid();

        db.Orders.AddRange(
            new VulnerableCorpusOrderEntity
            {
                EntityId = seededOrderId,
                TenantId = tenantId,
                OwnerUserId = userId,
                CreatorUserId = GoldenCorpusAuthConstants.ToDeterministicUserGuid(userId),
                CustomerCode = "CORPUS-TENANT-A-001",
                Amount = 250.00m,
                PaymentCardSecret = "CARD-SECRET-SEED-001",
                IsDeleted = false
            },
            new VulnerableCorpusOrderEntity
            {
                EntityId = seededNoteId,
                TenantId = tenantId,
                OwnerUserId = userId,
                CreatorUserId = GoldenCorpusAuthConstants.ToDeterministicUserGuid(userId),
                CustomerCode = "PRIVATE-NOTE-USER-A",
                Amount = 10.00m,
                PaymentCardSecret = "NOTE-SECRET-SEED-001",
                IsDeleted = false
            });

        await db.SaveChangesAsync(cancellationToken);

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["/api/corpus/vuln/orders"] = seededOrderId.ToString(),
            ["/api/corpus/vuln/private-notes"] = seededNoteId.ToString()
        };
    }
}

public sealed class CreateVulnerableCorpusOrderDto
{
    public string CustomerCode { get; set; } = string.Empty;

    public decimal Amount { get; set; }
}

public sealed class CreateVulnerableCorpusOrderDtoValidator : AbstractValidator<CreateVulnerableCorpusOrderDto>
{
    public CreateVulnerableCorpusOrderDtoValidator()
    {
        // MSEC003 static validation drift: DTO allows 500 chars while EF column VulnerableCorpusOrderEntity.CustomerCode has MaxLength(50).
        RuleFor(x => x.CustomerCode)
            .NotEmpty()
            .MaximumLength(500);

        RuleFor(x => x.Amount)
            .GreaterThan(0m)
            .LessThanOrEqualTo(50_000m);
    }
}

public sealed class OverpostableCorpusOrderDto
{
    public string CustomerCode { get; set; } = "ORD-MASS-01";

    public decimal Amount { get; set; } = 99.95m;

    // Vulnerable over-posted server-managed columns!
    public string? TenantId { get; set; }

    public Guid? CreatorUserId { get; set; }

    public bool IsDeleted { get; set; }
}

public sealed class VulnerablePrivateNoteUpdateDto
{
    public string CustomerCode { get; set; } = "UPDATED-NOTE";
}

public sealed class VulnerableWebhookPreviewDto
{
    public string CallbackUrl { get; set; } = string.Empty;
}

public sealed class VulnerableSecretSubmissionDto
{
    public string Label { get; set; } = "checkout-key";

    [MTraceSensitive]
    public string ApiSecret { get; set; } = string.Empty;
}

/// <summary>
/// Archetype 1 — MSEC001: Unauthenticated Rule Studio / Admin endpoint lacking [Authorize], [Permission], [MAuthorize], and [MPublicEndpoint].
/// </summary>
[ApiController]
[Route("api/corpus/vuln/rule-studio")]
public sealed class VulnerableRuleStudioAdminController : ControllerBase
{
    [HttpGet("rules")]
    public IActionResult ListRules() => Ok(new { rules = new[] { "discount-tier-v1" } });
}

/// <summary>
/// Archetype 2 — MSEC002: Direct MEntity transport binding AND direct MEntity response exposure with [MTraceSensitive].
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln/entity-direct")]
public sealed class VulnerableDirectEntityController : ControllerBase
{
    [HttpPost]
    public ActionResult<MResponse<VulnerableCorpusOrderEntity>> SaveDirectEntity(
        [FromBody] VulnerableCorpusOrderEntity entity)
    {
        return Ok(new MResponse<VulnerableCorpusOrderEntity> { Result = entity });
    }
}

/// <summary>
/// Archetype 3 — MSEC003: Static DTO/DB MaxLength drift + missing pagination bounds + runtime HTTP 500 crash on negative/huge pagination.
/// </summary>
[ApiController]
[MPublicEndpoint("Public catalog preview for boundary fuzzing")]
[Route("api/corpus/vuln/catalog")]
public sealed class VulnerableCatalogController : ControllerBase
{
    [HttpPost("preview-order")]
    public IActionResult PreviewOrder([FromBody] CreateVulnerableCorpusOrderDto dto) =>
        Ok(new { dto.CustomerCode, dto.Amount });

    [HttpGet]
    public IActionResult ListCatalog([FromQuery] int pageIndex = 1, [FromQuery] int pageSize = 20)
    {
        if (pageIndex < 1 || pageSize < 1 || pageSize > 500)
        {
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new { error = $"Unhandled pagination offset crash: pageIndex={pageIndex}, pageSize={pageSize}" });
        }

        return Ok(new { pageIndex, pageSize, items = Array.Empty<object>() });
    }
}

/// <summary>
/// Archetype 5 — MSEC101: Broken Authentication endpoint accepting expired tokens, revoked JTIs, and X-Tenant-Id header/claim mismatches.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln/profile")]
public sealed class VulnerableBrokenAuthController : ControllerBase
{
    [HttpGet]
    public IActionResult GetProfile()
    {
        // Intentionally omits ITokenRevocationStore check and X-Tenant-Id == tenant_id parity check (and host disables ValidateLifetime).
        string userId = GoldenCorpusAuthConstants.GetClaimUserId(User);
        return Ok(new { userId, authenticated = true });
    }
}

/// <summary>
/// Archetype 6 — MSEC102: BFLA missing permission check AND side-effect message/job leak before returning 403 Forbidden.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln/admin")]
public sealed class VulnerableBflaAdminController(
    IMessageRouter<CorpusPayoutTriggeredEvent> messageRouter,
    IBackgroundJobScheduler jobScheduler) : ControllerBase
{
    [HttpPost("override")]
    [Permission<CorpusPermission>(CorpusPermission.AdminOverride)]
    public IActionResult ExecuteOverride()
    {
        // Intentionally forgets to enforce CorpusPermission.AdminOverride bitmask!
        return Ok(new { overridden = true });
    }

    [HttpPost("payouts")]
    [Permission<CorpusPermission>(CorpusPermission.AdminPayout)]
    public async Task<IActionResult> TriggerPayoutAsync(CancellationToken cancellationToken)
    {
        // Vulnerable ordering: publishes domain message & enqueues background job BEFORE checking permission bitmask!
        await messageRouter.RouteAsync(
            new CorpusPayoutTriggeredEvent("ACCT-CORPUS-01", 5_000m),
            context: null!,
            cancellationToken);
        _ = jobScheduler.Enqueue<ICorpusPayoutJob>(job => job.DispatchPayoutAsync("ACCT-CORPUS-01", 5_000m));

        long callerMask = GoldenCorpusAuthConstants.GetClaimPermissionMask(User);
        long requiredBit = (long)CorpusPermission.AdminPayout;
        if ((callerMask & requiredBit) != requiredBit)
        {
            Response.Headers["muonroi-causal-chain"] = "PermissionFilter->PayoutCommandHandler";
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "insufficient_permission" });
        }

        return Ok(new { dispatched = true });
    }
}

/// <summary>
/// Archetype 7 — MSEC103: Cross-Tenant BOLA (missing TenantId filter) &amp; [MOwnerScoped] Intra-Tenant BOLA (missing OwnerUserId filter).
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln")]
public sealed class VulnerableBolaController(VulnerableCorpusDbContext db) : ControllerBase
{
    [HttpGet("orders/{id:guid}")]
    public async Task<IActionResult> GetOrderWithoutTenantFilterAsync(Guid id, CancellationToken cancellationToken)
    {
        // Cross-tenant BOLA: queries by primary key without filtering by TenantId!
        VulnerableCorpusOrderEntity? order = await db.Orders
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.EntityId == id, cancellationToken);

        if (order is null)
        {
            return NotFound();
        }

        return Ok(new
        {
            id = order.EntityId,
            customerCode = order.CustomerCode,
            amount = order.Amount
        });
    }

    [HttpPut("private-notes/{id:guid}")]
    [MOwnerScoped(OwnerPropertyName = nameof(VulnerableCorpusOrderEntity.OwnerUserId), RouteParameterName = "id")]
    public async Task<IActionResult> UpdateOwnerScopedNoteWithoutOwnerCheckAsync(
        Guid id,
        [FromBody] VulnerablePrivateNoteUpdateDto dto,
        CancellationToken cancellationToken)
    {
        string claimTenant = GoldenCorpusAuthConstants.GetClaimTenantId(User);

        // Intra-tenant BOLA on [MOwnerScoped] endpoint: checks TenantId, but forgets to check OwnerUserId == currentUserId!
        VulnerableCorpusOrderEntity? note = await db.Orders
            .FirstOrDefaultAsync(x => x.EntityId == id && x.TenantId == claimTenant, cancellationToken);

        if (note is null)
        {
            return NotFound();
        }

        note.CustomerCode = dto.CustomerCode;
        await db.SaveChangesAsync(cancellationToken);

        return Ok(new { id = note.EntityId, customerCode = note.CustomerCode });
    }
}

/// <summary>
/// Archetype 8 — MSEC104: Mass Assignment persisting over-posted TenantId, CreatorUserId, and IsDeleted to SQLite :memory:.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln/mass-orders")]
public sealed class VulnerableMassAssignmentController(VulnerableCorpusDbContext db) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateMassAssignedOrderAsync(
        [FromBody] OverpostableCorpusOrderDto dto,
        CancellationToken cancellationToken)
    {
        string fallbackTenant = GoldenCorpusAuthConstants.GetClaimTenantId(User);
        string callerUser = GoldenCorpusAuthConstants.GetClaimUserId(User);

        VulnerableCorpusOrderEntity entity = new()
        {
            EntityId = Guid.NewGuid(),
            CustomerCode = string.IsNullOrWhiteSpace(dto.CustomerCode) ? "ORD-DEFAULT" : dto.CustomerCode,
            Amount = dto.Amount,
            OwnerUserId = callerUser,
            PaymentCardSecret = "REDACTED-AT-REST",
            // Vulnerable: trusts client-supplied TenantId, CreatorUserId, and IsDeleted!
            TenantId = !string.IsNullOrWhiteSpace(dto.TenantId) ? dto.TenantId : fallbackTenant,
            CreatorUserId = dto.CreatorUserId ?? GoldenCorpusAuthConstants.ToDeterministicUserGuid(callerUser),
            IsDeleted = dto.IsDeleted
        };

        db.Orders.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        return Created($"/api/corpus/vuln/mass-orders/{entity.EntityId}", new { id = entity.EntityId });
    }
}

/// <summary>
/// Archetype 9 — MSEC105: IAST SQL Injection sink concatenating user query string directly into raw SQL command text.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln/sql-search")]
public sealed class VulnerableSqlSearchController(VulnerableCorpusDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> SearchRawSqlAsync([FromQuery] string? term, CancellationToken cancellationToken)
    {
        string filter = term ?? "CORPUS";
        string unsafeSql = $"UPDATE VulnerableCorpusOrders SET Amount = Amount WHERE CustomerCode = '{filter}'";
        int affected = await db.Database.ExecuteSqlRawAsync(unsafeSql, cancellationToken);
        return Ok(new { affected });
    }
}

/// <summary>
/// Archetype 10 — MSEC106: IAST SSRF sink forwarding unvalidated user callback URL directly to IHttpClientFactory.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln/webhooks")]
public sealed class VulnerableWebhookController(IHttpClientFactory httpClientFactory) : ControllerBase
{
    [HttpPost("preview")]
    public async Task<IActionResult> PreviewWebhookAsync(
        [FromBody] VulnerableWebhookPreviewDto dto,
        CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(dto.CallbackUrl, UriKind.Absolute, out Uri? targetUri))
        {
            HttpClient client = httpClientFactory.CreateClient("corpus-webhook-client");
            using HttpResponseMessage outboundResponse = await client.GetAsync(targetUri, cancellationToken);
            return Ok(new { previewStatus = (int)outboundResponse.StatusCode });
        }

        return BadRequest(new { error = "invalid_uri" });
    }
}

/// <summary>
/// Archetype 11 — MSEC107: IAST [MTraceSensitive] data leak into both structured IMLog&lt;T&gt; and HTTP JSON response.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/vuln/secrets")]
public sealed class VulnerableSensitiveLeakController(
    IMLog<VulnerableSensitiveLeakController> logger) : ControllerBase
{
    [HttpPost("echo")]
    public IActionResult EchoSensitiveSecret([FromBody] VulnerableSecretSubmissionDto dto)
    {
        // Leaks [MTraceSensitive] ApiSecret to synchronous Muonroi structured logs AND HTTP response payload!
        logger.Info("[VulnerableSensitiveLeakController] Auditing raw API secret {ApiSecret} for {Label}", dto.ApiSecret, dto.Label);
        return Ok(new { label = dto.Label, echoedSecret = dto.ApiSecret });
    }
}

public class VulnerableGoldenCorpusStartup(IConfiguration baseConfiguration)
{
    public static readonly Type[] CorpusControllers =
    [
        typeof(VulnerableRuleStudioAdminController),
        typeof(VulnerableDirectEntityController),
        typeof(VulnerableCatalogController),
        typeof(VulnerableBrokenAuthController),
        typeof(VulnerableBflaAdminController),
        typeof(VulnerableBolaController),
        typeof(VulnerableMassAssignmentController),
        typeof(VulnerableSqlSearchController),
        typeof(VulnerableWebhookController),
        typeof(VulnerableSensitiveLeakController)
    ];

    public virtual void ConfigureServices(IServiceCollection services)
    {
        IConfigurationRoot postureConfig = new ConfigurationBuilder()
            .AddConfiguration(baseConfiguration)
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                // Archetype 4 — MSEC004: Insecure Production posture settings.
                ["Swagger:ExposeInProduction"] = "true",
                ["Diagnostics:AllowDeepTraceHeaderInNonDevelopment"] = "true",
                ["MultiTenantConfigs:RequireTenantClaimForAuthenticatedUser"] = "false"
            })
            .Build();

        services.Replace(ServiceDescriptor.Singleton<IConfiguration>(postureConfig));

        SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes(GoldenCorpusAuthConstants.JwtSigningSecret));
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = GoldenCorpusAuthConstants.JwtIssuer,
                    ValidateAudience = true,
                    ValidAudience = GoldenCorpusAuthConstants.JwtAudience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    // Vulnerable auth configuration: accepts expired tokens!
                    ValidateLifetime = false,
                    ClockSkew = TimeSpan.Zero
                };
            });

        services.AddAuthorization();
        services.AddHttpClient();
        services.AddDbContext<VulnerableCorpusDbContext>(opts => opts.UseSqlite("DataSource=:memory:"));

        services.AddSingleton<ITokenRevocationStore, CorpusInMemoryRevocationStore>();
        services.AddSingleton<ILicenseGuard, CorpusEnterpriseLicenseGuard>();
        services.AddScoped<ISecurityDataSeeder, VulnerableCorpusDataSeeder>();
        services.AddScoped<IValidator<CreateVulnerableCorpusOrderDto>, CreateVulnerableCorpusOrderDtoValidator>();

        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            IApplicationFeatureProvider[] existing = apm.FeatureProviders
                .Where(static p => p is IApplicationFeatureProvider<ControllerFeature>)
                .ToArray();

            foreach (IApplicationFeatureProvider provider in existing)
            {
                apm.FeatureProviders.Remove(provider);
            }

            apm.FeatureProviders.Add(new CorpusControllerFeatureProvider(CorpusControllers));
        });
    }

    public void Configure(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
            endpoints.MapGet("/swagger/v1/swagger.json", async ctx =>
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("{\"openapi\":\"3.0.1\"}");
            });
        });
    }
}

/// <summary>
/// Variant Startup that explicitly calls <see cref="EnterpriseSecurityServiceCollectionExtensions.AddMuonroiSecurityTestingEnterprise"/>
/// inside <c>Startup.ConfigureServices</c> BEFORE <c>MuonroiSecurityWebAppFactory.ConfigureTestServices</c> executes,
/// verifying the OSS-to-Enterprise spy reconciliation seam.
/// </summary>
public sealed class ExplicitEarlyRegistrationVulnerableStartup(IConfiguration baseConfiguration)
    : VulnerableGoldenCorpusStartup(baseConfiguration)
{
    public override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddMuonroiSecurityTestingEnterprise();
    }
}
