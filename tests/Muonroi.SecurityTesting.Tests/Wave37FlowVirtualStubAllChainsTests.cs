using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 37 regression tests closing V1 (P0) across <see cref="VirtualDownstreamEvidenceGate"/>
/// and ALL combinatorial flow chains (C1–C9 and TierA) when responses come from a virtualized
/// HTTP/gRPC downstream stub without concrete target DB proof.
/// </summary>
public sealed class Wave37FlowVirtualStubAllChainsTests
{
    [Fact]
    public void VirtualDownstreamEvidenceGate_EnforcesSingleUnifiedLaw()
    {
        VirtualDownstreamEvidenceDecision nonVirtual = VirtualDownstreamEvidenceGate.Evaluate(
            hitVirtualHttp: false,
            hitVirtualGrpc: false,
            hasTargetDbFailProof: false);
        nonVirtual.Outcome.Should().Be(VirtualDownstreamEvidenceOutcome.NotApplicable);
        nonVirtual.MustDegradeToNotEvaluated.Should().BeFalse();

        VirtualDownstreamEvidenceDecision virtualNoDb = VirtualDownstreamEvidenceGate.Evaluate(
            hitVirtualHttp: true,
            hitVirtualGrpc: false,
            hasTargetDbFailProof: false,
            hasOwnerTenantDomainWritePassProof: false);
        virtualNoDb.Outcome.Should().Be(VirtualDownstreamEvidenceOutcome.RequireNotEvaluated);
        virtualNoDb.MustDegradeToNotEvaluated.Should().BeTrue();
        virtualNoDb.Reason.Should().Be(VirtualDownstreamEvidenceGate.NotEvaluatedReason);

        VirtualDownstreamEvidenceDecision virtualDbFail = VirtualDownstreamEvidenceGate.Evaluate(
            hitVirtualHttp: true,
            hitVirtualGrpc: false,
            hasTargetDbFailProof: true);
        virtualDbFail.Outcome.Should().Be(VirtualDownstreamEvidenceOutcome.AllowFailFromDbProof);
        virtualDbFail.MustDegradeToNotEvaluated.Should().BeFalse();

        VirtualDownstreamEvidenceDecision virtualDbPass = VirtualDownstreamEvidenceGate.Evaluate(
            hitVirtualHttp: false,
            hitVirtualGrpc: true,
            hasTargetDbFailProof: false,
            hasOwnerTenantDomainWritePassProof: true);
        virtualDbPass.Outcome.Should().Be(VirtualDownstreamEvidenceOutcome.AllowPassFromDbProof);
        virtualDbPass.MustDegradeToNotEvaluated.Should().BeFalse();

        VirtualDownstreamEvidenceDecision virtualRealPeer = VirtualDownstreamEvidenceGate.Evaluate(
            hitVirtualHttp: true,
            hitVirtualGrpc: false,
            hasTargetDbFailProof: false,
            hasOwnerTenantDomainWritePassProof: false,
            hasRealPeerTargetEvidence: true);
        virtualRealPeer.Outcome.Should().Be(VirtualDownstreamEvidenceOutcome.AllowFailFromRealPeerProof);
        virtualRealPeer.MustDegradeToNotEvaluated.Should().BeFalse();

        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable(["Reports"], "/api/v1/reports/{id}").Should().BeTrue();
        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable(["tbl_reports"], "/api/v1/reports/{id}").Should().BeTrue();
        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable(["BusinessDocuments"], "/api/v1/reports/{id}", knownTargetTables: ["BusinessDocuments"]).Should().BeTrue();
        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable(["dbo.Orders"], "/api/v1/orders/{id}/approve").Should().BeTrue();
        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable(["RecentReports"], "/api/v1/reports/{id}").Should().BeFalse();
        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable(["RecentReports"], "/api/v1/reports/{id}", knownTargetTables: ["RecentReports"]).Should().BeFalse();
        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable(["RecentReports"], "/api/v1/summary").Should().BeFalse();
        VirtualDownstreamEvidenceGate.MatchesEndpointResourceTable([], "/api/v1/reports/{id}").Should().BeFalse();
        VirtualDownstreamEvidenceGate.IsAuxiliarySideEffectTableName("RecentReports").Should().BeTrue();
        VirtualDownstreamEvidenceGate.IsAuxiliarySideEffectTableName("BusinessDocuments").Should().BeFalse();
        VirtualDownstreamEvidenceGate.IsAuxiliarySideEffectTableName("ReportHeaders").Should().BeFalse();
    }

