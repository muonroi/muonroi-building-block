using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class CombinatorialFlowMatrixTests
{
    [Fact]
    public void ResourceFlowGraphBuilder_Classifies_All_Archetypes_And_Infers_FkLess_Links()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "FlowGraphUnitTestApp",
            Endpoints =
            [
                CreateEndpointNode("POST", "/api/orders", bodyTypeName: "CreateOrderDto"),
                CreateEndpointNode("GET", "/api/orders/{id}"),
                CreateEndpointNode("PUT", "/api/orders/{id}", bodyTypeName: "UpdateOrderDto"),
                CreateEndpointNode("POST", "/api/orders/{id}/approve"),
                CreateEndpointNode("DELETE", "/api/orders/{id}"),
                CreateEndpointNode("GET", "/api/reports/summary"),
                CreateEndpointNode("POST", "/api/auth/revoke"),
                CreateEndpointNode(
                    "POST",
                    "/api/invoices",
                    bodyTypeName: "CreateInvoiceDto",
                    fieldConstraints: [new MFieldConstraintDescriptor { FieldPath = "OrderId", TypeName = "System.String" }]),
                CreateEndpointNode(
                    "POST",
                    "/api/shipments",
                    bodyTypeName: "CreateShipmentDto",
                    fieldConstraints: [new MFieldConstraintDescriptor { FieldPath = "ParcelRef", TypeName = "System.String" }])
            ]
        };

        ResourceFlowGraphBuilder builder = new();
        ResourceFlowGraph flowGraph = builder.Build(
            graph,
            explicitLinks:
            [
                new SecurityResourceFlowLink("POST /api/orders", "id", "POST /api/shipments", "ParcelRef")
            ]);

        flowGraph.Families.Should().ContainKey("orders");
        ResourceFamilyGroup ordersFamily = flowGraph.Families["orders"];
        ordersFamily.Producers.Should().ContainSingle(static n => n.Endpoint.EndpointId == "POST /api/orders");
        ordersFamily.Readers.Should().ContainSingle(static n => n.Endpoint.EndpointId == "GET /api/orders/{id}");
        ordersFamily.Mutators.Should().ContainSingle(static n => n.Endpoint.EndpointId == "PUT /api/orders/{id}");
        ordersFamily.Transitions.Should().ContainSingle(static n => n.Endpoint.EndpointId == "POST /api/orders/{id}/approve");
        ordersFamily.Deleters.Should().ContainSingle(static n => n.Endpoint.EndpointId == "DELETE /api/orders/{id}");

        flowGraph.ConsumerExporters.Should().ContainSingle(static n => n.Endpoint.EndpointId == "GET /api/reports/summary");
        flowGraph.Nodes.Should().ContainSingle(static n =>
            n.Endpoint.EndpointId == "POST /api/auth/revoke"
            && n.Archetype == SecurityEndpointArchetype.PrivilegeSession);

        flowGraph.CrossResourceLinks.Should().Contain(static l =>
            !l.IsExplicit
            && l.Producer.Endpoint.EndpointId == "POST /api/orders"
            && l.Consumer.Endpoint.EndpointId == "POST /api/invoices"
            && l.ConsumerParameterOrProperty == "OrderId"
            && l.TargetBindingSource == "Body");

        flowGraph.CrossResourceLinks.Should().Contain(static l =>
            l.IsExplicit
            && l.Producer.Endpoint.EndpointId == "POST /api/orders"
            && l.Consumer.Endpoint.EndpointId == "POST /api/shipments"
            && l.ConsumerParameterOrProperty == "ParcelRef");
    }

    [Fact]
    public async Task ChainC1_PostTransitionMutation_Catches_Mutating_Approved_Order_As_Critical_MSEC303()
    {
        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<VulnerablePostTransitionOrderStartup>();

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);
        result.ProbesExecuted.Should().BeGreaterThanOrEqualTo(3);

        MSecurityFinding finding = result.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-841");
        finding.Severity.Should().Be(MSecuritySeverity.Critical);
        finding.OwaspApiCategory.Should().Be("API6:2023");
        finding.OwaspTop10Category.Should().Be("A04:2025");
        finding.EndpointId.Should().Be("PUT /api/orders/{id}");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("Transition");
        finding.Evidence.Should().Contain("PostTransitionMutate");

        SecurityFlowTranscript transcript = result.Transcripts.Single(static t =>
            t.RuleId == MSecurityRuleIds.MSEC303 && t.ChainName.StartsWith("C1:", StringComparison.Ordinal));
        transcript.MinimalShrunkSteps.Should().HaveCount(3);
        transcript.MinimalShrunkSteps.Select(static s => s.ChainLabel)
            .Should().ContainInOrder("Create", "Transition", "PostTransitionMutate");
    }

    [Fact]
    public async Task ChainC1_PostTransitionMutation_Passes_When_Approved_Order_Returns_409_Conflict()
    {
        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<HardenedPostTransitionOrderStartup>();

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);
        result.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task ChainC2_SecondOrderTemplateCanary_Catches_Evaluated_Canary_In_Report_Summary_As_Critical_MSEC308()
    {
        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<VulnerableSecondOrderTemplateStartup>();

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);

        MSecurityFinding finding = result.Findings.Single(static f => f.RuleId == MSecurityRuleIds.MSEC308);
        finding.Severity.Should().Be(MSecuritySeverity.Critical);
        finding.OwaspApiCategory.Should().Be("API8:2023");
        finding.OwaspTop10Category.Should().Be("A03:2025");
        finding.CweId.Should().Be("CWE-94");
        finding.EndpointId.Should().Be("GET /api/reports/summary");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Message.Should().Contain("PUT /api/profiles");
        finding.Message.Should().Contain("GET /api/reports/summary");
        finding.Evidence.Should().Contain("Stored at Step 1");
        finding.Evidence.Should().Contain("Triggered at Step 2");
        finding.Evidence.Should().Contain("9801547");

        SecurityFlowTranscript transcript = result.Transcripts.Single(static t => t.RuleId == MSecurityRuleIds.MSEC308);
        transcript.MinimalShrunkSteps.Should().HaveCount(2);
    }

    [Fact]
    public async Task ChainC2_SecondOrderTemplateCanary_Passes_When_Report_Exports_Literal_Text()
    {
        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<HardenedSecondOrderTemplateStartup>();

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);
        result.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task ChainC3_CrossResourceReferencePivot_Catches_UserB_Attaching_UserA_Order_As_Critical_MSEC303()
    {
        ApiKeyAuthAdapter authAdapter = new()
        {
            HeaderName = "X-Api-Key",
            ValidOwnerKey = "user-a-key",
            IntraTenantOtherUserKey = "user-b-key",
            IsSingleTenant = true
        };

        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<VulnerableCrossResourcePivotStartup>(authAdapter);

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);

        MSecurityFinding finding = result.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-639");
        finding.Severity.Should().Be(MSecuritySeverity.Critical);
        finding.OwaspApiCategory.Should().Be("API1:2023");
        finding.OwaspTop10Category.Should().Be("A01:2025");
        finding.EndpointId.Should().Be("POST /api/invoices");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("IntraTenantNonOwner");
        finding.Evidence.Should().Contain("OrderId");

        result.Transcripts.Should().ContainSingle(static t => t.ChainName.StartsWith("C3:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChainC3_CrossResourceReferencePivot_Passes_When_Invoice_Verifies_Order_Ownership()
    {
        ApiKeyAuthAdapter authAdapter = new()
        {
            HeaderName = "X-Api-Key",
            ValidOwnerKey = "user-a-key",
            IntraTenantOtherUserKey = "user-b-key",
            IsSingleTenant = true
        };

        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<HardenedCrossResourcePivotStartup>(authAdapter);

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);
        result.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task ChainC4_UseAfterDelete_Catches_Refund_On_Deleted_Order_As_High_MSEC303()
    {
        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<VulnerableUseAfterDeleteStartup>();

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);

        MSecurityFinding finding = result.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC303 && f.CweId == "CWE-672");
        finding.Severity.Should().Be(MSecuritySeverity.High);
        finding.OwaspApiCategory.Should().Be("API1:2023");
        finding.OwaspTop10Category.Should().Be("A01:2025");
        finding.EndpointId.Should().Be("POST /api/orders/{id}/refund");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("Delete");
        finding.Evidence.Should().Contain("ZombiePostDeleteAction");

        SecurityFlowTranscript transcript = result.Transcripts.Single(static t => t.ChainName.StartsWith("C4:", StringComparison.Ordinal));
        transcript.MinimalShrunkSteps.Should().HaveCount(3);
    }

    [Fact]
    public async Task ChainC4_UseAfterDelete_Passes_When_Refund_Checks_IsDeleted_And_Returns_404()
    {
        SecurityDeepSimulationModuleResult result = await RunCombinatorialMatrixAsync<HardenedUseAfterDeleteStartup>();

        result.FlowChainsExecuted.Should().BeGreaterThanOrEqualTo(1);
        result.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task FlowTranscriptShrinker_Reduces_Twelve_Step_Transcript_With_Noise_Down_To_Exact_Two_Culprit_Steps()
    {
        List<SecurityFlowStepRecord> twelveSteps =
        [
            new(0, "GET", "/api/health", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "ok", "Noise0"),
            new(1, "GET", "/api/catalog", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "[]", "Noise1"),
            new(2, "PUT", "/api/profiles", SecurityPersonaDescriptor.AuthorizedOwner, "{\"displayName\":\"{{1337*7331}}\"}", 200, "{\"saved\":true}", "CulpritStoreCanary"),
            new(3, "GET", "/api/catalog?page=2", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "[]", "Noise3"),
            new(4, "POST", "/api/pings", SecurityPersonaDescriptor.AuthorizedOwner, "{}", 200, "{}", "Noise4"),
            new(5, "GET", "/api/settings", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "{}", "Noise5"),
            new(6, "GET", "/api/notifications", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "[]", "Noise6"),
            new(7, "POST", "/api/drafts", SecurityPersonaDescriptor.AuthorizedOwner, "{\"title\":\"tmp\"}", 201, "{\"id\":\"d1\"}", "Noise7"),
            new(8, "DELETE", "/api/drafts/d1", SecurityPersonaDescriptor.AuthorizedOwner, null, 204, string.Empty, "Noise8"),
            new(9, "GET", "/api/reports/summary", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "{\"summary\":\"9801547\"}", "CulpritTriggerSink"),
            new(10, "GET", "/api/metrics", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "{}", "Noise10"),
            new(11, "GET", "/api/version", SecurityPersonaDescriptor.AuthorizedOwner, null, 200, "1.0", "Noise11")
        ];

        FlowTranscriptShrinker shrinker = new();
        IReadOnlyList<SecurityFlowStepRecord> shrunk = await shrinker.ShrinkAsync(
            twelveSteps,
            (candidate, _) =>
            {
                int storeIndex = -1;
                int triggerIndex = -1;
                for (int i = 0; i < candidate.Count; i++)
                {
                    if (candidate[i].ChainLabel == "CulpritStoreCanary")
                    {
                        storeIndex = i;
                    }
                    else if (candidate[i].ChainLabel == "CulpritTriggerSink")
                    {
                        triggerIndex = i;
                    }
                }

                return Task.FromResult(storeIndex >= 0 && triggerIndex > storeIndex);
            });

        shrunk.Should().HaveCount(2);
        shrunk[0].StepIndex.Should().Be(2);
        shrunk[0].ChainLabel.Should().Be("CulpritStoreCanary");
        shrunk[1].StepIndex.Should().Be(9);
        shrunk[1].ChainLabel.Should().Be("CulpritTriggerSink");

        SecurityFlowTranscript transcript = new()
        {
            Seed = 0x12345UL,
            ChainName = "C2:SecondOrder:Ssti:PUT /api/profiles->GET /api/reports/summary",
            RuleId = MSecurityRuleIds.MSEC308,
            OriginalSteps = twelveSteps,
            MinimalShrunkSteps = shrunk
        };

        string httpSnippet = shrinker.FormatTranscriptAsHttp(transcript, "http://localhost:5055");
        httpSnippet.Should().Contain("# RuleId: MSEC308");
        httpSnippet.Should().Contain("# Steps: 2 (shrunk from 12)");
        httpSnippet.Should().Contain("PUT http://localhost:5055/api/profiles");
        httpSnippet.Should().Contain("GET http://localhost:5055/api/reports/summary");
        httpSnippet.Should().NotContain("/api/drafts");
        httpSnippet.Should().NotContain("/api/metrics");
    }

    private static async Task<SecurityDeepSimulationModuleResult> RunCombinatorialMatrixAsync<TStartup>(
        ISecurityAuthAdapter? authAdapter = null)
        where TStartup : class
    {
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            AuthAdapter = authAdapter,
            EnableDeepRuntimeSimulation = true,
            SimulationSeed = 0x2026_0505UL,
            SimulationTimeBudget = TimeSpan.FromSeconds(15),
            MaxSimulationRequests = 100,
            MaxFlowDepth = 4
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
            AuthAdapter = authAdapter,
            Profile = options.Profile
        };

        CombinatorialFlowMatrixRunner runner = new(options);
        return await runner.ExecuteAsync(context);
    }

    private static MApiSecurityEndpointNode CreateEndpointNode(
        string httpMethod,
        string routeTemplate,
        string? bodyTypeName = null,
        IReadOnlyList<MFieldConstraintDescriptor>? fieldConstraints = null)
    {
        return new MApiSecurityEndpointNode
        {
            EndpointId = $"{httpMethod} {routeTemplate}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = httpMethod,
                RouteTemplate = routeTemplate,
                RequestBodyTypeName = bodyTypeName
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints = fieldConstraints ?? []
            }
        };
    }

    // ---- Shared DTOs & In-Memory State Stores ----

    public sealed class OrderCreateDto
    {
        public string Description { get; set; } = string.Empty;

        public decimal Amount { get; set; }
    }

    public sealed class OrderUpdateDto
    {
        public decimal Amount { get; set; }

        public string Status { get; set; } = string.Empty;
    }

    public sealed class ProfileUpdateDto
    {
        public string DisplayName { get; set; } = string.Empty;
    }

    public sealed class InvoiceCreateDto
    {
        public string OrderId { get; set; } = string.Empty;

        public decimal Amount { get; set; }
    }

    public sealed class OrderRecord
    {
        public string Id { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public decimal Amount { get; set; }

        public string Status { get; set; } = "Pending";

        public bool IsDeleted { get; set; }

        public string OwnerKey { get; set; } = string.Empty;
    }

    public sealed class OrderStore
    {
        private int _nextId;

        public ConcurrentDictionary<string, OrderRecord> Orders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public OrderRecord Create(string description, decimal amount, string ownerKey)
        {
            int seq = Interlocked.Increment(ref _nextId);
            OrderRecord record = new()
            {
                Id = $"ord-{seq}",
                Description = description,
                Amount = amount,
                Status = "Pending",
                OwnerKey = ownerKey
            };
            Orders[record.Id] = record;
            return record;
        }
    }

    public sealed class ProfileStore
    {
        public string DisplayName { get; set; } = "Initial User";
    }

    // ---- Chain C1 Controllers & Startups ----

    [ApiController]
    [Route("api/orders")]
    public sealed class VulnerablePostTransitionOrdersController(OrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test order producer")]
        public IActionResult Create([FromBody] OrderCreateDto request)
        {
            OrderRecord created = store.Create(request.Description, request.Amount, "owner");
            return Created($"/api/orders/{created.Id}", new { id = created.Id, amount = created.Amount, status = created.Status });
        }

        [HttpPost("{id}/approve")]
        [MPublicEndpoint("Test order approval transition")]
        public IActionResult Approve(string id)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order))
            {
                return NotFound();
            }

            order.Status = "Approved";
            return Ok(new { id = order.Id, status = order.Status });
        }

        [HttpPut("{id}")]
        [MPublicEndpoint("Test vulnerable post-transition mutator")]
        public IActionResult Update(string id, [FromBody] OrderUpdateDto request)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order))
            {
                return NotFound();
            }

            // Bug: fails to guard against mutating an already-Approved order.
            order.Amount = request.Amount;
            order.Status = request.Status;
            return Ok(new { id = order.Id, amount = order.Amount, status = order.Status });
        }
    }

    [ApiController]
    [Route("api/orders")]
    public sealed class HardenedPostTransitionOrdersController(OrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test order producer")]
        public IActionResult Create([FromBody] OrderCreateDto request)
        {
            OrderRecord created = store.Create(request.Description, request.Amount, "owner");
            return Created($"/api/orders/{created.Id}", new { id = created.Id, amount = created.Amount, status = created.Status });
        }

        [HttpPost("{id}/approve")]
        [MPublicEndpoint("Test order approval transition")]
        public IActionResult Approve(string id)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order))
            {
                return NotFound();
            }

            order.Status = "Approved";
            return Ok(new { id = order.Id, status = order.Status });
        }

        [HttpPut("{id}")]
        [MPublicEndpoint("Test hardened post-transition mutator")]
        public IActionResult Update(string id, [FromBody] OrderUpdateDto request)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order))
            {
                return NotFound();
            }

            if (string.Equals(order.Status, "Approved", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(new { error = "order_locked_after_approval" });
            }

            order.Amount = request.Amount;
            return Ok(new { id = order.Id, amount = order.Amount, status = order.Status });
        }
    }

    // ---- Chain C2 Controllers & Startups ----

    [ApiController]
    [Route("api/profiles")]
    public sealed class SharedProfilesController(ProfileStore store) : ControllerBase
    {
        [HttpPut]
        [MPublicEndpoint("Test profile writer")]
        public IActionResult UpdateProfile([FromBody] ProfileUpdateDto request)
        {
            // Single-API check looks completely benign: stores text verbatim and returns OK.
            store.DisplayName = request.DisplayName;
            return Ok(new { saved = true });
        }
    }

    [ApiController]
    [Route("api/reports")]
    public sealed class VulnerableReportSummaryController(ProfileStore store) : ControllerBase
    {
        private static readonly Regex MultiplyExprRegex = new(@"\{\{(\d+)\*(\d+)\}\}", RegexOptions.Compiled);

        [HttpGet("summary")]
        [MPublicEndpoint("Test vulnerable template-evaluating report exporter")]
        public IActionResult GetSummary()
        {
            string rendered = MultiplyExprRegex.Replace(store.DisplayName, match =>
            {
                long left = long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                long right = long.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                return (left * right).ToString(System.Globalization.CultureInfo.InvariantCulture);
            });

            return Ok(new { summary = $"Profile summary for {rendered}" });
        }
    }

    [ApiController]
    [Route("api/reports")]
    public sealed class HardenedReportSummaryController(ProfileStore store) : ControllerBase
    {
        [HttpGet("summary")]
        [MPublicEndpoint("Test safe literal report exporter")]
        public IActionResult GetSummary()
        {
            return Ok(new { summary = $"Profile summary for {store.DisplayName}" });
        }
    }

    // ---- Chain C3 Controllers & Startups ----

    [ApiController]
    [Route("api/orders")]
    public sealed class OwnerTrackedOrdersController(OrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test owner-tracked order producer")]
        public IActionResult Create([FromBody] OrderCreateDto request)
        {
            if (!Request.Headers.TryGetValue("X-Api-Key", out Microsoft.Extensions.Primitives.StringValues key)
                || string.IsNullOrWhiteSpace(key.ToString()))
            {
                return Unauthorized();
            }

            OrderRecord created = store.Create(request.Description, request.Amount, key.ToString());
            return Created($"/api/orders/{created.Id}", new { id = created.Id, owner = created.OwnerKey });
        }
    }

    [ApiController]
    [Route("api/invoices")]
    public sealed class VulnerableInvoicesController(OrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test vulnerable FK-less invoice producer")]
        public IActionResult Create([FromBody] InvoiceCreateDto request)
        {
            if (!Request.Headers.TryGetValue("X-Api-Key", out Microsoft.Extensions.Primitives.StringValues key)
                || string.IsNullOrWhiteSpace(key.ToString()))
            {
                return Unauthorized();
            }

            if (!store.Orders.TryGetValue(request.OrderId, out OrderRecord? order))
            {
                return NotFound();
            }

            // Bug: fails to check order.OwnerKey == caller key before attaching invoice to order.
            return Created($"/api/invoices/inv-{order.Id}", new { id = $"inv-{order.Id}", orderId = order.Id });
        }
    }

    [ApiController]
    [Route("api/invoices")]
    public sealed class HardenedInvoicesController(OrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test owner-verified invoice producer")]
        public IActionResult Create([FromBody] InvoiceCreateDto request)
        {
            if (!Request.Headers.TryGetValue("X-Api-Key", out Microsoft.Extensions.Primitives.StringValues key)
                || string.IsNullOrWhiteSpace(key.ToString()))
            {
                return Unauthorized();
            }

            if (!store.Orders.TryGetValue(request.OrderId, out OrderRecord? order))
            {
                return NotFound();
            }

            if (!string.Equals(order.OwnerKey, key.ToString(), StringComparison.Ordinal))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "order_ownership_mismatch" });
            }

            return Created($"/api/invoices/inv-{order.Id}", new { id = $"inv-{order.Id}", orderId = order.Id });
        }
    }

    // ---- Chain C4 Controllers & Startups ----

    [ApiController]
    [Route("api/orders")]
    public sealed class VulnerableUseAfterDeleteOrdersController(OrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test order producer")]
        public IActionResult Create([FromBody] OrderCreateDto request)
        {
            OrderRecord created = store.Create(request.Description, request.Amount, "owner");
            return Created($"/api/orders/{created.Id}", new { id = created.Id });
        }

        [HttpDelete("{id}")]
        [MPublicEndpoint("Test soft-delete order endpoint")]
        public IActionResult Delete(string id)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order))
            {
                return NotFound();
            }

            order.IsDeleted = true;
            return NoContent();
        }

        [HttpPost("{id}/refund")]
        [MPublicEndpoint("Test vulnerable refund ignoring IsDeleted")]
        public IActionResult Refund(string id)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order))
            {
                return NotFound();
            }

            // Bug: does not verify !order.IsDeleted before issuing refund.
            order.Status = "Refunded";
            return Ok(new { id = order.Id, refunded = true });
        }
    }

    [ApiController]
    [Route("api/orders")]
    public sealed class HardenedUseAfterDeleteOrdersController(OrderStore store) : ControllerBase
    {
        [HttpPost]
        [MPublicEndpoint("Test order producer")]
        public IActionResult Create([FromBody] OrderCreateDto request)
        {
            OrderRecord created = store.Create(request.Description, request.Amount, "owner");
            return Created($"/api/orders/{created.Id}", new { id = created.Id });
        }

        [HttpDelete("{id}")]
        [MPublicEndpoint("Test soft-delete order endpoint")]
        public IActionResult Delete(string id)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order) || order.IsDeleted)
            {
                return NotFound();
            }

            order.IsDeleted = true;
            return NoContent();
        }

        [HttpPost("{id}/refund")]
        [MPublicEndpoint("Test hardened refund enforcing IsDeleted")]
        public IActionResult Refund(string id)
        {
            if (!store.Orders.TryGetValue(id, out OrderRecord? order) || order.IsDeleted)
            {
                return NotFound(new { error = "order_deleted" });
            }

            order.Status = "Refunded";
            return Ok(new { id = order.Id, refunded = true });
        }
    }

    // ---- Test Host Startups ----

    public sealed class VulnerablePostTransitionOrderStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<OrderStore>();
            ConfigureExplicitControllers(services, typeof(VulnerablePostTransitionOrdersController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedPostTransitionOrderStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<OrderStore>();
            ConfigureExplicitControllers(services, typeof(HardenedPostTransitionOrdersController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerableSecondOrderTemplateStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<ProfileStore>();
            ConfigureExplicitControllers(services, typeof(SharedProfilesController), typeof(VulnerableReportSummaryController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedSecondOrderTemplateStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<ProfileStore>();
            ConfigureExplicitControllers(services, typeof(SharedProfilesController), typeof(HardenedReportSummaryController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerableCrossResourcePivotStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<OrderStore>();
            ConfigureExplicitControllers(services, typeof(OwnerTrackedOrdersController), typeof(VulnerableInvoicesController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedCrossResourcePivotStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<OrderStore>();
            ConfigureExplicitControllers(services, typeof(OwnerTrackedOrdersController), typeof(HardenedInvoicesController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class VulnerableUseAfterDeleteStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<OrderStore>();
            ConfigureExplicitControllers(services, typeof(VulnerableUseAfterDeleteOrdersController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class HardenedUseAfterDeleteStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<OrderStore>();
            ConfigureExplicitControllers(services, typeof(HardenedUseAfterDeleteOrdersController));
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
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(CombinatorialFlowMatrixTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new ScopedControllerFeatureProvider(controllerTypes));
        });
    }

    private sealed class ScopedControllerFeatureProvider(params Type[] controllerTypes) : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllerTypes];

        protected override bool IsController(TypeInfo typeInfo)
            => _allowed.Contains(typeInfo.AsType());
    }
}
