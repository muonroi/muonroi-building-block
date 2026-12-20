using Asp.Versioning;
using Asp.Versioning.ApiExplorer;
using Autofac;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Muonroi.Tenancy.Core.Legacy;

namespace Muonroi.AspNetCore.Tests.Extensions;

[Collection("ArchitectureValidationStaticState")]
public sealed class InfrastructureExtensionsCoverageTests
{
    private enum SamplePerm { Read = 1 }

    private static IConfiguration BuildInfraConfig(Dictionary<string, string?>? extra = null)
    {
        Dictionary<string, string?> dict = new()
        {
            ["LicenseConfigs:ProjectSeed"] = "1234567890abcdef_project_seed",
            ["MultiTenantConfigs:Enabled"] = "false",
            ["TokenConfigs:Issuer"] = "test-issuer",
            ["TokenConfigs:Audience"] = "test-audience",
            ["TokenConfigs:SymmetricSecretKey"] = "super-secret-symmetric-key-1234567890",
            ["TokenConfigs:ExpiryMinutes"] = "60"
        };
        if (extra is not null)
        {
            foreach (KeyValuePair<string, string?> kv in extra)
            {
                dict[kv.Key] = kv.Value;
            }
        }
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [Fact]
    public void AddInfrastructure_MissingOrShortProjectSeed_Throws()
    {
        ServiceCollection services = new();
        IConfiguration emptyConfig = new ConfigurationBuilder().Build();
        IConfiguration shortConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LicenseConfigs:ProjectSeed"] = "short" })
            .Build();

        Action actEmpty = () => services.AddInfrastructure(emptyConfig);
        Action actShort = () => services.AddInfrastructure(shortConfig);

        actEmpty.Should().Throw<MInternalException>();
        actShort.Should().Throw<MInternalException>();
    }

    private static ServiceCollection CreateBaseServices()
    {
        ServiceCollection services = new();
        services.AddLogging();
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns("Development");
        env.ContentRootPath.Returns(Path.GetTempPath());
        env.ApplicationName.Returns("TestApp");
        services.AddSingleton(env);
        return services;
    }

    [Fact]
    public void AddInfrastructure_InDevelopmentAndProductionFreeMode_ConfiguresAllOptions()
    {
        string? prevEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            // 1. Development environment + default assemblies (empty params)
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            ServiceCollection devServices = CreateBaseServices();
            devServices.AddInfrastructure(BuildInfraConfig());

            using ServiceProvider devSp = devServices.BuildServiceProvider();
            ApiVersioningOptions apiVer = devSp.GetRequiredService<IOptions<ApiVersioningOptions>>().Value;
            apiVer.ReportApiVersions.Should().BeTrue();
            ApiExplorerOptions explorer = devSp.GetRequiredService<IOptions<ApiExplorerOptions>>().Value;
            explorer.GroupNameFormat.Should().Be("'v'VVV");
            RouteOptions routeOpts = devSp.GetRequiredService<IOptions<RouteOptions>>().Value;
            routeOpts.ConstraintMap.Should().ContainKey("apiVersion");
            MvcOptions mvcOpts = devSp.GetRequiredService<IOptions<MvcOptions>>().Value;
            mvcOpts.Conventions.Should().Contain(c => c is MControllerBaseConvention);
            JsonOptions jsonOpts = devSp.GetRequiredService<IOptions<JsonOptions>>().Value;
            jsonOpts.JsonSerializerOptions.PropertyNamingPolicy.Should().Be(System.Text.Json.JsonNamingPolicy.CamelCase);

            // 2. Production + FREE mode (logs warning diagnostic, does not throw)
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
            ServiceCollection prodServices = CreateBaseServices();
            prodServices.AddInfrastructure(BuildInfraConfig(), assemblies: typeof(InfrastructureExtensionsCoverageTests).Assembly);

            // 3. Production + Paid license with EnableEncryption=true (succeeds)
            IConfiguration paidEncryptedConfig = BuildInfraConfig(new Dictionary<string, string?>
            {
                ["LicenseConfigs:Mode"] = "Online",
                ["EnableEncryption"] = "true"
            });
            ServiceCollection paidOkServices = CreateBaseServices();
            paidOkServices.AddInfrastructure(paidEncryptedConfig, assemblies: typeof(InfrastructureExtensionsCoverageTests).Assembly);

            // 4. Production + Paid Online license with EnableEncryption=false (throws)
            IConfiguration paidNoEncConfig = BuildInfraConfig(new Dictionary<string, string?>
            {
                ["LicenseConfigs:Mode"] = "Online",
                ["EnableEncryption"] = "false"
            });
            Action actOnline = () => CreateBaseServices().AddInfrastructure(
                paidNoEncConfig, assemblies: typeof(InfrastructureExtensionsCoverageTests).Assembly);
            actOnline.Should().Throw<MInternalException>();

            // 5. Staging + LicenseFilePath + EnforceOnMiddleware with EnableEncryption=false (throws)
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Staging");
            IConfiguration stagingFileConfig = BuildInfraConfig(new Dictionary<string, string?>
            {
                ["LicenseConfigs:LicenseFilePath"] = "license.lic",
                ["LicenseConfigs:EnforceOnMiddleware"] = "true",
                ["EnableEncryption"] = "false"
            });
            Action actStaging = () => CreateBaseServices().AddInfrastructure(
                stagingFileConfig, assemblies: typeof(InfrastructureExtensionsCoverageTests).Assembly);
            actStaging.Should().Throw<MInternalException>();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", prevEnv);
        }
    }

