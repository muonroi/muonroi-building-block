using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 35b (Z1, Z2 Half A, Z3 from ChatbotGatewayEval gap-analysis-alpha34-bf011f3c-vs-source.md):
/// - Z1: C6 concurrency race must never report High MSEC303 when a 500 is caused by sandbox-blocked outbound HTTP
///   (DownstreamVirtualized) or when the crashing operation also fails solo (SoloBaselineAlsoFailed).
/// - Z2 (Half A): Blocked outbound HTTP 500s (ValidationCoverageRunner baseline/mutation + MiddlewareLifecycleProbe
///   reconciliation with TraceId or blockedBy marker) must never be classified as ApplicationUnhandledError.
/// - Z3: ReconcileUnreportedServerErrors must match inline placeholder route templates (e.g. v{version:apiVersion})
///   so concrete IDs (-1, 0, 999) merge into a single canonical route-template MSEC307 finding.
/// </summary>
public sealed class Wave35bChatbotZ1ToZ3Tests
{
    [Fact]
    public async Task Z1_C6Race_WhenTransitionHitsBlockedOutboundHttpAndReturns500_EmitsNotEvaluatedDownstreamVirtualizedNeverHigh()
    {
        SandboxOutboundHttpSpy outboundSpy = new();
        int nextId = 100;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";
            if (req.Method == HttpMethod.Post && path.Equals("/api/v1/notificationconfig", StringComparison.OrdinalIgnoreCase))
            {
                int id = Interlocked.Increment(ref nextId);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":{id},\"status\":\"Active\"}}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/broadcast", StringComparison.OrdinalIgnoreCase))
            {
                // Simulate blocked outbound HTTP call during broadcast (e.g. SsrfHttpSpyHandler returning 403 blockedBy).
                outboundSpy.Record("POST", new Uri("http://127.0.0.1:18000/notify/send"), wasBlocked: true);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{\"message\":\"API thong bao tra ve loi HTTP 403\"}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Put && path.StartsWith("/api/v1/notificationconfig/", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"updated\":true}", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });
        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = outboundSpy.AttemptedRequests;

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ChatbotBroadcastZ1App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/notificationconfig",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/notificationconfig" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/notificationconfig/{id}/broadcast",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/notificationconfig/{id}/broadcast" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/notificationconfig/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/notificationconfig/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        MuonroiSecurityTestOptions options = new()
        {
            SimulationSeed = 3501UL,
            EnableAdaptiveRandomWalk = false,
            AuthAdapter = new StubOwnerAuthAdapter()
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
            f => f.RuleId == MSecurityRuleIds.MSEC303 && f.Severity >= MSecuritySeverity.High,
            "Z1: a 500 caused by a sandbox-blocked outbound HTTP call must never be reported as a High concurrency race");

