using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Scenarios;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave29EnvelopeAndFlowBuilderTests
{
    // =========================================================================
    // 1. ResponseEnvelopeInspector (R1 + R2)
    // =========================================================================

    [Fact]
    public void ResponseEnvelopeInspector_TcisEnvelope_NeverHarvestsRootId_AndExtractsInnerEntityId()
    {
        const string rootCorrelationId = "aaaaaaaa-2901-4901-8901-000000000001";
        const string innerEntityId = "bbbbbbbb-2901-4901-8901-000000000002";

        string envelopeWithEntityId = $$$"""{"id":"{{{rootCorrelationId}}}","utcTime":"2026-12-24T00:00:00Z","source":0,"isSuccess":true,"data":{"entityId":"{{{innerEntityId}}}","name":"Order A"}}""";
        string envelopeWithDataTrue = $$$"""{"id":"{{{rootCorrelationId}}}","utcTime":"2026-12-24T00:00:00Z","isSuccess":true,"data":true}""";
        string envelopeWithoutDataProp = $$$"""{"id":"{{{rootCorrelationId}}}","utcTime":"2026-12-24T00:00:00Z","isSuccess":true,"message":"OK"}""";
        string envelopeIsSuccessFalse = $$$"""{"id":"{{{rootCorrelationId}}}","isSuccess":false,"errorCode":"ERR_DENIED","data":{"id":"{{{innerEntityId}}}"}}""";
        string nestedIsSuccessFalse = $$$"""{"id":"{{{rootCorrelationId}}}","isSuccess":true,"data":{"id":"{{{innerEntityId}}}","isSuccess":false,"errorCode":"INNER_DENIED"}}""";
        string paginatedEnvelope = $$$"""{"id":"{{{rootCorrelationId}}}","isSuccess":true,"data":{"totalCount":2,"items":[{"id":"{{{innerEntityId}}}","title":"First"}]}}""";
        string plainEntity = $$$"""{"id":"{{{innerEntityId}}}","tenantId":"tenant-ignored","siteId":"site-ignored","correlationId":"corr-ignored","name":"Plain"}""";

        using (JsonDocument doc = JsonDocument.Parse(envelopeWithEntityId))
        {
            ResponseEnvelopeInspector.IsWrapperEnvelopeObject(doc.RootElement).Should().BeTrue();
            ResponseEnvelopeInspector.ExtractIdFromJsonElement(doc.RootElement).Should().Be(innerEntityId);
            IReadOnlyList<(string PropertyName, string Value, int Priority)> candidates =
                ResponseEnvelopeInspector.ExtractEntityIdentifierCandidates(doc.RootElement);
            candidates.Should().NotContain(c => c.Value == rootCorrelationId);
            candidates.Should().Contain(c => c.PropertyName == "entityId" && c.Value == innerEntityId);
        }

        ResponseEnvelopeInspector.TryHarvestEntityId(null, envelopeWithDataTrue).Should().BeNull();
        ResponseEnvelopeInspector.TryHarvestEntityId(null, envelopeWithoutDataProp).Should().BeNull();
        ResponseEnvelopeInspector.TryHarvestEntityId(null, envelopeIsSuccessFalse).Should().BeNull();
        ResponseEnvelopeInspector.TryHarvestEntityId(null, nestedIsSuccessFalse).Should().BeNull();
        ResponseEnvelopeInspector.TryHarvestEntityId(null, paginatedEnvelope).Should().Be(innerEntityId);

        using (JsonDocument plainDoc = JsonDocument.Parse(plainEntity))
        {
            ResponseEnvelopeInspector.IsWrapperEnvelopeObject(plainDoc.RootElement).Should().BeFalse();
            IReadOnlyList<(string PropertyName, string Value, int Priority)> plainCandidates =
                ResponseEnvelopeInspector.ExtractEntityIdentifierCandidates(plainDoc.RootElement);
            plainCandidates.Should().ContainSingle(c => c.PropertyName == "id" && c.Value == innerEntityId);
        }
    }

    [Fact]
    public void ResponseEnvelopeInspector_DetectsNestedDataIsSuccessFalse_AndDelegatesFromMiddlewareProbe()
    {
        const string nestedFailureJson = """{"id":"11111111-2902-4902-8902-000000000001","isSuccess":true,"data":{"isSuccess":false,"errorCode":"NESTED_ERR"}}""";

        bool detectedDirect = ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope(nestedFailureJson, out string? summaryDirect);
        detectedDirect.Should().BeTrue();
        summaryDirect.Should().NotBeNullOrWhiteSpace();
        summaryDirect.Should().Contain("data.isSuccess=false");
        summaryDirect.Should().Contain("data.errorCode=NESTED_ERR");

        bool detectedViaMiddleware = MiddlewareLifecycleProbe.TryDetectStructuredErrorEnvelope(nestedFailureJson, out string? summaryMiddleware);
        detectedViaMiddleware.Should().BeTrue();
        summaryMiddleware.Should().Be(summaryDirect);

        using JsonDocument doc = JsonDocument.Parse(nestedFailureJson);
        ResponseEnvelopeInspector.IsStructuredErrorEnvelopeObject(doc.RootElement).Should().BeTrue();
        ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement).Should().BeNull();
    }

    [Fact]
    public void ResponseEnvelopeInspector_UnwrapEnvelopePayload_UnwrapsNestedSuccessAndPreservesPlainObjects()
    {
        const string nestedSuccess = """{"id":"corr-1","isSuccess":true,"data":{"isSuccess":true,"result":{"id":"ent-9","name":"Widget"}}}""";
        using (JsonDocument doc = JsonDocument.Parse(nestedSuccess))
        {
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(doc.RootElement);
            unwrapped.HasValue.Should().BeTrue();
            unwrapped!.Value.GetProperty("id").GetString().Should().Be("ent-9");
        }

        const string plainJson = """{"id":"ent-10","name":"Direct"}""";
        using (JsonDocument plainDoc = JsonDocument.Parse(plainJson))
        {
            JsonElement? unwrapped = ResponseEnvelopeInspector.UnwrapEnvelopePayload(plainDoc.RootElement);
            unwrapped.HasValue.Should().BeTrue();
            unwrapped!.Value.GetProperty("id").GetString().Should().Be("ent-10");
        }
    }

    // =========================================================================
    // 2. ResourceValuePool Delegation to ResponseEnvelopeInspector
    // =========================================================================

    [Fact]
    public void ResourceValuePool_NeverHarvestsEnvelopeRootId_OrErrorEnvelopes_AndHarvestsPaginatedItems()
    {
        const string rootCorrelationId = "aaaaaaaa-2903-4903-8903-000000000001";
        const string realOrderId = "bbbbbbbb-2903-4903-8903-000000000002";
        const string pagedOrderId = "cccccccc-2903-4903-8903-000000000003";

        ResourceValuePool pool = new();

        // 1. TCIS envelope with root id + data: true -> nothing harvested
        string? ackResult = pool.ExtractAndRecordFromJson(
            "orders",
            SecurityPersonaDescriptor.AuthorizedOwner,
            $$$"""{"id":"{{{rootCorrelationId}}}","utcTime":"2026-12-24T00:00:00Z","isSuccess":true,"data":true}""");
        ackResult.Should().BeNull();

        // 2. Root isSuccess=false -> nothing harvested
        string? rootErr = pool.ExtractAndRecordFromJson(
            "orders",
            SecurityPersonaDescriptor.AuthorizedOwner,
            $$$"""{"id":"{{{rootCorrelationId}}}","isSuccess":false,"data":{"id":"{{{realOrderId}}}"}}""");
        rootErr.Should().BeNull();

        // 3. Nested data.isSuccess=false -> nothing harvested
        string? nestedErr = pool.ExtractAndRecordFromJson(
            "orders",
            SecurityPersonaDescriptor.AuthorizedOwner,
            $$$"""{"id":"{{{rootCorrelationId}}}","isSuccess":true,"data":{"id":"{{{realOrderId}}}","isSuccess":false}}""");
        nestedErr.Should().BeNull();

        pool.GetAllIds("orders").Should().BeEmpty();

        // 4. Success TCIS envelope -> harvests inner id, NEVER root correlation id
        string? extracted = pool.ExtractAndRecordFromJson(
            "orders",
            SecurityPersonaDescriptor.AuthorizedOwner,
            $$$"""{"id":"{{{rootCorrelationId}}}","utcTime":"2026-12-24T00:00:00Z","isSuccess":true,"data":{"id":"{{{realOrderId}}}"}}""");
        extracted.Should().Be(realOrderId);
        pool.GetAllIds("orders").Should().Contain(realOrderId);
        pool.GetAllIds("orders").Should().NotContain(rootCorrelationId);

        // 5. Paginated envelope -> harvests items[0].id
        string? pagedExtracted = pool.ExtractAndRecordFromJson(
            "invoices",
            SecurityPersonaDescriptor.AuthorizedOwner,
            $$$"""{"id":"{{{rootCorrelationId}}}","isSuccess":true,"data":{"totalCount":1,"items":[{"id":"{{{pagedOrderId}}}"}]}}""");
        pagedExtracted.Should().Be(pagedOrderId);
        pool.GetLatestId("invoices").Should().Be(pagedOrderId);
    }

    // =========================================================================
    // 3. Declarative Multi-Step Business Flow Builder (R8)
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecurityScenarioBuilder_MultiStepFlow_ExecutesPerStepPersonas_InterpolatesVars_AndEvaluatesInvariant(
        bool vulnerableApproveEndpoint)
    {
        const string createdOrderId = "ord-2904-alpha";
        string orderStatus = "Pending";
        List<(string? Auth, string Method, string Path, string? Body)> recordedCalls = [];

        using HttpClient client = new(new StubHttpHandler((req, body) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? vals)
                ? vals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            recordedCalls.Add((auth, req.Method.Method, path, body));

            if (req.Method == HttpMethod.Post && path == "/api/v1/orders")
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        $$$"""{"id":"corr-create","isSuccess":true,"data":{"id":"{{{createdOrderId}}}","status":"Pending"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path == $"/api/v1/orders/{createdOrderId}/approve")
            {
                if (vulnerableApproveEndpoint)
                {
                    orderStatus = "Approved";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"isSuccess":true,"data":{"status":"Approved"}}""", Encoding.UTF8, "application/json")
                    };
                }

                // Patched endpoint returns HTTP 200 structured error envelope to verify IsSuccess detects envelope failure!
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"isSuccess":false,"errorCode":"FORBIDDEN_APPROVAL"}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path == $"/api/v1/orders/{createdOrderId}")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"isSuccess":true,"data":{"id":"{{{createdOrderId}}}","status":"{{{orderStatus}}}"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        ISecurityAttackScenario scenario = SecurityScenarioBuilder
            .Create("CrossPersonaOrderApprovalFlow", MSecurityRuleIds.MSEC303)
            .WithSeverity(MSecuritySeverity.Critical)
            .AddFlowStep(
                stepName: "CreateOrder",
                method: HttpMethod.Post,
                relativeUriTemplate: "/api/v1/orders",
                persona: SecurityPersonaDescriptor.AuthorizedOwner,
                jsonBodyTemplate: """{"amount":100}""",
                extractVariables: (outcome, vars) =>
                {
                    string? id = ResponseEnvelopeInspector.TryHarvestEntityId(null, outcome.ResponseBody, "order");
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        vars["orderId"] = id;
                    }
                },
                continueIf: static outcome => outcome.IsSuccess)
            .AddFlowStep(
                stepName: "UnauthorizedApprove",
                method: HttpMethod.Post,
                relativeUriTemplate: "/api/v1/orders/{{orderId}}/approve",
                persona: SecurityPersonaDescriptor.IntraTenantNonOwner,
                jsonBodyTemplate: """{"orderId":"{{orderId}}","reason":"escalate"}""")
            .AddFlowStep(
                stepName: "VerifyOrderState",
                method: HttpMethod.Get,
                relativeUriTemplate: "/api/v1/orders/{{orderId}}",
                persona: SecurityPersonaDescriptor.AuthorizedOwner)
            .AssertFlowInvariant((_, outcomes, vars) =>
            {
                outcomes.Should().HaveCount(3);
                vars["orderId"].Should().Be(createdOrderId);

                SecurityFlowStepOutcome approve = outcomes[1];
                SecurityFlowStepOutcome verify = outcomes[2];

                if (approve.IsSuccess || verify.ResponseBody.Contains("\"Approved\"", StringComparison.Ordinal))
                {
                    return Task.FromResult<string?>(
                        $"Non-owner approved order {vars["orderId"]} (ApproveStatus={approve.StatusCode}, ApproveIsSuccess={approve.IsSuccess}).");
                }

                return Task.FromResult<string?>(null);
            })
            .Build();

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext hostContext = new(sp, () => client);
        SecurityScenarioContext context = new()
        {
            HostContext = hostContext,
            Graph = new MApiSecurityGraph(),
            Client = client,
            AuthAdapter = new PersonaTokenHeaderAdapter()
        };

        SecurityScenarioResult result = await scenario.ExecuteAsync(context);

        result.ProbesExecuted.Should().Be(3);
        recordedCalls.Should().HaveCount(3);
        recordedCalls[0].Auth.Should().Be("Bearer AuthorizedOwner");
        recordedCalls[1].Auth.Should().Be("Bearer IntraTenantNonOwner");
        recordedCalls[1].Path.Should().Be($"/api/v1/orders/{createdOrderId}/approve");
        recordedCalls[1].Body.Should().Contain(createdOrderId);
        recordedCalls[2].Auth.Should().Be("Bearer AuthorizedOwner");

        if (vulnerableApproveEndpoint)
        {
            MSecurityFinding finding = result.Findings.Should().ContainSingle().Subject;
            finding.RuleId.Should().Be(MSecurityRuleIds.MSEC303);
            finding.Severity.Should().Be(MSecuritySeverity.Critical);
            finding.Evidence.Should().Contain("FlowSteps=[");
            finding.Evidence.Should().Contain("1:CreateOrder");
            finding.Evidence.Should().Contain("2:UnauthorizedApprove");
            finding.Evidence.Should().Contain("3:VerifyOrderState");
            finding.Evidence.Should().Contain("InvariantViolation=");
        }
        else
        {
            result.Findings.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task SecurityScenarioBuilder_MultiStepFlow_ContinueIfFalse_StopsSubsequentStepsCleanly()
    {
        int requestsSent = 0;
        using HttpClient client = new(new StubHttpHandler((_, _) =>
        {
            requestsSent++;
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"validation failed"}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        };

        int observedOutcomeCount = -1;
        ISecurityAttackScenario scenario = SecurityScenarioBuilder
            .Create("StoppedFlowScenario", MSecurityRuleIds.MSEC204)
            .AddFlowStep(
                stepName: "SetupStep",
                method: HttpMethod.Post,
                relativeUriTemplate: "/api/v1/setup",
                persona: SecurityPersonaDescriptor.AuthorizedOwner,
                continueIf: static outcome => outcome.IsSuccess)
            .AddFlowStep(
                stepName: "ShouldNotExecute",
                method: HttpMethod.Post,
                relativeUriTemplate: "/api/v1/never-reached",
                persona: SecurityPersonaDescriptor.AuthorizedOwner)
            .AssertFlowInvariant((_, outcomes, _) =>
            {
                observedOutcomeCount = outcomes.Count;
                return Task.FromResult<string?>(null);
            })
            .Build();

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        SecurityScenarioResult result = await scenario.ExecuteAsync(new SecurityScenarioContext
        {
            HostContext = new StubHostContext(sp, () => client),
            Graph = new MApiSecurityGraph(),
            Client = client,
            AuthAdapter = new PersonaTokenHeaderAdapter()
        });

        requestsSent.Should().Be(1);
        result.ProbesExecuted.Should().Be(1);
        observedOutcomeCount.Should().Be(1);
        result.Findings.Should().BeEmpty();
    }

    // =========================================================================
    // 4. R6 Coverage Counters, Orchestrator Oracle Merge & SARIF/HTML Reporting
    // =========================================================================

    [Fact]
    public async Task OrchestratorAndWriters_AggregateFlowChainCounters_AndMergeSimulationOracleVerifications()
    {
        StubSimulationModule simModule = new();

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            BaseAddress = new Uri("http://localhost")
        };
        StubHostContext hostContext = new(sp, () => client);

        SecurityAuditOrchestrator orchestrator = new(scanner: new EmptyGraphScanner());
        MuonroiSecurityTestOptions options = new()
        {
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableBehavioralAuthVerification = false,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = false,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            EnableAutoGrpcDownstreamVerification = false
        };
        options.CustomSimulationModules.Add(simModule);

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(hostContext, options);

        report.Coverage.SimulationFlowChainsAttempted.Should().Be(7);
        report.Coverage.SimulationFlowChainsCompleted.Should().Be(5);
        report.Coverage.SimulationFlowChainsEvaluated.Should().Be(4);
        report.Coverage.SimulationFlowChainsExecuted.Should().Be(5);

        report.OracleVerifications.Should().ContainSingle(static v =>
            v.RuleId == MSecurityRuleIds.MSEC303
            && v.EndpointId == "POST /api/v1/orders/{id}/approve"
            && v.Outcome == "Pass");

        SarifReportWriter sarifWriter = new();
        using JsonDocument sarifDoc = JsonDocument.Parse(sarifWriter.Serialize(report));
        JsonElement runProps = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("properties");
        runProps.GetProperty("simulationFlowChainsExecuted").GetInt32().Should().Be(5);
        runProps.GetProperty("simulationFlowChainsAttempted").GetInt32().Should().Be(7);
        runProps.GetProperty("simulationFlowChainsCompleted").GetInt32().Should().Be(5);
        runProps.GetProperty("simulationFlowChainsEvaluated").GetInt32().Should().Be(4);

        HtmlExecutiveReportWriter htmlWriter = new();
        string html = htmlWriter.BuildHtml(report);
        html.Should().Contain("Attempted 7");
        html.Should().Contain("Completed 5");
        html.Should().Contain("Evaluated 4");
    }

    // =========================================================================
    // Test Doubles
    // =========================================================================

    private sealed class EmptyGraphScanner : IApiAnatomyScanner
    {
        public MApiSecurityGraph Scan(IServiceProvider serviceProvider)
            => new() { ApplicationName = "Wave29TestApp", Endpoints = [] };
    }

    private sealed class StubSimulationModule : ISecurityDeepSimulationModule
    {
        public string Name => nameof(StubSimulationModule);

        public Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
            SecurityScenarioContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityDeepSimulationModuleResult
            {
                FlowChainsAttempted = 7,
                FlowChainsCompleted = 5,
                FlowChainsEvaluated = 4,
                ProbesExecuted = 12,
                OracleVerifications =
                [
                    new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC303,
                        Persona: nameof(SecurityPersonaDescriptor.IntraTenantNonOwner),
                        EndpointId: "POST /api/v1/orders/{id}/approve",
                        Outcome: "Pass",
                        StatusCode: 403,
                        Reason: "PostTransitionMutationRejected")
                ]
            });
        }
    }

    private sealed class PersonaTokenHeaderAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestBearer";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => true;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                BearerToken = request.Persona.ToString(),
                SubjectUserId = request.Persona.ToString(),
                ClaimTenantId = request.TenantId
            });
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => clientFactory();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            return handler(request, body);
        }
    }
}
