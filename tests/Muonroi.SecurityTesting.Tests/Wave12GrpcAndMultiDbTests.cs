using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave12GrpcAndMultiDbTests
{
    // =========================================================================
    // T3: Universal ADO.NET / Dapper SQL Listener + EF Core Deduplication
    // =========================================================================

    [Fact]
    public void ScopedEfSqlAuditListener_CapturesSqlClientDapperCommands_AndDeduplicatesAgainstEfCore()
    {
        using ScopedEfSqlAuditListener listener = new();
        using DiagnosticListener efDiagnostic = new("Microsoft.EntityFrameworkCore");
        using DiagnosticListener sqlDiagnostic = new("SqlClientDiagnosticListener");

        List<ObservedSqlCommand> captured;
        using (listener.BeginCapture(out captured))
        {
            // 1. EF Core command executed over SqlClient (same DbCommand object fires BOTH listeners) -> count ONCE
            using FakeDbCommand efSharedCmd = new("INSERT INTO [dbo].[Workspaces] ([TenantId], [Name]) VALUES (@p0, @p1)");
            efDiagnostic.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting", new { Command = efSharedCmd });
            sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = efSharedCmd });

            // 2. Pure Dapper / ADO.NET SELECT via Microsoft.Data.SqlClient
            using FakeDbCommand dapperSelect = new("SELECT Id, Name FROM [dbo].[Workspaces] WHERE TenantId = @TenantId");
            sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = dapperSelect });

            // 3. Pure Dapper CTE-based UPDATE without TenantId predicate
            using FakeDbCommand dapperCteUpdate = new(
                "WITH cte AS (SELECT TOP (10) Id FROM [notification].[NotificationDelivery] WHERE Status = 0) UPDATE cte SET Status = 1");
            sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = dapperCteUpdate });

            // 4. Pure ADO.NET MERGE via System.Data.SqlClient
            using FakeDbCommand adoMerge = new("MERGE INTO [dbo].[PortsRef] AS target USING @src AS s ON target.Code = s.Code WHEN MATCHED THEN UPDATE SET Name = s.Name;");
            sqlDiagnostic.Write("System.Data.SqlClient.WriteCommandBefore", new { Command = adoMerge });

            // 5. Pure ADO.NET DELETE with TenantId predicate
            using FakeDbCommand adoDelete = new("DELETE FROM [dbo].[OutboxEntries] WHERE tenant_id = @tid");
            sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = adoDelete });

            // 6. Two consecutive identical Dapper commands (NO EF Core event) -> BOTH must be recorded!
            using FakeDbCommand dapperDup1 = new("UPDATE [dbo].[Ledger] SET Amount = 1 WHERE Id = 1");
            using FakeDbCommand dapperDup2 = new("UPDATE [dbo].[Ledger] SET Amount = 1 WHERE Id = 1");
            sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = dapperDup1 });
            sqlDiagnostic.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = dapperDup2 });
        }

        Assert.Equal(7, captured.Count);

        // EF + SqlClient deduped to 1 INSERT
        Assert.Single(captured, c => c.Operation == "INSERT" && c.TableName == "Workspaces");

        // Dapper SELECT captured with TenantId predicate
        Assert.Single(captured, c => c.Operation == "SELECT" && c.TableName == "Workspaces" && c.HasTenantPredicate);

        // CTE UPDATE resolved underlying table NotificationDelivery with HasTenantPredicate = false
        Assert.Single(captured, c => c.Operation == "UPDATE" && c.TableName == "NotificationDelivery" && !c.HasTenantPredicate);

        // MERGE captured
        Assert.Single(captured, c => c.Operation == "MERGE" && c.TableName == "PortsRef");

        // DELETE captured with tenant_id predicate
        Assert.Single(captured, c => c.Operation == "DELETE" && c.TableName == "OutboxEntries" && c.HasTenantPredicate);

        // Two consecutive Dapper UPDATEs both preserved
        Assert.Equal(2, captured.Count(c => c.Operation == "UPDATE" && c.TableName == "Ledger"));
    }

    // =========================================================================
    // T4 / T5 / T6: Inbound gRPC Auth Oracle, Tenant Header Probe, Internal Port Posture
    // =========================================================================

    [Fact]
    public async Task GrpcServerSimulation_PublicPort_FlagsInvalidArgumentAndNotFoundAsCritical_AndEmitsSurfaceRecords()
    {
        using MuonroiSecurityWebAppFactory<PublicGrpcStartup> factory = new(new MuonroiSecurityTestOptions
        {
            EnableDeepRuntimeSimulation = true,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false
        });

        GrpcServerSecuritySimulationModule module = new(factory.SecurityOptions);
        SecurityAuditOrchestrator orchestrator = new();
        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, factory.SecurityOptions);

        // T4 + Wave 22 H2: InvalidArgument (3) and NotFound (5) on unauthenticated calls prove handler was reached ->
        // consolidated into 1 service-level Medium MSEC309 finding on in-process TestServer with explicit ExposureAssumption metadata
        MSecurityFinding catalogMsec309 = Assert.Single(report.Findings, f => f.RuleId == MSecurityRuleIds.MSEC309);
        Assert.Equal(MSecuritySeverity.Medium, catalogMsec309.Severity);
        Assert.Equal("GRPC /acme.catalog.v1.CatalogQueries/*", catalogMsec309.EndpointId);
        Assert.NotNull(catalogMsec309.Evidence);
        Assert.Contains("ExposureAssumption=InProcessUnverified_IfInternalGrpcPortExposed", catalogMsec309.Evidence, StringComparison.Ordinal);
        Assert.Contains("ReachedWithoutAuthCount=2/4", catalogMsec309.Evidence, StringComparison.Ordinal);
        Assert.Contains("AnonymousOtherHandlerStatusCount=2", catalogMsec309.Evidence, StringComparison.Ordinal);
        Assert.Contains("GetItemByCode", catalogMsec309.Evidence, StringComparison.Ordinal);
        Assert.Contains("GetItemById", catalogMsec309.Evidence, StringComparison.Ordinal);

        // Hardened method returning Unauthenticated (16) must NOT appear in MSEC309
        Assert.DoesNotContain("ProtectedAdminRpc", catalogMsec309.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("UploadStream", catalogMsec309.Evidence, StringComparison.Ordinal);

        // Verify direct module result emits SecurityAsyncSurfaceRecord for ALL discovered methods (including ClientStreaming)
        using HttpClient client = factory.CreateSecurityClient();
        SecurityScenarioContext ctx = new()
        {
            HostContext = factory,
            Client = client,
            Graph = report.Graph,
            Profile = factory.SecurityOptions.Profile
        };
        SecurityDeepSimulationModuleResult directResult = await module.ExecuteAsync(ctx);
        Assert.Equal(4, directResult.SurfaceRecords.Count);
        Assert.Contains(directResult.SurfaceRecords, r =>
            r.SurfaceKind == "GrpcMethod"
            && r.MemberName == "GetItemByCode"
            && r.Status == "ReachedHandler");
        Assert.Contains(directResult.SurfaceRecords, r =>
            r.SurfaceKind == "GrpcMethod"
            && r.MemberName == "ProtectedAdminRpc"
            && r.Status == "AuthRejected");
        Assert.Contains(directResult.SurfaceRecords, r =>
            r.SurfaceKind == "GrpcMethod"
            && r.MemberName == "UploadStream"
            && r.Notes != null
            && r.Notes.Contains("RpcType=ClientStreaming", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GrpcServerSimulation_InternalPortAndTenantHeader_CalibratesToMediumServiceGroupedFinding()
    {
        MuonroiSecurityTestOptions options = new()
        {
            EnableDeepRuntimeSimulation = true,
            EnableBoundaryValidationRunner = false,
            EnableBuiltInBusinessLogicPacks = false,
            EnableBuiltInSinkProbes = false,
            EnableIlBranchSeedFuzzing = false,
            EnableCoverageGuidedFuzzing = false,
            EnableAdaptiveRandomWalk = false,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = false,
            EnableBackgroundJobSimulation = false,
            AuthAdapter = new DelegateAuthAdapter("DevHeader", (req, _) =>
            {
                if (req.Persona == SecurityPersonaDescriptor.Anonymous)
                {
                    return Task.FromResult(SecurityAuthEnvelope.Anonymous());
                }

                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = req.Persona,
                    IsSupported = true,
                    TenantHeaderName = "X-Site-Code",
                    TenantHeaderValue = "ALPHA",
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Dev-User-Id"] = "user-1",
                        ["X-Dev-Tenant-Id"] = "tenant-1",
                        ["X-Dev-Roles"] = "admin",
                        ["X-Site-Code"] = "ALPHA"
                    }
                });
            })
        };

        using InternalPortGrpcFactory factory = new(options);
        using HttpClient client = factory.CreateSecurityClient();
        GrpcServerSecuritySimulationModule module = new(options);

        SecurityScenarioContext ctx = new()
        {
            HostContext = factory,
            Client = client,
            Graph = new MApiSecurityGraph(),
            AuthAdapter = options.AuthAdapter,
            Profile = SecurityAuditProfile.StandardAspNetCore
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(ctx);

        // T6: Exactly ONE service-level Medium MSEC309 finding listing all 3 unauthenticated RPC methods
        List<MSecurityFinding> msec309 = result.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC309)
            .ToList();

        MSecurityFinding finding = Assert.Single(msec309);
        Assert.Equal(MSecuritySeverity.Medium, finding.Severity);
        Assert.Equal("GRPC /acme.portcalls.v1.PortCallQueries/*", finding.EndpointId);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("InternalPortPosture=True", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("ExploitationCondition=IfInternalGrpcPortExposed", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AffectedCount=3/3", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("TenantHeaderRoutable=True", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("ListPortCalls", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("GetPortCallById", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("GetSchedule", finding.Evidence, StringComparison.Ordinal);

        // Verify the module sent an anonymous probe with ONLY X-Site-Code and ZERO auth/X-Dev-* headers
        Assert.True(InternalPortGrpcStartup.SawCleanTenantOnlyAnonymousProbe);

        // T5: SurfaceRecords emitted for all 3 methods with ReachedHandler status
        Assert.Equal(3, result.SurfaceRecords.Count);
        Assert.All(result.SurfaceRecords, r =>
        {
            Assert.Equal("GrpcMethod", r.SurfaceKind);
            Assert.Equal("ReachedHandler", r.Status);
            Assert.True(r.ProbesRun >= 2);
            Assert.NotNull(r.Notes);
            Assert.Contains("InternalPortPosture=True", r.Notes, StringComparison.Ordinal);
            Assert.Contains("TenantHeaderRoutable=True", r.Notes, StringComparison.Ordinal);
        });
    }

    // =========================================================================
    // T13: Per-Tenant Distinct Database Provisioning in Container
    // =========================================================================

    [Fact]
    public void BuildContainerConnectionStringOverrides_PreservesDistinctMultiTenantDatabases_AndKeepsSingleDbUnchanged()
    {
        // Case 1: Multi-tenant Tier-3 SQL Server config with distinct databases
        IConfigurationRoot multiTenantSqlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:ConnectionString"] = "Server=placeholder;Database=ServiceTenantA;",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:ConnectionString"] = "Server=placeholder;Initial Catalog=ServiceTenantB;",
                ["Redis:ConnectionString"] = "localhost:6379",
                ["Kafka:ConnectionString"] = "localhost:9092"
            })
            .Build();

        const string sqlContainerConn = "Server=127.0.0.1,14330;User Id=sa;Password=TestPass123!;TrustServerCertificate=True;Database=master;";
        Dictionary<string, string?> sqlOverrides = MuonroiSecurityWebAppFactory<PublicGrpcStartup>
            .BuildContainerConnectionStringOverridesWithDatabases(
                multiTenantSqlConfig,
                sqlContainerConn,
                "SqlServer",
                out List<(string DatabaseName, string ConnectionString)> distinctSqlDbs);

        string? tenantAConn = sqlOverrides["MultiTenancy:Stores:ConfigurationStore:Tenants:0:ConnectionString"];
        string? tenantBConn = sqlOverrides["MultiTenancy:Stores:ConfigurationStore:Tenants:1:ConnectionString"];

        Assert.NotNull(tenantAConn);
        Assert.NotNull(tenantBConn);
        Assert.NotEqual(tenantAConn, tenantBConn);
        Assert.Contains("127.0.0.1,14330", tenantAConn, StringComparison.Ordinal);
        Assert.Contains("ServiceTenantA", tenantAConn, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("127.0.0.1,14330", tenantBConn, StringComparison.Ordinal);
        Assert.Contains("ServiceTenantB", tenantBConn, StringComparison.OrdinalIgnoreCase);
        Assert.False(sqlOverrides.ContainsKey("Redis:ConnectionString"));
        Assert.False(sqlOverrides.ContainsKey("Kafka:ConnectionString"));
        Assert.Equal(2, distinctSqlDbs.Count);

        // Case 2: Multi-tenant PostgreSQL config with distinct databases
        IConfigurationRoot multiTenantPgConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tenants:0:ConnectionString"] = "Host=prod-pg;Port=5432;Database=app-alpha;Username=app;Password=pw",
                ["Tenants:1:ConnectionString"] = "Host=prod-pg;Port=5432;Database=app-beta;Username=app;Password=pw"
            })
            .Build();

        const string pgContainerConn = "Host=127.0.0.1;Port=55432;Database=postgres;Username=postgres;Password=postgres";
        Dictionary<string, string?> pgOverrides = MuonroiSecurityWebAppFactory<PublicGrpcStartup>
            .BuildContainerConnectionStringOverridesWithDatabases(
                multiTenantPgConfig,
                pgContainerConn,
                "PostgreSql",
                out List<(string DatabaseName, string ConnectionString)> distinctPgDbs);

        Assert.Equal(2, distinctPgDbs.Count);
        string? pgTenant0 = pgOverrides["Tenants:0:ConnectionString"];
        string? pgTenant1 = pgOverrides["Tenants:1:ConnectionString"];
        Assert.NotNull(pgTenant0);
        Assert.NotNull(pgTenant1);
        Assert.Contains("app_alpha", pgTenant0, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("app_beta", pgTenant1, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("55432", pgTenant0, StringComparison.Ordinal);

        // Case 3: Single-DB app (identical DB names across keys) -> keeps exact unmodified containerConnectionString
        IConfigurationRoot singleDbConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=placeholder;Database=SingleAppDb;",
                ["Persistence:ConnectionString"] = "Server=placeholder;Database=SingleAppDb;"
            })
            .Build();

        Dictionary<string, string?> singleOverrides = MuonroiSecurityWebAppFactory<PublicGrpcStartup>
            .BuildContainerConnectionStringOverridesWithDatabases(
                singleDbConfig,
                sqlContainerConn,
                "SqlServer",
                out List<(string DatabaseName, string ConnectionString)> distinctSingleDbs);

        Assert.Empty(distinctSingleDbs);
        Assert.Equal(sqlContainerConn, singleOverrides["ConnectionStrings:DefaultConnection"]);
        Assert.Equal(sqlContainerConn, singleOverrides["Persistence:ConnectionString"]);
    }

    // =========================================================================
    // T14: Outbound gRPC Virtualization Ahead of Sandbox/SSRF Filters & SocketsHttpHandler Hiding
    // =========================================================================

    [Fact]
    public async Task VirtualGrpcDownstream_InterceptsGrpcAheadOfSandboxFilters_AndHidesSocketsHttpHandlerFromGrpcChannel()
    {
        ServiceCollection services = new();
        services.AddHttpClient("grpc-downstream")
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true
            });

        // Register virtual gRPC downstream FIRST, then register a blocking SSRF/sandbox filter AFTER it
        // (simulating Enterprise SsrfHttpMessageHandlerBuilderFilter registered after AddVirtualGrpcDownstream)
        VirtualGrpcDownstreamHandler grpcHandler = new();
        services.AddVirtualGrpcDownstream(grpcHandler);
        services.AddSingleton<IHttpMessageHandlerBuilderFilter, AlwaysBlockingSsrfTestFilter>();
        VirtualGrpcDownstreamServiceCollectionExtensions.PromoteVirtualGrpcDownstreamFilterToHead(services);

        using ServiceProvider provider = services.BuildServiceProvider();
        IHttpMessageHandlerFactory handlerFactory = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        HttpMessageHandler pipeline = handlerFactory.CreateHandler("grpc-downstream");

        // 1. Walking DelegatingHandler.InnerHandler (exactly like Grpc.Net.Client's HttpRequestHelpers.GetHttpHandlerType<SocketsHttpHandler>)
        // must NOT find SocketsHttpHandler, so GrpcChannel selects PassiveSubchannelTransport instead of opening a raw TCP socket!
        Assert.False(ContainsVisibleSocketsHttpHandler(pipeline));

        using HttpClient client = new(pipeline, disposeHandler: false);

        // 2. Outbound HTTP/2 application/grpc request to unreachable port is intercepted cleanly with 200 OK + empty 5-byte frame + grpc-status=0
        using HttpRequestMessage grpcReq = new(HttpMethod.Post, "http://127.0.0.1:19999/acme.downstream.v1.Queries/GetAll")
        {
            Version = HttpVersion.Version20,
            Content = new ByteArrayContent([0, 0, 0, 0, 0])
        };
        grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        grpcReq.Headers.TryAddWithoutValidation("X-Site-Code", "ALPHA");

        using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
        Assert.Equal(HttpStatusCode.OK, grpcRes.StatusCode);
        Assert.Equal(HttpVersion.Version20, grpcRes.Version);
        byte[] bodyBytes = await grpcRes.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0 }, bodyBytes);
        Assert.True(grpcRes.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? statuses));
        Assert.NotNull(statuses);
        Assert.Equal("0", statuses.Single());
        Assert.Single(grpcHandler.CapturedCalls);
        Assert.Equal("/acme.downstream.v1.Queries/GetAll", grpcHandler.CapturedCalls[0].GrpcPath);

        // 3. Non-gRPC HTTP request is NOT swallowed by VirtualGrpcDownstreamHandler and still reaches the inner SSRF/sandbox filter
        using HttpRequestMessage restReq = new(HttpMethod.Get, "http://127.0.0.1:19999/api/items");
        using HttpResponseMessage restRes = await client.SendAsync(restReq);
        Assert.Equal(HttpStatusCode.Forbidden, restRes.StatusCode);
    }

    private static bool ContainsVisibleSocketsHttpHandler(HttpMessageHandler handler)
    {
        if (handler is SocketsHttpHandler)
        {
            return true;
        }

        HttpMessageHandler? current = handler;
        while (current is DelegatingHandler delegating)
        {
            current = delegating.InnerHandler;
            if (current is SocketsHttpHandler)
            {
                return true;
            }
        }

        return false;
    }

    // =========================================================================
    // Fixtures
    // =========================================================================

    private sealed class AlwaysBlockingSsrfTestFilter : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
        {
            return builder =>
            {
                next(builder);
                builder.AdditionalHandlers.Insert(0, new AlwaysBlockingSsrfTestHandler());
            };
        }
    }

    private sealed class AlwaysBlockingSsrfTestHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                RequestMessage = request,
                ReasonPhrase = "Blocked by simulated SSRF filter"
            });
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

    public sealed class GrpcMethodMetadata(Type serviceType, object method)
    {
        public Type ServiceType { get; } = serviceType;
        public object Method { get; } = method;
    }

    public sealed class FakeGrpcMethod<TReq, TRes>(string serviceName, string name, string rpcType = "Unary")
    {
        public string ServiceName { get; } = serviceName;
        public string Name { get; } = name;
        public string FullName => $"/{ServiceName}/{Name}";
        public string Type { get; } = rpcType;
    }

    public sealed class FakeRequest
    {
        public string Code { get; set; } = string.Empty;
    }

    public sealed class FakeResponse;

    public sealed class CatalogQueriesService
    {
        public Task GetItemByCode() => Task.CompletedTask;
        public Task GetItemById() => Task.CompletedTask;
        public Task ProtectedAdminRpc() => Task.CompletedTask;
        public Task UploadStream() => Task.CompletedTask;
    }

    public sealed class PublicGrpcStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                // Unauthenticated call reaches handler validation -> grpc-status=3 (InvalidArgument)
                endpoints.MapPost("/acme.catalog.v1.CatalogQueries/GetItemByCode", ctx =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "3";
                    ctx.Response.Headers["grpc-message"] = "Code is required";
                    return Task.CompletedTask;
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(CatalogQueriesService),
                    new FakeGrpcMethod<FakeRequest, FakeResponse>("acme.catalog.v1.CatalogQueries", "GetItemByCode")));

                // Unauthenticated call reaches handler -> grpc-status=5 (NotFound)
                endpoints.MapPost("/acme.catalog.v1.CatalogQueries/GetItemById", ctx =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "5";
                    ctx.Response.Headers["grpc-message"] = "Not found";
                    return Task.CompletedTask;
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(CatalogQueriesService),
                    new FakeGrpcMethod<FakeRequest, FakeResponse>("acme.catalog.v1.CatalogQueries", "GetItemById")));

                // Hardened: rejects unauthenticated with grpc-status=16 (Unauthenticated)
                endpoints.MapPost("/acme.catalog.v1.CatalogQueries/ProtectedAdminRpc", ctx =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "16";
                    ctx.Response.Headers["grpc-message"] = "Unauthenticated";
                    return Task.CompletedTask;
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(CatalogQueriesService),
                    new FakeGrpcMethod<FakeRequest, FakeResponse>("acme.catalog.v1.CatalogQueries", "ProtectedAdminRpc")));

                // ClientStreaming RPC (must also be discovered and recorded in SurfaceRecords)
                endpoints.MapPost("/acme.catalog.v1.CatalogQueries/UploadStream", ctx =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = "16";
                    return Task.CompletedTask;
                }).WithMetadata(new GrpcMethodMetadata(
                    typeof(CatalogQueriesService),
                    new FakeGrpcMethod<FakeRequest, FakeResponse>("acme.catalog.v1.CatalogQueries", "UploadStream", "ClientStreaming")));
            });
        }
    }

    public sealed class PortCallQueriesService
    {
        public Task ListPortCalls() => Task.CompletedTask;
        public Task GetPortCallById() => Task.CompletedTask;
        public Task GetSchedule() => Task.CompletedTask;
    }

    public sealed class InternalPortGrpcStartup
    {
        public static bool SawCleanTenantOnlyAnonymousProbe { get; private set; }

        public void ConfigureServices(IServiceCollection services)
        {
            SawCleanTenantOnlyAnonymousProbe = false;
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                static Task HandleMultiTenantInternalRpc(HttpContext ctx, string grpcStatus)
                {
                    // Multi-tenant middleware blocks missing X-Site-Code with HTTP 403
                    if (!ctx.Request.Headers.TryGetValue("X-Site-Code", out Microsoft.Extensions.Primitives.StringValues site)
                        || string.IsNullOrWhiteSpace(site.ToString()))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return Task.CompletedTask;
                    }

                    // Record when a pure tenant-header-only anonymous probe arrives (X-Site-Code present, ZERO auth/X-Dev-* headers)
                    if (!ctx.Request.Headers.ContainsKey("Authorization")
                        && !ctx.Request.Headers.ContainsKey("X-Dev-User-Id")
                        && !ctx.Request.Headers.ContainsKey("X-Dev-Tenant-Id")
                        && !ctx.Request.Headers.ContainsKey("X-Dev-Roles"))
                    {
                        SawCleanTenantOnlyAnonymousProbe = true;
                    }

                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.Headers["grpc-status"] = grpcStatus;
                    ctx.Response.Headers["grpc-message"] = "Handler validation";
                    return Task.CompletedTask;
                }

                endpoints.MapPost("/acme.portcalls.v1.PortCallQueries/ListPortCalls", ctx => HandleMultiTenantInternalRpc(ctx, "0"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(PortCallQueriesService),
                        new FakeGrpcMethod<FakeRequest, FakeResponse>("acme.portcalls.v1.PortCallQueries", "ListPortCalls")));

                endpoints.MapPost("/acme.portcalls.v1.PortCallQueries/GetPortCallById", ctx => HandleMultiTenantInternalRpc(ctx, "3"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(PortCallQueriesService),
                        new FakeGrpcMethod<FakeRequest, FakeResponse>("acme.portcalls.v1.PortCallQueries", "GetPortCallById")));

                endpoints.MapPost("/acme.portcalls.v1.PortCallQueries/GetSchedule", ctx => HandleMultiTenantInternalRpc(ctx, "9"))
                    .WithMetadata(new GrpcMethodMetadata(
                        typeof(PortCallQueriesService),
                        new FakeGrpcMethod<FakeRequest, FakeResponse>("acme.portcalls.v1.PortCallQueries", "GetSchedule")));
            });
        }
    }

    private sealed class InternalPortGrpcFactory(MuonroiSecurityTestOptions options)
        : MuonroiSecurityWebAppFactory<InternalPortGrpcStartup>(options)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://+:8080",
                ["Kestrel:Endpoints:Http:Protocols"] = "Http1",
                ["Kestrel:Endpoints:Grpc:Url"] = "http://+:8081",
                ["Kestrel:Endpoints:Grpc:Protocols"] = "Http2"
            }));
            base.ConfigureWebHost(builder);
        }
    }
}
