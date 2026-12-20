using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Muonroi.Tenancy.Abstractions.Licensing;

namespace Muonroi.Governance.Tests;

public sealed class LicenseServiceCollectionExtensionsTests
{
    [Fact]
    public void AddLicenseProtection_Throws_When_Arguments_Are_Null()
    {
        IServiceCollection? nullServices = null;
        IConfiguration config = new ConfigurationBuilder().Build();

        Assert.Throws<MArgumentException>(() => nullServices!.AddLicenseProtection(config));
        Assert.Throws<MArgumentException>(() => new ServiceCollection().AddLicenseProtection(null!));
    }

    [Fact]
    public void AddLicenseProtection_Offline_Registers_And_Resolves_All_Services_With_Default_ChainPath()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(CreateHostEnvironment());
        IConfiguration config = new ConfigurationBuilder().Build();

        services.AddLicenseProtection(config);
        using ServiceProvider sp = services.BuildServiceProvider();

        LicenseConfigs configs = sp.GetRequiredService<LicenseConfigs>();
        configs.ChainFilePath.Should().Be(Path.Combine("logs", "license-chain.log"));

        sp.GetRequiredService<IPolicyStore>().Should().BeOfType<FilePolicyStore>();
        sp.GetRequiredService<PolicyVerifier>().Should().NotBeNull();
        sp.GetRequiredService<LicenseStore>().Should().NotBeNull();
        sp.GetRequiredService<ILicenseStore>().Should().BeSameAs(sp.GetRequiredService<LicenseStore>());
        sp.GetRequiredService<LicenseVerifier>().Should().NotBeNull();
        sp.GetRequiredService<LicenseRuntimeStatus>().Should().NotBeNull();
        sp.GetRequiredService<ProofTierAccessor>().Should().NotBeNull();
        sp.GetRequiredService<IAssemblyHashCollector>().Should().NotBeNull();
        sp.GetRequiredService<ILicenseFingerprintProvider>().Should().NotBeNull();
        sp.GetRequiredService<LicenseStateNotifier>().Should().NotBeNull();
        sp.GetRequiredService<IFingerprintChainStore>().Should().BeOfType<NoopFingerprintChainStore>();
        sp.GetRequiredService<IFingerprintSigner>().Should().BeOfType<NoopFingerprintSigner>();
        sp.GetRequiredService<ILicenseActivationService>().Should().BeOfType<LicenseActivationService>();

        LicenseState state = sp.GetRequiredService<LicenseState>();
        state.IsValid.Should().BeTrue();
        state.Tier.Should().Be(LicenseTier.Free);

        // NoopLicenseGuardEnhancer full coverage
        ILicenseGuardEnhancer enhancer = sp.GetRequiredService<ILicenseGuardEnhancer>();
        enhancer.OnStartup(configs, state);
        enhancer.OnEnsureValid("db.query", state);
        enhancer.OnRecordAction(new LicenseActionContext { ActionType = "test", Timestamp = DateTimeOffset.UtcNow }, state);

        using IServiceScope scope = sp.CreateScope();
        ILicenseGuard guard = scope.ServiceProvider.GetRequiredService<ILicenseGuard>();
        guard.Should().BeOfType<LicenseGuard>();

        ITenantLicenseFeatureGate gate = scope.ServiceProvider.GetRequiredService<ITenantLicenseFeatureGate>();
        gate.HasFeature(FreeTierFeatures.DbQuery).Should().BeTrue();
        gate.HasFeature(FreeTierFeatures.Premium.RuleEngine).Should().BeFalse();

