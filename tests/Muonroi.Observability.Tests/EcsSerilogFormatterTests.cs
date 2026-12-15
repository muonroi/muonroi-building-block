namespace Muonroi.Observability.Tests;

using System.IO;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;

public class EcsSerilogFormatterTests
{
    private static MEcsSerilogFormatter CreateFormatter() => new(new MEcsDocumentWriter(
        new MEcsOptions { ServiceName = "orders-api" }, new MLogMasker(new MLogMaskingOptions())));

    private static Dictionary<string, JsonElement> LogOnce(Action<ILogger> act)
    {
        var sink = new CapturingSink(CreateFormatter());
        using (Logger logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger())
        {
            act(logger);
        }

        return Flatten(Assert.Single(sink.Lines));
    }

    private static Dictionary<string, JsonElement> Flatten(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Walk(document.RootElement, null, result);
        return result;
    }

    private static void Walk(JsonElement element, string? prefix, Dictionary<string, JsonElement> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                Walk(property.Value, prefix == null ? property.Name : prefix + "." + property.Name, result);
            }

            return;
        }

        result[prefix ?? string.Empty] = element.Clone();
    }

    [Fact]
    public void Format_SerilogEvent_ProducesEcs()
    {
        var doc = LogOnce(log => log.ForContext("tenant.id", "T1").ForContext("SourceContext", "Orders.Service").Information("x {V}", 1));

        Assert.Equal("T1", doc["organization.id"].GetString());
        Assert.Equal("1", doc["extra.V"].GetString());
        Assert.Equal("x {V}", doc["extra.message_template"].GetString());
        Assert.Equal("x 1", doc["message"].GetString());
        Assert.Equal("info", doc["log.level"].GetString());
        Assert.Equal("Orders.Service", doc["log.logger"].GetString());
        Assert.Equal("orders-api", doc["service.name"].GetString());
        Assert.False(doc.ContainsKey("extra.SourceContext"));
    }

    [Fact]
    public void Format_MuonroiEnricherNames_MapToEcs()
    {
        var doc = LogOnce(log => log
            .ForContext("TenantId", "T1").ForContext("UserId", "U1").ForContext("CorrelationId", "C1")
            .ForContext("TraceId", "abc").ForContext("SpanId", "def")
            .ForContext("service.name", "from-enricher").ForContext("host.hostname", "box")
            .Warning("w"));

        Assert.Equal("T1", doc["organization.id"].GetString());
        Assert.Equal("U1", doc["user.id"].GetString());
        Assert.Equal("C1", doc["extra.correlation_id"].GetString());
        Assert.Equal("abc", doc["trace.id"].GetString());
        Assert.Equal("def", doc["span.id"].GetString());
        Assert.Equal("orders-api", doc["service.name"].GetString());
        Assert.Equal("warn", doc["log.level"].GetString());
        Assert.DoesNotContain(doc.Keys, k => k.StartsWith("extra.service", StringComparison.Ordinal) || k.StartsWith("extra.host", StringComparison.Ordinal));
    }

    [Fact]
    public void Format_DestructuredObject_GoesToExtraData()
    {
        var doc = LogOnce(log => log.Information("order {@Order}", new { Id = 42, Lines = new[] { 1, 2 } }));

        Assert.Equal(42, doc["extra.data.Order.Id"].GetInt32());
        Assert.False(doc.ContainsKey("extra.Order"));
    }

    [Fact]
    public void Format_DestructuredSecret_IsMaskedInExtraData()
    {
        var doc = LogOnce(log => log.Information("login {@Login}", new { User = "bob", Password = "hunter2", Token = "abc" }));

        Assert.Equal("bob", doc["extra.data.Login.User"].GetString());
        Assert.Equal("***", doc["extra.data.Login.Password"].GetString());
        Assert.Equal("***", doc["extra.data.Login.Token"].GetString());
    }

    [Fact]
    public void Format_HugeStructure_IsOmitted()
    {
        var doc = LogOnce(log => log.Information("bulk {@Rows}", Enumerable.Range(0, 20_000).Select(i => new { I = i, Name = "row-" + i }).ToArray()));

        Assert.False(doc.ContainsKey("extra.data.Rows"));
        Assert.StartsWith("[OMITTED: payload of ", doc["extra.Rows"].GetString());
    }

    [Fact]
    public void Format_ExceptionAndFatal_MapToEcsError()
    {
        var doc = LogOnce(log => log.Fatal(new InvalidOperationException("password=hunter2"), "crash"));

        Assert.Equal("fatal", doc["log.level"].GetString());
        Assert.Equal("System.InvalidOperationException", doc["error.type"].GetString());
        Assert.DoesNotContain("hunter2", doc["error.message"].GetString());
    }

    [Fact]
    public void MSerilogAction_FileFormatEcs_WritesEcsFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "muonroi-ecs-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "app.log");
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:File:Path"] = path,
            ["Serilog:File:Format"] = "ecs"
        }).Build();
        var environment = new FakeEnvironment();
        var services = new ServiceCollection()
            .AddSingleton(new TenantIdEnricher(Mock.Of<ISystemExecutionContextAccessor>(a => a.Get() == Mock.Of<ISystemExecutionContext>())))
            .AddSingleton(new ServiceContextEnricher(environment, configuration))
            .BuildServiceProvider();
        var context = new HostBuilderContext(new Dictionary<object, object>()) { Configuration = configuration, HostingEnvironment = environment };
        var loggerConfiguration = new LoggerConfiguration();

        try
        {
            MSerilogAction.Configure(context, services, loggerConfiguration, useConsole: false);
            using (Logger logger = loggerConfiguration.CreateLogger())
            {
                logger.Information("hello {Who}", "world");
            }

            var doc = Flatten(File.ReadLines(path).First());
            Assert.Equal(MEcsFields.EcsVersion, doc["ecs.version"].GetString());
            Assert.Equal("world", doc["extra.Who"].GetString());
            Assert.Equal("orders-app", doc["service.name"].GetString());
            Assert.Equal("Testing", doc["service.environment"].GetString());
        }
        finally
        {
            services.Dispose();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "orders-app";

        public string ContentRootPath { get; set; } = string.Empty;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingSink(ITextFormatter formatter) : ILogEventSink
    {
        public List<string> Lines { get; } = [];

        public void Emit(LogEvent logEvent)
        {
            var output = new StringWriter();
            formatter.Format(logEvent, output);
            Lines.AddRange(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        }
    }
}
