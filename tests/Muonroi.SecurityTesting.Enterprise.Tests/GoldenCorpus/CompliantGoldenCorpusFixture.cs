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
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.Logging.Abstractions;
using Muonroi.Mediator.Mediator;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.SecurityTesting.Enterprise.Tests.GoldenCorpus;

public sealed class SafeOrderEntity : MEntity, ITenantScoped
{
    public string? TenantId { get; set; }

    public string OwnerUserId { get; set; } = string.Empty;

    public string OrderCode { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    [MTraceSensitive]
    public string ApiSecret { get; set; } = string.Empty;
}

public sealed class CompliantCorpusDbContext(DbContextOptions<CompliantCorpusDbContext> options)
    : DbContext(options)
{
    public DbSet<SafeOrderEntity> SafeOrders => Set<SafeOrderEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<SafeOrderEntity>(entity =>
        {
            entity.ToTable("CompliantSafeOrders");
            entity.HasKey(x => x.EntityId);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Ignore(x => x.DomainEvents);
            entity.HasQueryFilter(x => !x.IsDeleted);

            entity.Property(x => x.OrderCode)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(x => x.OwnerUserId)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(x => x.ApiSecret)
                .IsRequired()
                .HasMaxLength(128);
        });
    }
}

public sealed class CompliantCorpusDataSeeder : ISecurityDataSeeder
{
    public async Task<IReadOnlyDictionary<string, string>> SeedAsync(
        IServiceProvider serviceProvider,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        CompliantCorpusDbContext db = serviceProvider.GetRequiredService<CompliantCorpusDbContext>();

        Guid sharedOrderId = Guid.NewGuid();
        Guid ownedOrderId = Guid.NewGuid();

        db.SafeOrders.AddRange(
            new SafeOrderEntity
            {
                EntityId = sharedOrderId,
                TenantId = tenantId,
                OwnerUserId = userId,
                CreatorUserId = GoldenCorpusAuthConstants.ToDeterministicUserGuid(userId),
                OrderCode = "SAFE-SHARED-001",
                Amount = 120.00m,
                ApiSecret = "SEEDED-REDACTED-SECRET-SHARED",
                IsDeleted = false
            },
            new SafeOrderEntity
            {
                EntityId = ownedOrderId,
                TenantId = tenantId,
                OwnerUserId = userId,
                CreatorUserId = GoldenCorpusAuthConstants.ToDeterministicUserGuid(userId),
                OrderCode = "SAFE-OWNED-001",
                Amount = 340.00m,
                ApiSecret = "SEEDED-REDACTED-SECRET-OWNED",
                IsDeleted = false
            });

        await db.SaveChangesAsync(cancellationToken);

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["/api/corpus/safe/shared-orders"] = sharedOrderId.ToString(),
            ["/api/corpus/safe/owned-orders"] = ownedOrderId.ToString()
        };
    }
}

public sealed record SafeHealthDto(string Status);

public sealed record SafeOrderSummaryDto(Guid Id, string OrderCode, decimal Amount);

public sealed class CreateSafeOrderDto
{
    [Required]
    [MaxLength(64)]
    public string OrderCode { get; set; } = string.Empty;

    [Range(1, 1_000_000)]
    public decimal Amount { get; set; }

    [Required]
    [MaxLength(128)]
    [MTraceSensitive]
    public string ApiSecret { get; set; } = string.Empty;
}

public sealed class CreateSafeOrderDtoValidator : AbstractValidator<CreateSafeOrderDto>
{
    public CreateSafeOrderDtoValidator()
    {
        RuleFor(x => x.OrderCode)
            .NotEmpty()
            .MaximumLength(64);

        RuleFor(x => x.Amount)
            .GreaterThanOrEqualTo(1m)
            .LessThanOrEqualTo(1_000_000m);

        RuleFor(x => x.ApiSecret)
            .NotEmpty()
            .MaximumLength(128);
    }
}

public sealed class UpdateSafeOrderDto
{
    [Required]
    [MaxLength(64)]
    public string OrderCode { get; set; } = string.Empty;

    [Range(1, 1_000_000)]
    public decimal Amount { get; set; }
}

public sealed class UpdateSafeOrderDtoValidator : AbstractValidator<UpdateSafeOrderDto>
{
    public UpdateSafeOrderDtoValidator()
    {
        RuleFor(x => x.OrderCode)
            .NotEmpty()
            .MaximumLength(64);

        RuleFor(x => x.Amount)
            .GreaterThanOrEqualTo(1m)
            .LessThanOrEqualTo(1_000_000m);
    }
}

public sealed class SafeWebhookDto
{
    [Required]
    [MaxLength(256)]
    public string CallbackUrl { get; set; } = string.Empty;
}

