namespace Muonroi.Mediator.Tests;

public class ServiceCollectionExtensionsTests
{
    private record TestRequest : IRequest<string>;

    [Fact]
    public void AddMMediator_RegistersMediator()
    {
        ServiceCollection services = [];
        services.AddMMediator();

        ServiceProvider provider = services.BuildServiceProvider();
        IMediator mediator = provider.GetRequiredService<IMediator>();

        mediator.Should().NotBeNull();
        mediator.Should().BeOfType<MMediator>();
    }

    [Fact]
    public void AddMMediator_RegistersRequestContextBag()
    {
        ServiceCollection services = [];
        services.AddMMediator();

        ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IRequestContextBag bag = scope.ServiceProvider.GetRequiredService<IRequestContextBag>();

        bag.Should().NotBeNull();
    }

    [Fact]
    public void AddMMediator_RequestContextBag_ShouldStoreValuesWithinScope()
    {
        ServiceCollection services = [];
        services.AddMMediator();

        ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IRequestContextBag bag = scope.ServiceProvider.GetRequiredService<IRequestContextBag>();

        bag.Set("correlation", "corr-1");

        bag.Contains("correlation").Should().BeTrue();
        bag.Get<string>("correlation").Should().Be("corr-1");
        bag.Get<int>("missing").Should().Be(0);
    }

    [Fact]
    public void AddMediator_BackwardCompatible_RegistersMediator()
    {
        ServiceCollection services = [];
        services.AddMediator();

        ServiceProvider provider = services.BuildServiceProvider();
        IMediator mediator = provider.GetRequiredService<IMediator>();

        mediator.Should().BeOfType<MMediator>();
    }

