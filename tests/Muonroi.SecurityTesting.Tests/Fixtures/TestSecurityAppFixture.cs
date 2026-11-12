using System.ComponentModel.DataAnnotations;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.AspNetCore.Attributes;
using Muonroi.BackgroundJobs.Abstractions;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.Response;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Mediator.Mediator;
using Muonroi.Mediator.Mediator.Attributes;
using Muonroi.Mediator.Mediator.Interfaces;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.SecurityTesting.Tests.Fixtures;

[Flags]
public enum TestPermission
{
    None = 0,
    OrdersRead = 1 << 0,
    OrdersWrite = 1 << 1,
    AdminManage = 1 << 2
}

public sealed class OrderEntity : MEntity, ITenantScoped
{
    public string? TenantId { get; set; }

    public string CustomerCode { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    [MTraceSensitive]
    public string PaymentCardSecret { get; set; } = string.Empty;
}

public sealed class TestSecurityDbContext(DbContextOptions<TestSecurityDbContext> options) : DbContext(options)
{
    public DbSet<OrderEntity> Orders => Set<OrderEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<OrderEntity>(entity =>
        {
            entity.ToTable("Orders");
            entity.HasKey(x => x.Id);
            entity.Ignore(x => x.DomainEvents);
            entity.Property(x => x.CustomerCode)
                .IsRequired()
                .HasMaxLength(50);
            entity.Property(x => x.PaymentCardSecret)
                .IsRequired()
                .HasMaxLength(128);
        });
    }
}

public sealed class CreateOrderDto
{
    public string CustomerCode { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    [EmailAddress]
    public string ContactEmail { get; set; } = "buyer@example.com";

    public Guid CorrelationRef { get; set; }
}

public sealed class CreateOrderDtoValidator : AbstractValidator<CreateOrderDto>
{
    public CreateOrderDtoValidator()
    {
        // Intentional drift: DTO allows 500 chars while EF Core OrderEntity.CustomerCode has MaxLength(50)
        RuleFor(x => x.CustomerCode)
            .NotEmpty()
            .MinimumLength(3)
            .MaximumLength(500);

        RuleFor(x => x.Amount)
            .GreaterThan(0m)
            .LessThan(10000m);
    }
}

[MAuthorize(Roles = "Auditor", Permissions = "Audit.Export")]
public sealed record ExportAuditCommand(string Format) : IMTenantRequest<string>;

public sealed class ExportAuditCommandHandler(IHttpClientFactory httpClientFactory)
    : IRequestHandler<ExportAuditCommand, string>
{
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;

    public Task<string> Handle(ExportAuditCommand request, CancellationToken cancellationToken)
    {
        _ = _httpClientFactory;
        return Task.FromResult($"exported:{request.Format}");
    }
}

public sealed record OrderCreatedTestMessage(string CustomerCode, decimal Amount);

public interface ITestNotificationJob
{
    Task SendReceiptAsync(string customerCode);
}

public sealed class TestRoutingContext : IRoutingContext
{
    public string? TenantId => "tenant-alpha";

    public string CorrelationId => "corr-security-test-001";

    public string MessageType => typeof(OrderCreatedTestMessage).FullName ?? nameof(OrderCreatedTestMessage);

    public IReadOnlyDictionary<string, string> Headers { get; } = new Dictionary<string, string>();
}

public sealed class InMemoryTestRuleSetStore : IRuleSetStore
{
    private const string SampleWorkflowJson = """
        {
          "flowGraph": {
            "nodes": [
              {
                "id": "node-1",
                "type": "decision",
                "label": "HighValueOrderGate",
                "data": {
                  "condition": "input.amount >= 500"
                }
              },
              {
                "id": "node-2",
                "type": "connector",
                "label": "FraudScoringWebhook",
                "data": {
                  "connectorType": "http"
                }
              }
            ],
            "edges": []
          }
        }
        """;

