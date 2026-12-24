using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

public sealed class Wave7DeepFuzzerAndMeshTests
{
    [Fact]
    public async Task CoverageGuidedFuzzEngine_PenetratesThreeLevelNestedIfBranches_UsingBranchAndBehavioralFeedback_MSEC307()
    {
        // A 1-at-a-time fuzzer can NEVER crash NestedThreeGateController because all 3 fields must match simultaneously.
        // CoverageGuidedFuzzEngine unlocks Gate 1 -> promotes seed -> unlocks Gate 2 -> promotes seed -> unlocks Gate 3 -> CRASH!
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<NestedThreeGateStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false; // Prove CoverageGuidedFuzzEngine alone solves all 3 nested gates!
                options.EnableCoverageGuidedFuzzing = true;
                options.SimulationSeed = 0x4D53454353494D31UL;
                options.MaxCoverageFuzzIterations = 400;
                options.EnableAdaptiveRandomWalk = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC307
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "POST /api/v1/nested-gates/evaluate"
                && f.Evidence != null
                && f.Evidence.Contains("HitBranches=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoverageGuidedFuzzEngine_DetectsLatencyAnomalyDoS_WhenThresholdExceeded()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<SlowBranchStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableCoverageGuidedFuzzing = true;
                options.SimulationSeed = 0x4D53454353494D31UL;
                options.MaxCoverageFuzzIterations = 80;
                options.MaxLatencyAnomalyMilliseconds = 80;
                options.EnableAdaptiveRandomWalk = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC307
                && f.Severity == MSecuritySeverity.Medium
                && f.CweId == "CWE-400"
                && f.EndpointId == "POST /api/v1/slow-dos/run");
    }

