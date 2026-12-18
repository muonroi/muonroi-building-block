using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.AspNetCore.Attributes;
using Muonroi.BackgroundJobs.Abstractions;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.Models;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Logging.Queueing;
using Muonroi.Mediator.Mediator;
using Muonroi.Mediator.Mediator.Attributes;
using Muonroi.Mediator.Mediator.Interfaces;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Tests.Fixtures;
using Muonroi.Tenancy.Abstractions;
using NSubstitute;

namespace Muonroi.SecurityTesting.Tests;

// Reflected option test stubs — only picked up when explicitly registered in a test's DI container
public sealed class MDiagnosticsSecurityOptions
{
    public bool AllowDeepTraceHeaderInNonDevelopment { get; set; }
}

public sealed class TenantResolutionOptions
{
    public bool RequireTenantClaimForAuthenticatedUser { get; set; } = true;
}

public interface IDummyPipelineBehavior<TRequest, TResponse>
{
}

public sealed class MDiagnosticsBehavior<TRequest, TResponse> : IDummyPipelineBehavior<TRequest, TResponse>
{
}

public sealed class ApiAnatomyScannerDeepCoverageTests
{
    [Fact]
    public async Task Scan_Covers_MinimalApis_BindingSources_SwaggerFiltering_And_SensitiveTypes()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IMinimalHelperService, MinimalHelperService>();

        await using WebApplication app = builder.Build();

        // Swagger & OpenAPI routes with different auth attributes
        app.MapGet("/swagger/v1/swagger.json", () => "{}").RequireAuthorization();
        app.MapGet("/openapi/v1.json", () => "{}").AllowAnonymous();

        // Minimal APIs exercising all binding sources, ignored special params, MEntity, arrays, lists, nullable, sensitive, pagination
        app.MapPost("/api/min/submit/{itemId:guid}", (
            [FromRoute] Guid itemId,
            [FromBody] MinimalSubmitDto body,
            [FromHeader(Name = "X-Trace-Id")] string? traceId,
            [FromQuery] int? pageSize,
            [FromServices] IMinimalHelperService svc,
            HttpContext httpContext,
            HttpRequest httpRequest,
            HttpResponse httpResponse,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            _ = (itemId, body, traceId, pageSize, svc, httpContext, httpRequest, httpResponse, user, ct);
            return Results.Ok();
        }).RequireAuthorization();

        app.MapPut("/api/min/direct-entity/{id}", (
            string id,
            OrderEntity entity,
            [MTraceSensitive] string? secretQuery) =>
        {
            _ = (id, entity, secretQuery);
            return Results.Ok();
        }).AllowAnonymous();

        app.MapPost("/api/min/entity-array", (
            [FromBody] OrderEntity[] entities) =>
        {
            _ = entities;
            return Results.Ok();
        }).RequireAuthorization();

        app.MapPost("/api/min/entity-list", (
            [FromBody] List<OrderEntity> entities) =>
        {
            _ = entities;
            return Results.Ok();
        }).RequireAuthorization();

        // Route without leading slash & ProducesResponseType (IApiResponseMetadataProvider) on IResult
        app.MapGet("api/min/produces", () => Results.Ok())
            .WithMetadata(new ProducesResponseTypeAttribute(typeof(OrderEntity), StatusCodes.Status200OK))
            .WithMetadata(new MPublicEndpointAttribute("Minimal produces test"));

        // Root / empty route template
        app.MapGet("", () => "root")
            .WithMetadata(new MPublicEndpointAttribute("Root probe"));

        await app.StartAsync();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(app.Services);
        await app.StopAsync();

