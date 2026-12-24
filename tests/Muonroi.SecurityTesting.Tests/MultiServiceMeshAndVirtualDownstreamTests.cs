using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// End-to-end tests for multi-service in-process HTTP/event mesh verification (<c>MSEC305</c>/<c>MSEC306</c>),
/// zero-trust virtual downstream chaos resilience (<c>MSEC306</c>), portable <c>security-graph.json</c> export,
/// and SARIF v2.1.0 canonical rule descriptors (<c>MSEC301</c>–<c>MSEC308</c>).
/// </summary>
public sealed class MultiServiceMeshAndVirtualDownstreamTests
{
    [Fact]
    public async Task Mesh_VerifyTenantAndAuthPropagation_Catches_MSEC305_When_Orders_Drops_TenantHeader()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<OrdersStartup>("orders")
            .AddService<BillingStartup>("billing")
            .RouteHttp("orders", "https://billing.internal", "billing");

        IReadOnlyList<MSecurityFinding> findings = await mesh.VerifyTenantAndAuthPropagationAsync(
            entryService: "orders",
            method: HttpMethod.Post,
            relativeUri: "/api/orders/leaky",
            expectedTenantId: "tenant-alpha",
            bearerToken: "mesh-alpha-token",
            jsonBody: "{\"amount\":125}");

        mesh.RecordedCrossServiceCalls.Should().ContainSingle();
        MeshHttpCallRecord hop = mesh.RecordedCrossServiceCalls[0];
        hop.SourceService.Should().Be("orders");
        hop.TargetService.Should().Be("billing");
        hop.RequestUri.Should().Be("https://billing.internal/api/charges");
        hop.StatusCode.Should().Be(StatusCodes.Status200OK);
        hop.TenantHeaderValue.Should().BeNull();

        findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC305
            && f.Severity == MSecuritySeverity.Critical
            && f.OwaspApiCategory == "API1:2023"
            && f.OwaspTop10Category == "A01:2025"
            && f.CweId == "CWE-441"
            && f.IsRuntimeFinding);
    }

    [Fact]
    public async Task Mesh_VerifyTenantAndAuthPropagation_Passes_When_Orders_Propagates_TenantAndAuth()
    {
        await using SecurityMeshHost mesh = new();
        mesh.AddService<OrdersStartup>("orders")
            .AddService<BillingStartup>("billing")
            .RouteHttp("orders", "https://billing.internal", "billing");

        IReadOnlyList<MSecurityFinding> findings = await mesh.VerifyTenantAndAuthPropagationAsync(
            entryService: "orders",
            method: HttpMethod.Post,
            relativeUri: "/api/orders/secure",
            expectedTenantId: "tenant-alpha",
            bearerToken: "mesh-alpha-token",
            jsonBody: "{\"amount\":125}");

        mesh.RecordedCrossServiceCalls.Should().ContainSingle();
        MeshHttpCallRecord hop = mesh.RecordedCrossServiceCalls[0];
        hop.SourceService.Should().Be("orders");
        hop.TargetService.Should().Be("billing");
        hop.TenantHeaderValue.Should().Be("tenant-alpha");
        hop.HadAuthorizationHeader.Should().BeTrue();
        hop.StatusCode.Should().Be(StatusCodes.Status200OK);

        findings.Should().BeEmpty();
    }

    [Fact]
    public async Task Mesh_VerifyEventIdempotency_Catches_MSEC306_On_Duplicate_And_Passes_When_Deduplicated()
    {
        await using SecurityMeshHost mesh = new();
        List<string> nonIdempotentLedger = [];
        mesh.EventBridge.Subscribe("OrderPaidUnsafe", (envelope, _) =>
        {
            nonIdempotentLedger.Add(envelope.EventId);
            return Task.CompletedTask;
        });

        MeshEventEnvelope unsafeEnvelope = new(
            EventId: "evt-dup-1001",
            EventType: "OrderPaidUnsafe",
            SourceService: "orders",
            TenantId: "tenant-alpha",
            PayloadJson: "{\"orderId\":42,\"amount\":125}");

        IReadOnlyList<MSecurityFinding> unsafeFindings = await mesh.VerifyEventIdempotencyAsync(
            unsafeEnvelope,
            () => Task.FromResult(nonIdempotentLedger.Count));

        nonIdempotentLedger.Should().HaveCount(2);
        unsafeFindings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC306
            && f.Severity == MSecuritySeverity.High
            && f.OwaspApiCategory == "API4:2023"
            && f.OwaspTop10Category == "A04:2025"
            && f.CweId == "CWE-841"
            && f.IsRuntimeFinding);

        HashSet<string> processedIds = new(StringComparer.Ordinal);
        List<string> idempotentLedger = [];
        mesh.EventBridge.Subscribe("OrderPaidIdempotent", (envelope, _) =>
        {
            if (processedIds.Add(envelope.EventId))
            {
                idempotentLedger.Add(envelope.EventId);
            }

            return Task.CompletedTask;
        });

        MeshEventEnvelope safeEnvelope = new(
            EventId: "evt-safe-2002",
            EventType: "OrderPaidIdempotent",
            SourceService: "orders",
            TenantId: "tenant-alpha",
            PayloadJson: "{\"orderId\":99,\"amount\":250}");

        IReadOnlyList<MSecurityFinding> safeFindings = await mesh.VerifyEventIdempotencyAsync(
            safeEnvelope,
            () => Task.FromResult(idempotentLedger.Count));

        idempotentLedger.Should().ContainSingle().Which.Should().Be("evt-safe-2002");
        safeFindings.Should().BeEmpty();
    }

    [Fact]
    public async Task VirtualDownstream_Catches_MSEC306_When_Service_Fails_With_Unhandled_500_And_Passes_On_Graceful_503()
    {
        VirtualDownstreamMessageHandler virtualDownstream = new(
            "https://payments.external",
            VirtualDownstreamMode.Healthy,
            "{\"approved\":true}");

        await using MuonroiSecurityWebAppFactory<CheckoutServiceStartup> factory = new(
            new MuonroiSecurityTestOptions(),
            services => services.AddVirtualDownstream(virtualDownstream));

        using HttpClient client = factory.CreateSecurityClient();
        VirtualDownstreamResilienceVerifier verifier = new();

        IReadOnlyList<MSecurityFinding> unsafeFindings = await verifier.VerifyAsync(
            client,
            virtualDownstream,
            HttpMethod.Post,
            "/api/checkout/unsafe",
            "{\"amount\":50}");

        unsafeFindings.Should().HaveCount(3);
        unsafeFindings.Should().OnlyContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC306
            && f.Severity == MSecuritySeverity.High
            && f.OwaspApiCategory == "API10:2023"
            && f.OwaspTop10Category == "A10:2025"
            && f.CweId == "CWE-755"
            && f.IsRuntimeFinding);
        unsafeFindings.Select(static f => f.LocationMember).Should().BeEquivalentTo(
        [
            nameof(VirtualDownstreamMode.ServiceUnavailable503),
            nameof(VirtualDownstreamMode.Timeout),
            nameof(VirtualDownstreamMode.MalformedJson)
        ]);

        IReadOnlyList<MSecurityFinding> resilientFindings = await verifier.VerifyAsync(
            client,
            virtualDownstream,
            HttpMethod.Post,
            "/api/checkout/resilient",
            "{\"amount\":50}");

        resilientFindings.Should().BeEmpty();
    }

    [Fact]
    public async Task Orchestrator_Writes_Valid_Portable_SecurityGraphJson_When_GraphOutputPath_Configured()
    {
        string tempGraphPath = Path.Combine(
            Path.GetTempPath(),
            "muonroi-security-graph-" + Guid.NewGuid().ToString("N") + ".json");

        try
        {
            MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<OrdersStartup>(options =>
            {
                options.GraphOutputPath = tempGraphPath;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
            });

            File.Exists(tempGraphPath).Should().BeTrue();
            string json = await File.ReadAllTextAsync(tempGraphPath);

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement endpoints = doc.RootElement.GetProperty("Endpoints");
            endpoints.GetArrayLength().Should().Be(report.Graph.Endpoints.Count);
            endpoints.GetArrayLength().Should().BeGreaterThanOrEqualTo(2);

            List<string> routeTemplates = endpoints.EnumerateArray()
                .Select(static e => e.GetProperty("Transport").GetProperty("RouteTemplate").GetString() ?? string.Empty)
                .ToList();

            routeTemplates.Should().Contain("/api/orders/leaky");
            routeTemplates.Should().Contain("/api/orders/secure");
        }
        finally
        {
            if (File.Exists(tempGraphPath))
            {
                File.Delete(tempGraphPath);
            }
        }
    }

    [Fact]
    public void SarifReportWriter_Exports_Canonical_MSEC301_To_MSEC308_Rules_And_SimulationFlowChainsExecuted()
    {
        string[] expectedDeepRuleIds =
        [
            MSecurityRuleIds.MSEC301,
            MSecurityRuleIds.MSEC302,
            MSecurityRuleIds.MSEC303,
            MSecurityRuleIds.MSEC304,
            MSecurityRuleIds.MSEC305,
            MSecurityRuleIds.MSEC306,
            MSecurityRuleIds.MSEC308
        ];

        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph { ApplicationName = "MeshCommerce.Api" },
            Coverage = new MSecurityCoverageAxisReport
            {
                TotalEndpoints = 6,
                StaticAuditedEndpoints = 6,
                SimulationFlowChainsExecuted = 19
            },
            Findings = expectedDeepRuleIds
                .Select(ruleId => new MSecurityFinding
                {
                    RuleId = ruleId,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-755",
                    EndpointId = $"POST /api/sim/{ruleId.ToLowerInvariant()}",
                    Message = $"Simulated finding for {ruleId}.",
                    IsRuntimeFinding = true
                })
                .ToArray()
        };

        SarifReportWriter writer = new();
        string sarifJson = writer.Serialize(report);

        using JsonDocument doc = JsonDocument.Parse(sarifJson);
        JsonElement run = doc.RootElement.GetProperty("runs")[0];

        run.GetProperty("properties")
            .GetProperty("simulationFlowChainsExecuted")
            .GetInt32()
            .Should()
            .Be(19);

        List<string> registeredRuleIds = run
            .GetProperty("tool")
            .GetProperty("driver")
            .GetProperty("rules")
            .EnumerateArray()
            .Select(static r => r.GetProperty("id").GetString() ?? string.Empty)
            .ToList();

        registeredRuleIds.Should().Contain(expectedDeepRuleIds);

        List<string> resultRuleIds = run
            .GetProperty("results")
            .EnumerateArray()
            .Select(static r => r.GetProperty("ruleId").GetString() ?? string.Empty)
            .ToList();

        resultRuleIds.Should().BeEquivalentTo(expectedDeepRuleIds);
    }
}