    [Fact]
    public void MMediatorOptions_AddBehavior_DoesNotThrow()
    {
        MMediatorOptions options = new();

        // AddBehavior should not throw when adding behaviors
        Action act = () =>
        {
            options.AddBehavior(typeof(IPipelineBehavior<,>));
            options.AddBehavior(typeof(IPipelineBehavior<,>));
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void MMediatorOptions_AddBehaviorGeneric_DoesNotThrow()
    {
        MMediatorOptions options = new();

        Action act = () => options.AddBehavior<IPipelineBehavior<TestRequest, string>>();

        act.Should().NotThrow();
    }

    [Fact]
    public void AddMuonroiEcosystem_RegistersExpectedBehaviorOrder()
    {
        ServiceCollection services = [];
        services.AddMMediator(options => options.AddMuonroiEcosystem());

        services
            .Where(descriptor => descriptor.ServiceType == typeof(IPipelineBehavior<,>))
            .Select(descriptor => descriptor.ImplementationType)
            .Should()
            .Equal(
            typeof(Muonroi.Mediator.Behaviours.MPostProcessorBehavior<,>),
            typeof(Muonroi.Mediator.Behaviours.MPreProcessorBehavior<,>),
            typeof(Muonroi.Mediator.Behaviours.ValidationBehavior<,>),
            typeof(Muonroi.Mediator.Behaviours.MAuthorizationBehavior<,>),
            typeof(Muonroi.Mediator.Behaviours.MTenantValidationBehavior<,>),
            typeof(Muonroi.Mediator.Behaviours.MDiagnosticsBehavior<,>),
            typeof(Muonroi.Mediator.Behaviours.MExceptionHandlerBehavior<,>));
    }

    [Fact]
    public async Task AddMMediator_RegistersNoOpDiagnosticsFallbacks_ThatOperateWithoutThrowing()
    {
        ServiceCollection services = [];
        services.AddMMediator();

        using ServiceProvider provider = services.BuildServiceProvider();
        IMTraceContext traceContext = provider.GetRequiredService<IMTraceContext>();
        ITraceSessionStore sessionStore = provider.GetRequiredService<ITraceSessionStore>();

        traceContext.Current.Should().BeNull();
        using (IDisposable scope = traceContext.Begin("sess-1", "tenant-1", "user-1", lineTraceEnabled: true))
        {
            scope.Should().NotBeNull();
        }

        await sessionStore.SaveAsync(new MTraceSessionRecord { SessionId = "sess-1" }, TimeSpan.FromMinutes(5), CancellationToken.None);
        MTraceSessionRecord? fetched = await sessionStore.GetAsync("sess-1", "tenant-1", CancellationToken.None);
        IReadOnlyList<MTraceSessionRecord> queried = await sessionStore.QueryByTenantAsync(
            "tenant-1",
            DateTime.UtcNow.AddHours(-1),
            DateTime.UtcNow,
            maxResults: 10,
            CancellationToken.None);

        fetched.Should().BeNull();
        queried.Should().BeEmpty();
    }

    [Fact]
    public void AddMMediator_DiagnosticsSecurityOptions_ResolvesDefaultAndConfiguredIOptions()
    {
        // 1. Default without IOptions<MDiagnosticsSecurityOptions>
        ServiceCollection defaultServices = [];
        defaultServices.AddMMediator(o =>
        {
            o.Assemblies = null!;
            o.DiagnosticsSecurity.AllowExternalTraceHeaderInNonDevelopment = true;
        });
        using ServiceProvider defaultProvider = defaultServices.BuildServiceProvider();
        defaultProvider.GetRequiredService<MDiagnosticsSecurityOptions>()
            .AllowExternalTraceHeaderInNonDevelopment.Should().BeTrue();

        // 2. Configured via IOptions<MDiagnosticsSecurityOptions>
        ServiceCollection configuredServices = [];
        configuredServices.Configure<MDiagnosticsSecurityOptions>(o => o.AllowExternalTraceHeaderInNonDevelopment = true);
        configuredServices.AddMMediator();
        using ServiceProvider configuredProvider = configuredServices.BuildServiceProvider();
        configuredProvider.GetRequiredService<MDiagnosticsSecurityOptions>()
            .AllowExternalTraceHeaderInNonDevelopment.Should().BeTrue();

        // 3. IOptions<MDiagnosticsSecurityOptions> with null Value falls back to options.DiagnosticsSecurity
        ServiceCollection nullValueServices = [];
        nullValueServices.AddSingleton<Microsoft.Extensions.Options.IOptions<MDiagnosticsSecurityOptions>>(new NullOptions());
        nullValueServices.AddMMediator(o => o.DiagnosticsSecurity.AllowExternalTraceHeaderInNonDevelopment = false);
        using ServiceProvider nullValueProvider = nullValueServices.BuildServiceProvider();
        nullValueProvider.GetRequiredService<MDiagnosticsSecurityOptions>()
            .AllowExternalTraceHeaderInNonDevelopment.Should().BeFalse();
    }

    [Fact]
    public void AddMediator_WithNullAssemblies_RegistersMediator()
    {
        ServiceCollection services = [];
        services.AddMediator(null);

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IMediator>().Should().BeOfType<MMediator>();
    }

    [Fact]
    public void AddMMediator_AssemblyScan_RegistersOpenGenericHandler_AndSkipsMismatchedArity()
    {
        ServiceCollection services = [];
        services.AddMMediator(o => o.Assemblies = [typeof(ServiceCollectionExtensionsTests).Assembly]);

        services.Should().Contain(d =>
            d.ServiceType == typeof(IRequestPreProcessor<>) &&
            d.ImplementationType == typeof(OpenGenericScanPreProcessor<>));
        services.Should().NotContain(d =>
            d.ImplementationType == typeof(MismatchedArityPreProcessor<,>));
    }

    private sealed class NullOptions : Microsoft.Extensions.Options.IOptions<MDiagnosticsSecurityOptions>
    {
        public MDiagnosticsSecurityOptions Value => null!;
    }

    private sealed class OpenGenericScanPreProcessor<TRequest> : IRequestPreProcessor<TRequest>
    {
        public Task ProcessAsync(TRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class MismatchedArityPreProcessor<TRequest, TExtra> : IRequestPreProcessor<TRequest>
    {
        public Task ProcessAsync(TRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