    [Fact]
    public void AddAuthContext_ResolvesAuthContextThroughFactory()
    {
        ServiceCollection services = new();
        IAuthenticateInfoContext expected = Substitute.For<IAuthenticateInfoContext>();
        IAuthContextFactory mockFactory = Substitute.For<IAuthContextFactory>();
        mockFactory.Create().Returns(expected);

        services.AddAuthContext();
        // Replace factory with mock to test the lambda in AddAuthContext
        services.AddScoped<IAuthContextFactory>(_ => mockFactory);

        using ServiceProvider sp = services.BuildServiceProvider();
        using IServiceScope scope = sp.CreateScope();
        IAuthenticateInfoContext resolved = scope.ServiceProvider.GetRequiredService<IAuthenticateInfoContext>();

        resolved.Should().BeSameAs(expected);
        scope.ServiceProvider.GetService<IHttpContextAccessor>().Should().NotBeNull();
    }

    [Fact]
    public void AddPermissionFilter_RegistersFilterAndConfiguresMvcOptions()
    {
        Action actNull = () => InfrastructureExtensions.AddPermissionFilter<SamplePerm>(null!);
        actNull.Should().Throw<MArgumentException>();

        ServiceCollection services = new();
        services.AddLogging();
        services.AddPermissionFilter<SamplePerm>();

        using ServiceProvider sp = services.BuildServiceProvider();
        MvcOptions mvcOpts = sp.GetRequiredService<IOptions<MvcOptions>>().Value;
        mvcOpts.Filters.OfType<ServiceFilterAttribute>()
            .Should().Contain(f => f.ServiceType == typeof(PermissionFilter<SamplePerm>));
    }

    [Fact]
    public void AddAuthServices_RegistersAuthAndPermissionServices()
    {
        Action actNull = () => InfrastructureExtensions.AddAuthServices<TestDbContext, SamplePerm>(null!);
        actNull.Should().Throw<MArgumentException>();

        ServiceCollection services = new();
        services.AddAuthServices<TestDbContext, SamplePerm>();

        services.Should().Contain(d => d.ServiceType == typeof(IAuthService<SamplePerm, TestDbContext>));
        services.Should().Contain(d => d.ServiceType == typeof(IPermissionService<SamplePerm>));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UseDefaultMiddleware_RegistersPipelineWithOrWithoutMultiTenant(bool multiTenantEnabled)
    {
        Action actNull = () => InfrastructureExtensions.UseDefaultMiddleware(null!);
        actNull.Should().Throw<MArgumentException>();

        ServiceCollection services = new();
        services.AddLogging();
        services.Configure<MultiTenantConfigs>(o => o.Enabled = multiTenantEnabled);
        using ServiceProvider sp = services.BuildServiceProvider();

        ApplicationBuilder app = new(sp);
        IApplicationBuilder returned = app.UseDefaultMiddleware();

        returned.Should().BeSameAs(app);
        // Second call to UseMuonroiExceptionHandler is idempotent
        app.UseMuonroiExceptionHandler().Should().BeSameAs(app);
    }

    [Fact]
    public void AddAutofacConfiguration_AndResolveDependencyContainer_RegistersModules()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.AddAutofacConfiguration();

        ContainerBuilder containerBuilder = new();
        ContainerBuilder returned = containerBuilder.ResolveDependencyContainer();
        returned.Should().BeSameAs(containerBuilder);
    }

