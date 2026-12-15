using Microsoft.Extensions.Options;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;

namespace Muonroi.Observability.Logging;

/// <summary>
/// Configures Serilog sinks and enrichers for the host.
/// </summary>
public static class MSerilogAction
{
    /// <summary>
    /// Applies Serilog configuration and optional console logging. Set <c>Serilog:File:Format</c> or
    /// <c>Serilog:Console:Format</c> to <c>ecs</c> to write Elastic Common Schema JSON lines (see
    /// <see cref="MEcsSerilogFormatter"/>); the default file format stays Serilog's <c>JsonFormatter</c>.
    /// </summary>
    /// <param name="context">Host builder context.</param>
    /// <param name="services">Service provider for enrichers.</param>
    /// <param name="loggerConfiguration">Logger configuration to update.</param>
    /// <param name="useConsole">Whether to enable console logging.</param>
    public static void Configure(
        HostBuilderContext context,
        IServiceProvider services,
        LoggerConfiguration loggerConfiguration,
        bool useConsole = true)
    {
        _ = loggerConfiguration
            .ReadFrom.Configuration(context.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .Enrich.With(services.GetRequiredService<TenantIdEnricher>())
            .Enrich.With(services.GetRequiredService<ServiceContextEnricher>());

        MEcsSerilogFormatter? ecsFormatter = null;
        MEcsSerilogFormatter Ecs() => ecsFormatter ??= CreateEcsFormatter(context, services);

        loggerConfiguration.WriteTo.Async(a =>
        {
            AddOpenTelemetrySink(context.Configuration, a);
            AddFileSink(context.Configuration, a, Ecs);

            if (useConsole)
            {
                _ = IsEcs(context.Configuration["Serilog:Console:Format"]) ? a.Console(Ecs()) : a.Console();
            }
        });
    }

    private static bool IsEcs(string? format) => string.Equals(format, "ecs", StringComparison.OrdinalIgnoreCase);

    private static MEcsSerilogFormatter CreateEcsFormatter(HostBuilderContext context, IServiceProvider services)
    {
        // Same identity values as ServiceContextEnricher, written as ECS service.* fields.
        MLogMasker masker = services.GetService<MLogMasker>()
            ?? new MLogMasker(services.GetService<IOptions<MLogMaskingOptions>>()?.Value ?? new MLogMaskingOptions());
        var options = new MEcsOptions
        {
            ServiceName = context.HostingEnvironment?.ApplicationName,
            ServiceEnvironment = context.HostingEnvironment?.EnvironmentName,
            ServiceVersion = context.Configuration["AppVersion"] ?? "1.0.0"
        };
        return new MEcsSerilogFormatter(new MEcsDocumentWriter(options, masker));
    }

    private static void AddOpenTelemetrySink(IConfiguration configuration, Serilog.Configuration.LoggerSinkConfiguration sinkConfig)
    {
        IConfigurationSection otelSection = configuration.GetSection("Serilog:OpenTelemetry");
        if (!otelSection.Exists())
        {
            return;
        }

        string? endpoint = otelSection["Endpoint"];
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return;
        }

        string protocol = otelSection["Protocol"]?.ToLowerInvariant() switch
        {
            "http" or "httpprotobuf" => "HttpProtobuf",
            _ => "Grpc"
        };

        sinkConfig.OpenTelemetry(options =>
        {
            options.Endpoint = endpoint;
            options.Protocol = Enum.Parse<OtlpProtocol>(protocol);

            string? resourceAttributes = otelSection["ResourceAttributes"];
            if (!string.IsNullOrWhiteSpace(resourceAttributes))
            {
                foreach (string pair in resourceAttributes.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] kv = pair.Split('=', 2);
                    if (kv.Length == 2)
                    {
                        options.ResourceAttributes[kv[0].Trim()] = kv[1].Trim();
                    }
                }
            }
        });
    }

    private static void AddFileSink(IConfiguration configuration, Serilog.Configuration.LoggerSinkConfiguration sinkConfig, Func<MEcsSerilogFormatter> ecsFormatter)
    {
        IConfigurationSection fileSection = configuration.GetSection("Serilog:File");
        string? path = fileSection["Path"];
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
        catch (Exception)
        {
            MGuard.Configured(false, "Invalid log file path.", "Serilog:LogFilePath");
        }

        Serilog.Formatting.ITextFormatter formatter = IsEcs(fileSection["Format"])
            ? ecsFormatter()
            : new Serilog.Formatting.Json.JsonFormatter();
        sinkConfig.File(
            formatter,
            path,
            rollingInterval: RollingInterval.Infinite);
    }
}