        result.OracleVerifications.Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC303
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "DownstreamVirtualized", StringComparison.OrdinalIgnoreCase),
            "Z1: C6 must record NotEvaluated DownstreamVirtualized when a race branch hits a blocked outbound HTTP 500");
    }

    [Fact]
    public async Task Z1_C6Race_WhenTransitionCrashesSoloWithoutConcurrency_EmitsNotEvaluatedSoloBaselineAlsoFailedNeverHigh()
    {
        int nextId = 200;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";
            if (req.Method == HttpMethod.Post && path.Equals("/api/v1/orders", StringComparison.OrdinalIgnoreCase))
            {
                int id = Interlocked.Increment(ref nextId);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":{id},\"status\":\"Draft\"}}", Encoding.UTF8, "application/json")
                });
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/approve", StringComparison.OrdinalIgnoreCase))
            {
                // Always returns 500 even when invoked solo (not a concurrency race).
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{\"message\":\"Always broken handler\"}", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"updated\":true}", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SoloCrashNotRaceApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders/{id}/approve",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders/{id}/approve" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/orders/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        MuonroiSecurityTestOptions options = new()
        {
            SimulationSeed = 3502UL,
            EnableAdaptiveRandomWalk = false,
            AuthAdapter = new StubOwnerAuthAdapter()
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
            f => f.RuleId == MSecurityRuleIds.MSEC303 && f.Severity >= MSecuritySeverity.High,
            "Z1: an operation that crashes 500 solo must never be reported as a High concurrency race");

        result.OracleVerifications.Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC303
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "SoloBaselineAlsoFailed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Z2_ValidationCoverageRunner_Baseline500WithBlockedOutboundHttp_ClassifiedAsDownstreamHttpBlockedInSandboxInfo()
    {
        SandboxOutboundHttpSpy outboundSpy = new();
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            outboundSpy.Record("POST", new Uri("http://127.0.0.1:18000/llm/supervised"), wasBlocked: true);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{\"message\":\"Downstream returned 403\"}", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });
        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = outboundSpy.AttemptedRequests;

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "BlockedLlmBaselineApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/llm/supervised",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/llm/supervised",
                        RequestBodyTypeName = "SupervisedPromptRequest"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = false, HasAllowAnonymous = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "Prompt",
                                TypeName = "System.String",
                                IsNotNull = true,
                                IsNotEmpty = true,
                                MinLength = 3,
                                MaxLength = 100
                            }
                        ]
                    }
                }
            ]
        };

        ValidationCoverageRunner runner = new(logger: NullLogger<ValidationCoverageRunner>.Instance);
        ValidationCoverageRunResult result = await runner.RunAsync(
            host,
            graph,
            new MuonroiSecurityTestOptions());

        result.Findings.Should().NotContain(
            f => f.Severity >= MSecuritySeverity.Medium
                 && f.Evidence != null
                 && f.Evidence.Contains("Cause=ApplicationUnhandledError", StringComparison.OrdinalIgnoreCase),
            "Z2: 500s caused by blocked outbound HTTP must never be emitted as Medium ApplicationUnhandledError");

        result.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC307
                 && f.Severity == MSecuritySeverity.Info
                 && f.Evidence != null
                 && f.Evidence.Contains("Cause=DownstreamHttpBlockedInSandbox", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Z2_ReconcileUnreportedServerErrors_ObservationWithTraceMatchedBlockedOutboundOrBlockedByMarker_NeverEmittedAsAppError()
    {
        SandboxOutboundHttpSpy outboundSpy = new();
        outboundSpy.Record("POST", new Uri("http://127.0.0.1:18000/llm/train"), traceId: "trace-z2-blocked-01", wasBlocked: true);

        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient());
        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = outboundSpy.AttemptedRequests;
        host.Properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] = new List<MiddlewareLifecycleObservation>
        {
            new(
                Method: "POST",
                Path: "/api/v1/llm/train",
                StatusCode: 500,
                DownstreamExceptionType: "System.InvalidOperationException",
                DownstreamExceptionMessage: "Khong the cap nhat du lieu hoc giam sat",
                ExceptionEscaped: false,
                ExceptionSwallowedToOk: false,
                ResponseHeaders: new Dictionary<string, string>(),
                ObservedAtUtc: DateTimeOffset.UtcNow,
                ProbeId: "probe-z2-1",
                TraceId: "trace-z2-blocked-01",
                ResponseBodySnippet: "{\"error\":\"Khong the cap nhat du lieu hoc giam sat\"}"),
            new(
                Method: "POST",
                Path: "/api/v1/llm/sync",
                StatusCode: 500,
                DownstreamExceptionType: "System.InvalidOperationException",
                DownstreamExceptionMessage: "Upstream body: {\"blockedBy\":\"Muonroi.SsrfHttpSpyHandler\"}",
                ExceptionEscaped: false,
                ExceptionSwallowedToOk: false,
                ResponseHeaders: new Dictionary<string, string>(),
                ObservedAtUtc: DateTimeOffset.UtcNow,
                ProbeId: "probe-z2-2",
                TraceId: "trace-z2-marker-02",
                ResponseBodySnippet: "{\"error\":\"Upstream error\"}")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ReconcileBlockedZ2App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/llm/train",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/llm/train" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/llm/sync",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/llm/sync" }
                }
            ]
        };

        List<MSecurityFinding> findings = [];
        SecurityAuditOrchestrator.ReconcileUnreportedServerErrors(host, graph, findings, meshCallsBaselineByHost: null, NullLogger.Instance);

        findings.Should().BeEmpty(
            "Z2: middleware 500 observations correlated by TraceId to a blocked outbound call or carrying blockedBy marker must not be reconciled as ApplicationUnhandledError");
    }

    [Fact]
    public void Z3_ReconcileUnreportedServerErrors_VersionedRouteTemplate_MergesConcreteIdsIntoSingleCanonicalEndpoint()
    {
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient());
        host.Properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] = new List<MiddlewareLifecycleObservation>
        {
            new("PUT", "/api/v1/CRM/jobtitle/-1", 500, "System.InvalidOperationException", "Not found", false, false, new Dictionary<string, string>(), DateTimeOffset.UtcNow, ProbeId: "p1", TraceId: "t1", ResponseBodySnippet: "{\"error\":\"NotFound\"}"),
            new("PUT", "/api/v1/CRM/jobtitle/0", 500, "System.InvalidOperationException", "Not found", false, false, new Dictionary<string, string>(), DateTimeOffset.UtcNow, ProbeId: "p2", TraceId: "t2", ResponseBodySnippet: "{\"error\":\"NotFound\"}"),
            new("PUT", "/api/v1/CRM/jobtitle/999999999", 500, "System.InvalidOperationException", "Not found", false, false, new Dictionary<string, string>(), DateTimeOffset.UtcNow, ProbeId: "p3", TraceId: "t3", ResponseBodySnippet: "{\"error\":\"NotFound\"}")
        };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VersionedRouteDedupZ3App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v{version:apiVersion}/CRM/jobtitle/{id:long}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v{version:apiVersion}/CRM/jobtitle/{id:long}"
                    }
                }
            ]
        };

        List<MSecurityFinding> findings = [];
        SecurityAuditOrchestrator.ReconcileUnreportedServerErrors(host, graph, findings, meshCallsBaselineByHost: null, NullLogger.Instance);

        MSecurityFinding single = findings.Should().ContainSingle(
            "Z3: concrete ID paths (-1, 0, 999999999) under v{version:apiVersion} must collapse into 1 canonical route-template MSEC307 finding").Subject;
        single.RuleId.Should().Be(MSecurityRuleIds.MSEC307);
        single.EndpointId.Should().Be("PUT /api/v{version:apiVersion}/CRM/jobtitle/{id:long}");
        single.Evidence.Should().Contain("ObservedCount=3");
    }

    [Fact]
    public async Task V1_C1PostTransitionMutation_OverVirtualizedHttpStubWithoutDb_EmitsNotEvaluatedNeverCritical()
    {
        SandboxOutboundHttpSpy outboundSpy = new();
        int nextId = 300;

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";
            if (req.Method == HttpMethod.Post && path.Equals("/api/v1/faqs", StringComparison.OrdinalIgnoreCase))
            {
                int id = Interlocked.Increment(ref nextId);
                outboundSpy.Record("POST", new Uri("http://127.0.0.1:18000/faqs"), wasBlocked: false);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":{id},\"status\":\"ok\"}}", Encoding.UTF8, "application/json")
                });
            }

            // Both approve and PUT proxy to virtualized HTTP downstream (wasBlocked: false) with no DB.
            outboundSpy.Record(req.Method.Method, new Uri($"http://127.0.0.1:18000{path}"), wasBlocked: false);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"ok\",\"success\":true}", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });
        host.Properties[SandboxPropertyKeys.OutboundHttpRequests] = outboundSpy.AttemptedRequests;

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VirtualizedHttpC1App",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/faqs",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/faqs" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/faqs/{id}/approve",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/faqs/{id}/approve" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/faqs/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/faqs/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        MuonroiSecurityTestOptions options = new()
        {
            SimulationSeed = 3601UL,
            EnableAdaptiveRandomWalk = false,
            AuthAdapter = new StubOwnerAuthAdapter()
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
            f => f.RuleId == MSecurityRuleIds.MSEC303 && f.Severity >= MSecuritySeverity.High,
            "V1: virtualized HTTP downstream responses without DB observation must NEVER emit Critical/High MSEC303");

        result.OracleVerifications.Should().Contain(
            v => v.RuleId == MSecurityRuleIds.MSEC303
                 && string.Equals(v.Outcome, "NotEvaluated", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(v.Reason, "ResponseSourcedFromVirtualDownstreamStub", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task V4_C6Race_TrueConcurrencyCrashWhenSoloSucceeds_StillEmitsHighMsec303()
    {
        int nextId = 400;
        System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, TaskCompletionSource Gate)> orderGates = new(StringComparer.OrdinalIgnoreCase);
        object gateSync = new();

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StubHostContext host = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "/";
            if (req.Method == HttpMethod.Post && path.Equals("/api/v1/orders", StringComparison.OrdinalIgnoreCase))
            {
                int id = Interlocked.Increment(ref nextId);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"id\":{id},\"status\":\"Draft\"}}", Encoding.UTF8, "application/json")
                };
            }

            // Solo approve or PUT succeeds 200 OK; overlapping concurrent calls on the same order ID
            // synchronize via a deterministic gate and trigger a 500 race crash on PUT.
            string[] segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string orderKey = segs.Length >= 4 ? segs[3] : path;
            TaskCompletionSource gate;
            bool overlapped;
            lock (gateSync)
            {
                if (!orderGates.TryGetValue(orderKey, out (int Count, TaskCompletionSource Gate) slot))
                {
                    slot = (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                int count = slot.Count + 1;
                gate = slot.Gate;
                orderGates[orderKey] = (count, gate);
                overlapped = count >= 2;
                if (overlapped)
                {
                    gate.TrySetResult();
                }
            }

            try
            {
                if (!overlapped)
                {
                    await Task.WhenAny(gate.Task, Task.Delay(TimeSpan.FromMilliseconds(500), ct)).ConfigureAwait(false);
                    overlapped = gate.Task.IsCompletedSuccessfully;
                }

                if (overlapped && req.Method == HttpMethod.Put)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("{\"message\":\"DbUpdateConcurrencyException\"}", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"Approved\"}", Encoding.UTF8, "application/json")
                };
            }
            finally
            {
                lock (gateSync)
                {
                    if (orderGates.TryGetValue(orderKey, out (int Count, TaskCompletionSource Gate) slot))
                    {
                        int remaining = slot.Count - 1;
                        if (remaining <= 0)
                        {
                            orderGates.TryRemove(orderKey, out _);
                        }
                        else
                        {
                            orderGates[orderKey] = (remaining, slot.Gate);
                        }
                    }
                }
            }
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "TrueConcurrencyCrashApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/orders/{id}/approve",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders/{id}/approve" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/orders/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "PUT", RouteTemplate = "/api/v1/orders/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        MuonroiSecurityTestOptions options = new()
        {
            SimulationSeed = 3602UL,
            EnableAdaptiveRandomWalk = false,
            AuthAdapter = new StubOwnerAuthAdapter()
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

        result.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC303 && f.Severity == MSecuritySeverity.High,
            "V4: genuine concurrent crash (solo succeeds 200 OK, concurrent overlap throws 500) must still emit High MSEC303");
    }

    private sealed class StubOwnerAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "StubOwner";

        public bool SupportsPersona(SecurityPersonaDescriptor persona)
            => persona == SecurityPersonaDescriptor.AuthorizedOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                SubjectUserId = "owner-1",
                ClaimTenantId = "tenant-a",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = "Bearer owner-token"
                }
            });
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services => services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
