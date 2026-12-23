using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave24ReconciliationTests
{
    [Fact]
    public void J1_UnreportedHttp500WithCorrelatedLivePeerGrpc13_ReconcilesSingleMsec307MediumFinding()
    {
        const string traceId = "96c46ba95f1e3173cb835051e890b652";
        const string probeId = "msec-j1test01";

        FakeReconciliationHostContext hostContext = new();
        hostContext.Properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] =
            new List<MiddlewareLifecycleObservation>
            {
                new(
                    Method: "PATCH",
                    Path: "/api/v1/account/lock-user",
                    StatusCode: StatusCodes.Status500InternalServerError,
                    DownstreamExceptionType: "Grpc.Core.RpcException",
                    DownstreamExceptionMessage: "Status(StatusCode=\"Internal\", Detail=\"Failed to persist login attempt history\")",
                    ExceptionEscaped: false,
                    ExceptionSwallowedToOk: false,
                    ResponseHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    ObservedAtUtc: DateTimeOffset.UtcNow,
                    ProbeId: probeId,
                    TraceId: traceId,
                    ResponseBodySnippet: "{\"isSuccess\":false,\"errorCode\":\"INTERNAL_ERROR\"}",
                    TopAppFrame: "AuthAggregate.Controllers.AccountController.LockUserAsync (AccountController.cs:114)",
                    RequestBodySnippet: "{\"userId\":\"11111111-1111-4111-8111-111111111111\",\"lockoutMinutes\":30}",
                    IsIntentionalFaultInjectionWindow: false)
            };

        // W3C traceparent format matches the 32-hex TraceId captured by MiddlewareLifecycleProbe.
        hostContext.Properties[SecurityAuditOrchestrator.MeshCrossServiceCallsPropertyKey] =
            new List<SecurityMeshCallTelemetry>
            {
                new(
                    SourceService: "auth-aggregate",
                    TargetService: "identity-grpc",
                    Method: "POST",
                    RequestUri: "http://127.0.0.1:5101/identity.IdentityGrpc/SetHistoryLoginAttempt",
                    StatusCode: 200,
                    GrpcStatus: "13",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: $"00-{traceId}-abcdef0123456789-01",
                    IsVirtualized: false,
                    ExceptionSummary: null,
                    ElapsedMs: 14)
            };

        MApiSecurityGraph graph = BuildSampleGraph("PATCH", "/api/v1/account/lock-user");
        List<MSecurityFinding> findings = [];

        SecurityAuditOrchestrator.ReconcileUnreportedServerErrors(hostContext, graph, findings);
        SecurityAuditOrchestrator.ConsolidateFindings(findings);

        MSecurityFinding reconciled = findings.Should().ContainSingle().Subject;
        reconciled.RuleId.Should().Be(MSecurityRuleIds.MSEC307);
        reconciled.Severity.Should().Be(MSecuritySeverity.Medium);
        reconciled.CweId.Should().Be("CWE-755");
        reconciled.EndpointId.Should().Be("PATCH /api/v1/account/lock-user");
        reconciled.IsRuntimeFinding.Should().BeTrue();
        reconciled.Evidence.Should().Contain("Cause=ApplicationUnhandledError");
        reconciled.Evidence.Should().Contain("ReconciledFrom=MiddlewareLifecycleProbe");
        reconciled.Evidence.Should().Contain($"ProbeId={probeId}");
        reconciled.Evidence.Should().Contain($"TraceId={traceId}");
        reconciled.Evidence.Should().Contain("ServerException=RpcException:");
        reconciled.Evidence.Should().Contain("TopAppFrame=AuthAggregate.Controllers.AccountController.LockUserAsync");
        reconciled.Evidence.Should().Contain("MatchedMeshGrpcError=/identity.IdentityGrpc/SetHistoryLoginAttempt(GrpcStatus=13)");
        reconciled.Evidence.Should().Contain("ObservedCount=1");
    }

    [Theory]
    [InlineData(MSecurityRuleIds.MSEC003)]
    [InlineData(MSecurityRuleIds.MSEC307)]
    public void J1_ExistingRuntimeCrashFindingForSameEndpointAndException_DoesNotDuplicate(string existingRuleId)
    {
        const string traceId = "abcdef1234567890abcdef1234567890";

        FakeReconciliationHostContext hostContext = new();
        hostContext.Properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] =
            new List<MiddlewareLifecycleObservation>
            {
                new(
                    Method: "PATCH",
                    Path: "/api/v1/account/lock-user",
                    StatusCode: StatusCodes.Status500InternalServerError,
                    DownstreamExceptionType: "Grpc.Core.RpcException",
                    DownstreamExceptionMessage: "Status(StatusCode=\"Internal\", Detail=\"Internal failure\")",
                    ExceptionEscaped: false,
                    ExceptionSwallowedToOk: false,
                    ResponseHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    ObservedAtUtc: DateTimeOffset.UtcNow,
                    ProbeId: "msec-dup00001",
                    TraceId: traceId,
                    ResponseBodySnippet: "{\"errorCode\":\"INTERNAL_ERROR\"}")
            };

        hostContext.Properties[SecurityAuditOrchestrator.MeshCrossServiceCallsPropertyKey] =
            new List<MeshHttpCallRecord>
            {
                new(
                    SourceService: "auth-aggregate",
                    TargetService: "identity-grpc",
                    Method: "POST",
                    RequestUri: "http://127.0.0.1:5101/identity.IdentityGrpc/SetHistoryLoginAttempt",
                    HadAuthorizationHeader: true,
                    TenantHeaderValue: "tenant-a",
                    StatusCode: 200,
                    GrpcStatus: "13",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: traceId,
                    IsVirtualized: false)
            };

        MApiSecurityGraph graph = BuildSampleGraph("PATCH", "/api/v1/account/lock-user");
        List<MSecurityFinding> findings =
        [
            new MSecurityFinding
            {
                RuleId = existingRuleId,
                Severity = MSecuritySeverity.Medium,
                CweId = "CWE-755",
                EndpointId = "PATCH /api/v1/account/lock-user",
                LocationType = "AccountController",
                LocationMember = "LockUser",
                Message = "PATCH /api/v1/account/lock-user: Unhandled RpcException.",
                Evidence = "Cause=ApplicationUnhandledError; ServerException=RpcException: Status(StatusCode=\"Internal\"); Status=HTTP 500; LeakedStackTrace=False",
                IsRuntimeFinding = true
            }
        ];

        SecurityAuditOrchestrator.ReconcileUnreportedServerErrors(hostContext, graph, findings);
        SecurityAuditOrchestrator.ConsolidateFindings(findings);

        MSecurityFinding surviving = findings.Should().ContainSingle().Subject;
        surviving.RuleId.Should().Be(existingRuleId);
        surviving.Evidence.Should().Contain("MeshGrpcError=/identity.IdentityGrpc/SetHistoryLoginAttempt(GrpcStatus=13)");
    }

    [Fact]
    public void J1_ChaosFaultInjectionScopeAndUnimplementedDownstream_AreNotReconciledAsApplicationUnhandledError()
    {
        FakeReconciliationHostContext hostContext = new();
        hostContext.Properties[MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey] =
            new List<MiddlewareLifecycleObservation>
            {
                // Intentional MSEC306 chaos fault injection window -> must be excluded.
                new(
                    Method: "GET",
                    Path: "/api/v1/account/profile",
                    StatusCode: StatusCodes.Status500InternalServerError,
                    DownstreamExceptionType: "Grpc.Core.RpcException",
                    DownstreamExceptionMessage: "Status(StatusCode=\"Internal\", Detail=\"Injected chaos fault\")",
                    ExceptionEscaped: false,
                    ExceptionSwallowedToOk: false,
                    ResponseHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    ObservedAtUtc: DateTimeOffset.UtcNow,
                    ProbeId: "msec-chaos001",
                    TraceId: "11111111111111111111111111111111",
                    ResponseBodySnippet: "{\"error\":\"chaos\"}",
                    IsIntentionalFaultInjectionWindow: true),

                // Unimplemented downstream gRPC method (StatusCode="Unimplemented" / gRPC 12) -> must be excluded.
                new(
                    Method: "POST",
                    Path: "/api/v1/account/legacy-sync",
                    StatusCode: StatusCodes.Status500InternalServerError,
                    DownstreamExceptionType: "Grpc.Core.RpcException",
                    DownstreamExceptionMessage: "Status(StatusCode=\"Unimplemented\", Detail=\"Method is unimplemented.\")",
                    ExceptionEscaped: false,
                    ExceptionSwallowedToOk: false,
                    ResponseHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    ObservedAtUtc: DateTimeOffset.UtcNow,
                    ProbeId: "msec-unimpl01",
                    TraceId: "22222222222222222222222222222222",
                    ResponseBodySnippet: "{\"error\":\"unimplemented\"}",
                    IsIntentionalFaultInjectionWindow: false)
            };

        // Live mesh call tied to the intentional chaos window must also be excluded.
        hostContext.Properties[SecurityAuditOrchestrator.MeshCrossServiceCallsPropertyKey] =
            new List<SecurityMeshCallTelemetry>
            {
                new(
                    SourceService: "auth-aggregate",
                    TargetService: "identity-grpc",
                    Method: "POST",
                    RequestUri: "http://127.0.0.1:5101/identity.IdentityGrpc/GetProfile",
                    StatusCode: 200,
                    GrpcStatus: "13",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: "11111111111111111111111111111111",
                    IsVirtualized: false)
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24ExclusionTestApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/account/profile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/account/profile"
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/account/legacy-sync",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/account/legacy-sync"
                    }
                }
            ]
        };

        List<MSecurityFinding> findings = [];
        SecurityAuditOrchestrator.ReconcileUnreportedServerErrors(hostContext, graph, findings);

        findings.Should().BeEmpty();
    }

    [Fact]
    public void J1_LiveMeshGrpcInternal13WithoutHttpObservation_EmitsReconciledMsec307Finding()
    {
        const string traceId = "777788889999aaaabbbbccccddddeeee";

        FakeReconciliationHostContext hostContext = new();
        hostContext.Properties[SecurityAuditOrchestrator.MeshCrossServiceCallsPropertyKey] =
            new List<SecurityMeshCallTelemetry>
            {
                new(
                    SourceService: "auth-aggregate",
                    TargetService: "identity-grpc",
                    Method: "POST",
                    RequestUri: "http://127.0.0.1:5101/identity.IdentityGrpc/SetHistoryLoginAttempt",
                    StatusCode: 200,
                    GrpcStatus: "13",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: traceId,
                    IsVirtualized: false,
                    ExceptionSummary: null,
                    ElapsedMs: 22),

                // Virtualized stub gRPC 13 must NOT be treated as a real live peer crash.
                new(
                    SourceService: "auth-aggregate",
                    TargetService: "virtual-stub",
                    Method: "POST",
                    RequestUri: "http://127.0.0.1:5999/stub.FakeGrpc/DoWork",
                    StatusCode: 200,
                    GrpcStatus: "13",
                    TimestampUtc: DateTimeOffset.UtcNow,
                    CorrelationId: "99999999999999999999999999999999",
                    IsVirtualized: true)
            };

        MApiSecurityGraph graph = new() { ApplicationName = "Wave24LiveMeshTestApp" };
        List<MSecurityFinding> findings = [];

        SecurityAuditOrchestrator.ReconcileUnreportedServerErrors(hostContext, graph, findings);

        MSecurityFinding finding = findings.Should().ContainSingle().Subject;
        finding.RuleId.Should().Be(MSecurityRuleIds.MSEC307);
        finding.Severity.Should().Be(MSecuritySeverity.Medium);
        finding.CweId.Should().Be("CWE-755");
        finding.EndpointId.Should().Be("GRPC /identity.IdentityGrpc/SetHistoryLoginAttempt");
        finding.IsRuntimeFinding.Should().BeTrue();
        finding.Evidence.Should().Contain("Cause=ApplicationUnhandledError");
        finding.Evidence.Should().Contain("ReconciledFrom=LiveMeshGrpcInternal");
        finding.Evidence.Should().Contain($"TraceId={traceId}");
        finding.Evidence.Should().Contain("GrpcMethod=/identity.IdentityGrpc/SetHistoryLoginAttempt");
        finding.Evidence.Should().Contain("GrpcStatus=13");
    }

    [Fact]
    public async Task J1_MiddlewareLifecycleProbe_CapturesResponseBodyTopAppFrameRequestBodyAndChaosScopeOnHttp500()
    {
        using MuonroiSecurityWebAppFactory<Wave24MiddlewareProbeStartup> factory = new(new MuonroiSecurityTestOptions
        {
            EnvironmentName = Environments.Production,
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableDeepRuntimeSimulation = true
        });

        using HttpClient client = factory.CreateSecurityClient();

        // 1. Normal unexpected HTTP 500 request
        using HttpRequestMessage normalReq = new(HttpMethod.Patch, "/api/v1/account/lock-user")
        {
            Content = new StringContent("{\"userId\":\"u-123\",\"reason\":\"fraud\"}", System.Text.Encoding.UTF8, "application/json")
        };
        normalReq.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, "msec-live500");

        using HttpResponseMessage normalResp = await client.SendAsync(normalReq);
        ((int)normalResp.StatusCode).Should().Be(StatusCodes.Status500InternalServerError);

        // 2. Intentional chaos fault-injection scope request
        using (MiddlewareLifecycleProbe.BeginChaosFaultInjectionScope())
        {
            MiddlewareLifecycleProbe.IsInChaosFaultInjectionScope.Should().BeTrue();
            using HttpRequestMessage chaosReq = new(HttpMethod.Patch, "/api/v1/account/lock-user")
            {
                Content = new StringContent("{\"userId\":\"u-chaos\"}", System.Text.Encoding.UTF8, "application/json")
            };
            chaosReq.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, "msec-chaos500");

            using HttpResponseMessage chaosResp = await client.SendAsync(chaosReq);
            ((int)chaosResp.StatusCode).Should().Be(StatusCodes.Status500InternalServerError);
        }

        MiddlewareLifecycleProbe.IsInChaosFaultInjectionScope.Should().BeFalse();

        factory.Properties.TryGetValue(MiddlewareLifecycleProbe.MiddlewareObservationsPropertyKey, out object? rawObs)
            .Should().BeTrue();
        IReadOnlyList<MiddlewareLifecycleObservation> observations = rawObs
            .Should().BeAssignableTo<IReadOnlyList<MiddlewareLifecycleObservation>>().Subject;

        MiddlewareLifecycleObservation normalObs = observations
            .Should().ContainSingle(o => o.ProbeId == "msec-live500").Subject;
        normalObs.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        normalObs.ResponseBodySnippet.Should().Contain("LOCK_USER_FAILED");
        normalObs.RequestBodySnippet.Should().Contain("\"userId\":\"u-123\"");
        normalObs.TopAppFrame.Should().Contain(nameof(Wave24MiddlewareProbeStartup));
        normalObs.IsIntentionalFaultInjectionWindow.Should().BeFalse();

        MiddlewareLifecycleObservation chaosObs = observations
            .Should().ContainSingle(o => o.ProbeId == "msec-chaos500").Subject;
        chaosObs.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        chaosObs.IsIntentionalFaultInjectionWindow.Should().BeTrue();

        // Reconciling over live observations must emit ONLY the non-chaos 500, ignoring the chaos-window 500.
        MApiSecurityGraph graph = BuildSampleGraph("PATCH", "/api/v1/account/lock-user");
        List<MSecurityFinding> findings = [];
        SecurityAuditOrchestrator.ReconcileUnreportedServerErrors(factory, graph, findings);

        MSecurityFinding reconciled = findings.Should().ContainSingle().Subject;
        reconciled.RuleId.Should().Be(MSecurityRuleIds.MSEC307);
        reconciled.Severity.Should().Be(MSecuritySeverity.Medium);
        reconciled.Evidence.Should().Contain("ProbeId=msec-live500");
        reconciled.Evidence.Should().Contain("ObservedCount=1");
        reconciled.Evidence.Should().Contain("TopAppFrame=");
    }

    private static MApiSecurityGraph BuildSampleGraph(string method, string routeTemplate)
    {
        return new MApiSecurityGraph
        {
            ApplicationName = "Wave24ReconciliationTestApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = $"{method.ToUpperInvariant()} {routeTemplate}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = method.ToUpperInvariant(),
                        RouteTemplate = routeTemplate,
                        ControllerTypeName = "AccountController",
                        ActionMethodName = "LockUser"
                    }
                }
            ]
        };
    }

    private sealed class FakeReconciliationHostContext : ISecurityTestHostContext
    {
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

        public IServiceProvider Services => _services;

        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        public HttpClient CreateClient() => throw new NotSupportedException("Not required for unit reconciliation tests.");
    }

    public sealed class Wave24MiddlewareProbeStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(errorApp =>
            {
                errorApp.Run(async context =>
                {
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{\"isSuccess\":false,\"errorCode\":\"LOCK_USER_FAILED\"}");
                });
            });

            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapMethods("/api/v1/account/lock-user", [HttpMethods.Patch], async context =>
                {
                    using StreamReader reader = new(context.Request.Body, leaveOpen: true);
                    _ = await reader.ReadToEndAsync();
                    ThrowApplicationFailure();
                });
            });
        }

        private static void ThrowApplicationFailure()
        {
            throw new InvalidOperationException("Simulated unhandled peer gRPC 13 crash in lock-user handler.");
        }
    }
}
