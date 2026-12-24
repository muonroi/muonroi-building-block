namespace Muonroi.Logging;

/// <summary>
/// Provides standalone extension methods for registering the zero-dependency Muonroi logging engine
/// (PII masking, bounded payload serialization, ambient scopes, async priority channel queueing, and ECS NDJSON file sink)
/// without depending on <c>Muonroi.Core.Abstractions</c>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone zero-dependency Muonroi.Logging.Core uses standard .NET guards and exceptions.")]
public static class StandaloneLoggingExtensions
{
    /// <summary>
    /// Registers standalone Muonroi logging services, including PII masking, bounded payload serialization,
    /// <see cref="IMLogContext"/>, <see cref="IMLogScopeFactory"/>, <see cref="IMLog{T}"/> (<see cref="StandaloneMLog{T}"/>),
    /// <see cref="IMLogFactory"/>, and optionally the async priority channel queue and background processor.
    /// </summary>
    /// <param name="builder">The <see cref="ILoggingBuilder"/> to configure.</param>
    /// <param name="useAsyncQueue">Whether to enable the bounded async priority channel queue and disk spool. Set to <see langword="false"/> for synchronous logging or unit tests.</param>
    /// <returns>The same <see cref="ILoggingBuilder"/> instance for chaining.</returns>
    public static ILoggingBuilder AddMuonroiStandaloneLogging(this ILoggingBuilder builder, bool useAsyncQueue = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddOptions<MLogMaskingOptions>();
        builder.Services.AddOptions<MLogBoundaryOptions>();
        builder.Services.AddOptions<MLogPayloadOptions>();

        builder.Services.TryAddSingleton<MSlowCallMonitor>();
        builder.Services.TryAddSingleton(sp => new MLogMasker(sp.GetRequiredService<IOptions<MLogMaskingOptions>>().Value));
        builder.Services.TryAddSingleton(sp => new MLogPayloadSerializer(
            sp.GetRequiredService<IOptions<MLogPayloadOptions>>().Value,
            sp.GetRequiredService<MLogMasker>()));

        builder.Services.TryAddSingleton<ILogExecutionContextProvider>(NullLogExecutionContextProvider.Instance);
        builder.Services.TryAddSingleton<IMLogContext, MLogContext>();
        builder.Services.TryAddSingleton<IMLogScopeFactory, StandaloneLogScopeFactory>();
        builder.Services.TryAddSingleton(typeof(IMLog<>), typeof(StandaloneMLog<>));
        builder.Services.TryAddSingleton<IMLogFactory, StandaloneMLogFactory>();
        builder.Services.TryAddSingleton<IMLogArgumentResolver, MLogArgumentResolver>();

        if (!builder.Services.Any(d => d.ServiceType == typeof(MLogScopeCaptureProvider)))
        {
            builder.Services.AddSingleton<MLogScopeCaptureProvider>();
            builder.Services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<MLogScopeCaptureProvider>());
        }

        builder.Services.TryAddSingleton<IInterceptedLogWriter, InterceptedLogWriter>();

        if (useAsyncQueue)
        {
            builder.Services.TryAddSingleton<IMuonroiLogQueue, MuonroiLogQueue>();
            builder.Services.TryAddSingleton<DiskBufferStore>();
            builder.Services.AddHostedService<LogBackgroundProcessor>();

            builder.Services.TryAddSingleton<ObjectPoolProvider, DefaultObjectPoolProvider>();
            builder.Services.TryAddSingleton<ObjectPool<LogEvent>>(sp =>
            {
                ObjectPoolProvider provider = sp.GetRequiredService<ObjectPoolProvider>();
                return provider.Create(new LogEventPooledObjectPolicy());
            });
        }

        return builder;
    }

    /// <summary>
    /// Adds the standalone Muonroi ECS NDJSON rotating file sink as the required delivery sink.
    /// Requires <see cref="AddMuonroiStandaloneLogging"/> to be called first with <c>useAsyncQueue: true</c>.
    /// </summary>
    /// <param name="builder">The <see cref="ILoggingBuilder"/> to configure.</param>
    /// <param name="configure">Optional file options (directory, prefix, rotation size, retention, service identity).</param>
    /// <returns>The same <see cref="ILoggingBuilder"/> instance for chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the async queue has not been registered.</exception>
    public static ILoggingBuilder AddMuonroiStandaloneEcsFile(this ILoggingBuilder builder, Action<MEcsFileOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        bool asyncQueue = builder.Services.Any(d =>
            d.ServiceType == typeof(IHostedService) &&
            d.ImplementationType == typeof(LogBackgroundProcessor));

        if (!asyncQueue)
        {
            throw new InvalidOperationException(
                "AddMuonroiStandaloneEcsFile needs AddMuonroiStandaloneLogging(useAsyncQueue: true) to be called first.");
        }

        OptionsBuilder<MEcsFileOptions> options = builder.Services.AddOptions<MEcsFileOptions>();
        if (configure != null)
        {
            options.Configure(configure);
        }

        builder.Services.TryAddSingleton(sp => new MEcsFileSink(
            sp.GetRequiredService<IOptions<MEcsFileOptions>>().Value,
            sp.GetRequiredService<MLogMasker>()));
        builder.Services.TryAddSingleton<IMLogRequiredSink>(sp => sp.GetRequiredService<MEcsFileSink>());
        return builder;
    }
}