    [Fact]
    public async Task FluentValidationBoundaryExtractor_GeneratesPairwiseInvertedRanges_And_NonPaginationQueryRouteMutations()
    {
        MApiSecurityEndpointNode node = new()
        {
            EndpointId = "POST /api/v1/pricing/{code}/quote",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/pricing/{code}/quote",
                RequestBodyTypeName = typeof(PricingRangeRequest).FullName,
                Parameters =
                [
                    new MApiParameterDescriptor { Name = "code", Source = "Route", TypeName = typeof(string).FullName! },
                    new MApiParameterDescriptor { Name = "search", Source = "Query", TypeName = typeof(string).FullName! }
                ]
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "FromDate", TypeName = typeof(DateTime).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "ToDate", TypeName = typeof(DateTime).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "MinPrice", TypeName = typeof(decimal).FullName! },
                    new MFieldConstraintDescriptor { FieldPath = "MaxPrice", TypeName = typeof(decimal).FullName! }
                ]
            }
        };

        FluentValidationBoundaryExtractor extractor = new();
        IReadOnlyList<BoundaryMutationCase> cases = extractor.ExtractMutations(node, maxMutationsPerEndpoint: 40, includePairwiseAndQueryMutations: true);

        cases.Should().Contain(c => c.MutationKind == "SpecialCharsRouteInjection" && c.TargetSource == "Route");
        cases.Should().Contain(c => c.MutationKind == "SpecialCharsQueryInjection" && c.TargetSource == "Query");
        cases.Should().Contain(c => c.MutationKind == "PairwiseInvertedDateRange" && c.TargetField == "FromDate+ToDate");
        cases.Should().Contain(c => c.MutationKind == "PairwiseInvertedNumericRange" && c.TargetField == "MinPrice+MaxPrice");

        // E2E verification: single-field mutations pass, ONLY pairwise MinPrice > MaxPrice crashes with HTTP 500 -> MSEC003 High!
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<PairwiseRangeCrashStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = true;
                options.EnablePairwiseMultiFieldMutations = true;
                options.MaxBoundaryMutationsPerEndpoint = 30;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Findings.Should().Contain(
            f => f.RuleId == MSecurityRuleIds.MSEC003
                && f.Severity == MSecuritySeverity.High
                && f.EndpointId == "POST /api/v1/pricing/quote"
                && f.Evidence != null
                && f.Evidence.Contains("PairwiseInvertedNumericRange", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SecurityMeshHost_RoutesHttp2GrpcCallsInMemory_PreservingTrailers_And_OrchestratorAutoRunsVirtualGrpcVerifier()
    {
        // Part A: Real in-process HTTP/2 gRPC hop between two TestServer hosts in SecurityMeshHost
        await using SecurityMeshHost mesh = new();
        mesh.AddService<GrpcDownstreamServiceStartup>(
                "grpc-downstream",
                o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<GrpcBffServiceStartup>(
                "grpc-bff",
                o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .RouteGrpc("grpc-bff", "http://grpc-downstream.local", "grpc-downstream");

        IReadOnlyList<MSecurityFinding> deputyFindings = await mesh.VerifyTenantAndAuthPropagationAsync(
            entryService: "grpc-bff",
            method: HttpMethod.Get,
            relativeUri: "/api/bff/call-grpc-drop-tenant",
            expectedTenantId: "tenant-a",
            tenantHeaderName: "TenantId");

        mesh.RecordedCrossServiceCalls.Should().ContainSingle(c =>
            c.SourceService == "grpc-bff"
            && c.TargetService == "grpc-downstream"
            && c.StatusCode == 200);
        deputyFindings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC305);

        // Part B: SecurityAuditOrchestrator auto-runs VirtualGrpcDownstreamVerifier when VirtualGrpcDownstreamHandler is registered
        VirtualGrpcDownstreamHandler virtualGrpc = new("grpc-downstream.local");
        MSecurityAuditReport autoReport = await AspNetSecurityAudit.RunDeepSimulationAsync<GrpcBffServiceStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableCoverageGuidedFuzzing = false;
                options.EnableAdaptiveRandomWalk = false;
                options.EnableAutoGrpcDownstreamVerification = true;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            },
            services => services.AddVirtualGrpcDownstream(virtualGrpc));

        autoReport.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC305);
        autoReport.Findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC306);
    }

    [Fact]
    public async Task DatabaseStateResetter_PreservesConfiguredSeedTables_And_BuildsPgAdminConnectionString()
    {
        (string dbName, string adminConn) = DatabaseStateResetter.BuildPostgreSqlAdminConnectionString(
            "Host=127.0.0.1;Port=5432;Database=license_eval;Username=postgres;Password=secret");
        dbName.Should().Be("license_eval");
        adminConn.Should().Contain("Database=postgres").And.NotContain("license_eval");

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnablePerFlowDatabaseReset = true
        };
        options.PreservedTablesOnReset.Add("SeededKeys");

        await using MuonroiSecurityWebAppFactory<TwoTableResetStartup> factory = new(options);
        using (IServiceScope seedScope = factory.Services.CreateScope())
        {
            TwoTableDbContext db = seedScope.ServiceProvider.GetRequiredService<TwoTableDbContext>();
            db.SeededKeys.Add(new SeededKeyRow { KeyName = "rsa-primary-key" });
            db.AuditEntries.Add(new AuditEntryRow { Action = "test-write" });
            await db.SaveChangesAsync();
        }

        DatabaseStateResetter resetter = new(options);
        int clearedCount = await resetter.ResetAsync(factory.Services);
        clearedCount.Should().Be(1);

        using (IServiceScope verifyScope = factory.Services.CreateScope())
        {
            TwoTableDbContext db = verifyScope.ServiceProvider.GetRequiredService<TwoTableDbContext>();
            (await db.SeededKeys.CountAsync()).Should().Be(1, "PreservedTablesOnReset must retain startup-seeded master rows");
            (await db.AuditEntries.CountAsync()).Should().Be(0, "mutable tables must be cleared between flows");
        }
    }

    [Fact]
    public async Task ExternalDependencyAutoProxy_VirtualizesRedisAndKafkaInterfacesAutomatically_WithZeroManualStubs()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunDeepSimulationAsync<ExternalDepsAppStartup>(
            options =>
            {
                options.EnvironmentName = Environments.Production;
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBoundaryValidationRunner = false;
                options.EnableBuiltInBusinessLogicPacks = false;
                options.EnableBuiltInSinkProbes = false;
                options.EnableIlBranchSeedFuzzing = false;
                options.EnableCoverageGuidedFuzzing = false;
                options.EnableAdaptiveRandomWalk = false;
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
            });

        report.Graph.Endpoints.Should().ContainSingle(e => e.EndpointId == "GET /api/v1/cache-ping");
        report.Findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC301);
    }

    public interface IExternalRedisCacheClient
    {
        Task SetAsync(string key, string value);
        Task<string?> GetAsync(string key);
    }

    public interface IExternalKafkaEventPublisher
    {
        Task PublishAsync(string topic, string payload);
    }

    private sealed class BrokenProductionRedisClient : IExternalRedisCacheClient
    {
        public Task SetAsync(string key, string value) => throw new InvalidOperationException("Cannot connect to Redis 10.0.0.5:6379");
        public Task<string?> GetAsync(string key) => throw new InvalidOperationException("Cannot connect to Redis 10.0.0.5:6379");
    }

    private sealed class BrokenProductionKafkaPublisher : IExternalKafkaEventPublisher
    {
        public Task PublishAsync(string topic, string payload) => throw new InvalidOperationException("Cannot connect to Kafka 10.0.0.6:9092");
    }

    public sealed class ExternalDepsAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<IExternalRedisCacheClient, BrokenProductionRedisClient>();
            services.AddSingleton<IExternalKafkaEventPublisher, BrokenProductionKafkaPublisher>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/v1/cache-ping", [AllowAnonymous] async (IExternalRedisCacheClient redis, IExternalKafkaEventPublisher kafka) =>
                {
                    await redis.SetAsync("k1", "ok");
                    string? v = await redis.GetAsync("k1");
                    await kafka.PublishAsync("audit", v ?? "empty");
                    return Results.Ok(new { value = v });
                });
            });
        }
    }

    // --- Fixtures ---

    public sealed class NestedThreeGateRequest
    {
        public string Tier { get; set; } = string.Empty;
        public string PromoCode { get; set; } = string.Empty;
        public int Quantity { get; set; }
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/nested-gates")]
    public sealed class NestedThreeGateController : ControllerBase
    {
        [HttpPost("evaluate")]
        public IActionResult Evaluate([FromBody] NestedThreeGateRequest req)
        {
            if (string.Equals(req.Tier, "GOLD", StringComparison.Ordinal))
            {
                SecurityBranchCoverageTracker.RecordBranch(101);
                if (string.Equals(req.PromoCode, "DEEP_99", StringComparison.Ordinal))
                {
                    SecurityBranchCoverageTracker.RecordBranch(102);
                    if (req.Quantity == 777)
                    {
                        SecurityBranchCoverageTracker.RecordBranch(103);
                        throw new InvalidOperationException("Reached 3-level nested gate crash!");
                    }

                    return BadRequest(new { stage = "gate2_passed_need_quantity" });
                }

                return BadRequest(new { stage = "gate1_passed_need_promo" });
            }

            return BadRequest(new { stage = "need_tier" });
        }
    }

    public sealed class NestedThreeGateStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(NestedThreeGateController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    public sealed class SlowBranchRequest
    {
        public string Mode { get; set; } = string.Empty;
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/slow-dos")]
    public sealed class SlowBranchController : ControllerBase
    {
        [HttpPost("run")]
        public async Task<IActionResult> Run([FromBody] SlowBranchRequest req)
        {
            if (string.Equals(req.Mode, "SLOW_DOS", StringComparison.Ordinal))
            {
                await Task.Delay(120);
                return Ok(new { slow = true });
            }

            return Ok(new { slow = false });
        }
    }

    public sealed class SlowBranchStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(SlowBranchController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    public sealed class PricingRangeRequest
    {
        public DateTime FromDate { get; set; }
        public DateTime ToDate { get; set; }
        public decimal MinPrice { get; set; }
        public decimal MaxPrice { get; set; }
    }

    [ApiController]
    [AllowAnonymous]
    [Route("api/v1/pricing")]
    public sealed class PairwiseRangeCrashController : ControllerBase
    {
        [HttpPost("quote")]
        public IActionResult Quote([FromBody] PricingRangeRequest req)
        {
            if (req.MinPrice > 0 && req.MaxPrice > 0 && req.MinPrice > req.MaxPrice)
            {
                throw new InvalidOperationException("Unhandled inverted price range!");
            }

            return Ok(new { ok = true });
        }
    }

    public sealed class PairwiseRangeCrashStartup
    {
        public void ConfigureServices(IServiceCollection services)
            => ConfigureSingleController(services, typeof(PairwiseRangeCrashController));

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapControllers());
        }
    }

    public sealed class GrpcDownstreamServiceStartup
    {
        public void ConfigureServices(IServiceCollection services) => services.AddRouting();

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/acme.v1.Vault/GetSecret", [AllowAnonymous] async (HttpContext ctx) =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    ctx.Response.ContentType = "application/grpc";
                    ctx.Response.AppendTrailer("grpc-status", "0");
                    await ctx.Response.Body.WriteAsync(new byte[] { 0, 0, 0, 0, 0 });
                });
            });
        }
    }

    public sealed class GrpcBffServiceStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("GrpcDownstream", c => c.BaseAddress = new Uri("http://grpc-downstream.local"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/bff/call-grpc-drop-tenant", [AllowAnonymous] async (IHttpClientFactory factory) =>
                {
                    HttpClient client = factory.CreateClient("GrpcDownstream");
                    using HttpRequestMessage grpcReq = new(HttpMethod.Post, "/acme.v1.Vault/GetSecret")
                    {
                        Version = HttpVersion.Version20,
                        Content = new ByteArrayContent([0, 0, 0, 0, 0])
                    };
                    grpcReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");

                    using HttpResponseMessage grpcRes = await client.SendAsync(grpcReq);
                    string grpcStatus = grpcRes.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? t)
                        ? t.FirstOrDefault() ?? "0"
                        : grpcRes.Headers.TryGetValues("grpc-status", out IEnumerable<string>? h)
                            ? h.FirstOrDefault() ?? "0"
                            : "0";
                    byte[] body = await grpcRes.Content.ReadAsByteArrayAsync();
                    if (grpcStatus != "0" || (body.Length >= 5 && body[4] == 0x7F))
                    {
                        return Results.StatusCode(StatusCodes.Status500InternalServerError);
                    }

                    return Results.Ok(new { grpcVersion = grpcRes.Version.ToString(), grpcStatus });
                });
            });
        }
    }

    public sealed class SeededKeyRow
    {
        public int Id { get; set; }
        public string KeyName { get; set; } = string.Empty;
    }

    public sealed class AuditEntryRow
    {
        public int Id { get; set; }
        public string Action { get; set; } = string.Empty;
    }

    public sealed class TwoTableDbContext(DbContextOptions<TwoTableDbContext> options) : DbContext(options)
    {
        public DbSet<SeededKeyRow> SeededKeys => Set<SeededKeyRow>();
        public DbSet<AuditEntryRow> AuditEntries => Set<AuditEntryRow>();
    }

    public sealed class TwoTableResetStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<TwoTableDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapGet("/ping", [AllowAnonymous] () => Results.Ok()));
        }
    }

    private static void ConfigureSingleController(IServiceCollection services, Type controllerType)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(Wave7DeepFuzzerAndMeshTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new SingleControllerFeatureProvider(controllerType));
        });
    }

    private sealed class SingleControllerFeatureProvider(Type allowed) : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == allowed;
    }
}