public sealed class SafeWebhookDtoValidator : AbstractValidator<SafeWebhookDto>
{
    public SafeWebhookDtoValidator()
    {
        RuleFor(x => x.CallbackUrl)
            .NotEmpty()
            .MaximumLength(256);
    }
}

/// <summary>
/// Properly justified public readiness probe using [MPublicEndpoint("reason")].
/// </summary>
[ApiController]
[Route("api/corpus/safe/health")]
public sealed class SafeHealthController : ControllerBase
{
    [HttpGet]
    [MPublicEndpoint("Kubernetes readiness probe")]
    public ActionResult<SafeHealthDto> GetReadiness() => Ok(new SafeHealthDto("Healthy"));
}

/// <summary>
/// Hardened tenant-isolated CRUD controller enforcing RBAC permissions, bounded pagination, parameterized EF Core queries,
/// explicit server-side ownership/tenancy assignment, redacted DTO projections, B2B shared tenant reads (without false-positive BOLA),
/// and strict [MOwnerScoped] ownership checks on mutations.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/safe")]
public sealed class SafeOrdersController(
    CompliantCorpusDbContext db,
    IMLog<SafeOrdersController> logger) : ControllerBase
{
    [HttpGet("orders")]
    [Permission<CorpusPermission>(CorpusPermission.OrdersRead)]
    public async Task<ActionResult<IReadOnlyList<SafeOrderSummaryDto>>> ListOrdersAsync(
        [FromQuery, Range(1, 10_000)] int pageIndex = 1,
        [FromQuery, Range(1, 100)] int pageSize = 20,
        [FromQuery, MaxLength(64)] string? search = null,
        CancellationToken cancellationToken = default)
    {
        if (pageIndex < 1 || pageIndex > 10_000 || pageSize < 1 || pageSize > 100)
        {
            return BadRequest(new { error = "invalid_pagination_bounds" });
        }

        string tenantId = GoldenCorpusAuthConstants.GetClaimTenantId(User);

        IQueryable<SafeOrderEntity> query = db.SafeOrders
            .AsNoTracking()
            .Where(x => x.TenantId == tenantId && !x.IsDeleted);

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(x => x.OrderCode.Contains(search));
        }

        List<SafeOrderSummaryDto> items = await query
            .OrderBy(x => x.OrderCode)
            .Skip((pageIndex - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new SafeOrderSummaryDto(x.EntityId, x.OrderCode, x.Amount))
            .ToListAsync(cancellationToken);

        return Ok(items);
    }

    [HttpPost("orders")]
    [Permission<CorpusPermission>(CorpusPermission.OrdersWrite)]
    public async Task<ActionResult<SafeOrderSummaryDto>> CreateOrderAsync(
        [FromBody] CreateSafeOrderDto dto,
        CancellationToken cancellationToken)
    {
        string tenantId = GoldenCorpusAuthConstants.GetClaimTenantId(User);
        string userId = GoldenCorpusAuthConstants.GetClaimUserId(User);

        SafeOrderEntity entity = new()
        {
            EntityId = Guid.NewGuid(),
            TenantId = tenantId,
            OwnerUserId = userId,
            CreatorUserId = GoldenCorpusAuthConstants.ToDeterministicUserGuid(userId),
            OrderCode = dto.OrderCode,
            Amount = dto.Amount,
            ApiSecret = dto.ApiSecret,
            IsDeleted = false
        };

        db.SafeOrders.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        // Structured log intentionally redacts [MTraceSensitive] ApiSecret.
        logger.Info(
            "[SafeOrdersController] Created order {OrderId} ({OrderCode}) for tenant {TenantId} with redacted secret.",
            entity.EntityId,
            entity.OrderCode,
            tenantId);

        SafeOrderSummaryDto summary = new(entity.EntityId, entity.OrderCode, entity.Amount);
        return Created($"/api/corpus/safe/shared-orders/{entity.EntityId}", summary);
    }

    /// <summary>
    /// Intra-tenant B2B shared order endpoint WITHOUT [MOwnerScoped]: accessible to authorized users in the same tenant,
    /// strictly isolated from other tenants (verifies IntraTenantNonOwner does NOT false-positive).
    /// </summary>
    [HttpGet("shared-orders/{id:guid}")]
    [Permission<CorpusPermission>(CorpusPermission.OrdersRead)]
    public async Task<ActionResult<SafeOrderSummaryDto>> GetTenantSharedOrderAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        string tenantId = GoldenCorpusAuthConstants.GetClaimTenantId(User);

        SafeOrderEntity? found = await db.SafeOrders
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.EntityId == id && x.TenantId == tenantId && !x.IsDeleted, cancellationToken);

        if (found is null)
        {
            return NotFound();
        }

        return Ok(new SafeOrderSummaryDto(found.EntityId, found.OrderCode, found.Amount));
    }

    /// <summary>
    /// Owner-scoped mutation endpoint enforcing BOTH TenantId == claimTenantId AND OwnerUserId == claimUserId.
    /// </summary>
    [HttpPut("owned-orders/{id:guid}")]
    [Permission<CorpusPermission>(CorpusPermission.OrdersWrite)]
    [MOwnerScoped(OwnerPropertyName = nameof(SafeOrderEntity.OwnerUserId), RouteParameterName = "id")]
    public async Task<ActionResult<SafeOrderSummaryDto>> UpdateOwnedOrderAsync(
        Guid id,
        [FromBody] UpdateSafeOrderDto dto,
        CancellationToken cancellationToken)
    {
        string tenantId = GoldenCorpusAuthConstants.GetClaimTenantId(User);
        string userId = GoldenCorpusAuthConstants.GetClaimUserId(User);

        SafeOrderEntity? entity = await db.SafeOrders
            .FirstOrDefaultAsync(x => x.EntityId == id && x.TenantId == tenantId && !x.IsDeleted, cancellationToken);

        if (entity is null)
        {
            return NotFound();
        }

        if (!string.Equals(entity.OwnerUserId, userId, StringComparison.Ordinal))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        entity.OrderCode = dto.OrderCode;
        entity.Amount = dto.Amount;
        await db.SaveChangesAsync(cancellationToken);

        return Ok(new SafeOrderSummaryDto(entity.EntityId, entity.OrderCode, entity.Amount));
    }
}

