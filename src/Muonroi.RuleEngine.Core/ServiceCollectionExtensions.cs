namespace Muonroi.RuleEngine.Core;

/// <summary>
/// Dependency injection helpers for the rule engine.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Registers the rule orchestrator.</summary>
    public static IServiceCollection AddRuleEngine(this IServiceCollection services, Action<MRuleEngineOptions>? configure = null)
    {
        services.AddScoped(typeof(RuleOrchestrator<>));
        services.AddScoped(typeof(IRuleFactory<>), typeof(DefaultRuleFactory<>));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUiEngineManifestContributor, RuleFlowManifestContributor>());
        // Singleton so idempotency keys dedupe across requests/scopes.
        // TryAdd: a host-registered shared store (DB/Redis) wins.
        services.TryAddSingleton<IRuleIdempotencyStore, InMemoryRuleIdempotencyStore>();
        services.AddOptions<MRuleEngineOptions>();
        if (configure != null)
        {
            services.Configure(configure);
        }
        return services;
    }

    /// <summary>
    /// Registers a context-specific rule engine pipeline with runtime mode routing support.
    /// </summary>
    public static MRuleEngineBuilder<TContext> AddMRuleEngine<TContext>(
        this IServiceCollection services,
        Action<MRuleEngineOptions>? configure = null)
    {
        services.GetOrCreateRegistry().Register(MCapability.RuleEngine);
        services.AddLogging();
        services.AddRuleEngine(configure);

        services.AddScoped<IMRuleExecutionRouter<TContext>, MRuleExecutionRouter<TContext>>();
        services.AddScoped<IMRuleWorkflowRunner<TContext>, MRuleWorkflowRunner<TContext>>();
        return new MRuleEngineBuilder<TContext>(services);
    }

    /// <summary>
    /// Configures workflow execution options for typed workflow runner.
    /// </summary>
    public static IServiceCollection ConfigureRuleWorkflow(
        this IServiceCollection services,
        Action<MRuleWorkflowOptions> configure)
    {
        services.Configure(configure);
        return services;
    }

    /// <summary>
    /// Unified API alias for registering a typed rule engine pipeline.
    /// </summary>
    public static MRuleEngineBuilder<TContext> AddRuleEngine<TContext>(
        this IServiceCollection services,
        Action<MRuleEngineOptions>? configure = null)
    {
        return services.AddMRuleEngine<TContext>(configure);
    }

    /// <summary>
    /// Legacy alias kept for backward compatibility.
    /// </summary>
    [Obsolete("Use AddRuleEngine<TContext>(...) or AddMRuleEngine<TContext>(...) instead.")]
    public static MRuleEngineBuilder<TContext> AddRuleOrchestrator<TContext>(
        this IServiceCollection services,
        Action<MRuleEngineOptions>? configure = null)
    {
        return services.AddMRuleEngine<TContext>(configure);
    }

    /// <summary>Scans assemblies and registers rules and hook handlers.</summary>
    public static IServiceCollection AddRulesFromAssemblies(this IServiceCollection services,
        params Assembly[] assemblies)
    {
        MGuard.NotNull(services);
        MGuard.NotNull(assemblies);

        HashSet<string> keys = [];

        foreach (Assembly assembly in assemblies.Where(a => a is not null).Distinct())
        {
            foreach (Type type in GetLoadableTypes(assembly))
            {
                if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition || type.ContainsGenericParameters)
                {
                    continue;
                }

                Type[] interfaces = type.GetInterfaces();
                if (!interfaces.Any(IsRuleOrHookInterface))
                {
                    continue;
                }

                foreach (Type iface in interfaces)
                {
                    if (iface.IsGenericTypeDefinition
                        || iface == typeof(IDisposable)
                        || iface == typeof(IAsyncDisposable))
                    {
                        continue;
                    }

                    services.AddScoped(iface, type);
                }

                foreach (RuleGroupAttribute group in type.GetCustomAttributes<RuleGroupAttribute>())
                {
                    keys.Add(group.Key);
                    RegisterKeyed(type, interfaces, group.Key);
                }

                foreach (TenantRuleGroupAttribute group in type.GetCustomAttributes<TenantRuleGroupAttribute>())
                {
                    keys.Add(group.Key);
                    RegisterKeyed(type, interfaces, group.Key);
                }
            }
        }

        foreach (string key in keys)
        {
            services.AddKeyedScoped(typeof(RuleOrchestrator<>), key, typeof(RuleOrchestrator<>));
        }

        return services;

        void RegisterKeyed(Type type, Type[] interfaces, string key)
        {
            foreach (Type iface in interfaces)
            {
                if (IsRuleOrHookInterface(iface))
                {
                    services.AddKeyedScoped(iface, key, type);
                }
            }
        }
    }

    private static bool IsRuleOrHookInterface(Type iface)
    {
        if (!iface.IsGenericType)
        {
            return false;
        }

        Type def = iface.GetGenericTypeDefinition();
        return def == typeof(IRule<>) || def == typeof(IHookHandler<>);
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // Partial type loading recovery: return all types that loaded successfully from the assembly.
            return ex.Types.OfType<Type>();
        }
    }
}
