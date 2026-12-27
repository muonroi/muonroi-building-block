using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Enterprise.Extensions;

/// <summary>
/// Dependency injection registration extensions for the commercial <c>Muonroi.SecurityTesting.Enterprise</c> engine.
/// </summary>
public static class EnterpriseSecurityServiceCollectionExtensions
{
    private static readonly ConditionalWeakTable<ServiceDescriptor, object> DecoratedDescriptors = new();
    private static readonly object DecoratedSentinel = new();

    private static readonly Func<IServiceProvider, object> ResolveSensitiveLeakLogSpyFactory =
        static sp => sp.GetRequiredService<SensitiveLeakLogSpy>();

    private static readonly Func<IServiceProvider, object> ResolveSensitiveLeakTraceStoreSpyFactory =
        static sp => sp.GetRequiredService<SensitiveLeakTraceStoreSpy>();

    private static readonly Func<IServiceProvider, object> ResolveBackgroundJobSpyFactory =
        static sp => sp.GetRequiredService<InMemoryBackgroundJobSpy>();

    private static readonly Func<IServiceProvider, object> ResolveFallbackEventOutboxSpyFactory =
        static sp => new InMemoryEventOutboxSpy(sp.GetRequiredService<InMemoryMessageRouterSpy>(), null);

    /// <summary>
    /// Registers the commercial <see cref="ISecuritySuiteEnterprisePlugin"/>, <see cref="SecurityEnterpriseLicenseGate"/>,
    /// <see cref="PersonaTokenMinter"/>, all IAST spies and interceptors (<see cref="DbCommandTaintInterceptor"/>,
    /// <see cref="SsrfHttpSpyHandler"/>, <see cref="SensitiveLeakLogSpy"/>, <see cref="InMemoryMessageRouterSpy"/>,
    /// <see cref="InMemoryBackgroundJobSpy"/>), and <see cref="SecurityComplianceEvidenceExporter"/> idempotently.
    /// </summary>
    /// <param name="services">The target <see cref="IServiceCollection"/>.</param>
    /// <param name="configure">Optional delegate configuring <see cref="EnterpriseSecurityAuditOptions"/>.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    public static IServiceCollection AddMuonroiSecurityTestingEnterprise(
        this IServiceCollection services,
        Action<EnterpriseSecurityAuditOptions>? configure = null)
    {
        MGuard.NotNull(services);

        _ = services.AddOptions<EnterpriseSecurityAuditOptions>();
        if (configure is not null)
        {
            _ = services.Configure(configure);
        }

        if (services.Any(static d => d.ServiceType == typeof(EnterpriseSecurityRegistrationMarker)))
        {
            ReconcileEnterpriseSpiesAndInterceptors(services);
            return services;
        }

        services.AddSingleton<EnterpriseSecurityRegistrationMarker>();

        // 1. License gate & persona token minter.
        // Resolve scoped ILicenseGuard safely via IServiceScopeFactory so ASP.NET Core Development hosts
        // with ValidateScopes=true never fail DI container construction when AddLicenseProtection() registers ILicenseGuard as Scoped.
        services.TryAddSingleton<SecurityEnterpriseLicenseGate>(static sp =>
            new SecurityEnterpriseLicenseGate(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetService<IMLog<SecurityEnterpriseLicenseGate>>()));
        services.TryAddSingleton<ISecurityEnterpriseLicenseGate>(static sp => sp.GetRequiredService<SecurityEnterpriseLicenseGate>());
        services.TryAddSingleton<PersonaTokenMinter>();
        services.TryAddSingleton<ISecurityAuthAdapter>(static sp =>
            sp.GetService<IOptions<EnterpriseSecurityAuditOptions>>()?.Value?.AuthAdapter
            ?? (ISecurityAuthAdapter)sp.GetRequiredService<PersonaTokenMinter>());

        // 2. Ambient probe capture & SQL taint interceptor.
        // Wave 15: merge passive log/audit table patterns from Enterprise + OSS options so the
        // probe-capture oracle excludes the same journaling tables as every other oracle.
        services.TryAddSingleton(static sp =>
        {
            EnterpriseSecurityAuditOptions enterpriseOptions =
                sp.GetService<IOptions<EnterpriseSecurityAuditOptions>>()?.Value
                ?? new EnterpriseSecurityAuditOptions();
            MuonroiSecurityTestOptions? ossOptions = sp.GetService<MuonroiSecurityTestOptions>();
            return new SecurityProbeCaptureContext(
                additionalPassiveWriteTablePatterns:
                [
                    .. enterpriseOptions.AdditionalPassiveWriteTablePatterns,
                    .. ossOptions?.AdditionalPassiveWriteTablePatterns ?? []
                ],
                substantiveWriteTableNames:
                [
                    .. enterpriseOptions.SubstantiveWriteTableNames,
                    .. ossOptions?.SubstantiveWriteTableNames ?? []
                ],
                serviceProvider: sp);
        });
        services.TryAddSingleton<DbCommandTaintInterceptor>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInterceptor, DbCommandTaintInterceptor>(
            static sp => sp.GetRequiredService<DbCommandTaintInterceptor>()));
        services.TryAddSingleton<EfDiagnosticTaintBridge>();

        // 3. Outbound HTTP SSRF spy store & handler + probe correlation propagation middleware across TestServer boundary.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.AspNetCore.Hosting.IStartupFilter, Muonroi.SecurityTesting.Simulation.SecurityProbeCorrelationStartupFilter>());
        services.TryAddSingleton<SsrfHttpSpyStore>();
        services.TryAddTransient<SsrfHttpSpyHandler>();

        // 4. Side-effect spy singletons & Layer Oracle.
        services.TryAddSingleton<InMemoryMessageRouterSpy>();
        services.TryAddSingleton<InMemoryBackgroundJobSpy>();
        services.TryAddSingleton<CausalChainLayerOracle>();

        // 5. Reconcile active HTTP filter, log/trace decorators, message/job spies, and DbContext interceptors.
        services.TryAddSingleton<RegisteredDbContextRegistry>();
        ReconcileEnterpriseSpiesAndInterceptors(services);

        // 5b. Register Enterprise second-order taint sink monitors (SQLi & Log taint -> MSEC308).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecondOrderTaintSinkMonitor, EnterpriseSqlSecondOrderSinkMonitor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecondOrderTaintSinkMonitor, EnterpriseLogSecondOrderSinkMonitor>());

        // 6. Stateful CRUD attack runner, built-in EF Core dummy entity seeder, business-logic attack packs, extended IAST sink probes, compliance evidence exporter, and Enterprise plugin.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecurityDataSeeder, AutoEntityDatabaseSeeder>());
        services.TryAddSingleton<StatefulCrudAttackRunner>();
        services.TryAddSingleton<ConcurrencyRaceConditionPack>();
        services.TryAddSingleton<PrivilegeEscalationAndImpersonationPack>();
        services.TryAddSingleton<WorkflowStateMachineSkippingPack>();
        services.TryAddSingleton<ExpressionAndTemplateInjectionProbe>();
        services.TryAddSingleton<FileUploadPathTraversalProbe>();
        services.TryAddSingleton<PdfAndHtmlRenderingSsrfProbe>();
        services.TryAddSingleton<SecurityComplianceEvidenceExporter>();
        services.TryAddSingleton<EnterpriseSecuritySuitePlugin>();
        services.TryAddSingleton<ISecuritySuiteEnterprisePlugin>(
            static sp => sp.GetRequiredService<EnterpriseSecuritySuitePlugin>());

        return services;
    }

    private static void ReconcileEnterpriseSpiesAndInterceptors(IServiceCollection services)
    {
        EnsureSsrfHttpFilterActive(services);
        EnsureSensitiveLeakLogSpyActive(services);
        EnsureSensitiveLeakTraceStoreSpyActive(services);
        EnsureMessageRouterSpyActive(services);
        EnsureEventOutboxSpyActive(services);
        EnsureBackgroundJobSpyActive(services);
        EnsurePersonaRefreshTokenValidatorActive(services);
        AttachDbContextInterceptorsAndRegistry(services);
    }

    private static void EnsurePersonaRefreshTokenValidatorActive(IServiceCollection services)
    {
        ServiceDescriptor? existing = services.LastOrDefault(static d => d.ServiceType == typeof(IRefreshTokenValidator));
        if (existing is null || existing.ImplementationType == typeof(PersonaAwareRefreshTokenValidator))
        {
            return;
        }

        if (DecoratedDescriptors.TryGetValue(existing, out _))
        {
            return;
        }

        DecoratedDescriptors.Add(existing, DecoratedSentinel);
        services.Remove(existing);
        ServiceDescriptor wrapped = new(
            typeof(IRefreshTokenValidator),
            sp =>
            {
                IRefreshTokenValidator? inner = ResolveDescriptorInstance<IRefreshTokenValidator>(sp, existing);
                IConfiguration configuration = sp.GetRequiredService<IConfiguration>();
                IMLog<PersonaAwareRefreshTokenValidator>? logger = sp.GetService<IMLog<PersonaAwareRefreshTokenValidator>>();
                return new PersonaAwareRefreshTokenValidator(inner, sp, configuration, logger);
            },
            existing.Lifetime);
        DecoratedDescriptors.Add(wrapped, DecoratedSentinel);
        services.Add(wrapped);
    }

    private static void EnsureSsrfHttpFilterActive(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (d.ServiceType == typeof(IHttpMessageHandlerBuilderFilter)
                && d.ImplementationType == typeof(SandboxHttpMessageHandlerBuilderFilter))
            {
                services.RemoveAt(i);
            }
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, SsrfHttpMessageHandlerBuilderFilter>());
    }

    private static void EnsureSensitiveLeakLogSpyActive(IServiceCollection services)
    {
        ServiceDescriptor? tail = services.LastOrDefault(static d => d.ServiceType == typeof(IInterceptedLogWriter));
        if (tail is not null && ReferenceEquals(tail.ImplementationFactory, ResolveSensitiveLeakLogSpyFactory))
        {
            return;
        }

        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(IInterceptedLogWriter)
                && ReferenceEquals(services[i].ImplementationFactory, ResolveSensitiveLeakLogSpyFactory))
            {
                services.RemoveAt(i);
            }
        }

        ServiceDescriptor? existingDescriptor = services.LastOrDefault(static d => d.ServiceType == typeof(IInterceptedLogWriter));
        services.RemoveAll<SensitiveLeakLogSpy>();
        if (existingDescriptor is not null)
        {
            services.Remove(existingDescriptor);
            services.AddSingleton<SensitiveLeakLogSpy>(sp =>
            {
                IInterceptedLogWriter? inner = ResolveDescriptorInstance<IInterceptedLogWriter>(sp, existingDescriptor);
                return new SensitiveLeakLogSpy(inner, sp.GetRequiredService<SecurityProbeCaptureContext>());
            });
        }
        else
        {
            services.AddSingleton<SensitiveLeakLogSpy>(static sp =>
                new SensitiveLeakLogSpy(null, sp.GetRequiredService<SecurityProbeCaptureContext>()));
        }

        services.Add(ServiceDescriptor.Singleton(typeof(IInterceptedLogWriter), ResolveSensitiveLeakLogSpyFactory));
    }

    private static void EnsureSensitiveLeakTraceStoreSpyActive(IServiceCollection services)
    {
        ServiceDescriptor? tail = services.LastOrDefault(static d => d.ServiceType == typeof(ITraceSessionStore));
        if (tail is not null && ReferenceEquals(tail.ImplementationFactory, ResolveSensitiveLeakTraceStoreSpyFactory))
        {
            return;
        }

        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(ITraceSessionStore)
                && ReferenceEquals(services[i].ImplementationFactory, ResolveSensitiveLeakTraceStoreSpyFactory))
            {
                services.RemoveAt(i);
            }
        }

        ServiceDescriptor? existingDescriptor = services.LastOrDefault(static d => d.ServiceType == typeof(ITraceSessionStore));
        services.RemoveAll<SensitiveLeakTraceStoreSpy>();
        if (existingDescriptor is not null)
        {
            services.Remove(existingDescriptor);
            services.AddSingleton<SensitiveLeakTraceStoreSpy>(sp =>
            {
                ITraceSessionStore? inner = ResolveDescriptorInstance<ITraceSessionStore>(sp, existingDescriptor);
                return new SensitiveLeakTraceStoreSpy(sp.GetRequiredService<SensitiveLeakLogSpy>(), inner);
            });
        }
        else
        {
            services.AddSingleton<SensitiveLeakTraceStoreSpy>(static sp =>
                new SensitiveLeakTraceStoreSpy(sp.GetRequiredService<SensitiveLeakLogSpy>(), null));
        }

        services.Add(ServiceDescriptor.Singleton(typeof(ITraceSessionStore), ResolveSensitiveLeakTraceStoreSpyFactory));
    }

    private static void EnsureMessageRouterSpyActive(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (d.ServiceType == typeof(IMessageRouter<>)
                && d.ImplementationType == typeof(SandboxMessageRouterSpy<>))
            {
                services.RemoveAt(i);
            }
        }

        services.TryAddSingleton<InMemoryMessageRouterSpy>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IMessageRouter<>), typeof(InMemoryMessageRouterSpy<>)));
    }

    private static void EnsureEventOutboxSpyActive(IServiceCollection services)
    {
        ServiceDescriptor? existingDescriptor = services.LastOrDefault(static d => d.ServiceType == typeof(IEventOutboxStore));
        if (existingDescriptor is not null)
        {
            if (ReferenceEquals(existingDescriptor.ImplementationFactory, ResolveFallbackEventOutboxSpyFactory)
                || DecoratedDescriptors.TryGetValue(existingDescriptor, out _))
            {
                return;
            }

            if (existingDescriptor.Lifetime == ServiceLifetime.Singleton)
            {
                services.Remove(existingDescriptor);
                ServiceDescriptor decorated = ServiceDescriptor.Singleton<IEventOutboxStore>(sp =>
                {
                    IEventOutboxStore? inner = ResolveDescriptorInstance<IEventOutboxStore>(sp, existingDescriptor);
                    return new InMemoryEventOutboxSpy(sp.GetRequiredService<InMemoryMessageRouterSpy>(), inner);
                });
                DecoratedDescriptors.AddOrUpdate(decorated, DecoratedSentinel);
                services.Add(decorated);
            }
        }
        else
        {
            services.Add(ServiceDescriptor.Singleton(typeof(IEventOutboxStore), ResolveFallbackEventOutboxSpyFactory));
        }
    }

    private static void EnsureBackgroundJobSpyActive(IServiceCollection services)
    {
        services.TryAddSingleton<InMemoryBackgroundJobSpy>();
        ServiceDescriptor? tail = services.LastOrDefault(static d => d.ServiceType == typeof(IBackgroundJobScheduler));
        if (tail is not null && ReferenceEquals(tail.ImplementationFactory, ResolveBackgroundJobSpyFactory))
        {
            return;
        }

        services.RemoveAll<IBackgroundJobScheduler>();
        services.Add(ServiceDescriptor.Singleton(typeof(IBackgroundJobScheduler), ResolveBackgroundJobSpyFactory));
    }

    private static void AttachDbContextInterceptorsAndRegistry(IServiceCollection services)
    {
        RegisteredDbContextRegistry? existingRegistry = services
            .Where(static d => d.ServiceType == typeof(RegisteredDbContextRegistry) && d.ImplementationInstance is RegisteredDbContextRegistry)
            .Select(static d => d.ImplementationInstance as RegisteredDbContextRegistry)
            .FirstOrDefault();

        if (existingRegistry is null)
        {
            existingRegistry = new RegisteredDbContextRegistry();
            services.Replace(ServiceDescriptor.Singleton(existingRegistry));
        }

        for (int i = 0; i < services.Count; i++)
        {
            ServiceDescriptor descriptor = services[i];
            if (typeof(DbContext).IsAssignableFrom(descriptor.ServiceType) && !descriptor.ServiceType.IsAbstract)
            {
                existingRegistry.Register(descriptor.ServiceType);
                continue;
            }

            if (!descriptor.ServiceType.IsGenericType ||
                descriptor.ServiceType.GetGenericTypeDefinition() != typeof(DbContextOptions<>))
            {
                continue;
            }

            Type contextType = descriptor.ServiceType.GetGenericArguments()[0];
            existingRegistry.Register(contextType);

            if (!DecoratedDescriptors.TryGetValue(descriptor, out _))
            {
                ServiceDescriptor decorated = DecorateDbContextOptionsDescriptor(descriptor);
                DecoratedDescriptors.AddOrUpdate(decorated, DecoratedSentinel);
                services[i] = decorated;
            }
        }
    }

    private static ServiceDescriptor DecorateDbContextOptionsDescriptor(ServiceDescriptor original)
    {
        return ServiceDescriptor.Describe(
            original.ServiceType,
            sp =>
            {
                // Ensure global EF DiagnosticListener bridge is also instantiated once per container.
                _ = sp.GetService<EfDiagnosticTaintBridge>();

                object? resolved = ResolveDescriptorObject(sp, original);
                if (resolved is DbContextOptions dbOptions)
                {
                    DbCommandTaintInterceptor interceptor = sp.GetRequiredService<DbCommandTaintInterceptor>();
                    CoreOptionsExtension coreExt = dbOptions.FindExtension<CoreOptionsExtension>() ?? new CoreOptionsExtension();
                    bool alreadyAdded = coreExt.Interceptors?.Contains(interceptor) == true;
                    if (!alreadyAdded)
                    {
                        CoreOptionsExtension updatedExt = coreExt.WithInterceptors([interceptor]);
                        return dbOptions.WithExtension(updatedExt);
                    }
                }

                return MGuard.NotNull(resolved);
            },
            original.Lifetime);
    }

    private static TService? ResolveDescriptorInstance<TService>(IServiceProvider sp, ServiceDescriptor descriptor)
        where TService : class
    {
        return ResolveDescriptorObject(sp, descriptor) as TService;
    }

    private static object? ResolveDescriptorObject(IServiceProvider sp, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is not null)
        {
            return descriptor.ImplementationInstance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return descriptor.ImplementationFactory(sp);
        }

        if (descriptor.ImplementationType is not null)
        {
            return ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType);
        }

        return null;
    }

    private sealed class EnterpriseSecurityRegistrationMarker;
}