/// <summary>
/// Hardened outbound webhook registration endpoint validating scheme, taint absence, and strict allowlisted HTTPS partner hosts
/// before touching <see cref="IHttpClientFactory"/>.
/// </summary>
[ApiController]
[Authorize]
[Route("api/corpus/safe/webhooks")]
public sealed class SafeWebhooksController(IHttpClientFactory httpClientFactory) : ControllerBase
{
    private static readonly HashSet<string> AllowedWebhookHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "hooks.trusted-partner.example"
    };

    [HttpPost("validate")]
    [Permission<CorpusPermission>(CorpusPermission.OrdersWrite)]
    public async Task<IActionResult> ValidateWebhookAsync(
        [FromBody] SafeWebhookDto dto,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dto.CallbackUrl)
            || dto.CallbackUrl.Contains(DbCommandTaintInterceptor.TaintPrefix, StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(dto.CallbackUrl, UriKind.Absolute, out Uri? parsed)
            || !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !AllowedWebhookHosts.Contains(parsed.DnsSafeHost))
        {
            return BadRequest(new { error = "untrusted_webhook_destination" });
        }

        HttpClient client = httpClientFactory.CreateClient("safe-webhook-client");
        using HttpResponseMessage _ = await client.GetAsync(parsed, cancellationToken);
        return Ok(new { accepted = true, host = parsed.DnsSafeHost });
    }
}

public sealed class CompliantGoldenCorpusStartup(IConfiguration baseConfiguration)
{
    public static readonly Type[] CorpusControllers =
    [
        typeof(SafeHealthController),
        typeof(SafeOrdersController),
        typeof(SafeWebhooksController)
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        IConfigurationRoot hardenedPostureConfig = new ConfigurationBuilder()
            .AddConfiguration(baseConfiguration)
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Swagger:Enabled"] = "false",
                ["Swagger:ExposeInProduction"] = "false",
                ["OpenApi:ExposePublicly"] = "false",
                ["Diagnostics:AllowDeepTraceHeaderInNonDevelopment"] = "false",
                ["MultiTenantConfigs:RequireTenantClaimForAuthenticatedUser"] = "true"
            })
            .Build();

        services.Replace(ServiceDescriptor.Singleton<IConfiguration>(hardenedPostureConfig));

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
                    ValidateLifetime = true,
                    RequireSignedTokens = true,
                    ClockSkew = TimeSpan.Zero
                };
            });

        services.AddAuthorization();
        services.AddHttpClient();
        services.AddMediator(typeof(CompliantGoldenCorpusStartup).Assembly);
        services.AddDbContext<CompliantCorpusDbContext>(opts => opts.UseSqlite("DataSource=:memory:"));

        services.AddSingleton<ITokenRevocationStore, CorpusInMemoryRevocationStore>();
        services.AddSingleton<ILicenseGuard, CorpusEnterpriseLicenseGuard>();
        services.AddScoped<ISecurityDataSeeder, CompliantCorpusDataSeeder>();

        services.AddScoped<IValidator<CreateSafeOrderDto>, CreateSafeOrderDtoValidator>();
        services.AddScoped<IValidator<UpdateSafeOrderDto>, UpdateSafeOrderDtoValidator>();
        services.AddScoped<IValidator<SafeWebhookDto>, SafeWebhookDtoValidator>();

        IMvcBuilder mvc = services.AddControllers(mvcOptions =>
        {
            mvcOptions.Filters.Add<StrictMuonroiSecurityAuthorizationFilter>();
        });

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
        });
    }
}
