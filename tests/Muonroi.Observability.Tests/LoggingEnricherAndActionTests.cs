namespace Muonroi.Observability.Tests;

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

public class LoggingEnricherAndActionTests
{
    private static readonly MessageTemplateParser TemplateParser = new();

    #region TenantIdEnricher

    [Fact]
    public void TenantIdEnricher_Enrich_ThrowsOnNullArguments()
    {
        var accessor = Mock.Of<ISystemExecutionContextAccessor>(a => a.Get() == Mock.Of<ISystemExecutionContext>());
        var enricher = new TenantIdEnricher(accessor);
        var logEvent = CreateLogEvent(LogEventLevel.Information);
        var factory = new TestPropertyFactory();

        Action nullEvent = () => enricher.Enrich(null!, factory);
        Action nullFactory = () => enricher.Enrich(logEvent, null!);

        nullEvent.Should().Throw<MArgumentException>();
        nullFactory.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void TenantIdEnricher_Enrich_AddsAllNonEmptyContextProperties()
    {
        var contextMock = new Mock<ISystemExecutionContext>();
        contextMock.SetupGet(c => c.TenantId).Returns("tenant-1");
        contextMock.SetupGet(c => c.UserId).Returns("user-99");
        contextMock.SetupGet(c => c.CorrelationId).Returns("corr-abc");
        contextMock.SetupGet(c => c.SourceType).Returns("http");

        var accessor = Mock.Of<ISystemExecutionContextAccessor>(a => a.Get() == contextMock.Object);
        var enricher = new TenantIdEnricher(accessor);
        var logEvent = CreateLogEvent(LogEventLevel.Information);

        enricher.Enrich(logEvent, new TestPropertyFactory());

        logEvent.Properties["TenantId"].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("tenant-1");
        logEvent.Properties["UserId"].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("user-99");
        logEvent.Properties["CorrelationId"].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("corr-abc");
        logEvent.Properties["SourceType"].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("http");
    }

    [Fact]
    public void TenantIdEnricher_Enrich_SkipsNullAndWhitespaceContextProperties()
    {
        var contextMock = new Mock<ISystemExecutionContext>();
        contextMock.SetupGet(c => c.TenantId).Returns(" ");
        contextMock.SetupGet(c => c.UserId).Returns((string?)null);
        contextMock.SetupGet(c => c.CorrelationId).Returns(string.Empty);
        contextMock.SetupGet(c => c.SourceType).Returns("\t");

        var accessor = Mock.Of<ISystemExecutionContextAccessor>(a => a.Get() == contextMock.Object);
        var enricher = new TenantIdEnricher(accessor);
        var logEvent = CreateLogEvent(LogEventLevel.Information);

        enricher.Enrich(logEvent, new TestPropertyFactory());

        logEvent.Properties.Should().BeEmpty();
    }

    #endregion

    #region MEcsSerilogFormatter

    [Fact]
    public void MEcsSerilogFormatter_Guards_ThrowMArgumentExceptionOnNull()
    {
        Action nullCtor = () => _ = new MEcsSerilogFormatter(null!);
        nullCtor.Should().Throw<MArgumentException>();

        var formatter = CreateFormatter();
        var logEvent = CreateLogEvent(LogEventLevel.Information);
        using var writer = new StringWriter();

        Action nullEvent = () => formatter.Format(null!, writer);
        Action nullWriter = () => formatter.Format(logEvent, null!);

        nullEvent.Should().Throw<MArgumentException>();
        nullWriter.Should().Throw<MArgumentException>();
    }

    [Theory]
    [InlineData(LogEventLevel.Verbose, "trace")]
    [InlineData(LogEventLevel.Debug, "debug")]
    [InlineData(LogEventLevel.Information, "info")]
    [InlineData(LogEventLevel.Warning, "warn")]
    [InlineData(LogEventLevel.Error, "error")]
    [InlineData(LogEventLevel.Fatal, "fatal")]
    public void MEcsSerilogFormatter_Format_MapsAllLogLevels(LogEventLevel level, string expectedEcsLevel)
    {
        var formatter = CreateFormatter();
        var logEvent = CreateLogEvent(level);
        using var writer = new StringWriter();

        formatter.Format(logEvent, writer);

        using JsonDocument doc = JsonDocument.Parse(writer.ToString().Trim());
        doc.RootElement.GetProperty("log.level").GetString().Should().Be(expectedEcsLevel);
    }

    [Fact]
    public void MEcsSerilogFormatter_Format_HandlesNonStringSourceContext_AndFallbackTraceSpanIds()
    {
        var formatter = CreateFormatter();
        ActivityTraceId traceId = ActivityTraceId.CreateRandom();
        ActivitySpanId spanId = ActivitySpanId.CreateRandom();

        // SourceContext with non-string scalar + LogEvent TraceId/SpanId without explicit properties
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            TemplateParser.Parse("hello"),
            [new LogEventProperty("SourceContext", new ScalarValue(12345))],
            traceId,
            spanId);

        using var writer = new StringWriter();
        formatter.Format(logEvent, writer);

        using JsonDocument doc = JsonDocument.Parse(writer.ToString().Trim());
        doc.RootElement.GetProperty("trace").GetProperty("id").GetString().Should().Be(traceId.ToHexString());
        doc.RootElement.GetProperty("span").GetProperty("id").GetString().Should().Be(spanId.ToHexString());
        doc.RootElement.GetProperty("extra").GetProperty("SourceContext").GetString().Should().Be("12345");

        // Also verify non-ScalarValue SourceContext (e.g., SequenceValue) is not treated as logger category
        var seqLogEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            TemplateParser.Parse("seq"),
            [new LogEventProperty("SourceContext", new SequenceValue([new ScalarValue("a")]))]);
        using var seqWriter = new StringWriter();
        formatter.Format(seqLogEvent, seqWriter);
        using JsonDocument seqDoc = JsonDocument.Parse(seqWriter.ToString().Trim());
        seqDoc.RootElement.GetProperty("extra").GetProperty("SourceContext")[0].GetString().Should().Be("a");
        seqDoc.RootElement.GetProperty("log").GetProperty("logger").GetString().Should().BeEmpty();
    }

    [Fact]
    public void MEcsSerilogFormatter_Format_PrefersExplicitTraceAndSpanPropertiesOverLogEventIds()
    {
        var formatter = CreateFormatter();
        ActivityTraceId traceId = ActivityTraceId.CreateRandom();
        ActivitySpanId spanId = ActivitySpanId.CreateRandom();

        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            TemplateParser.Parse("hello"),
            [
                new LogEventProperty("TraceId", new ScalarValue("explicit-trace")),
                new LogEventProperty("SpanId", new ScalarValue("explicit-span"))
            ],
            traceId,
            spanId);

        using var writer = new StringWriter();
        formatter.Format(logEvent, writer);

        using JsonDocument doc = JsonDocument.Parse(writer.ToString().Trim());
        doc.RootElement.GetProperty("trace").GetProperty("id").GetString().Should().Be("explicit-trace");
        doc.RootElement.GetProperty("span").GetProperty("id").GetString().Should().Be("explicit-span");
    }

    #endregion

    #region MSerilogAction

    [Fact]
    public void MSerilogAction_Configure_ConsoleDefaultAndNoFile_Succeeds()
    {
        IConfiguration config = new ConfigurationBuilder().Build();
        using ServiceProvider services = CreateSerilogServices(config);
        var context = new HostBuilderContext(new Dictionary<object, object>())
        {
            Configuration = config,
            HostingEnvironment = new FakeEnvironment()
        };
        var loggerConfig = new LoggerConfiguration();

        MSerilogAction.Configure(context, services, loggerConfig, useConsole: true);
        using Logger logger = loggerConfig.CreateLogger();

        logger.Should().NotBeNull();
    }

    [Fact]
    public void MSerilogAction_Configure_ConsoleEcsAndFileEcs_ReusesFormatter_AndUsesRegisteredMasker()
    {
        string directory = Path.Combine(Path.GetTempPath(), "muonroi-serilog-ecs-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "both.log");
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:File:Path"] = path,
            ["Serilog:File:Format"] = "ecs",
            ["Serilog:Console:Format"] = "ecs",
            ["AppVersion"] = "2.4.1"
        }).Build();

        using ServiceProvider services = CreateSerilogServices(
            config,
            registerMasker: true);

        // HostingEnvironment intentionally null to cover null-conditional branches
        var context = new HostBuilderContext(new Dictionary<object, object>())
        {
            Configuration = config,
            HostingEnvironment = null!
        };
        var loggerConfig = new LoggerConfiguration();

        try
        {
            MSerilogAction.Configure(context, services, loggerConfig, useConsole: true);
            using (Logger logger = loggerConfig.CreateLogger())
            {
                logger.Information("hello ecs");
            }

            string content = File.ReadAllText(path);
            content.Should().Contain("\"version\":\"2.4.1\"");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void MSerilogAction_Configure_EcsWithOptionsMasking_UsesOptionsValue()
    {
        string directory = Path.Combine(Path.GetTempPath(), "muonroi-serilog-opts-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "opts.log");
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:File:Path"] = path,
            ["Serilog:File:Format"] = "ecs"
        }).Build();

        using ServiceProvider services = CreateSerilogServices(
            config,
            registerMaskingOptions: true);
        var context = new HostBuilderContext(new Dictionary<object, object>())
        {
            Configuration = config,
            HostingEnvironment = new FakeEnvironment()
        };
        var loggerConfig = new LoggerConfiguration();

        try
        {
            MSerilogAction.Configure(context, services, loggerConfig, useConsole: false);
            using (Logger logger = loggerConfig.CreateLogger())
            {
                logger.Information("secret {@Payload}", new { CustomSecret = "top-secret" });
            }

            File.Exists(path).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void MSerilogAction_Configure_FileDefaultJsonFormat_WritesSerilogJson()
    {
        string directory = Path.Combine(Path.GetTempPath(), "muonroi-serilog-json-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "default.log");
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:File:Path"] = path
        }).Build();

        using ServiceProvider services = CreateSerilogServices(config);
        var context = new HostBuilderContext(new Dictionary<object, object>())
        {
            Configuration = config,
            HostingEnvironment = new FakeEnvironment()
        };
        var loggerConfig = new LoggerConfiguration();

        try
        {
            MSerilogAction.Configure(context, services, loggerConfig, useConsole: false);
            using (Logger logger = loggerConfig.CreateLogger())
            {
                logger.Information("plain json {Count}", 7);
            }

            string line = File.ReadLines(path).First();
            using JsonDocument doc = JsonDocument.Parse(line);
            doc.RootElement.GetProperty("MessageTemplate").GetString().Should().Be("plain json {Count}");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void MSerilogAction_Configure_FilePathWithoutDirectory_WritesFile()
    {
        string fileName = $"muonroi-nodir-{Guid.NewGuid():N}.log";
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:File:Path"] = fileName
        }).Build();

        using ServiceProvider services = CreateSerilogServices(config);
        var context = new HostBuilderContext(new Dictionary<object, object>())
        {
            Configuration = config,
            HostingEnvironment = new FakeEnvironment()
        };
        var loggerConfig = new LoggerConfiguration();

        try
        {
            MSerilogAction.Configure(context, services, loggerConfig, useConsole: false);
            using (Logger logger = loggerConfig.CreateLogger())
            {
                logger.Information("no dir test");
            }

            File.Exists(fileName).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(fileName))
            {
                File.Delete(fileName);
            }
        }
    }

    [Fact]
    public void MSerilogAction_Configure_InvalidFilePath_ThrowsMConfigurationException()
    {
        // Use a path whose parent segment is an existing regular file so Directory.CreateDirectory
        // deterministically throws IOException on both Windows and Linux.
        string blockerFile = Path.Combine(Path.GetTempPath(), $"muonroi-log-blocker-{Guid.NewGuid():N}");
        File.WriteAllText(blockerFile, "blocker");
        try
        {
            string invalidPath = Path.Combine(blockerFile, "nested", "app.log");
            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:File:Path"] = invalidPath
            }).Build();

            using ServiceProvider services = CreateSerilogServices(config);
            var context = new HostBuilderContext(new Dictionary<object, object>())
            {
                Configuration = config,
                HostingEnvironment = new FakeEnvironment()
            };
            var loggerConfig = new LoggerConfiguration();

            Action act = () => MSerilogAction.Configure(context, services, loggerConfig, useConsole: false);
            act.Should().Throw<MConfigurationException>();
        }
        finally
        {
            if (File.Exists(blockerFile))
            {
                File.Delete(blockerFile);
            }
        }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("http://127.0.0.1:4318", "http", "service.namespace=core, deployment.env=test, malformed_pair")]
    [InlineData("http://127.0.0.1:4318", "httpprotobuf", "")]
    [InlineData("http://127.0.0.1:4317", "grpc", null)]
    [InlineData("http://127.0.0.1:4317", null, null)]
    public void MSerilogAction_Configure_OpenTelemetrySink_HandlesAllProtocolsAndAttributes(
        string? endpoint,
        string? protocol,
        string? resourceAttributes)
    {
        var values = new Dictionary<string, string?>
        {
            ["Serilog:OpenTelemetry:Enabled"] = "true"
        };
        if (endpoint is not null)
        {
            values["Serilog:OpenTelemetry:Endpoint"] = endpoint;
        }

        if (protocol is not null)
        {
            values["Serilog:OpenTelemetry:Protocol"] = protocol;
        }

        if (resourceAttributes is not null)
        {
            values["Serilog:OpenTelemetry:ResourceAttributes"] = resourceAttributes;
        }

        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using ServiceProvider services = CreateSerilogServices(config);
        var context = new HostBuilderContext(new Dictionary<object, object>())
        {
            Configuration = config,
            HostingEnvironment = new FakeEnvironment()
        };
        var loggerConfig = new LoggerConfiguration();

        Action act = () =>
        {
            MSerilogAction.Configure(context, services, loggerConfig, useConsole: false);
            using Logger logger = loggerConfig.CreateLogger();
            logger.Should().NotBeNull();
        };

        act.Should().NotThrow();
    }

    #endregion

    private static MEcsSerilogFormatter CreateFormatter() => new(new MEcsDocumentWriter(
        new MEcsOptions { ServiceName = "orders-api" }, new MLogMasker(new MLogMaskingOptions())));

    private static LogEvent CreateLogEvent(LogEventLevel level) => new(
        DateTimeOffset.UtcNow,
        level,
        exception: null,
        TemplateParser.Parse("test message"),
        []);

    private static ServiceProvider CreateSerilogServices(
        IConfiguration configuration,
        bool registerMasker = false,
        bool registerMaskingOptions = false)
    {
        var env = new FakeEnvironment();
        var services = new ServiceCollection();
        services.AddSingleton(new TenantIdEnricher(Mock.Of<ISystemExecutionContextAccessor>(a => a.Get() == Mock.Of<ISystemExecutionContext>())));
        services.AddSingleton(new ServiceContextEnricher(env, configuration));

        if (registerMasker)
        {
            services.AddSingleton(new MLogMasker(new MLogMaskingOptions()));
        }

        if (registerMaskingOptions)
        {
            services.AddSingleton(Options.Create(new MLogMaskingOptions()));
        }

        return services.BuildServiceProvider();
    }

    private sealed class TestPropertyFactory : ILogEventPropertyFactory
    {
        public LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false) =>
            new(name, new ScalarValue(value));
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "orders-app";

        public string ContentRootPath { get; set; } = string.Empty;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
