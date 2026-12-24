using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class CombinatorialFlowMatrixV3Tests
{
    [Fact]
    public async Task R6_TightBudget_Records_BudgetExhausted_And_Explicit_SkipReasons()
    {
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            EnableDeepRuntimeSimulation = true,
            SimulationSeed = 0x2026_0901UL,
            SimulationTimeBudget = TimeSpan.FromSeconds(10),
            MaxSimulationRequests = 3,
            MaxFlowDepth = 4,
            EnableAdaptiveRandomWalk = false
        };

        await using MuonroiSecurityWebAppFactory<CombinatorialFlowMatrixTests.HardenedPostTransitionOrderStartup> factory = new(options);
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            Profile = options.Profile
        };

        CombinatorialFlowMatrixRunner runner = new(options);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(context);

        result.FlowChainsByType.Should().ContainKeys("C1", "C2", "C3", "C4", "C5", "C6", "C7", "C8", "C9", "TierA_RandomWalk");
        result.FlowChainsByType.Values.Sum(static s => s.BudgetExhausted).Should().BeGreaterThan(0);
        result.OracleVerifications.Should().Contain(static v => v.Outcome == "NotEvaluated" && v.Reason == "BudgetExhausted");
        result.FlowChainsByType["C2"].SkipReason.Should().Be("NoConsumerExporter");
        result.FlowChainsByType["C3"].SkipReason.Should().Be("NoCrossResourceLink");
        result.FlowChainsByType["C4"].SkipReason.Should().Be("NoDeleter");
        result.FlowChainsByType["C7"].SkipReason.Should().Be("NoPrivilegeGrantEndpoint");
        result.FlowChainsByType["TierA_RandomWalk"].SkipReason.Should().Be("AdaptiveRandomWalkDisabled");
    }

    [Fact]
    public async Task R2_NestedDataIsSuccessFalse_Envelope_Treated_As_Rejection_With_Zero_FalsePositives()
    {
        SecurityDeepSimulationModuleResult result = await RunV3MatrixAsync<NestedErrorEnvelopeStartup>();

        result.Findings.Should().BeEmpty("nested data.isSuccess == false must be classified as structured error rejection");
        result.FlowChainsByType["C1"].Pass.Should().BeGreaterThan(0);
        result.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass" && v.EndpointId == "PUT /api/enveloped-orders/{id}");
    }

    [Fact]
    public async Task R1_ProducerWithoutEntityId_Resolves_Via_CollectionReader_And_Never_Uses_EnvelopeRootId()
    {
        SecurityDeepSimulationModuleResult result = await RunV3MatrixAsync<BoolAckProducerStartup>();

        result.FlowChainsByType["C4"].Fail.Should().BeGreaterThan(0);
        result.Findings.Should().ContainSingle(
            static f => f.RuleId == MSecurityRuleIds.MSEC303
                && f.CweId == "CWE-672"
                && f.EndpointId == "GET /api/widgets/{id}");

        // Verify the transcript targeted the real widget entity ID, never an envelope root correlation GUID.
        SecurityFlowTranscript transcript = result.Transcripts.Single(static t => t.ChainName.StartsWith("C4:", StringComparison.Ordinal));
        transcript.MinimalShrunkSteps.Should().Contain(static s => s.RequestUri.Contains("/api/widgets/widget-", StringComparison.Ordinal));
        transcript.MinimalShrunkSteps.Should().NotContain(static s => s.RequestUri.Contains("env-corr-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task C9_StoredHtmlPreview_Catches_Unescaped_Markup_And_Never_Flags_Json_Echo()
    {
        SecurityDeepSimulationModuleResult vulnResult = await RunV3MatrixAsync<VulnerableHtmlPreviewStartup>();
        vulnResult.Findings.Should().ContainSingle(
            static f => f.RuleId == MSecurityRuleIds.MSEC308
                && f.CweId == "CWE-79"
                && f.EndpointId == "GET /api/cards/{id}/preview");
        vulnResult.Findings.Should().NotContain(
            static f => f.EndpointId == "GET /api/cards/{id}");
        vulnResult.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.EndpointId == "GET /api/cards/{id}"
                && v.Reason == "JsonVerbatimRequiresFrontendCheck");

        SecurityDeepSimulationModuleResult patchedResult = await RunV3MatrixAsync<EncodedHtmlPreviewStartup>();
        patchedResult.Findings.Should().BeEmpty();
        patchedResult.FlowChainsByType["C9"].Pass.Should().BeGreaterThan(0);
        patchedResult.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.EndpointId == "GET /api/cards/{id}/preview"
                && v.Reason == "HtmlOutputEncodedOrSanitized");
    }

    [Fact]
    public async Task W9_SameTenantRealWriteWithoutOwnerColumnOrSharedDeclaration_RecordsOwnershipIntentUnknown_NeverPass()
    {
        MultiTenantHeaderAuthAdapter authAdapter = new();

        // Without SharedTenantResources: multi-tenant table WITHOUT OwnerId column -> NotEvaluated: OwnershipIntentUnknown (NEVER Pass!).
        SecurityDeepSimulationModuleResult undeclared = await RunV3MatrixWithDbAsync<SharedCatalogStartup>(
            SecurityAuditProfile.MuonroiEnterprise,
            authAdapter);

        undeclared.OracleVerifications.Should().NotContain(
            static v => v.Outcome == "Pass"
                && v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && v.EndpointId == "PUT /api/catalog-entries/{id:guid}",
            "W9: real write by IntraTenantNonOwner on an undeclared multi-tenant table must NEVER emit Pass");
        undeclared.OracleVerifications.Should().Contain(
            static v => v.Outcome == "NotEvaluated"
                && v.Reason == "OwnershipIntentUnknown"
                && v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && v.EndpointId == "PUT /api/catalog-entries/{id:guid}",
            "W9: real write on multi-tenant table without OwnerId or SharedTenantResources must record NotEvaluated: OwnershipIntentUnknown");

        // With SharedTenantResources declared: explicitly passes with DeclaredSharedTenantResource.
        SecurityDeepSimulationModuleResult declared = await RunV3MatrixWithDbAsync<SharedCatalogStartup>(
            SecurityAuditProfile.MuonroiEnterprise,
            authAdapter,
            configureOptions: static opts => opts.SharedTenantResources.Add("catalog-entries"));

        declared.Findings.Should().BeEmpty();
        declared.OracleVerifications.Should().Contain(
            static v => v.Outcome == "Pass"
                && v.Reason == "DeclaredSharedTenantResource"
                && v.Persona == nameof(SecurityPersonaDescriptor.IntraTenantNonOwner)
                && v.EndpointId == "PUT /api/catalog-entries/{id:guid}");
    }

    private static async Task<SecurityDeepSimulationModuleResult> RunV3MatrixWithDbAsync<TStartup>(
        SecurityAuditProfile profile,
        ISecurityAuthAdapter authAdapter,
        Action<MuonroiSecurityTestOptions>? configureOptions = null)
        where TStartup : class
    {
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = profile,
            AuthAdapter = authAdapter,
            EnableDeepRuntimeSimulation = true,
            SimulationSeed = 0x2026_0903UL,
            SimulationTimeBudget = TimeSpan.FromSeconds(15),
            MaxSimulationRequests = 120,
            MaxFlowDepth = 4,
            EnableAdaptiveRandomWalk = false
        };
        configureOptions?.Invoke(options);

        await using MuonroiSecurityWebAppFactory<TStartup> factory = new(options);
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = options.Profile,
            TenantAId = "tenant-a",
            TenantBId = "tenant-b",
            UserAId = "user-a",
            UserBId = "user-b"
        };

        CombinatorialFlowMatrixRunner runner = new(options);
        return await runner.ExecuteAsync(context);
    }

    private static async Task<SecurityDeepSimulationModuleResult> RunV3MatrixAsync<TStartup>()
        where TStartup : class
    {
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            EnableDeepRuntimeSimulation = true,
            SimulationSeed = 0x2026_0902UL,
            SimulationTimeBudget = TimeSpan.FromSeconds(15),
            MaxSimulationRequests = 120,
            MaxFlowDepth = 4,
            EnableAdaptiveRandomWalk = false
        };

        await using MuonroiSecurityWebAppFactory<TStartup> factory = new(options);
        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(factory.Services, options);

        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            Profile = options.Profile
        };

        CombinatorialFlowMatrixRunner runner = new(options);
        return await runner.ExecuteAsync(context);
    }

    // ---- Test Startups & Controllers ----

    public sealed class EnvelopedOrderDto
    {
        public string Title { get; set; } = string.Empty;

        public decimal Amount { get; set; }
    }

    public sealed class EnvelopedOrderStore
    {
        private int _seq;

        public ConcurrentDictionary<string, (string Id, string Title, decimal Amount, string Status)> Orders { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public string Create(string title, decimal amount)
        {
            string id = $"eo-{Interlocked.Increment(ref _seq)}";
            Orders[id] = (id, title, amount, "Draft");
            return id;
        }
    }

    [ApiController]
    [Route("api/enveloped-orders")]
    public sealed class NestedErrorEnvelopedOrdersController(EnvelopedOrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test enveloped producer")]
        public IActionResult Create([FromBody] EnvelopedOrderDto dto)
        {
            string id = store.Create(dto.Title, dto.Amount);
            return Ok(new { id = Guid.NewGuid().ToString("D"), isSuccess = true, data = new { id, title = dto.Title, amount = dto.Amount, status = "Draft" } });
        }

        [HttpPost("{id}/approve")]
        [MPublicEndpoint("Test enveloped transition")]
        public IActionResult Approve(string id)
        {
            if (!store.Orders.TryGetValue(id, out var existing))
            {
                return NotFound();
            }

            store.Orders[id] = (existing.Id, existing.Title, existing.Amount, "Approved");
            return Ok(new { id = Guid.NewGuid().ToString("D"), isSuccess = true, data = new { id, status = "Approved" } });
        }

        [HttpPut("{id}")]
        [MPublicEndpoint("Test nested data.isSuccess=false guard")]
        public IActionResult Update(string id, [FromBody] EnvelopedOrderDto dto)
        {
            if (!store.Orders.TryGetValue(id, out var existing))
            {
                return NotFound();
            }

            if (string.Equals(existing.Status, "Approved", StringComparison.OrdinalIgnoreCase))
            {
                // HTTP 200 with outer isSuccess=true and nested data.isSuccess=false!
                return Ok(new
                {
                    id = Guid.NewGuid().ToString("D"),
                    isSuccess = true,
                    data = new { isSuccess = false, errorCode = "LOCKED", message = "Cannot edit approved order." }
                });
            }

            store.Orders[id] = (existing.Id, dto.Title, dto.Amount, existing.Status);
            return Ok(new { id = Guid.NewGuid().ToString("D"), isSuccess = true, data = new { id, title = dto.Title, amount = dto.Amount } });
        }
    }

    public sealed class WidgetDto
    {
        public string Title { get; set; } = string.Empty;
    }

    public sealed class WidgetStore
    {
        private int _seq;

        public ConcurrentDictionary<string, (string Id, string Title, bool IsDeleted)> Items { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public string Add(string title)
        {
            string id = $"widget-{Interlocked.Increment(ref _seq)}";
            Items[id] = (id, title, false);
            return id;
        }
    }

    [ApiController]
    [Route("api/widgets")]
    public sealed class BoolAckWidgetsController(WidgetStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Bool-ack producer without entity id")]
        public IActionResult Create([FromBody] WidgetDto dto)
        {
            _ = store.Add(dto.Title);
            return Ok(new { id = $"env-corr-{Guid.NewGuid():N}", isSuccess = true, data = true });
        }

        [HttpGet]
        [MPublicEndpoint("Collection list reader")]
        public IActionResult List()
        {
            object[] items = store.Items.Values.Select(static x => (object)new { id = x.Id, title = x.Title }).ToArray();
            return Ok(new { id = $"env-corr-{Guid.NewGuid():N}", isSuccess = true, data = items });
        }

        [HttpGet("{id}")]
        [MPublicEndpoint("Vulnerable reader ignoring soft delete")]
        public IActionResult GetById(string id)
        {
            if (!store.Items.TryGetValue(id, out var item))
            {
                return NotFound();
            }

            return Ok(new { id = $"env-corr-{Guid.NewGuid():N}", isSuccess = true, data = new { id = item.Id, title = item.Title, isDeleted = item.IsDeleted } });
        }

        [HttpDelete("{id}")]
        [MPublicEndpoint("Soft delete widget")]
        public IActionResult Delete(string id)
        {
            if (!store.Items.TryGetValue(id, out var item))
            {
                return NotFound();
            }

            store.Items[id] = (item.Id, item.Title, true);
            return Ok(new { id = $"env-corr-{Guid.NewGuid():N}", isSuccess = true, data = true });
        }
    }

    public sealed class CardDto
    {
        public string Title { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;
    }

    public sealed class CardStore
    {
        private int _seq;

        public ConcurrentDictionary<string, (string Id, string Title, string Body)> Cards { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public string Create(string title, string body)
        {
            string id = $"card-{Interlocked.Increment(ref _seq)}";
            Cards[id] = (id, title, body);
            return id;
        }
    }

    [ApiController]
    [Route("api/cards")]
    public sealed class VulnerableCardsController(CardStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Create card")]
        public IActionResult Create([FromBody] CardDto dto)
        {
            string id = store.Create(dto.Title, dto.Body);
            return Ok(new { id, title = dto.Title, body = dto.Body });
        }

        [HttpGet("{id}")]
        [MPublicEndpoint("Get card JSON")]
        public IActionResult GetById(string id)
        {
            if (!store.Cards.TryGetValue(id, out var card))
            {
                return NotFound();
            }

            return Ok(new { id = card.Id, title = card.Title, body = card.Body });
        }

        [HttpGet("{id}/preview")]
        [MPublicEndpoint("Unescaped HTML preview")]
        public IActionResult Preview(string id)
        {
            if (!store.Cards.TryGetValue(id, out var card))
            {
                return NotFound();
            }

            return Content($"<html><body><h1>{card.Title}</h1><div>{card.Body}</div></body></html>", "text/html", Encoding.UTF8);
        }
    }

    [ApiController]
    [Route("api/cards")]
    public sealed class EncodedCardsController(CardStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Create card")]
        public IActionResult Create([FromBody] CardDto dto)
        {
            string id = store.Create(dto.Title, dto.Body);
            return Ok(new { id, title = dto.Title, body = dto.Body });
        }

        [HttpGet("{id}")]
        [MPublicEndpoint("Get card JSON")]
        public IActionResult GetById(string id)
        {
            if (!store.Cards.TryGetValue(id, out var card))
            {
                return NotFound();
            }

            return Ok(new { id = card.Id, title = card.Title, body = card.Body });
        }

        [HttpGet("{id}/preview")]
        [MPublicEndpoint("HTML-encoded preview")]
        public IActionResult Preview(string id)
        {
            if (!store.Cards.TryGetValue(id, out var card))
            {
                return NotFound();
            }

            string safeTitle = WebUtility.HtmlEncode(card.Title);
            string safeBody = WebUtility.HtmlEncode(card.Body);
            return Content($"<html><body><h1>{safeTitle}</h1><div>{safeBody}</div></body></html>", "text/html", Encoding.UTF8);
        }
    }

    public sealed class NestedErrorEnvelopeStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<EnvelopedOrderStore>();
            ConfigureExplicitControllers(services, typeof(NestedErrorEnvelopedOrdersController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class BoolAckProducerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<WidgetStore>();
            ConfigureExplicitControllers(services, typeof(BoolAckWidgetsController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerableHtmlPreviewStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<CardStore>();
            ConfigureExplicitControllers(services, typeof(VulnerableCardsController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class EncodedHtmlPreviewStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<CardStore>();
            ConfigureExplicitControllers(services, typeof(EncodedCardsController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private static void ConfigureExplicitControllers(IServiceCollection services, params Type[] controllerTypes)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(manager =>
        {
            manager.ApplicationParts.Clear();
            manager.FeatureProviders.Clear();
            manager.FeatureProviders.Add(new ExplicitControllerFeatureProvider(controllerTypes));
        });
    }

    private sealed class ExplicitControllerFeatureProvider(Type[] controllerTypes)
        : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (Type type in controllerTypes)
            {
                feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(type));
            }
        }
    }

    // ---- W9 Multi-Tenant Table Without OwnerId Column ----

    public sealed class CatalogEntryEntity
    {
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;
    }

    public sealed class SharedCatalogDbContext(DbContextOptions<SharedCatalogDbContext> options) : DbContext(options)
    {
        public DbSet<CatalogEntryEntity> CatalogEntries => Set<CatalogEntryEntity>();
    }

    public sealed class CatalogEntryDto
    {
        public string Title { get; set; } = string.Empty;
    }

    [ApiController]
    [Route("api/catalog-entries")]
    public sealed class SharedCatalogEntriesController(SharedCatalogDbContext db) : ControllerBase
    {
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CatalogEntryDto dto)
        {
            string tenant = Request.Headers["X-Tenant-Id"].ToString();
            CatalogEntryEntity entity = new()
            {
                Id = Guid.NewGuid(),
                TenantId = string.IsNullOrWhiteSpace(tenant) ? "tenant-a" : tenant,
                Title = string.IsNullOrWhiteSpace(dto.Title) ? "Entry" : dto.Title
            };
            db.CatalogEntries.Add(entity);
            await db.SaveChangesAsync();
            return Ok(new { id = entity.Id, tenantId = entity.TenantId, title = entity.Title });
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Update(Guid id, [FromBody] CatalogEntryDto dto)
        {
            string tenant = Request.Headers["X-Tenant-Id"].ToString();
            CatalogEntryEntity? entity = await db.CatalogEntries.FirstOrDefaultAsync(x => x.Id == id);
            if (entity is null || !string.Equals(entity.TenantId, tenant, StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(403);
            }

            entity.Title = string.IsNullOrWhiteSpace(dto.Title) ? entity.Title : dto.Title;
            await db.SaveChangesAsync();
            return Ok(new { id = entity.Id, tenantId = entity.TenantId, title = entity.Title });
        }
    }

    public sealed class SharedCatalogStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            SqliteConnection conn = new("Data Source=SharedCatalog_" + Guid.NewGuid().ToString("N") + ";Mode=Memory;Cache=Shared");
            conn.Open();
            services.AddSingleton(conn);
            services.AddDbContext<SharedCatalogDbContext>(o => o.UseSqlite(conn));
            ConfigureExplicitControllers(services, typeof(SharedCatalogEntriesController));
        }

        public void Configure(IApplicationBuilder app)
        {
            using IServiceScope scope = app.ApplicationServices.CreateScope();
            SharedCatalogDbContext db = scope.ServiceProvider.GetRequiredService<SharedCatalogDbContext>();
            db.Database.EnsureCreated();

            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private sealed class MultiTenantHeaderAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "HeaderTest";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
            SecurityPersonaDescriptor.AuthorizedOwner
            or SecurityPersonaDescriptor.IntraTenantNonOwner
            or SecurityPersonaDescriptor.CrossTenantAttacker;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            (string tenant, string token) = request.Persona switch
            {
                SecurityPersonaDescriptor.CrossTenantAttacker => ("tenant-b", "token-b"),
                SecurityPersonaDescriptor.IntraTenantNonOwner => ("tenant-a", "token-a2"),
                _ => ("tenant-a", "token-a")
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                BearerToken = token,
                TenantHeaderName = "X-Tenant-Id",
                TenantHeaderValue = tenant,
                ClaimTenantId = tenant
            });
        }
    }
}