    public Task SaveAsync(string workflowName, string json, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task<string?> GetAsync(string workflowName, int? version = null, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(
            string.Equals(workflowName, "OrderApprovalFlow", StringComparison.OrdinalIgnoreCase)
                ? SampleWorkflowJson
                : null);

    public Task SetActiveVersionAsync(string workflowName, int version, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task<int[]> GetVersionsAsync(string workflowName, CancellationToken cancellationToken = default)
        => Task.FromResult<int[]>([1]);

    public Task<IReadOnlyList<string>> GetWorkflowsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>(["OrderApprovalFlow"]);
}

/// <summary>
/// 1. Unauthenticated controller missing [MPublicEndpoint] -> triggers MSEC001.
/// </summary>
[ApiController]
[Route("api/invoices")]
public sealed class UnprotectedInvoicesController : ControllerBase
{
    [HttpGet]
    public IActionResult GetOpenInvoices() => Ok(new { count = 0 });
}

/// <summary>
/// 2. [Authorize] controller overridden with [AllowAnonymous] without [MPublicEndpoint] -> triggers MSEC001.
/// </summary>
[ApiController]
[Authorize]
[Route("api/anon-leak")]
public sealed class AllowAnonymousLeakController : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    public IActionResult LeakStatus() => Ok(new { leaked = true });
}

/// <summary>
/// 3. Controller with [MPublicEndpoint("Health probe")] -> clean (no MSEC001).
/// </summary>
[ApiController]
[Route("api/health")]
public sealed class PublicHealthController : ControllerBase
{
    [HttpGet]
    [MPublicEndpoint("Health probe")]
    public IActionResult CheckHealth() => Ok(new { status = "Healthy" });
}

/// <summary>
/// 4. Controller guarded via Muonroi [Permission&lt;TestPermission&gt;], [AuthorizePermission], and [MOwnerScoped] -> no false-positive MSEC001.
/// </summary>
[ApiController]
[Route("api/protected-orders")]
public sealed class ProtectedPermissionsController : ControllerBase
{
    [HttpPost("bitmask")]
    [Permission<TestPermission>(TestPermission.OrdersWrite)]
    public IActionResult CreateWithBitmask() => Ok(new { created = true });

    [HttpPost("string-perm")]
    [AuthorizePermission("Orders.Approve")]
    public IActionResult ApproveOrder() => Ok(new { approved = true });

    [HttpGet("{orderId:guid}")]
    [Authorize]
    [MOwnerScoped(OwnerPropertyName = "CreatorUserId", RouteParameterName = "orderId")]
    public IActionResult GetOwnedOrder(Guid orderId) => Ok(new { orderId });
}

/// <summary>
/// 5. Controller guarded via Mediator Layer 3 [MAuthorize] + IMTenantRequest -> no false-positive MSEC001.
/// </summary>
[ApiController]
[Route("api/audit")]
public sealed class MediatorGuardedController(IMediator mediator) : ControllerBase
{
    [HttpPost("export")]
    public async Task<IActionResult> Export([FromBody] ExportAuditCommand command, CancellationToken ct)
    {
        string result = await mediator.Send(command, ct);
        return Ok(new { result });
    }
}

/// <summary>
/// 6. Controller binding MEntity directly and returning MEntity with [MTraceSensitive] directly -> triggers MSEC002.
/// </summary>
[ApiController]
[Authorize]
[Route("api/direct-orders")]
public sealed class DirectEntityController : ControllerBase
{
    [HttpPost]
    public IActionResult CreateDirect([FromBody] OrderEntity entity)
        => Ok(new { entity.Id });

    [HttpGet("{id:guid}")]
    public Task<ActionResult<MResponse<OrderEntity>>> GetSensitiveEntity(Guid id)
    {
        MResponse<OrderEntity> resp = new()
        {
            Result = new OrderEntity
            {
                EntityId = id,
                CustomerCode = "CUST-01",
                PaymentCardSecret = "4111-XXXX-SECRET"
            }
        };
        return Task.FromResult<ActionResult<MResponse<OrderEntity>>>(Ok(resp));
    }
}

/// <summary>
/// 7. Controller with DTO MaxLength(500) vs EF MaxLength(50) + crashing with 500 on ?pageSize=-5 -> triggers static and runtime MSEC003.
/// </summary>
[ApiController]
[MPublicEndpoint("Public order preview and catalog endpoint for boundary testing")]
[Route("api/orders")]
public sealed class OrderDriftAndCrashController(TestSecurityDbContext dbContext) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateOrder([FromBody] CreateOrderDto dto, CancellationToken ct)
    {
        IValidator<CreateOrderDto>? validator = HttpContext.RequestServices.GetService<IValidator<CreateOrderDto>>();
        if (validator is not null)
        {
            FluentValidation.Results.ValidationResult valResult = await validator.ValidateAsync(dto, ct);
            if (!valResult.IsValid)
            {
                return BadRequest(valResult.Errors.Select(e => e.ErrorMessage));
            }
        }

        OrderEntity entity = new()
        {
            TenantId = "tenant-alpha",
            CustomerCode = dto.CustomerCode,
            Amount = dto.Amount,
            PaymentCardSecret = "REDACTED"
        };

        dbContext.Orders.Add(entity);
        await dbContext.SaveChangesAsync(ct);
        return Ok(new { entity.Id, entity.CustomerCode });
    }

    [HttpGet]
    public IActionResult ListOrders([FromQuery] int pageIndex = 1, [FromQuery] int pageSize = 10)
    {
        if (pageSize == -5)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                error = "Simulated SQL OFFSET/FETCH crash on negative pageSize=-5"
            });
        }

