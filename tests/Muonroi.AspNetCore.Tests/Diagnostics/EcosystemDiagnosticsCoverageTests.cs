using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Muonroi.AspNetCore.Tests.Diagnostics;

public sealed class EcosystemDiagnosticsCoverageTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // ConfigurationDiagnostic
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ConfigurationDiagnostic_Passes_WhenNoOwningServicesRegistered()
    {
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        using ServiceProvider sp = services.BuildServiceProvider();

        ConfigurationDiagnostic diagnostic = new();
        diagnostic.Name.Should().Be("ConfigurationDiagnostic");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Critical);

        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
        result.Message.Should().Contain("All required configuration sections are present");
    }

    [Fact]
    public async Task ConfigurationDiagnostic_Fails_WhenOwningServicesRegisteredAndSectionsMissing()
    {
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(Substitute.For<ILicenseGuard>());
        services.AddSingleton(Substitute.For<ITenantContext>());
        using ServiceProvider sp = services.BuildServiceProvider();

        ConfigurationDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.Message.Should().Contain("2 required configuration section(s)");
        result.FixSuggestion.Should().Contain("Muonroi:License").And.Contain("Muonroi:Tenancy");
        result.Details.Should().ContainKey("missingSections");
    }

    [Fact]
    public async Task ConfigurationDiagnostic_Passes_WhenOwningServicesRegisteredAndSectionsPopulated()
    {
        ServiceCollection services = new();
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Muonroi:License:Key"] = "abc",
                ["Muonroi:Tenancy:DefaultTenant"] = "default"
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(Substitute.For<ILicenseGuard>());
        services.AddSingleton(Substitute.For<ITenantContext>());
        using ServiceProvider sp = services.BuildServiceProvider();

        ConfigurationDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // LicenseStatusDiagnostic
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LicenseStatusDiagnostic_Passes_WhenLicenseIsValid()
    {
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.Current.Returns(LicenseState.CreateFree());
        guard.Tier.Returns(LicenseTier.Free);
        guard.IsFreeMode.Returns(true);

        ServiceCollection services = new();
        services.AddSingleton(guard);
        using ServiceProvider sp = services.BuildServiceProvider();

        LicenseStatusDiagnostic diagnostic = new();
        diagnostic.Name.Should().Be("LicenseStatusDiagnostic");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);

        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
        result.Message.Should().Contain("License is valid");
    }

    [Fact]
    public async Task LicenseStatusDiagnostic_Fails_WhenLicenseIsInvalid()
    {
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.Current.Returns(new LicenseState { IsValid = false, Tier = LicenseTier.Enterprise });
        guard.Tier.Returns(LicenseTier.Enterprise);
        guard.IsFreeMode.Returns(false);

        ServiceCollection services = new();
        services.AddSingleton(guard);
        using ServiceProvider sp = services.BuildServiceProvider();

        LicenseStatusDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.Message.Should().Contain("License is not valid");
        result.Details.Should().ContainKey("tier");
        result.Details.Should().ContainKey("isFreeMode");
    }

    [Fact]
    public async Task LicenseStatusDiagnostic_Fails_WhenGuardThrows()
    {
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.Current.Returns(_ => throw new InvalidOperationException("license boom"));

        ServiceCollection services = new();
        services.AddSingleton(guard);
        using ServiceProvider sp = services.BuildServiceProvider();

        LicenseStatusDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.Message.Should().Contain("license boom");
        result.Details.Should().ContainKey("exceptionType");
        result.Details.Should().ContainKey("exceptionMessage");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // ConnectivityDiagnostic
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ConnectivityDiagnostic_Passes_WhenInMemoryDbContextConnects()
    {
        DbContextOptions<SimpleTestDbContext> options = new DbContextOptionsBuilder<SimpleTestDbContext>()
            .UseInMemoryDatabase($"conn-diag-pass-{Guid.NewGuid()}")
            .Options;

        await using SimpleTestDbContext dbContext = new(options);
        ServiceCollection services = new();
        services.AddSingleton<DbContext>(dbContext);
        using ServiceProvider sp = services.BuildServiceProvider();

        ConnectivityDiagnostic diagnostic = new();
        diagnostic.Name.Should().Be("ConnectivityDiagnostic");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Critical);

        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
        result.Message.Should().Contain("Database connectivity confirmed");
    }

    [Fact]
    public async Task ConnectivityDiagnostic_ResolvesViaMDbContextFallback()
    {
        DbContextOptions<TestMDbContext> options = new DbContextOptionsBuilder<TestMDbContext>()
            .UseInMemoryDatabase($"conn-diag-mdb-{Guid.NewGuid()}")
            .Options;
        IMediator mediator = Substitute.For<IMediator>();
        await using TestMDbContext mdbContext = new(options, mediator);

        ServiceCollection services = new();
        services.AddSingleton<MDbContext>(mdbContext);
        using ServiceProvider sp = services.BuildServiceProvider();

        ConnectivityDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
        result.Message.Should().Contain(nameof(TestMDbContext));
    }

    [Fact]
    public async Task ConnectivityDiagnostic_Fails_WhenCanConnectReturnsFalse()
    {
        DbContext dbContext = Substitute.For<DbContext>();
        DatabaseFacade fakeDatabase = Substitute.For<DatabaseFacade>(dbContext);
        fakeDatabase.CanConnectAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(false));
        dbContext.Database.Returns(fakeDatabase);

        ServiceCollection services = new();
        services.AddSingleton(dbContext);
        using ServiceProvider sp = services.BuildServiceProvider();

        ConnectivityDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.Message.Should().Contain("Cannot connect to database");
        result.Details.Should().ContainKey("contextType");
    }

    [Fact]
    public async Task ConnectivityDiagnostic_Fails_WhenCanConnectThrows()
    {
        DbContext dbContext = Substitute.For<DbContext>();
        DatabaseFacade fakeDatabase = Substitute.For<DatabaseFacade>(dbContext);
        fakeDatabase.CanConnectAsync(Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("db down"));
        dbContext.Database.Returns(fakeDatabase);

        ServiceCollection services = new();
        services.AddSingleton(dbContext);
        using ServiceProvider sp = services.BuildServiceProvider();

        ConnectivityDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.Message.Should().Contain("db down");
        result.Details.Should().ContainKey("exceptionType");
        result.Details.Should().ContainKey("exceptionMessage");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // EcosystemRegistryDiagnostic
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EcosystemRegistryDiagnostic_Fails_WhenAuthFlagSetButLicenseGuardMissing()
    {
        MEcosystemRegistry registry = new();
        registry.Register(MCapability.Auth);

        ServiceCollection services = new();
        services.AddSingleton<IMEcosystemRegistry>(registry);
        using ServiceProvider sp = services.BuildServiceProvider();

        EcosystemRegistryDiagnostic diagnostic = new();
        diagnostic.Name.Should().Be("EcosystemRegistryDiagnostic");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);

        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.FixSuggestion.Should().Contain("ILicenseGuard");
        result.Details.Should().ContainKey("activeCapabilities");
        result.Details.Should().ContainKey("mismatches");
    }

    [Fact]
    public async Task EcosystemRegistryDiagnostic_Passes_WhenAuthFlagSetAndLicenseGuardPresent()
    {
        MEcosystemRegistry registry = new();
        registry.Register(MCapability.Auth);

        ServiceCollection services = new();
        services.AddSingleton<IMEcosystemRegistry>(registry);
        services.AddSingleton(Substitute.For<ILicenseGuard>());
        using ServiceProvider sp = services.BuildServiceProvider();

        EcosystemRegistryDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // TenantConfigDiagnostic
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TenantConfigDiagnostic_Passes_WhenConfigurationNotRegistered()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<ITenantContext>());
        using ServiceProvider sp = services.BuildServiceProvider();

        TenantConfigDiagnostic diagnostic = new();
        diagnostic.Name.Should().Be("TenantConfigDiagnostic");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);

        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task TenantConfigDiagnostic_Fails_WhenSectionMissing()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<ITenantContext>());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        using ServiceProvider sp = services.BuildServiceProvider();

        TenantConfigDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.FixSuggestion.Should().Contain(MultiTenantOptions.SectionName);
        result.Details.Should().ContainKey("issues");
    }

    [Fact]
    public async Task TenantConfigDiagnostic_Fails_WhenEnabledIsFalse()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<ITenantContext>());
        services.Configure<MultiTenantOptions>(o => o.Enabled = false);
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{MultiTenantOptions.SectionName}:Enabled"] = "false"
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        using ServiceProvider sp = services.BuildServiceProvider();

        TenantConfigDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.FixSuggestion.Should().Contain("MultiTenantOptions.Enabled=false");
    }

    [Fact]
    public async Task TenantConfigDiagnostic_Passes_WhenSectionExistsAndOptionsNotRegistered()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<ITenantContext>());
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{MultiTenantOptions.SectionName}:Enabled"] = "true"
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        using ServiceProvider sp = services.BuildServiceProvider();

        TenantConfigDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // DependencyGraphDiagnostic
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DependencyGraphDiagnostic_Passes_WhenCoreServicesRegistered()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IMJsonSerializeService>());
        services.AddSingleton(Substitute.For<IMDateTimeService>());
        using ServiceProvider sp = services.BuildServiceProvider();

        DependencyGraphDiagnostic diagnostic = new();
        diagnostic.Name.Should().Be("DependencyGraphDiagnostic");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Critical);

        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeTrue();
        result.Message.Should().Contain("All core Muonroi services resolved");
    }

    [Fact]
    public async Task DependencyGraphDiagnostic_Fails_WhenServiceResolutionThrows()
    {
        IServiceProvider sp = Substitute.For<IServiceProvider>();
        sp.GetService(Arg.Any<Type>()).Returns(_ => throw new InvalidOperationException("broken factory"));

        DependencyGraphDiagnostic diagnostic = new();
        DiagnosticResult result = await diagnostic.CheckAsync(sp, CancellationToken.None);

        result.Passed.Should().BeFalse();
        result.FixSuggestion.Should().Contain("broken factory");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // DiagnosticsExtensions (UseMuonroiDiagnostics branches)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void UseMuonroiDiagnostics_NoDiagnosticsRegistered_ReturnsAppWithoutThrowing()
    {
        ServiceCollection services = new();
        services.AddLogging();
        using ServiceProvider sp = services.BuildServiceProvider();
        FakeAppBuilder app = new(sp);

        IApplicationBuilder returned = app.UseMuonroiDiagnostics();

        returned.Should().BeSameAs(app);
    }

    [Fact]
    public void UseMuonroiDiagnostics_InfoAndWarningWithoutFixSuggestion_LogsAndContinues()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IMEcosystemDiagnostic>(new CustomDiagnostic("InfoDiag", DiagnosticSeverity.Info,
            DiagnosticResult.Fail("info msg", fixSuggestion: null)));
        services.AddSingleton<IMEcosystemDiagnostic>(new CustomDiagnostic("WarnDiag", DiagnosticSeverity.Warning,
            DiagnosticResult.Fail("warn msg", fixSuggestion: null)));
        using ServiceProvider sp = services.BuildServiceProvider();
        FakeAppBuilder app = new(sp);

        Action act = () => app.UseMuonroiDiagnostics();

        act.Should().NotThrow();
    }

    [Fact]
    public void UseMuonroiDiagnostics_DiagnosticThrowsException_TreatedAsFailure()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IMEcosystemDiagnostic>(new ThrowingDiagnostic(DiagnosticSeverity.Critical));
        using ServiceProvider sp = services.BuildServiceProvider();
        FakeAppBuilder app = new(sp);

        Action act = () => app.UseMuonroiDiagnostics();

        act.Should().Throw<MInternalException>()
            .WithMessage("*unhandled exception*");
    }

    [Fact]
    public void UseMuonroiDiagnostics_CriticalFailureWithoutFixSuggestion_Throws()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IMEcosystemDiagnostic>(new CustomDiagnostic("CritNoFix", DiagnosticSeverity.Critical,
            DiagnosticResult.Fail("critical msg", fixSuggestion: null)));
        using ServiceProvider sp = services.BuildServiceProvider();
        FakeAppBuilder app = new(sp);

        Action act = () => app.UseMuonroiDiagnostics();

        act.Should().Throw<MInternalException>()
            .WithMessage("*critical msg*");
    }

    private sealed class SimpleTestDbContext(DbContextOptions<SimpleTestDbContext> options) : DbContext(options) { }

    private sealed class TestMDbContext(DbContextOptions<TestMDbContext> options, IMediator mediator)
        : MDbContext(options, mediator) { }

    private sealed class CustomDiagnostic(string name, DiagnosticSeverity severity, DiagnosticResult result)
        : IMEcosystemDiagnostic
    {
        public string Name => name;
        public DiagnosticSeverity Severity => severity;
        public Task<DiagnosticResult> CheckAsync(IServiceProvider sp, CancellationToken ct) => Task.FromResult(result);
    }

    private sealed class ThrowingDiagnostic(DiagnosticSeverity severity) : IMEcosystemDiagnostic
    {
        public string Name => "ThrowingDiag";
        public DiagnosticSeverity Severity => severity;
        public Task<DiagnosticResult> CheckAsync(IServiceProvider sp, CancellationToken ct) =>
            throw new InvalidOperationException("diagnostic crashed");
    }

    private sealed class FakeAppBuilder(IServiceProvider sp) : IApplicationBuilder
    {
        public IServiceProvider ApplicationServices { get; set; } = sp;
        public IFeatureCollection ServerFeatures => new FeatureCollection();
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public IApplicationBuilder Use(Func<RequestDelegate, RequestDelegate> middleware) => this;
        public IApplicationBuilder New() => new FakeAppBuilder(ApplicationServices);
        public RequestDelegate Build() => _ => Task.CompletedTask;
    }
}
