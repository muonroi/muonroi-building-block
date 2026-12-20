using System.Reflection.Emit;
using Microsoft.Extensions.Hosting;
using Muonroi.Logging.Abstractions;

namespace Muonroi.Tenancy.SiteProfile.Tests;

public interface IDynamicConventionService
{
}

[Collection(SiteProfileTrackerCollection.Name)]
public class SiteProfileCoverageTests
{
    private readonly IConfiguration _emptyConfig = new ConfigurationBuilder().Build();

    private sealed record SingleProfileMarker(string SiteId);

    private sealed class SingleGenericProfile : ISiteProfile
    {
        public string SiteId => "SINGLE-GENERIC";

        public void RegisterServices(IServiceCollection services, IConfiguration configuration)
        {
            services.AddSingleton(new SingleProfileMarker(SiteId));
        }
    }

    private sealed class ParameterizedProfile(string siteId, Action<IServiceCollection, IConfiguration>? onRegister = null) : ISiteProfile
    {
        public string SiteId => siteId;

        public void RegisterServices(IServiceCollection services, IConfiguration configuration)
            => onRegister?.Invoke(services, configuration);
    }

    private abstract class AbstractProfile : ISiteProfile
    {
        public abstract string SiteId { get; }
        public abstract void RegisterServices(IServiceCollection services, IConfiguration configuration);
    }

    private sealed class UndiscoveredReflectionProfile : ISiteProfile
    {
        public string SiteId => "UNDISCOVERED-REFLECTION";
        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
    }

    private sealed class FakeDbContext : DbContext { }

    private sealed class FakeBehavior : ISiteProfileBehavior
    {
        public void Apply(IServiceCollection services, IConfiguration configuration, string siteId)
        {
            services.AddSingleton(new SingleProfileMarker(siteId));
        }
    }

    private interface IScopedTestService
    {
        string Source { get; }
    }

    private sealed class ScopedOverrideImpl : IScopedTestService
    {
        public string Source => "OVERRIDE";
    }

    private sealed class PartialLoadAssembly(Type?[]? loadedTypes, bool nullTypesArray = false) : Assembly
    {
        public override Type[] GetTypes()
        {
            if (nullTypesArray)
            {
                throw new ReflectionTypeLoadException(null, null);
            }

            throw new ReflectionTypeLoadException(loadedTypes, []);
        }

        public override AssemblyName GetName() => new("FakePartialLoadAssembly");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    // ─── Attributes & Default Interface Members & Tracker ─────────────────────

    [Fact]
    public void GenerateSiteProfileAttribute_StoresProperties()
    {
        var attr = new GenerateSiteProfileAttribute("SiteA", typeof(FakeDbContext));

        attr.SiteId.Should().Be("SiteA");
        attr.DbContextType.Should().Be(typeof(FakeDbContext));
        attr.SkipDbContextRegistration.Should().BeFalse();

        attr.SkipDbContextRegistration = true;
        attr.SkipDbContextRegistration.Should().BeTrue();
    }

    [Fact]
    public void SiteEntityMapAttribute_StoresProperties()
    {
        var attr = new SiteEntityMapAttribute(typeof(object), typeof(string), "TCI_ORDER");

        attr.CoreType.Should().Be(typeof(object));
        attr.SiteType.Should().Be(typeof(string));
        attr.Table.Should().Be("TCI_ORDER");
    }

