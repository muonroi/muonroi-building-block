namespace Muonroi.Logging;

/// <summary>
/// Provides extension methods for registering Muonroi logging services in an <see cref="ILoggingBuilder"/>.
/// </summary>
public static class MLogServiceCollectionExtensions
{
    /// <summary>
    /// Registers Muonroi logging services, including <see cref="IMLogContext"/> and generic <see cref="IMLog{T}"/>.
    /// </summary>
    /// <param name="builder">The <see cref="ILoggingBuilder"/> to configure.</param>
    /// <param name="useAsyncQueue">Optional. Set to false for synchronous testing.</param>
    /// <returns>The same <see cref="ILoggingBuilder"/> instance so that multiple calls can be chained.</returns>
    public static ILoggingBuilder AddMuonroiLogging(this ILoggingBuilder builder, bool useAsyncQueue = true)
    {
        MGuard.NotNull(builder);

        builder.Services.GetOrCreateRegistry().Register(MCapability.Logging);

        builder.Services.AddOptions<MLogMaskingOptions>();
        builder.Services.AddOptions<MLogBoundaryOptions>();
        builder.Services.TryAddSingleton<MSlowCallMonitor>();
        builder.Services.AddOptions<MLogPayloadOptions>();
        builder.Services.TryAddSingleton(sp => new MLogMasker(sp.GetRequiredService<IOptions<MLogMaskingOptions>>().Value));
        builder.Services.TryAddSingleton(sp => new MLogPayloadSerializer(
            sp.GetRequiredService<IOptions<MLogPayloadOptions>>().Value,
            sp.GetRequiredService<MLogMasker>()));

        builder.Services.TryAddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();
        builder.Services.TryAddSingleton<ILogExecutionContextProvider>(NullLogExecutionContextProvider.Instance);
        builder.Services.AddSingleton<IMLogContext, MLogContext>();
        builder.Services.AddSingleton(typeof(IMLog<>), typeof(MLog<>));
        builder.Services.AddSingleton<IMLogFactory, MLogFactory>();
        builder.Services.AddSingleton<ILogScopeFactory, MLogScopeFactory>();
        builder.Services.TryAddSingleton<IMLogScopeFactory>(sp =>
            sp.GetService<ILogScopeFactory>() as IMLogScopeFactory
            ?? new StandaloneLogScopeFactory(
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetRequiredService<MLogMasker>(),
                sp.GetRequiredService<MLogPayloadSerializer>()));
        
        // Register default gap implementations for Argument Resolver and Exception Classifier
        builder.Services.AddSingleton<Muonroi.Logging.Abstractions.IMLogArgumentResolver, MLogArgumentResolver>();
        builder.Services.AddSingleton<Muonroi.Logging.Abstractions.Exceptions.IExceptionClassifier, Muonroi.Logging.Exceptions.DefaultExceptionClassifier>();
        builder.Services.AddSingleton<MLogScopeCaptureProvider>();
        builder.Services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<MLogScopeCaptureProvider>());
        builder.Services.AddSingleton<Muonroi.Logging.Abstractions.IInterceptedLogWriter, InterceptedLogWriter>();
        
        if (useAsyncQueue)
        {
            // Register Queueing
            // TryAdd: an earlier registration (custom capacity or buffer directory) wins.
            builder.Services.TryAddSingleton<Muonroi.Logging.Queueing.IMuonroiLogQueue, Muonroi.Logging.Queueing.MuonroiLogQueue>();
            builder.Services.TryAddSingleton<Muonroi.Logging.Queueing.DiskBufferStore>();
            // Note: Hosted service will be shut down last if it is registered first, but ILoggingBuilder is usually called after standard host setup.
            // We register it here and recommend users call AddMuonroiLogging() early.
            builder.Services.AddHostedService<Muonroi.Logging.Queueing.LogBackgroundProcessor>();
            
            // Register ObjectPool for LogEvent
            builder.Services.AddSingleton<Microsoft.Extensions.ObjectPool.ObjectPoolProvider, Microsoft.Extensions.ObjectPool.DefaultObjectPoolProvider>();
            builder.Services.AddSingleton<Microsoft.Extensions.ObjectPool.ObjectPool<Muonroi.Logging.Abstractions.Models.LogEvent>>(sp =>
            {
                var provider = sp.GetRequiredService<Microsoft.Extensions.ObjectPool.ObjectPoolProvider>();
                return provider.Create(new Muonroi.Logging.Queueing.LogEventPooledObjectPolicy());
            });
        }

        return builder;
    }

    /// <summary>
    /// Adds the Muonroi-owned ECS NDJSON file sink as the required sink: a record counts as delivered (and a disk-spool
    /// file is acked) only once the file holds it; MEL providers (console, Serilog) become observers. Needs the async
    /// queue: call <see cref="AddMuonroiLogging"/> with <c>useAsyncQueue: true</c> first.
    /// </summary>
    /// <param name="builder">The <see cref="ILoggingBuilder"/> to configure.</param>
    /// <param name="configure">Optional file options (directory, prefix, rotation size, retention, service identity).</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="Muonroi.Core.Abstractions.Exceptions.MConfigurationException">The async queue is not registered.</exception>
    public static ILoggingBuilder AddMuonroiEcsFile(this ILoggingBuilder builder, Action<Muonroi.Logging.Ecs.MEcsFileOptions>? configure = null)
    {
        MGuard.NotNull(builder);
        bool asyncQueue = builder.Services.Any(d =>
            d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
            d.ImplementationType == typeof(Muonroi.Logging.Queueing.LogBackgroundProcessor));
        // Fail loud: in sync mode nothing would ever reach the file.
        MGuard.Configured(asyncQueue, "AddMuonroiEcsFile needs AddMuonroiLogging(useAsyncQueue: true) to be called first.", "Logging:EcsFile");

        OptionsBuilder<Muonroi.Logging.Ecs.MEcsFileOptions> options = builder.Services.AddOptions<Muonroi.Logging.Ecs.MEcsFileOptions>();
        if (configure != null)
        {
            options.Configure(configure);
        }

        builder.Services.TryAddSingleton(sp => new Muonroi.Logging.Ecs.MEcsFileSink(
            sp.GetRequiredService<IOptions<Muonroi.Logging.Ecs.MEcsFileOptions>>().Value,
            sp.GetRequiredService<Muonroi.Logging.Masking.MLogMasker>()));
        builder.Services.TryAddSingleton<Muonroi.Logging.Queueing.IMLogRequiredSink>(sp => sp.GetRequiredService<Muonroi.Logging.Ecs.MEcsFileSink>());
        return builder;
    }
}
