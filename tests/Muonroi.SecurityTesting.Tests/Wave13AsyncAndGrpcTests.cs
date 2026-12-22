using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave13AsyncAndGrpcTests
{
    // =========================================================================
    // W2 Part A: Schema-Valid Protobuf Stub Reply Synthesis & Counters
    // =========================================================================

    [Fact]
    public async Task VirtualGrpcDownstreamHandler_SynthesizesSchemaValidProtobufPayload_AndIncrementsCounters()
    {
        VirtualGrpcDownstreamHandler handler = new();
        long globalBefore = VirtualGrpcDownstreamHandler.GlobalVirtualGrpcInterceptCount;
        Assert.Equal(0, handler.TotalInterceptedCalls);
        Assert.Empty(handler.ObservedRequests);

        using HttpClient client = new(handler, disposeHandler: false);
        using HttpRequestMessage req = new(
            HttpMethod.Post,
            "http://127.0.0.1:5055/acme.voyage.v1.VoyageQueries/GetVoyageSnapshot")
        {
            Version = HttpVersion.Version20,
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        req.Headers.TryAddWithoutValidation("X-Site-Code", "PORT-A");

        using HttpResponseMessage res = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1, handler.TotalInterceptedCalls);
        Assert.Single(handler.ObservedRequests);
        Assert.True(VirtualGrpcDownstreamHandler.GlobalVirtualGrpcInterceptCount >= globalBefore + 1);
        Assert.True(res.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? statuses));
        Assert.Equal("0", statuses!.Single());

        byte[] frame = await res.Content.ReadAsByteArrayAsync();
        Assert.True(frame.Length > 5, "Expected synthesized non-empty protobuf payload wrapped in 5-byte gRPC frame.");
        Assert.Equal(0, frame[0]);
        int payloadLen = (frame[1] << 24) | (frame[2] << 16) | (frame[3] << 8) | frame[4];
        Assert.Equal(frame.Length - 5, payloadLen);

        string json = Encoding.UTF8.GetString(frame, 5, payloadLen);
        Wave13VoyageSnapshotReply? reply = JsonSerializer.Deserialize<Wave13VoyageSnapshotReply>(json);
        Assert.NotNull(reply);
        Assert.True(Guid.TryParse(reply!.PortCallId, out Guid parsedPortCallId) && parsedPortCallId != Guid.Empty);
        Assert.True(Guid.TryParse(reply.VesselOperatorId, out Guid parsedOpId) && parsedOpId != Guid.Empty);
        Assert.Equal("2026-12-01", reply.ScheduleDate);
        Assert.Equal("Pending", reply.Status);
        Assert.Equal("STUB", reply.SiteCode);
        Assert.Equal("STUB", reply.RouteCode);
        Assert.Equal("virtual-stub", reply.Notes);
        Assert.NotNull(reply.Nested);
        Assert.True(Guid.TryParse(reply.Nested!.ServiceId, out Guid parsedServiceId) && parsedServiceId != Guid.Empty);
    }

    // =========================================================================
    // W2 Part B: VirtualDownstreamContractArtifact Classification in Flow Matrix
    // =========================================================================

    [Fact]
    public async Task CombinatorialFlowMatrixRunner_ClassifiesFormatExceptionAfterVirtualGrpcIntercept_AsInfoArtifact()
    {
        using MuonroiSecurityWebAppFactory<VirtualGrpcContractArtifactStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AutoVirtualizeExternalDependencies = true,
            AutoVirtualizeGrpcDownstreams = true,
            EnableDeepRuntimeSimulation = true,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 8,
            MaxSimulationRequests = 120,
            MaxFlowDepth = 3,
            SimulationSeed = 0x13131313UL
        });

        using HttpClient client = factory.CreateSecurityClient();

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VirtualGrpcArtifactTest",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/visits",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/visits",
                        ControllerTypeName = "VisitsController",
                        ActionMethodName = "List"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/visits/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/visits/{id}",
                        ControllerTypeName = "VisitsController",
                        ActionMethodName = "GetById",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = typeof(Guid).FullName! }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = factory,
            Client = client,
            Graph = graph,
            AuthAdapter = new DelegateAuthAdapter("TestHeader", static (req, _) => Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                IsSupported = true,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-User"] = "user-a"
                }
            })),
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        CombinatorialFlowMatrixRunner runner = new(factory.SecurityOptions);
        SecurityDeepSimulationModuleResult result = await runner.ExecuteAsync(scenarioContext);

        // Must classify the FormatException after virtual gRPC stub call as Info VirtualDownstreamContractArtifact (never Medium/High!)
        MSecurityFinding artifactFinding = result.Findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC303
            && f.EndpointId == "GET /api/visits/{id}").Subject;

        artifactFinding.Severity.Should().Be(MSecuritySeverity.Info);
        artifactFinding.Evidence.Should().Contain("Cause=VirtualDownstreamContractArtifact");
        result.Findings.Should().NotContain(f =>
            f.EndpointId == "GET /api/visits/{id}"
            && f.Severity >= MSecuritySeverity.Medium);
    }

    // =========================================================================
    // W5: ScopedEfSqlAuditListener Captures SQL Across Suppressed-Flow Threads
    // =========================================================================

    [Fact]
    public async Task ScopedEfSqlAuditListener_CapturesSqlClientReads_WhenFiredOnThreadWithoutAsyncLocalFlow()
    {
        using ScopedEfSqlAuditListener listener = new();
        using DiagnosticListener sqlDiagnostic = new("SqlClientDiagnosticListener");

        List<ObservedSqlCommand> captured;
        using (listener.BeginCapture(out captured, allowFallbackAcrossThreads: true))
        {
            // Simulate ASP.NET Core TestServer / gRPC handler running on a thread where ExecutionContext/AsyncLocal did not flow.
            Task workerTask;
            using (ExecutionContext.SuppressFlow())
            {
                workerTask = Task.Run(() =>
                {
                    using FakeDbCommand cmd = new("SELECT Id, Code, Name FROM [dbo].[Vessels] WHERE TenantId = @tid");
                    sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = cmd });
                });
            }

            await workerTask;
        }

        // Command fired AFTER capture scope disposal must NOT be captured
        using (FakeDbCommand outsideCmd = new("SELECT Id FROM [dbo].[Vessels]"))
        {
            sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = outsideCmd });
        }

        // Filter to the unique table used by this test so concurrent xUnit tests executing EF Core queries
        // on unrelated tables do not interfere when allowFallbackAcrossThreads is enabled.
        List<ObservedSqlCommand> vesselCommands = captured
            .Where(c => string.Equals(c.TableName, "Vessels", StringComparison.OrdinalIgnoreCase))
            .ToList();

        vesselCommands.Should().ContainSingle();
        vesselCommands[0].Operation.Should().Be("SELECT");
        vesselCommands[0].TableName.Should().Be("Vessels");
        vesselCommands[0].HasTenantPredicate.Should().BeTrue();
        vesselCommands[0].CommandText.Should().Contain("TenantId = @tid");
    }

    // =========================================================================
    // MSEC309 Wording: Distinguishes Reached Handler vs OK / InvalidArgument / NotFound
    // =========================================================================

    [Fact]
    public async Task GrpcServerSimulation_Msec309Wording_DistinguishesReachedHandlerFromStatusBreakdown()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        };

        using Wave13InternalGrpcFactory factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();
        GrpcServerSecuritySimulationModule module = new(options);

        SecurityScenarioContext ctx = new()
        {
            HostContext = factory,
            Client = client,
            Graph = new MApiSecurityGraph(),
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(ctx);

        MSecurityFinding finding = result.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC309).Subject;
        finding.Severity.Should().Be(MSecuritySeverity.Medium);
        finding.Message.Should().Contain("allowed unauthenticated calls to reach handler logic on 4/4 method(s)");
        finding.Message.Should().Contain("(OK=1, InvalidArgument=1, NotFound=1, Unavailable=1)");
        finding.Message.Should().NotContain("accepted unauthenticated calls");
        finding.Evidence.Should().Contain("ReachedHandlerCount=4/4");
        finding.Evidence.Should().Contain("StatusBreakdown=[OK=1, InvalidArgument=1, NotFound=1, Unavailable=1]");
    }

    // =========================================================================
    // W3: ResolveTenantAsync + ApplyTenant + Ambient Inbound Message Bootstrap
    // =========================================================================

    [Fact]
    public async Task EventConsumerSimulation_DiscoversResolveAndApplyTenantExtensions_AndBootstrapsInboundMessageContext()
    {
        using Wave13ExtensionBootstrappedConsumerFactory factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEventConsumerSimulation = true
        });

        Wave13ConsumerExecutionLog execLog = factory.Services.GetRequiredService<Wave13ConsumerExecutionLog>();
        EventConsumerSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();

        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave13ConsumerBootstrapTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord inboxRecord = result.SurfaceRecords.Single(r => r.ServiceName == nameof(Wave13InboxGuardedConsumer));
        inboxRecord.Status.Should().Be("ReachedHandler");
        inboxRecord.Notes.Should().Contain("ResolveTenantAsync");
        inboxRecord.Notes.Should().Contain("ApplyTenant");
        inboxRecord.Notes.Should().Contain("InboundMessageBootstrap=");

        Assert.Contains(execLog.ObservedCalls, c =>
            c.AppliedTenantCode == "SITE-01"
            && !string.IsNullOrWhiteSpace(c.MessageKey)
            && Guid.TryParse(c.MessageKey, out _)
            && c.MessageGroup == "security-audit");

        // Missing broker storage table (e.g. Invalid object name 'bus_storage.Inbox') must be honestly reported as InvalidProbeSetup
        SecurityAsyncSurfaceRecord missingTableRecord = result.SurfaceRecords.Single(r => r.ServiceName == nameof(Wave13MissingBrokerTableConsumer));
        missingTableRecord.Status.Should().Be("InvalidProbeSetup");
        missingTableRecord.ExceptionSummary.Should().Contain("Invalid object name 'bus_storage.Inbox'");
        missingTableRecord.Notes.Should().Contain("Idempotency=NotEvaluated(InvalidProbeSetup)");
    }

    // =========================================================================
    // Worker Notes: UPDATE-only Job Emits NoSqlInsertsOnRun1 with Exact Counts
    // =========================================================================

    [Fact]
    public async Task BackgroundJobSimulation_UpdateOnlyWorker_EmitsNoSqlInsertsOnRun1WithUpdateCount()
    {
        using MuonroiSecurityWebAppFactory<UpdateOnlyDeliveryWorkerStartup> factory = new(new MuonroiSecurityTestOptions
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            AutoVirtualizeExternalDependencies = true,
            EnableBackgroundJobSimulation = true
        });

        BackgroundJobSecuritySimulationModule module = new(factory.SecurityOptions);
        using HttpClient client = factory.CreateClient();
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "UpdateOnlyWorkerTest" },
            Client = client
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Single(r => r.ServiceName == nameof(UpdateOnlyDeliveryWorker));
        record.SurfaceKind.Should().Be("BackgroundJob");
        record.Status.Should().Be("Executed");
        record.ObservedSqlWrites.Should().Be(3);
        record.Notes.Should().Contain("Idempotency=NotEvaluated(NoSqlInsertsOnRun1; Updates=3, Deletes=0)");
        record.Notes.Should().NotContain("NoSqlWritesOnRun1");
    }

    // =========================================================================
    // Fixtures: W2 Part A (Protobuf reflection & Method<TReq, TResp>)
    // =========================================================================

    public sealed class Method<TReq, TResp>(string serviceName, string name)
    {
        public string ServiceName { get; } = serviceName;
        public string Name { get; } = name;
    }

    public sealed class Wave13VoyageSnapshotRequest;

    public sealed class Wave13NestedServiceInfo
    {
        public string ServiceId { get; set; } = string.Empty;

        public byte[] ToByteArray() => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this));
    }

    public sealed class Wave13VoyageSnapshotReply
    {
        public string PortCallId { get; set; } = string.Empty;
        public string VesselOperatorId { get; set; } = string.Empty;
        public string ScheduleDate { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string SiteCode { get; set; } = string.Empty;
        public string RouteCode { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public Wave13NestedServiceInfo? Nested { get; set; }

        public byte[] ToByteArray() => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this));
    }

    public static class VoyageQueriesGrpcDescriptorHolder
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0052", Justification = "Discovered via reflection by VirtualGrpcDownstreamHandler.")]
        private static readonly Method<Wave13VoyageSnapshotRequest, Wave13VoyageSnapshotReply> MethodGetVoyageSnapshot =
            new("acme.voyage.v1.VoyageQueries", "GetVoyageSnapshot");
    }

    // =========================================================================
    // Fixtures: W2 Part B (HTTP endpoint calling VirtualGrpcDownstreamHandler & crashing with FormatException)
    // =========================================================================

    public sealed class VirtualGrpcContractArtifactStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("virtual-grpc-stub");
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseExceptionHandler(static errApp => errApp.Run(static async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"code":"INTERNAL_SERVER_ERROR"}""");
            }));
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/visits", () => Results.Ok(new[]
                {
                    new { id = "11111111-1111-4111-8111-111111111111" }
                })).WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapGet("/api/visits/{id:guid}", async (Guid id, IHttpClientFactory httpClientFactory) =>
                {
                    _ = id;
                    using HttpClient grpcClient = httpClientFactory.CreateClient("virtual-grpc-stub");
                    using HttpRequestMessage grpcReq = new(
                        HttpMethod.Post,
                        "http://127.0.0.1:19876/acme.unmapped.v1.StubOnly/GetEmpty")
                    {
                        Version = HttpVersion.Version20,
                        Content = new ByteArrayContent([0, 0, 0, 0, 0])
                    };
                    grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

                    using HttpResponseMessage grpcRes = await grpcClient.SendAsync(grpcReq);
                    _ = await grpcRes.Content.ReadAsByteArrayAsync();

                    // Simulate caller calling Guid.Parse("") on an empty stub reply field
                    _ = Guid.Parse(string.Empty);
                    return Results.Ok();
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    // =========================================================================
    // Fixtures: MSEC309 Wording (Internal Port gRPC with OK, InvalidArgument, NotFound, Unavailable)
    // =========================================================================

    public sealed class GrpcMethodMetadata(Type serviceType, object method)
    {
        public Type ServiceType { get; } = serviceType;
        public object Method { get; } = method;
    }

    public sealed class FakeGrpcMethod<TReq, TRes>(string serviceName, string name)
    {
        public string ServiceName { get; } = serviceName;
        public string Name { get; } = name;
        public string FullName => $"/{ServiceName}/{Name}";
        public string Type => "Unary";
    }

    public sealed class EmptyReq;
    public sealed class EmptyRes;

    public sealed class MasterDataQueriesService
    {
        public Task ListItems() => Task.CompletedTask;
        public Task GetByCode() => Task.CompletedTask;
        public Task GetById() => Task.CompletedTask;
        public Task GetFromDownstream() => Task.CompletedTask;
    }

    public sealed class Wave13InternalGrpcStartup
    {
        public void ConfigureServices(IServiceCollection services) => services.AddRouting();

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                static Task RespondGrpc(HttpContext ctx, string status)
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = status;
                    return Task.CompletedTask;
                }

                endpoints.MapPost("/acme.mdm.v1.MasterDataQueries/ListItems", ctx => RespondGrpc(ctx, "0"))
                    .WithMetadata(new GrpcMethodMetadata(typeof(MasterDataQueriesService), new FakeGrpcMethod<EmptyReq, EmptyRes>("acme.mdm.v1.MasterDataQueries", "ListItems")));

                endpoints.MapPost("/acme.mdm.v1.MasterDataQueries/GetByCode", ctx => RespondGrpc(ctx, "3"))
                    .WithMetadata(new GrpcMethodMetadata(typeof(MasterDataQueriesService), new FakeGrpcMethod<EmptyReq, EmptyRes>("acme.mdm.v1.MasterDataQueries", "GetByCode")));

                endpoints.MapPost("/acme.mdm.v1.MasterDataQueries/GetById", ctx => RespondGrpc(ctx, "5"))
                    .WithMetadata(new GrpcMethodMetadata(typeof(MasterDataQueriesService), new FakeGrpcMethod<EmptyReq, EmptyRes>("acme.mdm.v1.MasterDataQueries", "GetById")));

                endpoints.MapPost("/acme.mdm.v1.MasterDataQueries/GetFromDownstream", ctx => RespondGrpc(ctx, "14"))
                    .WithMetadata(new GrpcMethodMetadata(typeof(MasterDataQueriesService), new FakeGrpcMethod<EmptyReq, EmptyRes>("acme.mdm.v1.MasterDataQueries", "GetFromDownstream")));
            });
        }
    }

    private sealed class Wave13InternalGrpcFactory(MuonroiSecurityTestOptions options)
        : MuonroiSecurityWebAppFactory<Wave13InternalGrpcStartup>(options)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://+:8080",
                ["Kestrel:Endpoints:Http:Protocols"] = "Http1",
                ["Kestrel:Endpoints:Grpc:Url"] = "http://+:8082",
                ["Kestrel:Endpoints:Grpc:Protocols"] = "Http2"
            }));
            base.ConfigureWebHost(builder);
        }
    }

    // =========================================================================
    // Fixtures: W3 (ResolveTenantAsync + ApplyTenant + IInboundMessageAccessor + Missing Table)
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class Wave13DomainEvent
    {
        public Guid EventId { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string SiteCode { get; set; } = string.Empty;
    }

    public sealed class Wave13TenantRecord
    {
        public string Id { get; set; } = string.Empty;
        public string Identifier { get; set; } = string.Empty;
    }

    public sealed class Wave13TenantDirectory(IReadOnlyList<Wave13TenantRecord> tenants)
    {
        public Wave13TenantRecord? Find(string identifier) =>
            tenants.FirstOrDefault(t =>
                string.Equals(t.Identifier, identifier, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Id, identifier, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class Wave13AppliedTenantHolder
    {
        public Wave13TenantRecord? ActiveTenant { get; set; }
    }

    public sealed class Wave13InboundMessage
    {
        public string Key { get; set; } = string.Empty;
        public string Group { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
    }

    public interface IInboundMessageAccessor
    {
        Wave13InboundMessage? Current { get; set; }
    }

    public sealed class ScopedInboundMessageAccessor : IInboundMessageAccessor
    {
        public Wave13InboundMessage? Current { get; set; }
    }

    public sealed record Wave13ObservedConsumerCall(
        string AppliedTenantCode,
        string MessageKey,
        string MessageGroup);

    public sealed class Wave13ConsumerExecutionLog
    {
        public List<Wave13ObservedConsumerCall> ObservedCalls { get; } = [];
    }

    public sealed class Wave13InboxGuardedConsumer(
        Wave13AppliedTenantHolder tenantHolder,
        IInboundMessageAccessor inboundMessageAccessor,
        Wave13ConsumerExecutionLog log) : INotificationHandler<Wave13DomainEvent>
    {
        private readonly Wave13TenantRecord _tenant = tenantHolder.ActiveTenant
            ?? throw new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'.");

        public Task Handle(Wave13DomainEvent notification, CancellationToken cancellationToken)
        {
            _ = notification;
            _ = cancellationToken;
            Wave13InboundMessage msg = inboundMessageAccessor.Current
                ?? throw new InvalidOperationException("SYS_INBOX_NO_MESSAGE: scope is not processing any inbound message.");

            log.ObservedCalls.Add(new Wave13ObservedConsumerCall(_tenant.Identifier, msg.Key, msg.Group));
            return Task.CompletedTask;
        }
    }

    public sealed class Wave13MissingBrokerTableConsumer(Wave13AppliedTenantHolder tenantHolder)
        : INotificationHandler<Wave13DomainEvent>
    {
        private readonly Wave13TenantRecord _tenant = tenantHolder.ActiveTenant
            ?? throw new InvalidOperationException("SQL Server write connection string is missing for tenant 'Unknown'.");

        public Task Handle(Wave13DomainEvent notification, CancellationToken cancellationToken)
        {
            _ = _tenant;
            _ = notification;
            _ = cancellationToken;
            throw new InvalidOperationException("Invalid object name 'bus_storage.Inbox'.");
        }
    }

    public sealed class Wave13ExtensionBootstrappedConsumerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<Wave13ConsumerExecutionLog>();
            services.AddSingleton(new Wave13TenantDirectory(
            [
                new Wave13TenantRecord { Id = "aaaa1111-1111-4111-8111-111111111111", Identifier = "SITE-01" },
                new Wave13TenantRecord { Id = "bbbb2222-2222-4222-8222-222222222222", Identifier = "SITE-02" }
            ]));
            services.AddScoped<Wave13AppliedTenantHolder>();
            services.AddScoped<IInboundMessageAccessor, ScopedInboundMessageAccessor>();
            services.AddScoped<INotificationHandler<Wave13DomainEvent>, Wave13InboxGuardedConsumer>();
            services.AddScoped<INotificationHandler<Wave13DomainEvent>, Wave13MissingBrokerTableConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    private sealed class Wave13ExtensionBootstrappedConsumerFactory(MuonroiSecurityTestOptions options)
        : MuonroiSecurityWebAppFactory<Wave13ExtensionBootstrappedConsumerStartup>(options)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = "aaaa1111-1111-4111-8111-111111111111",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = "SITE-01",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Id"] = "bbbb2222-2222-4222-8222-222222222222",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Identifier"] = "SITE-02"
            }));
            base.ConfigureWebHost(builder);
        }
    }

    // =========================================================================
    // Fixtures: Worker Notes (UPDATE-only Dapper job)
    // =========================================================================

    public sealed class UpdateOnlyDeliveryWorker : BackgroundService
    {
        public Task ProcessOnceAsync(CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            using DiagnosticListener sqlDiagnostic = new("SqlClientDiagnosticListener");
            for (int i = 0; i < 3; i++)
            {
                using FakeDbCommand cmd = new(
                    "WITH cte AS (SELECT TOP (10) Id FROM [dbo].[DeliveryQueue] WHERE Status = 0) UPDATE cte SET Status = 1 WHERE TenantId = @tid");
                sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = cmd });
            }

            return Task.CompletedTask;
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => ProcessOnceAsync(stoppingToken);
    }

    public sealed class UpdateOnlyDeliveryWorkerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHostedService<UpdateOnlyDeliveryWorker>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    private sealed class FakeDbCommand(string commandText) : DbCommand
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = commandText;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }
}

/// <summary>
/// Top-level public static extension class simulating an external MultiTenancy.Extensions assembly
/// providing <c>ResolveTenantAsync</c>, <c>ApplyTenant</c>, and <c>ClearTenant</c> on <see cref="IServiceProvider"/>.
/// </summary>
public static class Wave13MultiTenancyServiceProviderExtensions
{
    public static Task<Wave13AsyncAndGrpcTests.Wave13TenantRecord?> ResolveTenantAsync(
        this IServiceProvider services,
        string identifier,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        Wave13AsyncAndGrpcTests.Wave13TenantDirectory? dir = services.GetService<Wave13AsyncAndGrpcTests.Wave13TenantDirectory>();
        return Task.FromResult(dir?.Find(identifier));
    }

    public static bool ApplyTenant(
        this IServiceProvider services,
        Wave13AsyncAndGrpcTests.Wave13TenantRecord tenant)
    {
        Wave13AsyncAndGrpcTests.Wave13AppliedTenantHolder? holder = services.GetService<Wave13AsyncAndGrpcTests.Wave13AppliedTenantHolder>();
        if (holder is null)
        {
            return false;
        }

        holder.ActiveTenant = tenant;
        return true;
    }

    public static void ClearTenant(this IServiceProvider services)
    {
        Wave13AsyncAndGrpcTests.Wave13AppliedTenantHolder? holder = services.GetService<Wave13AsyncAndGrpcTests.Wave13AppliedTenantHolder>();
        if (holder is not null)
        {
            holder.ActiveTenant = null;
        }
    }
}