    [Fact]
    public void SiteProfileAliasAttribute_StoresTargetAndGuardsNull()
    {
        var attr = new SiteProfileAliasAttribute("DEFAULT");
        attr.TargetSiteId.Should().Be("DEFAULT");

        var act = () => new SiteProfileAliasAttribute(null!);
        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void SiteProfileBehaviorAttribute_StoresBehaviorType()
    {
        var attr = new SiteProfileBehaviorAttribute(typeof(FakeBehavior));
        attr.BehaviorType.Should().Be(typeof(FakeBehavior));
    }

    [Fact]
    public void ISiteProfile_DefaultIsEnabled_ReturnsTrue()
    {
        ISiteProfile profile = new ParameterizedProfile("TCI");
        profile.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void SiteProfileRegistrationTracker_GetFailures_ReturnsRecordedFailures()
    {
        var tracker = new SiteProfileRegistrationTracker();
        var ex = new InvalidOperationException("boom");

        tracker.RecordRegistrationFailure("S1", ex);

        var failures = tracker.GetFailures();
        failures.Should().ContainSingle();
        failures[0].SiteId.Should().Be("S1");
        failures[0].Ex.Should().BeSameAs(ex);

        tracker.Clear();
        tracker.GetFailures().Should().BeEmpty();
    }

    // ─── SiteProfileRuleEngineExtensions ──────────────────────────────────────

    [Fact]
    public void AddSiteProfileRuleEngineIntegration_RegistersEnricherAndEnrichesFactBag()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();
        var profile = new ParameterizedProfile("RULE-SITE");

        services.AddMultiSiteProfilesCore(_emptyConfig, _ => "RULE-SITE", [profile]);
        var returned = services.AddSiteProfileRuleEngineIntegration();

        returned.Should().BeSameAs(services);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var enricher = scope.ServiceProvider.GetRequiredService<ISiteProfileFactBagEnricher>();
        var factBag = new Dictionary<string, object?>();

        enricher.Enrich(factBag);

        factBag[SiteProfileFactBagEnricher.SiteIdKey].Should().Be("RULE-SITE");
        factBag[SiteProfileFactBagEnricher.SiteProfileKey].Should().Be(nameof(ParameterizedProfile));
    }

    // ─── SiteProfileExtensions ────────────────────────────────────────────────

    [Fact]
    public void AddSiteProfile_Generic_RegistersProfileServicesTrackerAndValidatorOnce()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();

        services.AddSiteProfile<SingleGenericProfile>(_emptyConfig);
        // Second call exercises RegisterValidatorOnce early-return path
        services.AddSiteProfile<SingleGenericProfile>(_emptyConfig);

        services.Count(sd => sd.ServiceType == typeof(SiteProfileRegistrationTracker)).Should().Be(1);
        services.Count(sd => sd.ServiceType == typeof(IHostedService)
            && sd.ImplementationType == typeof(SiteProfileStartupValidator)).Should().Be(1);
        SiteProfileExtensions.SharedTracker.SiteIds.Should().Contain("SINGLE-GENERIC");

        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<ISiteProfile>().SiteId.Should().Be("SINGLE-GENERIC");
        sp.GetRequiredService<SingleProfileMarker>().SiteId.Should().Be("SINGLE-GENERIC");
    }

    [Fact]
    public void AddSiteProfile_Instance_RegistersServicesAndGuardsNull()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();

        var nullAct = () => services.AddSiteProfile((ISiteProfile)null!, _emptyConfig);
        nullAct.Should().Throw<MArgumentException>();

        var profile = new ParameterizedProfile("INST-SITE", (s, _) => s.AddSingleton(new SingleProfileMarker("INST-SITE")));
        var returned = services.AddSiteProfile(profile, _emptyConfig);

        returned.Should().BeSameAs(services);
        SiteProfileExtensions.SharedTracker.SiteIds.Should().Contain("INST-SITE");

        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<ISiteProfile>().Should().BeSameAs(profile);
        sp.GetRequiredService<SingleProfileMarker>().SiteId.Should().Be("INST-SITE");
    }

    [Fact]
    public void AddMultiSiteProfilesCore_WithDiagnosticLog_LogsWarningOnRegistrationFailure()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();
        var log = Substitute.For<IMLog>();
        var failing = new ParameterizedProfile("BROKEN", (_, _) => throw new InvalidOperationException("init failed"));

        var act = () => services.AddMultiSiteProfilesCore(_emptyConfig, _ => "BROKEN", [failing], diagnosticLog: log);