public sealed record MeshOrderPayload(decimal Amount);

[ApiController]
[Route("api/orders")]
public sealed class OrdersMeshController(IHttpClientFactory httpClientFactory) : ControllerBase
{
    [HttpPost("leaky")]
    [AllowAnonymous]
    [MPublicEndpoint("Test fixture for dropped tenant propagation")]
    public async Task<IActionResult> CreateLeakyOrder([FromBody] MeshOrderPayload payload, CancellationToken cancellationToken)
    {
        HttpClient billingClient = httpClientFactory.CreateClient("billing");
        using HttpRequestMessage downstream = new(HttpMethod.Post, "https://billing.internal/api/charges")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        // Intentionally drops X-Tenant-Id and Authorization headers to trigger MSEC305
        using HttpResponseMessage response = await billingClient.SendAsync(downstream, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        return StatusCode((int)response.StatusCode, body);
    }

    [HttpPost("secure")]
    [AllowAnonymous]
    [MPublicEndpoint("Test fixture for clean tenant and auth propagation")]
    public async Task<IActionResult> CreateSecureOrder([FromBody] MeshOrderPayload payload, CancellationToken cancellationToken)
    {
        HttpClient billingClient = httpClientFactory.CreateClient("billing");
        using HttpRequestMessage downstream = new(HttpMethod.Post, "https://billing.internal/api/charges")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        if (Request.Headers.TryGetValue("X-Tenant-Id", out Microsoft.Extensions.Primitives.StringValues tenantValues))
        {
            downstream.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantValues.ToString());
        }

        if (Request.Headers.TryGetValue("Authorization", out Microsoft.Extensions.Primitives.StringValues authValues))
        {
            downstream.Headers.TryAddWithoutValidation("Authorization", authValues.ToString());
        }

        using HttpResponseMessage response = await billingClient.SendAsync(downstream, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        return StatusCode((int)response.StatusCode, body);
    }
}

[ApiController]
[Route("api/charges")]
public sealed class BillingMeshController : ControllerBase
{
    [HttpPost]
    [AllowAnonymous]
    [MPublicEndpoint("In-process downstream billing receiver")]
    public IActionResult Charge([FromBody] MeshOrderPayload payload)
    {
        string? tenant = Request.Headers["X-Tenant-Id"].FirstOrDefault();
        bool hasAuth = Request.Headers.ContainsKey("Authorization");
        return Ok(new { charged = payload.Amount, tenant, hasAuth });
    }
}

[ApiController]
[Route("api/checkout")]
public sealed class CheckoutResilienceController(
    IHttpClientFactory httpClientFactory,
    ILogger<CheckoutResilienceController> logger) : ControllerBase
{
    [HttpPost("unsafe")]
    [AllowAnonymous]
    [MPublicEndpoint("Test fixture with unhandled downstream failures")]
    public async Task<IActionResult> UnsafeCheckout([FromBody] MeshOrderPayload payload, CancellationToken cancellationToken)
    {
        try
        {
            HttpClient paymentClient = httpClientFactory.CreateClient("payments");
            using HttpRequestMessage req = new(HttpMethod.Post, "https://payments.external/api/charge")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            using HttpResponseMessage response = await paymentClient.SendAsync(req, cancellationToken);
            response.EnsureSuccessStatusCode();
            string raw = await response.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument parsed = JsonDocument.Parse(raw);
            return Ok(new { approved = parsed.RootElement.GetProperty("approved").GetBoolean() });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[CheckoutResilienceController] Unhandled downstream failure in unsafe endpoint.");
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.ToString() });
        }
    }

    [HttpPost("resilient")]
    [AllowAnonymous]
    [MPublicEndpoint("Test fixture mapping downstream failures to 503 ProblemDetails")]
    public async Task<IActionResult> ResilientCheckout([FromBody] MeshOrderPayload payload, CancellationToken cancellationToken)
    {
        try
        {
            HttpClient paymentClient = httpClientFactory.CreateClient("payments");
            using HttpRequestMessage req = new(HttpMethod.Post, "https://payments.external/api/charge")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            using HttpResponseMessage response = await paymentClient.SendAsync(req, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "[CheckoutResilienceController] Payment gateway returned HTTP {StatusCode}.",
                    (int)response.StatusCode);

                return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
                {
                    Title = "Payment downstream unavailable",
                    Status = StatusCodes.Status503ServiceUnavailable,
                    Detail = "Please retry shortly."
                });
            }

            string raw = await response.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument parsed = JsonDocument.Parse(raw);
            return Ok(new { approved = parsed.RootElement.GetProperty("approved").GetBoolean() });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(
                ex,
                "[CheckoutResilienceController] Mapped downstream fault ({ExceptionType}) to 503 ProblemDetails.",
                ex.GetType().Name);

            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Title = "Payment downstream degraded",
                Status = StatusCodes.Status503ServiceUnavailable,
                Detail = "Downstream service could not be reached or returned an invalid payload."
            });
        }
    }
}