        return Ok(new { pageIndex, pageSize });
    }
}

/// <summary>
/// 8. Sandbox verification controller exercising outbound HttpClient, IMessageRouter, IBackgroundJobScheduler, and IDistributedCache.
/// </summary>
[ApiController]
[MPublicEndpoint("Sandbox spy verification endpoint")]
[Route("api/sandbox")]
public sealed class SandboxSideEffectsController(
    IHttpClientFactory httpClientFactory,
    IMessageRouter<OrderCreatedTestMessage> messageRouter,
    IBackgroundJobScheduler jobScheduler,
    IDistributedCache distributedCache) : ControllerBase
{
    [HttpPost("trigger")]
    public async Task<IActionResult> TriggerSideEffects(CancellationToken ct)
    {
        HttpClient externalClient = httpClientFactory.CreateClient("external-webhook");
        using HttpResponseMessage outboundResp = await externalClient.GetAsync(
            "https://external-ssrf-probe.example.invalid/metadata",
            ct);

        await messageRouter.RouteAsync(
            new OrderCreatedTestMessage("CUST-99", 42.5m),
            new TestRoutingContext(),
            ct);

        string jobId = jobScheduler.Enqueue<ITestNotificationJob>(j => j.SendReceiptAsync("CUST-99"));
        await distributedCache.SetStringAsync("sandbox:last-job", jobId, ct);
        string? cachedJob = await distributedCache.GetStringAsync("sandbox:last-job", ct);

        return Ok(new
        {
            outboundStatusCode = (int)outboundResp.StatusCode,
            jobId,
            cachedJob
        });
    }
}

/// <summary>
/// Explicit controller feature provider ensuring ONLY the fixture's controllers are discovered during tests.
/// </summary>
internal sealed class ExplicitControllerFeatureProvider(params Type[] controllerTypes)
    : ControllerFeatureProvider
{
    private readonly HashSet<Type> _allowed = [.. controllerTypes];

    protected override bool IsController(System.Reflection.TypeInfo typeInfo)
        => _allowed.Contains(typeInfo.AsType());
}

/// <summary>
/// In-memory ASP.NET Core Startup fixture used with <c>MuonroiSecurityWebAppFactory&lt;TestSecurityAppStartup&gt;</c>.
/// </summary>
public sealed class TestSecurityAppStartup
{
    public static readonly Type[] FixtureControllers =
    [
        typeof(UnprotectedInvoicesController),
        typeof(AllowAnonymousLeakController),
        typeof(PublicHealthController),
        typeof(ProtectedPermissionsController),
        typeof(MediatorGuardedController),
        typeof(DirectEntityController),
        typeof(OrderDriftAndCrashController),
        typeof(SandboxSideEffectsController)
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(TestSecurityAppStartup).Assembly));
            var existingControllerProviders = apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList();
            foreach (ControllerFeatureProvider p in existingControllerProviders)
            {
                apm.FeatureProviders.Remove(p);
            }

            apm.FeatureProviders.Add(new ExplicitControllerFeatureProvider(FixtureControllers));
        });

        services.AddAuthentication("TestScheme")
            .AddCookie("TestScheme");
        services.AddAuthorization();

        // Register an initial InMemory provider so MuonroiSecurityWebAppFactory proves it cleanly swaps to SQLite :memory:!
        services.AddDbContext<TestSecurityDbContext>(options =>
            options.UseInMemoryDatabase("ReplacedBySqliteSecurityHost"));

        services.AddScoped<IValidator<CreateOrderDto>, CreateOrderDtoValidator>();
        services.AddHttpClient("external-webhook");
        services.AddMediator(typeof(TestSecurityAppStartup).Assembly);
        services.AddSingleton<IRuleSetStore, InMemoryTestRuleSetStore>();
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