        act.Should().Throw<AggregateException>();
        log.Received(1).Warn(
            Arg.Is<string>(s => s.Contains("failed to register services")),
            Arg.Any<object?[]>());
        SiteProfileExtensions.SharedTracker.GetFailures().Should().ContainSingle(f => f.SiteId == "BROKEN");
    }

    [Fact]
    public void Resolver_UnknownSite_NonStrictWithNullOptionsAndLogger_LogsWarningAndFallsBack()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();
        var defaultProfile = new ParameterizedProfile("default");
        var resolverLog = Substitute.For<IMLog<SiteProfileResolver>>();

        services.AddMultiSiteProfilesCore(_emptyConfig, _ => "MISSING", [defaultProfile]);
        // Override IOptions<SiteProfileOptions> to return null so options?.StrictMode null branch is exercised
        services.AddScoped<IOptions<SiteProfileOptions>>(_ => null!);
        services.AddSingleton(resolverLog);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<ISiteProfileResolver>();

        resolver.Current.SiteId.Should().Be("default");
        resolverLog.Received(1).Warn(
            Arg.Is<string>(s => s.Contains("falling back to 'default'")),
            Arg.Any<object?[]>());
    }

    [Fact]
    public void AddSiteResolvedService_WithActiveSiteProfileScope_ResolvesUsingScopeSiteId()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();
        var defaultProfile = new ParameterizedProfile("TCI");
        var overrideProfile = new ParameterizedProfile("OVERRIDE");

        services.AddMultiSiteProfilesCore(_emptyConfig, _ => "TCI", [defaultProfile]);
        services.AddKeyedScoped<IScopedTestService, ScopedOverrideImpl>("OVERRIDE");
        services.AddSiteResolvedService<IScopedTestService>();

        using var sp = services.BuildServiceProvider();
        using (SiteProfileScope.ForSite(overrideProfile))
        {
            using var scope = sp.CreateScope();
            var resolved = scope.ServiceProvider.GetRequiredService<IScopedTestService>();
            resolved.Source.Should().Be("OVERRIDE");
        }
    }

    // ─── SiteProfileBootstrap ─────────────────────────────────────────────────

    [Fact]
    public void SiteProfileBootstrap_WithCurrentLog_LogsAllPaths()
    {
        var log = Substitute.For<IMLog>();
        var previous = SiteProfileBootstrap.CurrentLog;
        SiteProfileBootstrap.CurrentLog = log;
        try
        {
            var services = new ServiceCollection();

            // 1. DbContext registered + valid behavior
            SiteProfileBootstrap.RegisterSiteServices(
                "S1",
                typeof(FakeDbContext),
                [typeof(FakeBehavior)],
                services,
                _emptyConfig,
                skipDbContext: false);

            // 2. Skip DbContext + non-ISiteProfileBehavior (parameterless ctor -> else branch) + throwing ctor (string)
            SiteProfileBootstrap.RegisterSiteServices(
                "S2",
                typeof(FakeDbContext),
                [typeof(object), typeof(string)],
                services,
                _emptyConfig,
                skipDbContext: true);

            log.Received().Info(Arg.Is<string>(s => s.Contains("begin")), Arg.Any<object?[]>());
            log.Received().Info(Arg.Is<string>(s => s.Contains("Registered DbContext")), Arg.Any<object?[]>());
            log.Received().Debug(Arg.Is<string>(s => s.Contains("DbContext registration skipped")), Arg.Any<object?[]>());
            log.Received().Info(Arg.Is<string>(s => s.Contains("Applied behavior")), Arg.Any<object?[]>());
            log.Received().Warn(Arg.Is<string>(s => s.Contains("not ISiteProfileBehavior")), Arg.Any<object?[]>());
            log.Received().Error(Arg.Any<Exception?>(), Arg.Is<string>(s => s.Contains("Failed to create behavior instance")), Arg.Any<object?[]>());
            log.Received().Info(Arg.Is<string>(s => s.Contains("complete")), Arg.Any<object?[]>());
        }
        finally
        {
            SiteProfileBootstrap.CurrentLog = previous;
        }
    }

    [Fact]
    public void SiteProfileBootstrap_NonBehaviorWithNullLog_DoesNotThrow()
    {
        var previous = SiteProfileBootstrap.CurrentLog;
        SiteProfileBootstrap.CurrentLog = null;
        try
        {
            var services = new ServiceCollection();
            var act = () => SiteProfileBootstrap.RegisterSiteServices(
                "S3",
                null,
                [typeof(object)],
                services,
                _emptyConfig);

            act.Should().NotThrow();
        }
        finally
        {
            SiteProfileBootstrap.CurrentLog = previous;
        }
    }

    // ─── SiteProfileConventionExtensions ──────────────────────────────────────

    [Fact]
    public void AddSiteConventionServices_NullOrEmptyAssemblies_ReturnsServicesUnchanged()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();

        services.AddSiteConventionServices<IDynamicConventionService>((Assembly[])null!)
            .Should().BeSameAs(services);
        services.AddSiteConventionServices<IDynamicConventionService>()
            .Should().BeSameAs(services);

        services.Should().BeEmpty();
    }

    [Fact]
    public void AddSiteConventionServices_NullAssemblyElement_IsSkipped()
    {
        SiteProfileExtensions.ResetTracker();
        var services = new ServiceCollection();

        var act = () => services.AddSiteConventionServices<IDynamicConventionService>(null!, typeof(string).Assembly);
        act.Should().NotThrow();
    }

    [Fact]
    public void AddSiteConventionServices_DynamicAssembly_CoversThrowingCtorGlobalNamespaceAndNamespaceFallback()
    {
        SiteProfileExtensions.ResetTracker();

        // Build an isolated dynamic assembly containing:
        // 1) A profile whose parameterless ctor throws (hits catch block)
        // 2) A profile in global namespace (Namespace == null)
        // 3) A profile in "ConvNsA" namespace
        // 4) An impl in global namespace (t.Namespace == null) and an impl in "ConvNsB" (non-matching namespace)
        var asmName = new AssemblyName("DynSiteConv_" + Guid.NewGuid().ToString("N"));
        var ab = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
        var mb = ab.DefineDynamicModule("Main");

        DefineProfileType(mb, "ThrowingDynProfile", "THROW", throwInCtor: true);
        DefineProfileType(mb, "GlobalNsDynProfile", "GLOBAL-SITE", throwInCtor: false);
        DefineProfileType(mb, "ConvNsA.NamespacedDynProfile", "NS-SITE", throwInCtor: false);

        DefineImplType(mb, "GlobalNsDynImpl");
        DefineImplType(mb, "ConvNsB.OtherNsDynImpl");

        var services = new ServiceCollection();
        services.AddSiteConventionServices<IDynamicConventionService>(ab);

        using var sp = services.BuildServiceProvider();
        sp.GetKeyedService<IDynamicConventionService>("GLOBAL-SITE").Should().NotBeNull();
        sp.GetKeyedService<IDynamicConventionService>("NS-SITE").Should().NotBeNull();
        sp.GetKeyedService<IDynamicConventionService>("THROW").Should().BeNull();
    }

    private static void DefineProfileType(ModuleBuilder mb, string fullTypeName, string siteId, bool throwInCtor)
    {
        var tb = mb.DefineType(
            fullTypeName,
            TypeAttributes.Public | TypeAttributes.Class,
            typeof(object),
            [typeof(ISiteProfile)]);

        if (throwInCtor)
        {
            var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
            var il = ctor.GetILGenerator();
            var exCtor = typeof(InvalidOperationException).GetConstructor([typeof(string)])!;
            il.Emit(OpCodes.Ldstr, "ctor boom");
            il.Emit(OpCodes.Newobj, exCtor);
            il.Emit(OpCodes.Throw);
        }
        else
        {
            tb.DefineDefaultConstructor(MethodAttributes.Public);
        }

        var getSiteId = tb.DefineMethod(
            "get_SiteId",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.SpecialName | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            typeof(string),
            Type.EmptyTypes);
        var ilGet = getSiteId.GetILGenerator();
        ilGet.Emit(OpCodes.Ldstr, siteId);
        ilGet.Emit(OpCodes.Ret);
        tb.DefineMethodOverride(getSiteId, typeof(ISiteProfile).GetProperty(nameof(ISiteProfile.SiteId))!.GetMethod!);

        var reg = tb.DefineMethod(
            nameof(ISiteProfile.RegisterServices),
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            typeof(void),
            [typeof(IServiceCollection), typeof(IConfiguration)]);
        var ilReg = reg.GetILGenerator();
        ilReg.Emit(OpCodes.Ret);
        tb.DefineMethodOverride(reg, typeof(ISiteProfile).GetMethod(nameof(ISiteProfile.RegisterServices))!);

        tb.CreateType();
    }

    private static void DefineImplType(ModuleBuilder mb, string fullTypeName)
    {
        var tb = mb.DefineType(
            fullTypeName,
            TypeAttributes.Public | TypeAttributes.Class,
            typeof(object),
            [typeof(IDynamicConventionService)]);
        tb.DefineDefaultConstructor(MethodAttributes.Public);
        tb.CreateType();
    }

    // ─── SiteProfileStartupValidator ──────────────────────────────────────────

    [Fact]
    public async Task StartupValidator_StopAsync_CompletesImmediately()
    {
        var tracker = new SiteProfileRegistrationTracker();
        var sp = new ServiceCollection().BuildServiceProvider();
        var logger = new CapturingLogger<SiteProfileStartupValidator>();
        var validator = new SiteProfileStartupValidator(tracker, sp, logger);

        var task = validator.StopAsync(CancellationToken.None);
        await task;
        task.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task StartupValidator_ReflectionTypeLoadException_ProcessesPartialLoadedTypes()
    {
        var tracker = new SiteProfileRegistrationTracker();
        tracker.SetSkipValidation();

        var partialAsm = new PartialLoadAssembly(
        [
            null,
            typeof(ISiteProfile),
            typeof(AbstractProfile),
            typeof(string),
            typeof(ParameterizedProfile), // cannot instantiate (no parameterless ctor) -> hits catch
            typeof(UndiscoveredReflectionProfile)
        ]);
        var nullTypesAsm = new PartialLoadAssembly(null, nullTypesArray: true);

        var options = new SiteProfileOptions
        {
            SiteAssemblies = [partialAsm, nullTypesAsm]
        };

        var services = new ServiceCollection();
        services.AddSingleton<IOptions<SiteProfileOptions>>(
            Microsoft.Extensions.Options.Options.Create(options));

        using var sp = services.BuildServiceProvider();
        var logger = new CapturingLogger<SiteProfileStartupValidator>();
        var validator = new SiteProfileStartupValidator(tracker, sp, logger);

        await validator.StartAsync(CancellationToken.None);

        logger.Warnings.Should().Contain(w =>
            w.Contains("[SITE-ASSEMBLY]") && w.Contains("UNDISCOVERED-REFLECTION"));
    }

    [Fact]
    public async Task StartupValidator_NonKeyedServiceProvider_SkipsKeyedCheckWithoutError()
    {
        var tracker = new SiteProfileRegistrationTracker();
        tracker.RecordSiteId("TCI");
        tracker.RecordResolvedServiceType(typeof(IScopedTestService));

        var sp = Substitute.For<IServiceProvider>();
        var logger = new CapturingLogger<SiteProfileStartupValidator>();
        var validator = new SiteProfileStartupValidator(tracker, sp, logger);

        var act = () => validator.StartAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();
    }
}
