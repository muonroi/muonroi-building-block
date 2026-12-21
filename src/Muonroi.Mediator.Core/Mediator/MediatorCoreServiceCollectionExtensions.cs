namespace Muonroi.Mediator.Mediator;

/// <summary>
/// Configuration options for standalone <see cref="MediatorCoreServiceCollectionExtensions.AddMediatorCore"/> registration.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
public sealed class MediatorCoreOptions
{
    /// <summary>
    /// Gets or sets the default notification dispatch strategy. Defaults to <see cref="MNotificationStrategy.Sequential"/>.
    /// </summary>
    public MNotificationStrategy DefaultNotificationStrategy { get; set; } = MNotificationStrategy.Sequential;

    /// <summary>
    /// Gets or sets the assemblies to scan for handlers, pre-processors, post-processors, and exception handlers.
    /// Leave empty when using <c>Muonroi.Mediator.SourceGenerators</c> (<c>AddGeneratedMediator()</c>) in NativeAOT apps.
    /// </summary>
    public Assembly[] Assemblies { get; set; } = [];

    /// <summary>
    /// Gets the list of open-generic pipeline behavior types to register in DI registration order.
    /// </summary>
    public IList<Type> Behaviors { get; } = [];

    /// <summary>
    /// Adds a pipeline behavior type to <see cref="Behaviors"/> if not already present.
    /// </summary>
    /// <param name="behaviorType">The pipeline behavior type (typically open-generic <c>IPipelineBehavior&lt;,&gt;</c>).</param>
    /// <returns>The current <see cref="MediatorCoreOptions"/> instance for chaining.</returns>
    public MediatorCoreOptions AddBehavior(Type behaviorType)
    {
        ArgumentNullException.ThrowIfNull(behaviorType);
        if (!Behaviors.Contains(behaviorType))
        {
            Behaviors.Add(behaviorType);
        }

        return this;
    }

    /// <summary>
    /// Adds a pipeline behavior type to <see cref="Behaviors"/> if not already present.
    /// </summary>
    /// <typeparam name="TBehavior">The pipeline behavior type.</typeparam>
    /// <returns>The current <see cref="MediatorCoreOptions"/> instance for chaining.</returns>
    public MediatorCoreOptions AddBehavior<TBehavior>()
    {
        return AddBehavior(typeof(TBehavior));
    }
}

/// <summary>
/// Standalone dependency injection registration helpers for <c>Muonroi.Mediator.Core</c>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Mediator.Core uses standard .NET guards.")]
public static class MediatorCoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the standalone zero-dependency <see cref="IMediator"/> core services
    /// (<see cref="MMediator"/>, <see cref="ServiceFactory"/>, <see cref="IRequestContextBag"/>),
    /// optional assembly-scanned handlers, and configured pipeline behaviors.
    /// </summary>
    /// <param name="services">The target service collection.</param>
    /// <param name="configure">Optional configuration callback for <see cref="MediatorCoreOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddMediatorCore(
        this IServiceCollection services,
        Action<MediatorCoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        MediatorCoreOptions options = new();
        configure?.Invoke(options);

        services.AddScoped<IMediator, MMediator>();
        services.AddScoped(sp => new ServiceFactory(sp.GetService));
        services.AddScoped<IRequestContextBag, MRequestContextBag>();

        if (options.Assemblies is { Length: > 0 })
        {
            ScanAssemblies(services, options.Assemblies);
        }

        foreach (Type behaviorType in options.Behaviors)
        {
            RegisterBehavior(services, behaviorType);
        }

        return services;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Assembly scanning is opt-in via MediatorCoreOptions.Assemblies; NativeAOT consumers use AddGeneratedMediator().")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Assembly scanning registers discovered handler types when reflection scanning is opted into.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Assembly scanning registers discovered handler types when reflection scanning is opted into.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Assembly scanning inspects implemented interfaces when reflection scanning is opted into; NativeAOT uses AddGeneratedMediator().")]
    private static void ScanAssemblies(IServiceCollection services, Assembly[] assemblies)
    {
        foreach (Assembly assembly in assemblies)
        {
            foreach (TypeInfo type in assembly.DefinedTypes)
            {
                if (type.IsAbstract || type.IsInterface) continue;

                foreach (Type iface in type.ImplementedInterfaces)
                {
                    if (!iface.IsGenericType) continue;
                    Type def = iface.GetGenericTypeDefinition();

                    if (def == typeof(IRequestHandler<,>) ||
                        def == typeof(INotificationHandler<>) ||
                        def == typeof(IStreamRequestHandler<,>) ||
                        def == typeof(IRequestPreProcessor<>) ||
                        def == typeof(IRequestPostProcessor<,>) ||
                        def == typeof(IRequestExceptionHandler<,,>))
                    {
                        if (type.IsGenericTypeDefinition &&
                            type.GetGenericArguments().Length != def.GetGenericArguments().Length)
                        {
                            continue;
                        }

                        services.AddTransient(type.IsGenericTypeDefinition ? def : iface, type.AsType());
                    }
                }
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Behavior types supplied to MediatorCoreOptions.Behaviors are explicitly retained by caller.")]
    private static void RegisterBehavior(IServiceCollection services, Type behaviorType)
    {
        services.AddTransient(typeof(IPipelineBehavior<,>), behaviorType);
    }
}