        // Offline mode should NOT register LicenseRefreshHostedService
        IEnumerable<IHostedService> hostedServices = sp.GetServices<IHostedService>();
        hostedServices.Should().NotContain(s => s is LicenseRefreshHostedService);
    }

    [Fact]
    public void AddLicenseProtection_Preserves_Custom_ChainFilePath_And_Configures_Online_HttpClient()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(CreateHostEnvironment());
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:ChainFilePath"] = "custom/chain.log",
                [$"{LicenseConfigs.SectionName}:Online:Endpoint"] = "https://license.example",
                [$"{LicenseConfigs.SectionName}:Online:TimeoutSeconds"] = "0"
            })
            .Build();

        services.AddLicenseProtection(config);
        using ServiceProvider sp = services.BuildServiceProvider();

        sp.GetRequiredService<LicenseConfigs>().ChainFilePath.Should().Be("custom/chain.log");

        IHttpClientFactory factory = sp.GetRequiredService<IHttpClientFactory>();
        HttpClient client = factory.CreateClient("LicenseServer");
        client.BaseAddress.Should().Be(new Uri("https://license.example"));
        client.Timeout.Should().Be(TimeSpan.FromSeconds(30));

        sp.GetServices<IHostedService>().Should().Contain(s => s is LicenseRefreshHostedService);
    }

    [Fact]
    public async Task AddLicenseProtection_Online_ValidateOnline_Covers_Success_HttpError_Exception_And_LocalFallback()
    {
        using TempDir temp = new();

        int responseMode = 0; // 0 = 200 OK payload, 1 = 500 error
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = builder.Build();
        app.MapPost("/validate", () =>
        {
            if (responseMode == 0)
            {
                return Results.Ok(new LicensePayload { LicenseId = "FREE" });
            }

            return Results.StatusCode(500);
        });
        await app.StartAsync();

        string address = GetServerAddress(app);

        try
        {
            string activeLicensePath = Path.Combine(temp.Path, "active.json");
            File.WriteAllText(activeLicensePath, JsonSerializer.Serialize(new LicensePayload
            {
                LicenseId = "LIC-ONLINE-1",
                ServerNonce = "nonce-1"
            }));

            // 1. Success (200 OK) with IMLogFactory registered and TimeoutSeconds > 0
            IMLog<LicenseState> stateLogger = Substitute.For<IMLog<LicenseState>>();
            IMLogFactory logFactory = Substitute.For<IMLogFactory>();
            logFactory.CreateLogger<LicenseState>().Returns(stateLogger);

            LicenseState okState = ResolveOnlineState(address, activeLicensePath, timeoutSeconds: 5, logFactory);
            okState.IsValid.Should().BeTrue();
            okState.Tier.Should().Be(LicenseTier.Free);
            stateLogger.Received().Debug("[License] Online validation successful.");

            // Also verify named HttpClient timeout > 0 branch
            ServiceCollection timeoutServices = new();
            timeoutServices.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
            timeoutServices.AddLicenseProtection(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                    [$"{LicenseConfigs.SectionName}:Online:Endpoint"] = address,
                    [$"{LicenseConfigs.SectionName}:Online:TimeoutSeconds"] = "12"
                })
                .Build());
            using ServiceProvider timeoutSp = timeoutServices.BuildServiceProvider();
            timeoutSp.GetRequiredService<IHttpClientFactory>().CreateClient("LicenseServer")
                .Timeout.Should().Be(TimeSpan.FromSeconds(12));

            // 2. HTTP 500 failure
            responseMode = 1;
            IMLog<LicenseState> warnLogger = Substitute.For<IMLog<LicenseState>>();
            IMLogFactory warnFactory = Substitute.For<IMLogFactory>();
            warnFactory.CreateLogger<LicenseState>().Returns(warnLogger);

            LicenseState errState = ResolveOnlineState(address, activeLicensePath, timeoutSeconds: 0, warnFactory);
            errState.Should().NotBeNull();
            warnLogger.Received().Warn("[License] Online validation failed: {Status}", HttpStatusCode.InternalServerError);

            // 3. No LicenseFilePath
            ResolveOnlineState(address, null, timeoutSeconds: 5, null).Tier.Should().Be(LicenseTier.Free);

            // 4. Non-existent local file (relative path)
            ResolveOnlineState(address, $"missing_{Guid.NewGuid():N}.json", timeoutSeconds: 5, null).Tier.Should().Be(LicenseTier.Free);

            // 5. Local file with FREE LicenseId
            string freePath = Path.Combine(temp.Path, "free.json");
            File.WriteAllText(freePath, JsonSerializer.Serialize(new LicensePayload { LicenseId = "FREE" }));
            ResolveOnlineState(address, freePath, timeoutSeconds: 5, null).Tier.Should().Be(LicenseTier.Free);

            // 6. Local file with null LicenseId
            string nullIdPath = Path.Combine(temp.Path, "nullid.json");
            File.WriteAllText(nullIdPath, JsonSerializer.Serialize(new LicensePayload { LicenseId = null }));
            ResolveOnlineState(address, nullIdPath, timeoutSeconds: 5, null).Tier.Should().Be(LicenseTier.Free);

            // 7. Local file with invalid JSON -> LoadLocalLicense catch
            string badJsonPath = Path.Combine(temp.Path, "bad.json");
            File.WriteAllText(badJsonPath, "{bad json");
            ResolveOnlineState(address, badJsonPath, timeoutSeconds: 5, null).Tier.Should().Be(LicenseTier.Free);
        }
        finally
        {
            await app.StopAsync();
        }

        // 8. Stopped server -> connection refused -> catch Exception in ValidateOnline
        string activeAfterStopPath = Path.Combine(temp.Path, "active2.json");
        File.WriteAllText(activeAfterStopPath, JsonSerializer.Serialize(new LicensePayload { LicenseId = "LIC-ERR" }));
        IMLog<LicenseState> exLogger = Substitute.For<IMLog<LicenseState>>();
        IMLogFactory exFactory = Substitute.For<IMLogFactory>();
        exFactory.CreateLogger<LicenseState>().Returns(exLogger);

        LicenseState exState = ResolveOnlineState(address, activeAfterStopPath, timeoutSeconds: 2, exFactory);
        exState.Should().NotBeNull();
        exLogger.Received().Warn("[License] Online validation error: {Message}. Using cached license.", Arg.Any<string>());
    }

    [Fact]
    public void DefaultLicenseFingerprintProvider_Computes_Deterministic_Fingerprints_For_Both_Scopes()
    {
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ApplicationName.Returns("OrderService");

        string projectOnly1 = ResolveFingerprint(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:FingerprintScope"] = nameof(LicenseFingerprintScope.ProjectOnly),
                [$"{LicenseConfigs.SectionName}:ProjectSeed"] = "seed-A",
                [$"{LicenseConfigs.SectionName}:FingerprintSalt"] = "salt-1"
            },
            env);

        string projectOnly2 = ResolveFingerprint(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:FingerprintScope"] = nameof(LicenseFingerprintScope.ProjectOnly),
                [$"{LicenseConfigs.SectionName}:ProjectSeed"] = "seed-A",
                [$"{LicenseConfigs.SectionName}:FingerprintSalt"] = "salt-1"
            },
            env);

        string projectOnlyDefaults = ResolveFingerprintDirect(
            new LicenseConfigs
            {
                FingerprintScope = LicenseFingerprintScope.ProjectOnly,
                ProjectSeed = null,
                FingerprintSalt = null
            },
            env: null);

        string machineAndProject = ResolveFingerprint(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:FingerprintScope"] = nameof(LicenseFingerprintScope.MachineAndProject),
                [$"{LicenseConfigs.SectionName}:ProjectSeed"] = "seed-A",
                [$"{LicenseConfigs.SectionName}:FingerprintSalt"] = "salt-1"
            },
            env);

        projectOnly1.Should().HaveLength(64);
        projectOnly1.Should().Be(projectOnly2);
        projectOnly1.Should().NotBe(projectOnlyDefaults);
        projectOnly1.Should().NotBe(machineAndProject);
    }

    [Fact]
    public void AssemblyHashCollector_Collects_Muonroi_Assemblies_And_Caches_Result()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddLicenseProtection(new ConfigurationBuilder().Build());
        using ServiceProvider sp = services.BuildServiceProvider();

        IAssemblyHashCollector collector = sp.GetRequiredService<IAssemblyHashCollector>();

        IReadOnlyList<AssemblyManifestEntry> first = collector.Collect();
        IReadOnlyList<AssemblyManifestEntry> second = collector.Collect();

        first.Should().NotBeEmpty();
        first.Should().OnlyContain(e => e.AssemblyName.StartsWith("Muonroi.", StringComparison.Ordinal));
        first.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.Sha256Hash) && !string.IsNullOrWhiteSpace(e.Version));
        first.Should().BeInAscendingOrder(e => e.AssemblyName, StringComparer.Ordinal);
        second.Should().BeSameAs(first);
    }

    [Fact]
    public async Task LicenseConfigurationValidationHostedService_Validates_All_Branches()
    {
        using TempDir temp = new();

        // 1. Offline mode with logger & without proof path -> logs info, StopAsync completes
        (IHostedService offlineSvc, IRecordingLog? offlineLogger) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Offline),
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = ""
            },
            LicenseState.CreateFree(),
            "Development",
            withLogger: true);

        await offlineSvc.StartAsync(CancellationToken.None);
        await offlineSvc.StopAsync(CancellationToken.None);
        offlineLogger!.InfoMessages.Should().Contain("[License] Running in Offline mode.");

        // 2. Offline mode without logger -> no crash
        (IHostedService offlineNoLogger, _) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Offline),
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = "nonexistent.json"
            },
            LicenseState.CreateFree(),
            "Production",
            withLogger: false);
        await offlineNoLogger.StartAsync(CancellationToken.None);

        // 3. Online mode, FallbackToOnlineActivation=false, rooted missing proof -> throws LicenseException
        string missingRootedProof = Path.Combine(temp.Path, "missing-proof.json");
        (IHostedService missingRootedSvc, _) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:FallbackToOnlineActivation"] = "false",
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = missingRootedProof
            },
            LicenseState.CreateFree(),
            "Development",
            withLogger: false);
        Func<Task> actRooted = () => missingRootedSvc.StartAsync(CancellationToken.None);
        await actRooted.Should().ThrowAsync<LicenseException>().WithMessage("*Activation proof file was not found*");

        // 4. Online mode, FallbackToOnlineActivation=false, relative missing proof -> throws LicenseException
        (IHostedService missingRelativeSvc, _) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:FallbackToOnlineActivation"] = "false",
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = $"missing_{Guid.NewGuid():N}.json"
            },
            LicenseState.CreateFree(),
            "Development",
            withLogger: false);
        Func<Task> actRelative = () => missingRelativeSvc.StartAsync(CancellationToken.None);
        await actRelative.Should().ThrowAsync<LicenseException>();

        // 5. Online mode, FallbackToOnlineActivation=false, proof file exists -> succeeds
        string existingProof = Path.Combine(temp.Path, "proof.json");
        File.WriteAllText(existingProof, "{}");
        (IHostedService existingProofSvc, _) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:FallbackToOnlineActivation"] = "false",
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = existingProof
            },
            LicenseState.CreateFree(),
            "Development",
            withLogger: false);
        await existingProofSvc.StartAsync(CancellationToken.None);

        // 6. Online mode, FallbackToOnlineActivation=true, missing proof -> succeeds
        (IHostedService fallbackSvc, _) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:FallbackToOnlineActivation"] = "true",
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = missingRootedProof
            },
            LicenseState.CreateFree(),
            "Production",
            withLogger: false);
        await fallbackSvc.StartAsync(CancellationToken.None);

        // 7. Production + Enterprise with server validation & anti-tampering disabled -> logs both warnings
        LicenseState enterpriseState = new() { IsValid = true, Tier = LicenseTier.Enterprise };
        (IHostedService entWarnSvc, IRecordingLog? entLogger) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = "",
                [$"{LicenseConfigs.SectionName}:EnableServerValidation"] = "false",
                [$"{LicenseConfigs.SectionName}:EnableAntiTampering"] = "false"
            },
            enterpriseState,
            "Production",
            withLogger: true);
        await entWarnSvc.StartAsync(CancellationToken.None);
        entLogger!.WarnMessages.Should().Contain("[License] Enterprise tier is running without server validation.");
        entLogger.WarnMessages.Should().Contain("[License] Enterprise tier is running without anti-tampering protection.");

        // 8. Production + Enterprise without logger -> no crash
        (IHostedService entNoLoggerSvc, _) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = "",
                [$"{LicenseConfigs.SectionName}:EnableServerValidation"] = "false",
                [$"{LicenseConfigs.SectionName}:EnableAntiTampering"] = "false"
            },
            enterpriseState,
            "Production",
            withLogger: false);
        await entNoLoggerSvc.StartAsync(CancellationToken.None);

        // 9. Production + Enterprise with server validation & anti-tampering enabled -> no warnings
        (IHostedService entOkSvc, IRecordingLog? entOkLogger) = ResolveValidationHostedService(
            new Dictionary<string, string?>
            {
                [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
                [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = "",
                [$"{LicenseConfigs.SectionName}:EnableServerValidation"] = "true",
                [$"{LicenseConfigs.SectionName}:EnableAntiTampering"] = "true"
            },
            enterpriseState,
            "Production",
            withLogger: true);
        await entOkSvc.StartAsync(CancellationToken.None);
        entOkLogger!.WarnMessages.Should().BeEmpty();
    }

    private static LicenseState ResolveOnlineState(
        string endpoint,
        string? licenseFilePath,
        int timeoutSeconds,
        IMLogFactory? logFactory)
    {
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(CreateHostEnvironment());
        if (logFactory != null)
        {
            services.AddSingleton(logFactory);
        }

        Dictionary<string, string?> values = new()
        {
            [$"{LicenseConfigs.SectionName}:Mode"] = nameof(LicenseMode.Online),
            [$"{LicenseConfigs.SectionName}:Online:Endpoint"] = endpoint,
            [$"{LicenseConfigs.SectionName}:Online:TimeoutSeconds"] = timeoutSeconds.ToString(),
            [$"{LicenseConfigs.SectionName}:ActivationProofPath"] = ""
        };
        if (licenseFilePath != null)
        {
            values[$"{LicenseConfigs.SectionName}:LicenseFilePath"] = licenseFilePath;
        }

        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        services.AddLicenseProtection(config);

        using ServiceProvider sp = services.BuildServiceProvider();
        return sp.GetRequiredService<LicenseState>();
    }

    private static string ResolveFingerprint(Dictionary<string, string?> values, IHostEnvironment env)
    {
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(env);

        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        services.AddLicenseProtection(config);
        using ServiceProvider sp = services.BuildServiceProvider();
        return sp.GetRequiredService<ILicenseFingerprintProvider>().GetFingerprint();
    }

    private static string ResolveFingerprintDirect(LicenseConfigs configs, IHostEnvironment? env)
    {
        Type providerType = typeof(LicenseGuard).Assembly
            .GetType("Muonroi.Governance.License.DefaultLicenseFingerprintProvider")!;
        ILicenseFingerprintProvider provider = (ILicenseFingerprintProvider)Activator.CreateInstance(
            providerType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            [configs, env],
            null)!;
        return provider.GetFingerprint();
    }

    private static IHostEnvironment CreateHostEnvironment(string environmentName = "Development")
    {
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(environmentName);
        env.ApplicationName.Returns("GovernanceTests");
        env.ContentRootPath.Returns(AppContext.BaseDirectory);
        return env;
    }

    private static (IHostedService Service, IRecordingLog? Logger) ResolveValidationHostedService(
        Dictionary<string, string?> values,
        LicenseState state,
        string environmentName,
        bool withLogger)
    {
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(state);
        services.AddSingleton(CreateHostEnvironment(environmentName));

        IRecordingLog? logger = null;
        if (withLogger)
        {
            Type svcType = typeof(LicenseGuard).Assembly.GetType("Muonroi.Governance.License.LicenseConfigurationValidationHostedService")!;
            Type loggerInterfaceType = typeof(IMLog<>).MakeGenericType(svcType);
            Type recordingType = typeof(RecordingLogger<>).MakeGenericType(svcType);
            object instance = Activator.CreateInstance(recordingType)!;
            services.AddSingleton(loggerInterfaceType, instance);
            logger = (IRecordingLog)instance;
        }

        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        services.AddLicenseProtection(config);
        ServiceProvider sp = services.BuildServiceProvider();
        IHostedService service = sp.GetServices<IHostedService>()
            .Single(s => s.GetType().Name == "LicenseConfigurationValidationHostedService");
        return (service, logger);
    }

    private interface IRecordingLog
    {
        List<string> InfoMessages { get; }
        List<string> WarnMessages { get; }
    }

    private sealed class RecordingLogger<T> : IMLog<T>, IRecordingLog
    {
        public List<string> InfoMessages { get; } = [];
        public List<string> WarnMessages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        public IMLogContextScope BeginProperty(string key, object? value) => Substitute.For<IMLogContextScope>();
        public void Info(string messageTemplate, params object?[] args) => InfoMessages.Add(messageTemplate);
        public void Warn(string messageTemplate, params object?[] args) => WarnMessages.Add(messageTemplate);
        public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
        public void Debug(string messageTemplate, params object?[] args) { }
        public void InfoTrace(string messageTemplate, params object?[] args) { }
        public void InfoContext(string message, object? request = null, object? result = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
        public void ErrorContext(Exception ex, string message, object? request = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
        public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
    }

    private static string GetServerAddress(WebApplication app)
    {
        IServer server = app.Services.GetRequiredService<IServer>();
        IServerAddressesFeature feature = server.Features.Get<IServerAddressesFeature>()!;
        return feature.Addresses.First().TrimEnd('/');
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "muonroi-governance-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