        // /openapi/v1.json with AllowAnonymous -> SwaggerExposedPublicly = true; swagger/openapi routes excluded from graph.Endpoints
        graph.Posture.SwaggerExposedPublicly.Should().BeTrue();
        graph.Endpoints.Should().NotContain(e => e.Transport.RouteTemplate.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase));
        graph.Endpoints.Should().NotContain(e => e.Transport.RouteTemplate.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase));

        MApiSecurityEndpointNode submitNode = graph.Endpoints.Single(e => e.EndpointId == "POST /api/min/submit/{itemId:guid}");
        submitNode.Transport.RequestBodyTypeName.Should().Be(typeof(MinimalSubmitDto).FullName);
        submitNode.Transport.Parameters.Should().Contain(p => p.Name == "itemId" && p.Source == "Route");
        submitNode.Transport.Parameters.Should().Contain(p => p.Name == "traceId" && p.Source == "Header" && p.IsOptional);
        submitNode.Transport.Parameters.Should().Contain(p => p.Name == "pageSize" && p.Source == "Query" && p.IsPaginationParameter && p.IsOptional);
        submitNode.Transport.Parameters.Should().NotContain(p => p.Source == "Services");

        MApiSecurityEndpointNode directNode = graph.Endpoints.Single(e => e.EndpointId == "PUT /api/min/direct-entity/{id}");
        directNode.Transport.BindsEntityDirectly.Should().BeTrue();
        directNode.Transport.Parameters.Should().Contain(p => p.Name == "secretQuery" && p.IsSensitive);

        MApiSecurityEndpointNode arrNode = graph.Endpoints.Single(e => e.EndpointId == "POST /api/min/entity-array");
        arrNode.Transport.BindsEntityDirectly.Should().BeTrue();

        MApiSecurityEndpointNode listNode = graph.Endpoints.Single(e => e.EndpointId == "POST /api/min/entity-list");
        listNode.Transport.BindsEntityDirectly.Should().BeTrue();

        MApiSecurityEndpointNode producesNode = graph.Endpoints.Single(e => e.EndpointId == "GET /api/min/produces");
        producesNode.Transport.ResponseTypeName.Should().Be(typeof(OrderEntity).FullName);
        producesNode.Transport.ExposesSensitiveEntityDirectly.Should().BeTrue();

        graph.Endpoints.Should().Contain(e => e.EndpointId == "GET /");
    }

    [Fact]
    public async Task Scan_Covers_All_RuntimePosture_Detection_Paths_In_Production()
    {
        ApiAnatomyScanner scanner = new();

        // 1. Swagger:Enabled via config + DeepTrace via reflected direct MDiagnosticsSecurityOptions + TenantClaim via config=false
        {
            WebApplicationBuilder b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseTestServer();
            b.Configuration["Swagger:Enabled"] = "true";
            b.Configuration["MultiTenantConfigs:RequireTenantClaimForAuthenticatedUser"] = "false";
            b.Services.AddSingleton(new MDiagnosticsSecurityOptions { AllowDeepTraceHeaderInNonDevelopment = true });
            await using WebApplication app = b.Build();
            await app.StartAsync();

            MApiSecurityGraph g = scanner.Scan(app.Services);
            await app.StopAsync();
            g.Posture.SwaggerExposedPublicly.Should().BeTrue();
            g.Posture.DeepTraceHeaderAllowedInNonDevelopment.Should().BeTrue();
            g.Posture.RequireTenantClaimForAuthenticatedUser.Should().BeFalse();
        }

        // 2. OpenApi:ExposePublicly + DeepTrace via IOptions<MDiagnosticsSecurityOptions> + Direct MultiTenantOptions=false
        {
            WebApplicationBuilder b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseTestServer();
            b.Configuration["OpenApi:ExposePublicly"] = "true";
            b.Services.Configure<MDiagnosticsSecurityOptions>(o => o.AllowDeepTraceHeaderInNonDevelopment = true);
            b.Services.AddSingleton(new MultiTenantOptions { RequireTenantClaimForAuthenticatedUser = false });
            await using WebApplication app = b.Build();
            await app.StartAsync();

            MApiSecurityGraph g = scanner.Scan(app.Services);
            await app.StopAsync();
            g.Posture.SwaggerExposedPublicly.Should().BeTrue();
            g.Posture.DeepTraceHeaderAllowedInNonDevelopment.Should().BeTrue();
            g.Posture.RequireTenantClaimForAuthenticatedUser.Should().BeFalse();
        }

        // 3. Swagger route protected with [Authorize] (NOT publicly exposed) + DeepTrace via RegisteredHostServiceCatalog + IOptions<Legacy.MultiTenantConfigs>=false
        {
            WebApplicationBuilder b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseTestServer();
            b.Services.AddAuthorization();
            b.Services.AddSingleton(new RegisteredHostServiceCatalog
            {
                HasDiagnosticsPipelineBehavior = true,
                HasRealTraceSessionStore = true
            });
            b.Services.Configure<Muonroi.Tenancy.Core.Legacy.MultiTenantConfigs>(o => o.RequireTenantClaimForAuthenticatedUser = false);
            await using WebApplication app = b.Build();
            app.MapGet("/swagger/v1/swagger.json", () => "{}").RequireAuthorization();
            await app.StartAsync();

            MApiSecurityGraph g = scanner.Scan(app.Services);
            await app.StopAsync();
            g.Posture.SwaggerExposedPublicly.Should().BeFalse();
            g.Posture.DeepTraceHeaderAllowedInNonDevelopment.Should().BeTrue();
            g.Posture.RequireTenantClaimForAuthenticatedUser.Should().BeFalse();
        }

        // 4. DeepTrace via wrapped ITraceSessionStore (InnerStore property) + IMediator + Direct Legacy.MultiTenantConfigs=false
        {
            WebApplicationBuilder b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseTestServer();
            b.Services.AddSingleton<ITraceSessionStore>(new WrappingTraceSessionStore(new RealTestTraceSessionStore()));
            b.Services.AddSingleton(Substitute.For<IMediator>());
            b.Services.AddSingleton(new Muonroi.Tenancy.Core.Legacy.MultiTenantConfigs { RequireTenantClaimForAuthenticatedUser = false });
            await using WebApplication app = b.Build();
            await app.StartAsync();

            MApiSecurityGraph g = scanner.Scan(app.Services);
            await app.StopAsync();
            g.Posture.DeepTraceHeaderAllowedInNonDevelopment.Should().BeTrue();
            g.Posture.RequireTenantClaimForAuthenticatedUser.Should().BeFalse();
        }

        // 5. Wrapped ITraceSessionStore unwrapping to NoOpTraceSessionStore -> false + Reflected TenantResolutionOptions=false
        {
            WebApplicationBuilder b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseTestServer();
            b.Services.AddSingleton<ITraceSessionStore>(new WrappingTraceSessionStore(new NoOpTraceSessionStore()));
            b.Services.AddSingleton(Substitute.For<IMediator>());
            b.Services.AddSingleton(new TenantResolutionOptions { RequireTenantClaimForAuthenticatedUser = false });
            await using WebApplication app = b.Build();
            await app.StartAsync();

            MApiSecurityGraph g = scanner.Scan(app.Services);
            await app.StopAsync();
            g.Posture.DeepTraceHeaderAllowedInNonDevelopment.Should().BeFalse();
            g.Posture.RequireTenantClaimForAuthenticatedUser.Should().BeFalse();
        }

        // 6. Swagger route with [MPublicEndpoint] is NOT flagged as unprotected Swagger
        {
            WebApplicationBuilder b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            b.WebHost.UseTestServer();
            await using WebApplication app = b.Build();
            app.MapGet("/swagger/index.html", () => "ok").WithMetadata(new MPublicEndpointAttribute("Intentional public docs"));
            await app.StartAsync();

            MApiSecurityGraph g = scanner.Scan(app.Services);
            await app.StopAsync();
            g.Posture.SwaggerExposedPublicly.Should().BeFalse();
        }
    }

    [Fact]
    public async Task Scan_Covers_DeepControllers_DataAnnotations_FluentValidation_EfCore_GenericCrud_Mediator_And_RuleFlows()
    {
        await using MuonroiSecurityWebAppFactory<DeepScannerAppStartup> factory = new();
        IApiAnatomyScanner scanner = factory.Services.GetRequiredService<IApiAnatomyScanner>();

        MApiSecurityGraph graph = scanner.Scan(factory.Services);

        // 1. RichValidatedController: Roles, Policy, FromHeader, FromServices, Complex FromQuery expansion, DataAnnotations + FluentValidation
        MApiSecurityEndpointNode richPost = graph.Endpoints.Single(e => e.EndpointId == "POST /api/deep/rich");
        richPost.EndpointAuth.Roles.Should().Contain(["Admin", "Manager"]);
        richPost.EndpointAuth.Policies.Should().Contain("ElevatedPolicy");
        richPost.Transport.Parameters.Should().Contain(p => p.Name == "xCustom" && p.Source == "Header");
        richPost.Transport.Parameters.Should().NotContain(p => p.Source == "Services");
        // Complex [FromQuery] FilterQueryDto expanded pagination properties
        richPost.Transport.Parameters.Should().Contain(p => p.Name == "PageSize" && p.IsPaginationParameter);
        richPost.Transport.Parameters.Should().Contain(p => p.Name == "PageIndex" && p.IsPaginationParameter);

        // DataAnnotations + FluentValidation merged constraints
        IReadOnlyList<MFieldConstraintDescriptor> fields = richPost.ValidationAndStorage.FieldConstraints;
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.RequiredStrict)).IsNotEmpty.Should().BeTrue();
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.RequiredAllowEmpty)).IsNotNull.Should().BeTrue();
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.RequiredMemberProp)).IsNotNull.Should().BeTrue();
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.BoundedString)).MinLength.Should().BeGreaterThanOrEqualTo(3);
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.BoundedString)).MaxLength.Should().BeLessThanOrEqualTo(40);
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.PatternCode)).RegexPattern.Should().Be(@"^[A-Z]+$");
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.InclusiveScore)).GreaterThanOrEqual.Should().Be(1m);
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.InclusiveScore)).LessThanOrEqual.Should().Be(100m);
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.ExclusiveScore)).GreaterThan.Should().Be(0m);
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.ExclusiveScore)).LessThan.Should().Be(50m);
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.FluentEmail)).IsEmail.Should().BeTrue();
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.FluentRegex)).RegexPattern.Should().Be(@"^\d+$");
        fields.Single(f => f.FieldPath == nameof(RichValidatedDto.NotNullOnly)).IsNotNull.Should().BeTrue();
        fields.Single(f => f.FieldPath == "VirtualExtra").IsNotNull.Should().BeTrue();

        // Query param DataAnnotations extracted
        MApiSecurityEndpointNode queryAnnotated = graph.Endpoints.Single(e => e.EndpointId == "GET /api/deep/query-annotated");
        MFieldConstraintDescriptor qCode = queryAnnotated.ValidationAndStorage.FieldConstraints.Single(f => f.FieldPath == "code");
        qCode.MinLength.Should().Be(3);
        qCode.MaxLength.Should().Be(20);
        qCode.RegexPattern.Should().Be(@"^[A-Z]+$");
        qCode.IsNotEmpty.Should().BeTrue();

        // 2. Explicit GenericCrudPermissionController (PUT, PATCH, DELETE, HEAD, explicit perms) + SkipPermissionCheck
        graph.Endpoints.Single(e => e.EndpointId == "GET /api/explicit-crud")
            .EndpointAuth.Permissions.Should().ContainSingle(p => p.PermissionName == "Custom.Read");
        graph.Endpoints.Single(e => e.EndpointId == "POST /api/explicit-crud")
            .EndpointAuth.Permissions.Should().ContainSingle(p => p.PermissionName == "Custom.Create");
        graph.Endpoints.Single(e => e.EndpointId == "PUT /api/explicit-crud")
            .EndpointAuth.Permissions.Should().ContainSingle(p => p.PermissionName == "Custom.Update");
        graph.Endpoints.Single(e => e.EndpointId == "DELETE /api/explicit-crud")
            .EndpointAuth.Permissions.Should().ContainSingle(p => p.PermissionName == "Custom.Delete");
        graph.Endpoints.Single(e => e.EndpointId == "HEAD /api/explicit-crud")
            .EndpointAuth.Permissions.Should().ContainSingle(p => p.PermissionName == "Custom.Read");

        graph.Endpoints.Single(e => e.EndpointId == "GET /api/skip-crud")
            .EndpointAuth.Permissions.Should().BeEmpty();

        // 3. MGenericController<CategoryEntity, Guid> entity correlation, response unwrapping, and singularization (-ies, -xes, <=3)
        MApiSecurityEndpointNode catGet = graph.Endpoints.Single(e => e.EndpointId == "GET /api/categories");
        catGet.ValidationAndStorage.MappedEntityTypeName.Should().Be(typeof(CategoryEntity).FullName);
        catGet.Transport.ResponseTypeName.Should().Be(typeof(CategoryEntity).FullName);
        catGet.ValidationAndStorage.EntityIsTenantScoped.Should().BeTrue();

        MApiSecurityEndpointNode boxGet = graph.Endpoints.Single(e => e.EndpointId == "GET /api/boxes");
        boxGet.ValidationAndStorage.MappedEntityTypeName.Should().Be(typeof(BoxEntity).FullName);
        boxGet.ValidationAndStorage.EntityIsTenantScoped.Should().BeTrue();

        MApiSecurityEndpointNode taxGet = graph.Endpoints.Single(e => e.EndpointId == "GET /api/tax");
        taxGet.ValidationAndStorage.MappedEntityTypeName.Should().Be(typeof(TaxEntity).FullName);

        // 4. Response wrappers (array, MPagedResult, ValueTask, custom generic Tuple)
        graph.Endpoints.Single(e => e.EndpointId == "GET /api/deep/array-resp")
            .Transport.ResponseTypeName.Should().Be(typeof(CategoryEntity).FullName);
        graph.Endpoints.Single(e => e.EndpointId == "GET /api/deep/paged-resp")
            .Transport.ResponseTypeName.Should().Be(typeof(CategoryEntity).FullName);
        graph.Endpoints.Single(e => e.EndpointId == "GET /api/deep/tuple-resp")
            .Transport.ResponseTypeName.Should().Contain("Tuple");

        // 5. Mediator correlation by action/DTO name + IRequest<Unit> + constructor sinks (HttpClient, BackgroundJob, MessageBus, Sql)
        MApiSecurityEndpointNode correlatedMed = graph.Endpoints.Single(e => e.EndpointId == "POST /api/widgets/archive");
        correlatedMed.Mediator.Should().NotBeNull();
        correlatedMed.Mediator!.RequestTypeName.Should().Be(typeof(ArchiveWidgetCommand).FullName);
        correlatedMed.Mediator.ResponseTypeName.Should().BeNull(); // Unit unwrapped to null
        correlatedMed.RuleEngineAndSinks.Should().NotBeNull();
        correlatedMed.RuleEngineAndSinks!.ExternalSinks.Should().Contain(s => s.SinkKind == "Http");
        correlatedMed.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "BackgroundJob");
        correlatedMed.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "MessageBus");
        correlatedMed.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "Sql");

        // 6. RuleEngine connector sinks (sql, kafka, custom) + expression string + raw non-JSON FEEL expression
        richPost.RuleEngineAndSinks.Should().NotBeNull();
        richPost.RuleEngineAndSinks!.FeelExpressions.Should().Contain("x > 10");
        richPost.RuleEngineAndSinks.FeelExpressions.Should().Contain("y <= 20");
        richPost.RuleEngineAndSinks.FeelExpressions.Should().Contain("rawFeel >= 99");
        richPost.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "Sql");
        richPost.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "MessageBus");
        richPost.RuleEngineAndSinks.ExternalSinks.Should().Contain(s => s.SinkKind == "grpc");
    }

    [Fact]
    public async Task Scan_Handles_Throwing_RuleSetStore_Throwing_Validator_And_Throwing_DbContext_Gracefully()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(ApiAnatomyScannerDeepCoverageTests).Assembly));
            foreach (ControllerFeatureProvider p in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(p);
            }

            apm.FeatureProviders.Add(new ExplicitControllerFeatureProvider(typeof(FaultyDepsController)));
        });

        // Throwing IRuleSetStore
        IRuleSetStore throwingRuleStore = Substitute.For<IRuleSetStore>();
        throwingRuleStore.GetWorkflowsAsync(Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ => throw new InvalidOperationException("RuleStore down"));
        builder.Services.AddSingleton(throwingRuleStore);

        // Throwing IValidator<FaultyDto>
        builder.Services.AddTransient<IValidator<FaultyDto>>(_ => throw new InvalidOperationException("Validator ctor failed"));

        // Throwing DbContext resolution + DbContext throwing on Model access
        builder.Services.AddSingleton(new RegisteredHostServiceCatalog
        {
            DbContextTypes = [typeof(ThrowingResolutionDbContext), typeof(ThrowingModelDbContext)]
        });
        builder.Services.AddTransient<ThrowingResolutionDbContext>(_ => throw new InvalidOperationException("DbContext resolve failed"));
        builder.Services.AddTransient<ThrowingModelDbContext>(_ => new ThrowingModelDbContext(
            new DbContextOptionsBuilder<ThrowingModelDbContext>().UseInMemoryDatabase("throw-model-db").Options));

        await using WebApplication app = builder.Build();
        app.MapControllers();
        await app.StartAsync();

        ApiAnatomyScanner scanner = new();
        MApiSecurityGraph graph = scanner.Scan(app.Services);
        await app.StopAsync();
        graph.Endpoints.Should().ContainSingle(e => e.EndpointId == "POST /api/faulty");
    }

    [Fact]
    public async Task MuonroiSecurityWebAppFactory_Covers_DefaultHeaders_Environment_UseApplicationDefault_SyncLogging_Interceptors_And_CustomPlugin()
    {
        // 1. DefaultHeaders, EnvironmentName, UseApplicationDefault, LogQueue removal, Diagnostics catalog, IInterceptor, custom IMessageRouter removal, custom Enterprise plugin factory
        MuonroiSecurityTestOptions opts = new()
        {
            EnvironmentName = "Staging",
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableEnterprisePluginIfRegistered = true,
            DefaultHeaders = new Dictionary<string, string>
            {
                ["X-Test-Header"] = "alpha"
            }
        };

        await using MuonroiSecurityWebAppFactory<FactoryEdgeAppStartup> factory = new(opts, services =>
        {
            // Also register custom enterprise plugin via factory to cover ImplementationFactory branch
            services.AddSingleton<ISecuritySuiteEnterprisePlugin>(_ => Substitute.For<ISecuritySuiteEnterprisePlugin>());
        });

        using HttpClient client = factory.CreateSecurityClient();
        client.DefaultRequestHeaders.Contains("X-Test-Header").Should().BeTrue();
        factory.Services.GetRequiredService<IHostEnvironment>().EnvironmentName.Should().Be("Staging");

        RegisteredHostServiceCatalog catalog = factory.Services.GetRequiredService<RegisteredHostServiceCatalog>();
        catalog.HasDiagnosticsPipelineBehavior.Should().BeTrue();
        catalog.HasRealTraceSessionStore.Should().BeTrue();

        // IMuonroiLogQueue removed by EnforceSynchronousMuonroiLogging
        factory.Services.GetService<IMuonroiLogQueue>().Should().BeNull();

        // 2. SqliteInMemory with EF Core IInterceptor + BrokenDbContext (EnsureCreated catch block) + ITraceSessionStore as ImplementationInstance
        MuonroiSecurityTestOptions sqliteOpts = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEnterprisePluginIfRegistered = true
        };

        await using MuonroiSecurityWebAppFactory<FactorySqliteInterceptorStartup> sqliteFactory = new(sqliteOpts, services =>
        {
            services.AddSingleton<ISecuritySuiteEnterprisePlugin>(Substitute.For<ISecuritySuiteEnterprisePlugin>());
        });

        using HttpClient sqliteClient = sqliteFactory.CreateSecurityClient();
        sqliteClient.Should().NotBeNull();

        RegisteredHostServiceCatalog sqliteCatalog = sqliteFactory.Services.GetRequiredService<RegisteredHostServiceCatalog>();
        sqliteCatalog.HasRealTraceSessionStore.Should().BeTrue();

        // 3. CreateHostBuilder returns null for a class without Configure method
        NoStartupFactoryProbe noStartupFactory = new();
        noStartupFactory.InvokeCreateHostBuilder().Should().BeNull();
        noStartupFactory.Dispose();
    }

    // --- Helper types & fixtures for Deep Scanner tests ---

    public interface IMinimalHelperService { }
    public sealed class MinimalHelperService : IMinimalHelperService { }

    [MTraceSensitive]
    public sealed class MinimalSubmitDto
    {
        public string Name { get; set; } = string.Empty;
    }

    private sealed class RealTestTraceSessionStore : ITraceSessionStore
    {
        public Task SaveAsync(MTraceSessionRecord session, TimeSpan? ttl = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<MTraceSessionRecord?> GetAsync(string sessionId, string? tenantId, CancellationToken ct = default) => Task.FromResult<MTraceSessionRecord?>(null);
        public Task<IReadOnlyList<MTraceSessionRecord>> QueryByTenantAsync(string tenantId, DateTime from, DateTime to, int maxResults = 100, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MTraceSessionRecord>>([]);
    }

    private sealed class NoOpTraceSessionStore : ITraceSessionStore
    {
        public Task SaveAsync(MTraceSessionRecord session, TimeSpan? ttl = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<MTraceSessionRecord?> GetAsync(string sessionId, string? tenantId, CancellationToken ct = default) => Task.FromResult<MTraceSessionRecord?>(null);
        public Task<IReadOnlyList<MTraceSessionRecord>> QueryByTenantAsync(string tenantId, DateTime from, DateTime to, int maxResults = 100, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MTraceSessionRecord>>([]);
    }

    private sealed class WrappingTraceSessionStore(ITraceSessionStore inner) : ITraceSessionStore
    {
        public ITraceSessionStore InnerStore => inner;
        public Task SaveAsync(MTraceSessionRecord session, TimeSpan? ttl = null, CancellationToken ct = default) => inner.SaveAsync(session, ttl, ct);
        public Task<MTraceSessionRecord?> GetAsync(string sessionId, string? tenantId, CancellationToken ct = default) => inner.GetAsync(sessionId, tenantId, ct);
        public Task<IReadOnlyList<MTraceSessionRecord>> QueryByTenantAsync(string tenantId, DateTime from, DateTime to, int maxResults = 100, CancellationToken ct = default)
            => inner.QueryByTenantAsync(tenantId, from, to, maxResults, ct);
    }

    public sealed class OwnedAddress
    {
        public string Street { get; set; } = string.Empty;
    }

    public interface IMustHaveTenant
    {
        string TenantId { get; set; }
    }

    public sealed class CategoryEntity : MEntity, Muonroi.Tenancy.Core.Legacy.ITenantScoped
    {
        public string? TenantId { get; set; }
        public string Name { get; set; } = string.Empty;
        public OwnedAddress Address { get; set; } = new();
    }

    public sealed class BoxEntity : MEntity, IMustHaveTenant
    {
        public string TenantId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
    }

    public sealed class TaxEntity : MEntity
    {
        public string Code { get; set; } = string.Empty;
    }

    public sealed class DeepTestDbContext(DbContextOptions<DeepTestDbContext> options) : DbContext(options)
    {
        public DbSet<CategoryEntity> Categories => Set<CategoryEntity>();
        public DbSet<BoxEntity> Boxes => Set<BoxEntity>();
        public DbSet<TaxEntity> Taxes => Set<TaxEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<CategoryEntity>(e =>
            {
                e.HasKey(x => x.Id);
                e.Ignore(x => x.DomainEvents);
                e.OwnsOne(x => x.Address);
            });
            modelBuilder.Entity<BoxEntity>(e =>
            {
                e.HasKey(x => x.Id);
                e.Ignore(x => x.DomainEvents);
            });
            modelBuilder.Entity<TaxEntity>(e =>
            {
                e.HasKey(x => x.Id);
                e.Ignore(x => x.DomainEvents);
            });
        }
    }

    public sealed class RichFilterQueryDto
    {
        public int PageIndex { get; set; } = 1;
        public int PageSize { get; set; } = 20;
        public int ReadOnlySkip => 0;
        [MTraceSensitive]
        public string? SecretFilter { get; set; }
    }

    public sealed class RichValidatedDto
    {
        [Required]
        public string RequiredStrict { get; set; } = string.Empty;

        [Required(AllowEmptyStrings = true)]
        public string RequiredAllowEmpty { get; set; } = string.Empty;

        public required string RequiredMemberProp { get; set; }

        [MinLength(3)]
        [MaxLength(50)]
        [StringLength(40, MinimumLength = 4)]
        public string BoundedString { get; set; } = string.Empty;

        [RegularExpression(@"^[A-Z]+$")]
        public string PatternCode { get; set; } = string.Empty;

        [Range(1, 100)]
        public int InclusiveScore { get; set; }

        [Range(1.5, 99.5)]
        public double DoubleRange { get; set; }

        [Range(typeof(decimal), "5", "50")]
        public decimal DecimalRange { get; set; }

        public int ExclusiveScore { get; set; }
        public long LongScore { get; set; }
        public short ShortScore { get; set; }
        public byte ByteScore { get; set; }
        public float FloatScore { get; set; }
        public string FluentEmail { get; set; } = string.Empty;
        public string FluentRegex { get; set; } = string.Empty;
        public string? NotNullOnly { get; set; }
        public DateTime NonNumericBound { get; set; }

        // Read-only and indexer properties to cover skip branches in PopulateDtoPropertyConstraints
        public string ReadOnlyComputed => "x";
        public string this[int idx] => idx.ToString();
    }

    public sealed class RichValidatedDtoValidator : AbstractValidator<RichValidatedDto>
    {
        public RichValidatedDtoValidator()
        {
            // Empty property name rule
            RuleFor(x => x).Must(_ => true);

            RuleFor(x => x.NotNullOnly).NotNull();
            RuleFor(x => x.BoundedString).Length(3, 35);
            RuleFor(x => x.InclusiveScore).GreaterThanOrEqualTo(1).LessThanOrEqualTo(100).InclusiveBetween(1, 100);
            RuleFor(x => x.ExclusiveScore).ExclusiveBetween(0, 50);
            RuleFor(x => x.LongScore).GreaterThanOrEqualTo(1L);
            RuleFor(x => x.ShortScore).GreaterThanOrEqualTo((short)1);
            RuleFor(x => x.ByteScore).GreaterThanOrEqualTo((byte)1);
            RuleFor(x => x.FloatScore).GreaterThanOrEqualTo(1.5f);
            RuleFor(x => x.DoubleRange).LessThanOrEqualTo(90.5);
            RuleFor(x => x.FluentEmail).EmailAddress();
            RuleFor(x => x.FluentRegex).Matches(@"^\d+$");
            RuleFor(x => x.NonNumericBound).GreaterThan(DateTime.UnixEpoch);
            // Nested / virtual property not in constraintsByPath
            RuleFor(x => x.RequiredStrict).NotEmpty().OverridePropertyName("VirtualExtra");
        }
    }

    [MAuthorize(Roles = "Ops, Ops", Permissions = "Widget.Archive")]
    public sealed record ArchiveWidgetCommand(string WidgetId) : IRequest<Unit>;

    public sealed class ArchiveWidgetCommandHandler(
        HttpClient httpClient,
        IBackgroundJobScheduler scheduler,
        IMessageRouter<OrderCreatedTestMessage> router,
        DeepTestDbContext db) : IRequestHandler<ArchiveWidgetCommand, Unit>
    {
        public Task<Unit> Handle(ArchiveWidgetCommand request, CancellationToken cancellationToken)
        {
            _ = (httpClient, scheduler, router, db);
            return Task.FromResult(Unit.Value);
        }
    }

    public sealed class MultiWorkflowRuleSetStore : IRuleSetStore
    {
        private const string JsonWorkflow = """
            {
              "nodes": [
                { "id": "n0", "label": "NoDataNode" },
                {
                  "id": "n1",
                  "data": {
                    "expression": "x > 10",
                    "connectorType": "postgres"
                  }
                },
                {
                  "id": "n2",
                  "label": "KafkaSink",
                  "data": {
                    "condition": "y <= 20",
                    "connectorType": "kafka"
                  }
                },
                {
                  "id": "n3",
                  "label": "CustomGrpc",
                  "data": {
                    "connectorType": "grpc"
                  }
                },
                {
                  "id": "n4",
                  "data": {
                    "connectorType": ""
                  }
                }
              ]
            }
            """;

        public Task SaveAsync(string workflowName, string json, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> GetAsync(string workflowName, int? version = null, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(workflowName switch
            {
                "EmptyFlow" => "   ",
                "RichFlow" => JsonWorkflow,
                "RawFeelFlow" => "rawFeel >= 99",
                _ => null
            });
        public Task SetActiveVersionAsync(string workflowName, int version, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int[]> GetVersionsAsync(string workflowName, CancellationToken cancellationToken = default) => Task.FromResult<int[]>([1]);
        public Task<IReadOnlyList<string>> GetWorkflowsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(["EmptyFlow", "RichFlow", "RawFeelFlow"]);
    }

    [ApiController]
    [Authorize(Roles = "Admin, Manager", Policy = "ElevatedPolicy")]
    [Route("api/deep")]
    public sealed class DeepRichController : ControllerBase
    {
        [HttpPost("rich")]
        public IActionResult SubmitRich(
            [FromBody] RichValidatedDto dto,
            [FromHeader] string? xCustom,
            [FromQuery] RichFilterQueryDto filter,
            [FromServices] IMinimalHelperService helper)
        {
            _ = (dto, xCustom, filter, helper);
            return Ok();
        }

        [HttpGet("query-annotated")]
        public IActionResult QueryAnnotated(
            [FromQuery, Required, MinLength(2), MaxLength(25), StringLength(20, MinimumLength = 3), RegularExpression(@"^[A-Z]+$")]
            string code)
            => Ok(new { code });

        [HttpGet("array-resp")]
        public Task<CategoryEntity[]> GetArray() => Task.FromResult(Array.Empty<CategoryEntity>());

        [HttpGet("paged-resp")]
        public ValueTask<MPagedResult<CategoryEntity>> GetPaged() => ValueTask.FromResult(new MPagedResult<CategoryEntity>());

        [HttpGet("tuple-resp")]
        public Tuple<int, string> GetTuple() => Tuple.Create(1, "a");
    }

    [ApiController]
    [GenericCrudPermission(
        ReadPermission = "Custom.Read",
        CreatePermission = "Custom.Create",
        UpdatePermission = "Custom.Update",
        DeletePermission = "Custom.Delete")]
    [Route("api/explicit-crud")]
    public sealed class ExplicitCrudController : ControllerBase
    {
        [HttpGet] public IActionResult Get() => Ok();
        [HttpPost] public IActionResult Post() => Ok();
        [HttpPut] public IActionResult Put() => Ok();
        [HttpDelete] public IActionResult Delete() => Ok();
        [HttpHead] public IActionResult Head() => Ok();
    }

    [ApiController]
    [GenericCrudPermission(SkipPermissionCheck = true)]
    [Route("api/skip-crud")]
    public sealed class SkipCrudController : ControllerBase
    {
        [HttpGet] public IActionResult Get() => Ok();
    }

    public abstract class MGenericController<TEntity, TKey> : ControllerBase
        where TEntity : MEntity
    {
        [HttpGet]
        public virtual IActionResult GetAll() => Ok();
    }

    [ApiController]
    [Authorize]
    [Route("api/categories")]
    public sealed class CategoriesController : MGenericController<CategoryEntity, Guid>
    {
    }

    [ApiController]
    [Authorize]
    [Route("api/boxes")]
    public sealed class BoxesController : ControllerBase
    {
        [HttpGet]
        public IActionResult List() => Ok();
    }

    [ApiController]
    [Authorize]
    [Route("api/tax")]
    public sealed class TaxController : ControllerBase
    {
        [HttpGet]
        public IActionResult Get() => Ok();
    }

    [ApiController]
    [Authorize]
    [Route("api/widgets")]
    public sealed class WidgetsController : ControllerBase
    {
        [HttpPost("archive")]
        public IActionResult ArchiveAsync() => Ok();
    }

    public sealed class DeepScannerAppStartup
    {
        private static readonly Type[] Controllers =
        [
            typeof(DeepRichController),
            typeof(ExplicitCrudController),
            typeof(SkipCrudController),
            typeof(CategoriesController),
            typeof(BoxesController),
            typeof(TaxController),
            typeof(WidgetsController)
        ];

        public void ConfigureServices(IServiceCollection services)
        {
            IMvcBuilder mvc = services.AddControllers();
            mvc.ConfigureApplicationPartManager(apm =>
            {
                apm.ApplicationParts.Clear();
                apm.ApplicationParts.Add(new AssemblyPart(typeof(DeepScannerAppStartup).Assembly));
                foreach (ControllerFeatureProvider p in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                {
                    apm.FeatureProviders.Remove(p);
                }

                apm.FeatureProviders.Add(new ExplicitControllerFeatureProvider(Controllers));
            });

            services.AddAuthorization();
            services.AddSingleton<IMinimalHelperService, MinimalHelperService>();
            services.AddDbContext<DeepTestDbContext>(o => o.UseInMemoryDatabase("DeepScannerDb"));
            services.AddScoped<IValidator<RichValidatedDto>, RichValidatedDtoValidator>();
            services.AddHttpClient();
            services.AddScoped<HttpClient>();
            services.AddScoped<IRequestHandler<ArchiveWidgetCommand, Unit>, ArchiveWidgetCommandHandler>();
            services.AddSingleton<IRuleSetStore, MultiWorkflowRuleSetStore>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthorization();
            app.UseEndpoints(endpoints => endpoints.MapControllers());
        }
    }

    public sealed class FaultyDto { public string Name { get; set; } = string.Empty; }

    [ApiController]
    [MPublicEndpoint("Faulty test")]
    [Route("api/faulty")]
    public sealed class FaultyDepsController : ControllerBase
    {
        [HttpPost]
        public IActionResult Post([FromBody] FaultyDto dto) => Ok(dto);
    }

    public sealed class ThrowingResolutionDbContext(DbContextOptions<ThrowingResolutionDbContext> options) : DbContext(options) { }

    public sealed class ThrowingModelDbContext(DbContextOptions<ThrowingModelDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            throw new InvalidOperationException("Broken model");
        }
    }

    private sealed class DummyInterceptor : SaveChangesInterceptor { }

    public sealed class FactoryEdgeAppStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton(Substitute.For<IMuonroiLogQueue>());
            services.AddTransient(typeof(IDummyPipelineBehavior<,>), typeof(MDiagnosticsBehavior<,>));
            services.AddSingleton<ITraceSessionStore, RealTestTraceSessionStore>();
            services.AddSingleton(Substitute.For<IMessageRouter<OrderCreatedTestMessage>>());
            services.AddSingleton(typeof(IMessageRouter<>), typeof(DummyOpenMessageRouter<>));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapGet("/ping", () => "pong"));
        }
    }

    public sealed class FactorySqliteInterceptorStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<IInterceptor, DummyInterceptor>();
            services.AddSingleton<ITraceSessionStore>(new RealTestTraceSessionStore());
            services.AddDbContext<ThrowingModelDbContext>(o => o.UseInMemoryDatabase("BrokenForEnsureCreated"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(e => e.MapGet("/ping", () => "pong"));
        }
    }

    private sealed class DummyOpenMessageRouter<T> : IMessageRouter<T> where T : class
    {
        public int Order => 0;
        public string Code => "Dummy";
        public Task<IRoutingDecision> RouteAsync(T message, IRoutingContext context, CancellationToken ct = default)
            => Task.FromResult(RoutingDecision.PassThrough);
    }

    public sealed class EmptyEntryPointMarker { }

    private sealed class NoStartupFactoryProbe : MuonroiSecurityWebAppFactory<EmptyEntryPointMarker>
    {
        public IHostBuilder? InvokeCreateHostBuilder() => CreateHostBuilder();
    }
}
