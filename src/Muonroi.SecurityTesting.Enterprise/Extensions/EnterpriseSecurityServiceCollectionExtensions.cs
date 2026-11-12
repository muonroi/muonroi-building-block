using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Extensions;

/// <summary>
/// Dependency injection registration extensions for the commercial <c>Muonroi.SecurityTesting.Enterprise</c> engine.
/// </summary>
public static class EnterpriseSecurityServiceCollectionExtensions
{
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
            AttachDbContextInterceptorsAndRegistry(services);
            return services;
        }

        services.AddSingleton<EnterpriseSecurityRegistrationMarker>();

        // 1. License gate & persona token minter.
        services.TryAddSingleton<SecurityEnterpriseLicenseGate>();
        services.TryAddSingleton<ISecurityEnterpriseLicenseGate>(static sp => sp.GetRequiredService<SecurityEnterpriseLicenseGate>());
        services.TryAddSingleton<PersonaTokenMinter>();

        // 2. Ambient probe capture & SQL taint interceptor.
        services.TryAddSingleton<SecurityProbeCaptureContext>();
        services.TryAddSingleton<DbCommandTaintInterceptor>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInterceptor, DbCommandTaintInterceptor>(
            static sp => sp.GetRequiredService<DbCommandTaintInterceptor>()));
        services.TryAddSingleton<EfDiagnosticTaintBridge>();

        // 3. Outbound HTTP SSRF spy handler & IHttpClientFactory filter.
        services.TryAddSingleton<SsrfHttpSpyStore>();
        services.TryAddTransient<SsrfHttpSpyHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, SsrfHttpMessageHandlerBuilderFilter>());

        // 4. Sensitive data leak spies (decorating IInterceptedLogWriter & ITraceSessionStore if already registered).
        RegisterSensitiveLeakLogSpy(services);
        RegisterSensitiveLeakTraceStoreSpy(services);

        // 5. Side-effect spies (IMessageRouter<T>, IEventOutboxStore, IBackgroundJobScheduler) & Layer Oracle.
        services.TryAddSingleton<InMemoryMessageRouterSpy>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IMessageRouter<>), typeof(InMemoryMessageRouterSpy<>)));
        RegisterEventOutboxSpy(services);

        services.TryAddSingleton<InMemoryBackgroundJobSpy>();
        services.Replace(ServiceDescriptor.Singleton<IBackgroundJobScheduler>(
            static sp => sp.GetRequiredService<InMemoryBackgroundJobSpy>()));

        services.TryAddSingleton<CausalChainLayerOracle>();

        // 6. Stateful CRUD attack runner, compliance evidence exporter, and Enterprise plugin.
        services.TryAddSingleton<RegisteredDbContextRegistry>();
        AttachDbContextInterceptorsAndRegistry(services);

        services.TryAddSingleton<StatefulCrudAttackRunner>();
        services.TryAddSingleton<SecurityComplianceEvidenceExporter>();
        services.TryAddSingleton<EnterpriseSecuritySuitePlugin>();
        services.TryAddSingleton<ISecuritySuiteEnterprisePlugin>(
            static sp => sp.GetRequiredService<EnterpriseSecuritySuitePlugin>());

        return services;
    }

    private static void RegisterSensitiveLeakLogSpy(IServiceCollection services)
    {
        ServiceDescriptor? existingDescriptor = services.LastOrDefault(static d => d.ServiceType == typeof(IInterceptedLogWriter));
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
            services.TryAddSingleton<SensitiveLeakLogSpy>(static sp =>
                new SensitiveLeakLogSpy(null, sp.GetRequiredService<SecurityProbeCaptureContext>()));
        }

        services.AddSingleton<IInterceptedLogWriter>(static sp => sp.GetRequiredService<SensitiveLeakLogSpy>());
    }

    private static void RegisterSensitiveLeakTraceStoreSpy(IServiceCollection services)
    {
        ServiceDescriptor? existingDescriptor = services.LastOrDefault(static d => d.ServiceType == typeof(ITraceSessionStore));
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
            services.TryAddSingleton<SensitiveLeakTraceStoreSpy>(static sp =>
                new SensitiveLeakTraceStoreSpy(sp.GetRequiredService<SensitiveLeakLogSpy>(), null));
        }

        services.AddSingleton<ITraceSessionStore>(static sp => sp.GetRequiredService<SensitiveLeakTraceStoreSpy>());
    }

    private static void RegisterEventOutboxSpy(IServiceCollection services)
    {
        ServiceDescriptor? existingDescriptor = services.LastOrDefault(static d => d.ServiceType == typeof(IEventOutboxStore));
        if (existingDescriptor is not null && existingDescriptor.Lifetime == ServiceLifetime.Singleton)
        {
            services.Remove(existingDescriptor);
            services.AddSingleton<IEventOutboxStore>(sp =>
            {
                IEventOutboxStore? inner = ResolveDescriptorInstance<IEventOutboxStore>(sp, existingDescriptor);
                return new InMemoryEventOutboxSpy(sp.GetRequiredService<InMemoryMessageRouterSpy>(), inner);
            });
        }
        else if (existingDescriptor is null)
        {
            services.AddSingleton<IEventOutboxStore>(static sp =>
                new InMemoryEventOutboxSpy(sp.GetRequiredService<InMemoryMessageRouterSpy>(), null));
        }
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

            services[i] = DecorateDbContextOptionsDescriptor(descriptor);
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