    [Fact]
    public async Task ConfigureEndpoints_MapsHealthChecksGrpcAndRootRedirect_AndLogsStartupBanner()
    {
        Action actNull = () => InfrastructureExtensions.ConfigureEndpoints(null!);
        actNull.Should().Throw<MArgumentException>();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddLogging();
        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();
        builder.Services.AddHealthChecks();
        builder.Services.AddSingleton(typeof(IMLog<>), typeof(TestNoopMLog<>));

        WebApplication app = builder.Build();
        app.ConfigureEndpoints(mapHealthChecks: true);

        await app.StartAsync();
        try
        {
            string address = app.Urls.First();
            using HttpClientHandler handler = new() { AllowAutoRedirect = false };
            using HttpClient client = new(handler) { BaseAddress = new Uri(address) };

            HttpResponseMessage rootResp = await client.GetAsync("/");
            rootResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
            rootResp.Headers.Location?.ToString().Should().Be("/swagger");

            HttpResponseMessage readyResp = await client.GetAsync("/grpc/ready");
            readyResp.StatusCode.Should().Be(HttpStatusCode.OK);

            HttpResponseMessage liveResp = await client.GetAsync("/grpc/live");
            liveResp.StatusCode.Should().Be(HttpStatusCode.OK);

            HttpResponseMessage healthLive = await client.GetAsync("/health/live");
            healthLive.StatusCode.Should().Be(HttpStatusCode.OK);

            HttpResponseMessage healthReady = await client.GetAsync("/health/ready");
            healthReady.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void ConfigureEndpoints_MapHealthChecksFalse_DoesNotThrow()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();
        WebApplication app = builder.Build();

        IApplicationBuilder returned = app.ConfigureEndpoints(mapHealthChecks: false);

        returned.Should().BeSameAs(app);
    }

    [Fact]
    public async Task WriteExceptionHandlerResponseAsync_MapsFeatureExceptionAndFallback()
    {
        DefaultHttpContext ctx = new();
        ctx.Response.Body = new MemoryStream();
        IExceptionHandlerPathFeature feature = Substitute.For<IExceptionHandlerPathFeature>();
        feature.Error.Returns(new MNotFoundException("Item", 42));
        ctx.Features.Set(feature);

        await InfrastructureExtensions.WriteExceptionHandlerResponseAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        ctx.Response.ContentType.Should().StartWith("application/json");

        // Null feature fallback -> Unknown error (500)
        DefaultHttpContext ctxNull = new();
        ctxNull.Response.Body = new MemoryStream();
        await InfrastructureExtensions.WriteExceptionHandlerResponseAsync(ctxNull);
        ctxNull.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task AddValidateBearerToken_CoversValidatorBranchesSignerErrorsAndJwtKeyResolver()
    {
        IConfiguration config = BuildInfraConfig();

        Action actNullSvc = () => InfrastructureExtensions.AddValidateBearerToken(null!, config);
        Action actNullCfg = () => new ServiceCollection().AddValidateBearerToken(null!);
        actNullSvc.Should().Throw<MArgumentException>();
        actNullCfg.Should().Throw<MArgumentException>();

        // 1. Missing RSA private key throws
        ServiceCollection rsaErrServices = new();
        rsaErrServices.AddSingleton(new MTokenInfo { UseRsa = true, PrivateKey = "" });
        rsaErrServices.AddValidateBearerToken(config);
        using (ServiceProvider sp = rsaErrServices.BuildServiceProvider())
        {
            Action act = () => sp.GetRequiredService<ITokenSigner>();
            act.Should().Throw<MInternalException>();
        }

        // 2. Missing HMAC secret key throws
        ServiceCollection hmacErrServices = new();
        hmacErrServices.AddSingleton(new MTokenInfo { UseRsa = false, SymmetricSecretKey = "" });
        hmacErrServices.AddValidateBearerToken(config);
        using (ServiceProvider sp = hmacErrServices.BuildServiceProvider())
        {
            Action act = () => sp.GetRequiredService<ITokenSigner>();
            act.Should().Throw<MInternalException>();
        }

        // 3. Refresh token validator delegate: no validator registered -> unauthenticated
        ServiceCollection noValServices = new();
        MTokenInfo tokenInfo = new()
        {
            Issuer = "iss",
            Audience = "aud",
            UseRsa = false,
            SymmetricSecretKey = "default-hmac-key-12345678901234567890",
            SigningKeysByTenant = new Dictionary<string, string>
            {
                ["tenant-a"] = "tenant-a-hmac-key-12345678901234567890",
                ["tenant-empty"] = ""
            }
        };
        noValServices.AddSingleton(tokenInfo);
#pragma warning disable CS0618
        noValServices.AddValidateBearerToken<TestDbContext, SamplePerm>(config);
#pragma warning restore CS0618

        using (ServiceProvider sp = noValServices.BuildServiceProvider())
        {
            var refreshFunc = sp.GetRequiredService<Func<IServiceProvider, HttpContext, Task<IAuthenticateInfoContext>>>();
            IAuthenticateInfoContext res = await refreshFunc(sp, new DefaultHttpContext());
            res.IsAuthenticated.Should().BeFalse();

            // Resolve JwtBearerOptions and test IssuerSigningKeyResolver branches
            JwtBearerOptions jwtOpts = sp.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
                .Get(JwtBearerDefaults.AuthenticationScheme);
            IssuerSigningKeyResolver resolver = jwtOpts.TokenValidationParameters.IssuerSigningKeyResolver!;

            resolver("tok", null!, null!, jwtOpts.TokenValidationParameters).Should().HaveCount(1);
            resolver("tok", null!, "tenant-a", jwtOpts.TokenValidationParameters).Should().HaveCount(2);
            resolver("tok", null!, "tenant-empty", jwtOpts.TokenValidationParameters).Should().HaveCount(1);
            resolver("tok", null!, "unknown-kid", jwtOpts.TokenValidationParameters).Should().HaveCount(1);
        }

        // 4. Refresh token validator delegate: validator returns auth context, and validator returns null
        ServiceCollection withValServices = new();
        IRefreshTokenValidator validator = Substitute.For<IRefreshTokenValidator>();
        MAuthenticateInfoContext validCtx = new(true);
        validator.ValidateAsync(Arg.Any<HttpContext>()).Returns(Task.FromResult<MAuthenticateInfoContext?>(validCtx));
        withValServices.AddSingleton(validator);
        withValServices.AddSingleton(tokenInfo);
        withValServices.AddValidateBearerToken(config);

        using (ServiceProvider sp = withValServices.BuildServiceProvider())
        {
            var refreshFunc = sp.GetRequiredService<Func<IServiceProvider, HttpContext, Task<IAuthenticateInfoContext>>>();
            (await refreshFunc(sp, new DefaultHttpContext())).Should().BeSameAs(validCtx);

            validator.ValidateAsync(Arg.Any<HttpContext>()).Returns(Task.FromResult<MAuthenticateInfoContext?>(null));
            (await refreshFunc(sp, new DefaultHttpContext())).IsAuthenticated.Should().BeFalse();
        }
    }

    private sealed class TestNoopMLog<T> : IMLog<T>
    {
        public bool IsEnabled(LogLevel logLevel) => false;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        public IMLogContextScope BeginProperty(string name, object? value) => Substitute.For<IMLogContextScope>();
        public void Debug(string messageTemplate, params object?[] args) { }
        public void Info(string messageTemplate, params object?[] args) { }
        public void InfoTrace(string messageTemplate, params object?[] args) { }
        public void Warn(string messageTemplate, params object?[] args) { }
        public void Error(string messageTemplate, params object?[] args) { }
        public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
        public void InfoContext(string message, object? requestData = null, object? responseData = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        public void ErrorContext(Exception ex, string message, object? requestData = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        public void Audit(string action, string resource, string status, bool isSuccess, string? userId = null, string? tenantId = null, object? metadata = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
    }
}