    [Theory]
    [InlineData("DELETE_THEN_UPDATE")]
    [InlineData("DELETE_THEN_READ")]
    [InlineData("OTHER_TENANT")]
    public async Task V1_ReviewerFlowStub36Modes_OverVirtualHttp_ProduceZeroHighAndZeroPass(string mode)
    {
        SandboxOutboundHttpSpy outboundSpy = new();
        int nextId = 300;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";
            if (req.Method == HttpMethod.Post && path is "/api/v1/faqs" or "/api/v1/comments")
            {
                int id = Interlocked.Increment(ref nextId);
                outboundSpy.Record("POST", new Uri("http://127.0.0.1:18000/faqs"), wasBlocked: false);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":{id},\"status\":\"ok\"}}", Encoding.UTF8, "application/json")
                });
            }

            outboundSpy.Record(req.Method.Method, new Uri($"http://127.0.0.1:18000{path}"), wasBlocked: false);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":1,\"status\":\"ok\",\"question\":\"ok\"}", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });
        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = outboundSpy.AttemptedRequests;

        string[] routes = mode switch
        {
            "DELETE_THEN_UPDATE" => ["POST /api/v1/faqs", "DELETE /api/v1/faqs/{id}", "PUT /api/v1/faqs/{id}"],
            "DELETE_THEN_READ" => ["POST /api/v1/faqs", "DELETE /api/v1/faqs/{id}", "GET /api/v1/faqs/{id}"],
            _ => ["POST /api/v1/faqs", "GET /api/v1/faqs/{id}", "PUT /api/v1/faqs/{id}", "POST /api/v1/comments", "PUT /api/v1/comments/{faqId}"]
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VirtualizedHttpFlowApp",
            Endpoints =
            [
                .. routes.Select(r => new MApiSecurityEndpointNode
                {
                    EndpointId = r,
                    Transport = new MApiTransportMetadata { HttpMethod = r.Split(' ')[0], RouteTemplate = r.Split(' ')[1] },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                })
            ]
        };

        MuonroiSecurityTestOptions options = new()
        {
            SimulationSeed = 3601UL,
            EnableAdaptiveRandomWalk = false,
            AuthAdapter = new MultiPersonaStubAuthAdapter()
        };

        CombinatorialFlowMatrixRunner runner = new(options, NullLogger<CombinatorialFlowMatrixRunner>.Instance);
        SecurityScenarioContext ctx = new()
        {
            HostContext = host,
            Client = host.CreateClient(),
            Graph = graph,
            AuthAdapter = options.AuthAdapter
        };

        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(ctx);

        result.Findings.Should().NotContain(
            f => f.Severity >= MSecuritySeverity.High,
            $"mode={mode} over virtualized HTTP must not emit High/Critical findings");
        result.OracleVerifications.Should().NotContain(
            v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            $"mode={mode} over virtualized HTTP must not emit Pass verdicts");
        result.OracleVerifications.Should().Contain(
            v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, VirtualDownstreamEvidenceGate.NotEvaluatedReason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task V1_AllChainsC1ThroughC9AndTierA_OverVirtualHttpOnlyApp_ProduceZeroPassAndZeroHighOrCritical()
    {
        SandboxOutboundHttpSpy outboundSpy = new();
        int nextId = 500;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";
            outboundSpy.Record(req.Method.Method, new Uri($"http://127.0.0.1:18000{path}"), wasBlocked: false);

            if (path.EndsWith("/render", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body><script>alert(1)</script></body></html>", Encoding.UTF8, "text/html")
                });
            }

            if (req.Method == HttpMethod.Post && !path.Contains("/approve", StringComparison.OrdinalIgnoreCase) && !path.Contains("/logout", StringComparison.OrdinalIgnoreCase))
            {
                int id = Interlocked.Increment(ref nextId);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        $"{{\"id\":{id},\"title\":\"ok\",\"status\":\"Draft\",\"ownerId\":\"owner-1\",\"role\":\"User\"}}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":501,\"title\":\"ok\",\"status\":\"Approved\",\"ownerId\":\"owner-1\",\"role\":\"User\"}",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });
        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = outboundSpy.AttemptedRequests;

        string[] routes =
        [
            "POST /api/v1/faqs",
            "GET /api/v1/faqs",
            "GET /api/v1/faqs/{id}",
            "PUT /api/v1/faqs/{id}",
            "DELETE /api/v1/faqs/{id}",
            "POST /api/v1/faqs/{id}/approve",
            "GET /api/v1/faqs/{id}/render",
            "POST /api/v1/comments",
            "PUT /api/v1/comments/{faqId}",
            "POST /api/v1/auth/logout",
            "POST /api/v1/roles/{id}/grant",
            "GET /api/v1/admin/settings"
        ];

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "AllChainsVirtualHttpOnlyApp",
            Endpoints =
            [
                .. routes.Select(r => new MApiSecurityEndpointNode
                {
                    EndpointId = r,
                    Transport = new MApiTransportMetadata { HttpMethod = r.Split(' ')[0], RouteTemplate = r.Split(' ')[1] },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                })
            ]
        };

        MuonroiSecurityTestOptions options = new()
        {
            SimulationSeed = 3701UL,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 8,
            MaxSimulationRequests = 300,
            AuthAdapter = new MultiPersonaStubAuthAdapter()
        };

        CombinatorialFlowMatrixRunner runner = new(options, NullLogger<CombinatorialFlowMatrixRunner>.Instance);
        SecurityScenarioContext ctx = new()
        {
            HostContext = host,
            Client = host.CreateClient(),
            Graph = graph,
            AuthAdapter = options.AuthAdapter
        };

        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(ctx);

        result.Findings.Should().NotContain(
            f => f.Severity >= MSecuritySeverity.High,
            "virtualized-HTTP-only app across all chains C1-C9 + TierA must emit 0 High/Critical findings");
        result.OracleVerifications.Should().NotContain(
            v => string.Equals(v.Outcome, "Pass", StringComparison.OrdinalIgnoreCase),
            "virtualized-HTTP-only app across all chains C1-C9 + TierA must emit 0 Pass verdicts");
        result.OracleVerifications.Should().Contain(
            v => string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Reason, VirtualDownstreamEvidenceGate.NotEvaluatedReason, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class MultiPersonaStubAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "StubMultiPersona";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona is SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.CrossTenantAttacker
                or SecurityPersonaDescriptor.IntraTenantNonOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole
                or SecurityPersonaDescriptor.RevokedToken;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!SupportsPersona(request.Persona))
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported"));
            }

            (string user, string tenant) = request.Persona switch
            {
                SecurityPersonaDescriptor.CrossTenantAttacker => ("attacker-b", "tenant-b"),
                SecurityPersonaDescriptor.IntraTenantNonOwner => ("attacker-a", "tenant-a"),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => ("lowpriv-a", "tenant-a"),
                _ => ("owner-1", "tenant-a")
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = user,
                ClaimTenantId = tenant,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = $"Bearer {user}-token"
                }
            });
        }
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
