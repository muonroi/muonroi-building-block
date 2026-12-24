namespace Muonroi.Logging.Core.Tests;

public sealed class StandaloneLoggingTests
{
    [Fact]
    public void StandaloneLoggingAssemblies_HaveZeroThirdPartyAndZeroNonLoggingMuonroiDependencies()
    {
        Assembly[] assemblies =
        [
            typeof(IMLog).Assembly,                 // Muonroi.Logging.Abstractions
            typeof(MLogMasker).Assembly,            // Muonroi.Logging.Core
            typeof(MEcsConsoleFormatter).Assembly   // Muonroi.Logging.Console
        ];

        string[] forbiddenThirdParty = ["Serilog", "Newtonsoft", "FluentValidation", "Polly", "Scrutor", "AutoMapper"];

        foreach (Assembly assembly in assemblies)
        {
            string assemblyName = assembly.GetName().Name ?? string.Empty;
            string[] referencedNames = [.. assembly.GetReferencedAssemblies().Select(static r => r.Name ?? string.Empty)];

            foreach (string thirdParty in forbiddenThirdParty)
            {
                referencedNames.Should().NotContain(
                    name => name.Contains(thirdParty, StringComparison.OrdinalIgnoreCase),
                    $"{assemblyName} must have zero third-party dependencies.");
            }

            foreach (string name in referencedNames)
            {
                if (name.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase))
                {
                    bool allowedMuonroi = name.Equals("Muonroi.Logging.Abstractions", StringComparison.Ordinal)
                        || (assemblyName.Equals("Muonroi.Logging.Console", StringComparison.Ordinal)
                            && name.Equals("Muonroi.Logging.Core", StringComparison.Ordinal));

                    allowedMuonroi.Should().BeTrue(
                        $"{assemblyName} must not depend on non-Logging Muonroi assembly '{name}'.");
                }
                else
                {
                    bool allowedFramework = name.Equals("System.Runtime", StringComparison.Ordinal)
                        || name.StartsWith("System.", StringComparison.Ordinal)
                        || name.Equals("netstandard", StringComparison.Ordinal)
                        || name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal)
                        || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal);

                    allowedFramework.Should().BeTrue(
                        $"{assemblyName} referenced unexpected non-BCL/Microsoft.Extensions assembly '{name}'.");
                }
            }
        }
    }

    [Fact]
    public void AddMuonroiStandaloneLogging_SyncMode_ResolvesServices_MasksPii_AndEnrichesExecutionContext()
    {
        var capture = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddSingleton<ILogExecutionContextProvider>(
            new FixedExecutionContextProvider(new LogExecutionContextSnapshot("corr-99", "tenant-42", "user-7", "req-1")));
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(capture);
            b.AddMuonroiStandaloneLogging(useAsyncQueue: false);
        });

        using ServiceProvider sp = services.BuildServiceProvider();

        IMLog<StandaloneLoggingTests> log = sp.GetRequiredService<IMLog<StandaloneLoggingTests>>();
        log.Should().BeOfType<StandaloneMLog<StandaloneLoggingTests>>();
        sp.GetRequiredService<IMLogFactory>().Should().BeOfType<StandaloneMLogFactory>();
        sp.GetRequiredService<IMLogContext>().Should().BeOfType<MLogContext>();
        sp.GetRequiredService<IMLogScopeFactory>().Should().BeOfType<StandaloneLogScopeFactory>();

        var payload = new
        {
            OrderId = "ORD-100",
            Password = "SuperSecretPassword!",
            AccessToken = "tok_live_abc123",
            Email = "alice.smith@example.com",
            Phone = "+15551234567",
            CardNumber = "4111111111111111",
            Items = Enumerable.Range(1, 100).Select(i => new { Index = i, Description = new string('x', 300) }).ToArray()
        };

        log.Info("Checkout password={Password} token={Token} email={Email} payload={@Payload}",
            "hunter2", "secret-token-xyz", "bob@example.com", payload);

        CapturedRecord record = capture.Records.Should().ContainSingle(r => r.Category == typeof(StandaloneLoggingTests).FullName).Subject;
        record.Rendered.Should().NotContain("hunter2");
        record.Rendered.Should().NotContain("secret-token-xyz");
        record.Rendered.Should().NotContain("bob@example.com");
        record.Rendered.Should().NotContain("SuperSecretPassword!");
        record.Rendered.Should().NotContain("tok_live_abc123");
        record.Rendered.Should().NotContain("alice.smith@example.com");
        record.Rendered.Should().NotContain("4111111111111111");
        record.Rendered.Should().Contain("***");
        record.Rendered.Should().Contain("ORD-100");

        record.Scope[LogPropertyConventions.TenantId].Should().Be("tenant-42");
        record.Scope[LogPropertyConventions.UserId].Should().Be("user-7");
        record.Scope[LogPropertyConventions.CorrelationId].Should().Be("corr-99");
        record.Scope["request.id"].Should().Be("req-1");
    }

    [Fact]
    public void MLogger_ZeroDiFactory_MasksSensitiveFields_AndCapturesStructuredProperties()
    {
        var capture = new CapturingProvider();
        using ILoggerFactory factory = MLogger.CreateEcsFactory(b =>
        {
            b.ClearProviders();
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(capture);
        });

        IMLog<StandaloneLoggingTests> log = MLogger.Create(factory.CreateLogger<StandaloneLoggingTests>());

        using (log.BeginProperty("order.id", "O-777"))
        using (log.BeginProperty("apiKey", "sk-live-secret-9999"))
        {
            log.Info("Processed order {OrderCode} for {Email} with token {Token}",
                "ORD-777", "customer@example.com", "my-secret-token");
        }

        CapturedRecord record = capture.Records.Should().ContainSingle().Subject;
        record.Rendered.Should().Contain("ORD-777");
        record.Rendered.Should().NotContain("customer@example.com");
        record.Rendered.Should().NotContain("my-secret-token");
        record.State["OrderCode"].Should().Be("ORD-777");
        record.State["Token"].Should().Be("***");
        record.Scope["order.id"].Should().Be("O-777");
        record.Scope["apiKey"].Should().Be("***");
    }

    [Fact]
    public void EcsDocumentWriter_And_EcsConsoleFormatter_FormatValidEcsJsonLines()
    {
        var masker = new MLogMasker(new MLogMaskingOptions());
        var writer = new MEcsDocumentWriter(
            new MEcsOptions { ServiceName = "billing-worker", ServiceVersion = "1.2.3", ServiceEnvironment = "production" },
            masker);

        var record = new MEcsLogRecord(
            new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
            LogLevel.Information,
            "Billing.Worker",
            "Charged user alice@example.com",
            "Charged user {Email}",
            null,
            [
                new KeyValuePair<string, object?>(LogPropertyConventions.TenantId, "acme"),
                new KeyValuePair<string, object?>("password", "top-secret"),
                new KeyValuePair<string, object?>("order.total", 49.99m)
            ]);

        string ecsLine = writer.Format(record);
        using (JsonDocument doc = JsonDocument.Parse(ecsLine))
        {
            JsonElement root = doc.RootElement;
            root.GetProperty("@timestamp").GetString().Should().StartWith("2026-12-21T12:00:00");
            root.GetProperty("ecs.version").GetString().Should().Be(MEcsFields.EcsVersion);
            root.GetProperty("log.level").GetString().Should().Be("info");
            root.GetProperty("log").GetProperty("logger").GetString().Should().Be("Billing.Worker");
            root.GetProperty("service").GetProperty("name").GetString().Should().Be("billing-worker");
            root.GetProperty("service").GetProperty("version").GetString().Should().Be("1.2.3");
            root.GetProperty("service").GetProperty("environment").GetString().Should().Be("production");
            root.GetProperty("organization").GetProperty("id").GetString().Should().Be("acme");
            root.GetProperty("message").GetString().Should().NotContain("alice@example.com");
            root.GetProperty("extra").GetProperty("password").GetString().Should().Be("***");
            root.GetProperty("extra").GetProperty("order_total").GetString().Should().Be("49.99");
        }

        // Verify MEcsConsoleFormatter produces a valid single-line ECS JSON document
        using var formatter = new MEcsConsoleFormatter(
            new StaticOptionsMonitor<MEcsConsoleFormatterOptions>(new MEcsConsoleFormatterOptions { ServiceName = "cli-tool" }),
            Options.Create(new MLogMaskingOptions()));

        using var sw = new StringWriter();
        var state = new List<KeyValuePair<string, object?>>
        {
            new("SecretKey", "super-secret"),
            new("Count", 3),
            new("{OriginalFormat}", "Processed {Count} items with {SecretKey}")
        };
        var entry = new LogEntry<IReadOnlyList<KeyValuePair<string, object?>>>(
            LogLevel.Warning,
            "Cli.Runner",
            new EventId(1),
            state,
            null,
            static (s, _) => "Processed 3 items with token=super-secret");

        formatter.Write(in entry, scopeProvider: null, sw);

        string consoleLine = sw.ToString().TrimEnd('\r', '\n');
        consoleLine.Should().NotContain("\n");
        using JsonDocument consoleDoc = JsonDocument.Parse(consoleLine);
        JsonElement consoleRoot = consoleDoc.RootElement;
        consoleRoot.GetProperty("log.level").GetString().Should().Be("warn");
        consoleRoot.GetProperty("service").GetProperty("name").GetString().Should().Be("cli-tool");
        consoleRoot.GetProperty("message").GetString().Should().NotContain("super-secret");
        consoleRoot.GetProperty("extra").GetProperty("SecretKey").GetString().Should().Be("***");
    }

    [Fact]
    public void MuonroiLogQueue_BoundedPriorityQueueing_PreservesPriorityCapacityAndFifoOrder()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 2, priorityCapacity: 2);

        queue.TryEnqueue(new LogEvent { Level = LogLevel.Information, MessageTemplate = "n1", IsPriority = false }).Should().BeTrue();
        queue.TryEnqueue(new LogEvent { Level = LogLevel.Information, MessageTemplate = "n2", IsPriority = false }).Should().BeTrue();
        // Normal capacity exhausted -> rejected and counted
        queue.TryEnqueue(new LogEvent { Level = LogLevel.Information, MessageTemplate = "n3", IsPriority = false }).Should().BeFalse();
        queue.DroppedCount.Should().Be(1);

        // Priority capacity is independent -> still accepted!
        queue.TryEnqueue(new LogEvent { Level = LogLevel.Error, MessageTemplate = "p1", IsPriority = true }).Should().BeTrue();
        queue.TryEnqueue(new LogEvent { Level = LogLevel.Critical, MessageTemplate = "p2", IsPriority = true }).Should().BeTrue();
        // Priority capacity exhausted -> rejected (not counted as normal drop)
        queue.TryEnqueue(new LogEvent { Level = LogLevel.Error, MessageTemplate = "p3", IsPriority = true }).Should().BeFalse();
        queue.DroppedCount.Should().Be(1);

        queue.Complete();
        string[] drained = [.. queue.Drain().Select(static e => e.MessageTemplate)];
        drained.Should().Equal("n1", "n2", "p1", "p2");
    }

    [Fact]
    public void AddMuonroiStandaloneEcsFile_RequiresAsyncQueue()
    {
        var syncServices = new ServiceCollection();
        Action act = () => syncServices.AddLogging(b =>
        {
            b.AddMuonroiStandaloneLogging(useAsyncQueue: false);
            b.AddMuonroiStandaloneEcsFile();
        });

        act.Should().Throw<InvalidOperationException>();

        string tempDir = Path.Combine(Path.GetTempPath(), "mlog-core-ecs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var asyncServices = new ServiceCollection();
            asyncServices.AddLogging(b =>
            {
                b.AddMuonroiStandaloneLogging(useAsyncQueue: true);
                b.AddMuonroiStandaloneEcsFile(o => o.Directory = tempDir);
            });

            using ServiceProvider sp = asyncServices.BuildServiceProvider();
            sp.GetRequiredService<IMLogRequiredSink>().Should().BeOfType<MEcsFileSink>();
            sp.GetServices<IHostedService>().OfType<LogBackgroundProcessor>().Should().ContainSingle();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FixedExecutionContextProvider(LogExecutionContextSnapshot snapshot) : ILogExecutionContextProvider
    {
        public LogExecutionContextSnapshot GetCurrent() => snapshot;
    }

    private sealed class StaticOptionsMonitor<TOptions>(TOptions currentValue) : IOptionsMonitor<TOptions>
    {
        public TOptions CurrentValue { get; } = currentValue;

        public TOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<TOptions, string?> listener) => null;
    }

    private sealed record CapturedRecord(
        string Category,
        LogLevel Level,
        string Rendered,
        IReadOnlyDictionary<string, object?> State,
        IReadOnlyDictionary<string, object?> Scope);

    private sealed class CapturingProvider : ILoggerProvider, ISupportExternalScope
    {
        private readonly ConcurrentQueue<CapturedRecord> _records = new();
        private IExternalScopeProvider? _scopes;

        public IReadOnlyList<CapturedRecord> Records => [.. _records];

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var stateMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (KeyValuePair<string, object?> pair in pairs)
                    {
                        stateMap[pair.Key] = pair.Value;
                    }
                }

                var scopeMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                owner._scopes?.ForEachScope((s, map) =>
                {
                    if (s is IEnumerable<KeyValuePair<string, object?>> sp)
                    {
                        foreach (KeyValuePair<string, object?> pair in sp)
                        {
                            map[pair.Key] = pair.Value;
                        }
                    }
                }, scopeMap);

                owner._records.Enqueue(new CapturedRecord(category, logLevel, formatter(state, exception), stateMap, scopeMap));
            }
        }
    }
}