public sealed class OrdersStartup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddHttpClient("billing");
        ConfigureScopedControllers(services, typeof(OrdersMeshController));
    }

    public void Configure(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }

    internal static void ConfigureScopedControllers(IServiceCollection services, params Type[] controllers)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(OrdersStartup).Assembly));

            List<ControllerFeatureProvider> existingProviders = apm.FeatureProviders
                .OfType<ControllerFeatureProvider>()
                .ToList();

            foreach (ControllerFeatureProvider provider in existingProviders)
            {
                apm.FeatureProviders.Remove(provider);
            }

            apm.FeatureProviders.Add(new ScopedMeshControllerFeatureProvider(controllers));
        });
    }

    private sealed class ScopedMeshControllerFeatureProvider(params Type[] controllerTypes)
        : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllerTypes];

        protected override bool IsController(TypeInfo typeInfo)
            => _allowed.Contains(typeInfo.AsType());
    }
}

public sealed class BillingStartup
{
    public void ConfigureServices(IServiceCollection services)
    {
        OrdersStartup.ConfigureScopedControllers(services, typeof(BillingMeshController));
    }

    public void Configure(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}

public sealed class CheckoutServiceStartup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddHttpClient("payments");
        OrdersStartup.ConfigureScopedControllers(services, typeof(CheckoutResilienceController));
    }

    public void Configure(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}
