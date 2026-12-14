namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class EcsConsoleFormatterTests
{
    private static MEcsConsoleFormatter CreateFormatter()
    {
        var options = new MEcsConsoleFormatterOptions { ServiceName = "orders-api" };
        return new MEcsConsoleFormatter(
            new StaticOptionsMonitor<MEcsConsoleFormatterOptions>(options),
            Options.Create(new MLogMaskingOptions()));
    }

    [Fact]
    public void Write_StateAndScopes_ProducesOneEcsLine()
    {
        MEcsConsoleFormatter formatter = CreateFormatter();
        var scopes = new LoggerExternalScopeProvider();
        using IDisposable scope = scopes.Push(new Dictionary<string, object?> { ["tenant.id"] = "T1" });
        var state = new LogValuesState("x {V}", 1);
        var output = new StringWriter();

        formatter.Write(new LogEntry<LogValuesState>(LogLevel.Information, "Orders", default, state, null, LogValuesState.Format), scopes, output);

        string[] lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var doc = EcsDocumentWriterTests.Flatten(Assert.Single(lines));
        Assert.Equal("T1", doc["organization.id"].GetString());
        Assert.Equal(1, doc["extra.V"].GetInt32());
        Assert.Equal("x {V}", doc["extra.message_template"].GetString());
        Assert.Equal("x 1", doc["message"].GetString());
        Assert.Equal("orders-api", doc["service.name"].GetString());
    }

    [Fact]
    public void Write_TextScope_GoesToExtraScope()
    {
        MEcsConsoleFormatter formatter = CreateFormatter();
        var scopes = new LoggerExternalScopeProvider();
        using IDisposable outer = scopes.Push("request A");
        using IDisposable inner = scopes.Push("step 2");
        var output = new StringWriter();

        formatter.Write(new LogEntry<LogValuesState>(LogLevel.Warning, "Orders", default, new LogValuesState("m"), null, LogValuesState.Format), scopes, output);

        var doc = EcsDocumentWriterTests.Flatten(output.ToString().Trim());
        Assert.Equal("request A => step 2", doc["extra.scope"].GetString());
    }

    [Fact]
    public void AddMuonroiEcsConsole_RegistersFormatter()
    {
        using ServiceProvider provider = new ServiceCollection()
            .AddLogging(b => b.AddMuonroiEcsConsole(o => o.ServiceName = "svc"))
            .BuildServiceProvider();

        Assert.Equal(MEcsConsoleFormatter.FormatterName, provider.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue.FormatterName);
        Assert.Contains(provider.GetServices<ConsoleFormatter>(), f => f is MEcsConsoleFormatter);
        Assert.Equal("svc", provider.GetRequiredService<IOptionsMonitor<MEcsConsoleFormatterOptions>>().CurrentValue.ServiceName);
    }

    [Fact]
    public async Task EndToEnd_WithMuonroiLoggingAsync_ReplayedScopeAppearsInEcs()
    {
        var sink = new FormatterSinkProvider(CreateFormatter());
        var (sp, cap) = TestLogging.Build(async: true, after: s => s.AddSingleton<ILoggerProvider>(sink));

        await TestLogging.RunAsync<EcsConsoleFormatterTests>(sp, cap, log =>
        {
            using (log.BeginProperty("order.id", "O-42"))
            {
                log.Info("approved {Order}", new { Id = 42, Token = "t1" });
            }
        });

        string line = Assert.Single(sink.Lines, l => l.Contains(typeof(EcsConsoleFormatterTests).FullName!, StringComparison.Ordinal));
        var doc = EcsDocumentWriterTests.Flatten(line);
        Assert.Equal("O-42", doc["extra.order_id"].GetString());
        Assert.Equal("TENANT-1", doc["organization.id"].GetString());
        Assert.Equal("CORR-1", doc["extra.correlation_id"].GetString());
        Assert.Equal(42, doc["extra.data.Order.Id"].GetInt32());
        Assert.Equal("***", doc["extra.data.Order.Token"].GetString());
    }

    /// <summary>State shaped like MEL's FormattedLogValues: key/value pairs ending with {OriginalFormat}.</summary>
    private sealed class LogValuesState(string template, params object?[] args) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly List<KeyValuePair<string, object?>> _pairs = BuildPairs(template, args);

        public static string Format(LogValuesState state, Exception? exception) => state.Render();

        private string Render()
        {
            string result = template;
            foreach (KeyValuePair<string, object?> pair in _pairs.Where(p => p.Key != "{OriginalFormat}"))
            {
                result = result.Replace("{" + pair.Key + "}", Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }

            return result;
        }

        private static List<KeyValuePair<string, object?>> BuildPairs(string template, object?[] args)
        {
            var pairs = new List<KeyValuePair<string, object?>>();
            int start = template.IndexOf('{');
            int index = 0;
            while (start >= 0 && index < args.Length)
            {
                int end = template.IndexOf('}', start);
                pairs.Add(new(template[(start + 1)..end], args[index++]));
                start = template.IndexOf('{', end);
            }

            pairs.Add(new("{OriginalFormat}", template));
            return pairs;
        }

        public KeyValuePair<string, object?> this[int index] => _pairs[index];

        public int Count => _pairs.Count;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _pairs.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>A provider that renders through the ECS formatter into memory (no console dependency).</summary>
    private sealed class FormatterSinkProvider(ConsoleFormatter formatter) : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        private ConsoleFormatter Formatter { get; } = formatter;

        public List<string> Lines { get; } = [];

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public ILogger CreateLogger(string categoryName) => new SinkLogger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class SinkLogger(FormatterSinkProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> format)
            {
                var output = new StringWriter();
                owner.Formatter.Write(new LogEntry<TState>(logLevel, category, eventId, state, exception, format), owner._scopes, output);
                lock (owner.Lines)
                {
                    owner.Lines.AddRange(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
                }
            }
        }
    }
}
