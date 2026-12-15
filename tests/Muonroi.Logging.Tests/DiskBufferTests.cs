namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Diagnostics;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

[CollectionDefinition("SelfDiagnostics", DisableParallelization = true)]
public sealed class SelfDiagnosticsCollection
{
}

[Collection("SelfDiagnostics")]
public sealed class DiskBufferTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-disk-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _diagnostics = new();

    public DiskBufferTests()
    {
        MLogSelfDiagnostics.Output = _diagnostics;
    }

    public void Dispose()
    {
        MLogSelfDiagnostics.Output = null;
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void WriteBatch_ThenRead_PreservesScopeAndExceptionType()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event()]);

        LogEvent recovered = Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events);

        Assert.Equal("O-42", recovered.Scope!["order.id"]);
        Assert.Contains("System.InvalidOperationException", recovered.Exception!.Message);
        Assert.Contains("boom", recovered.Exception.Message);
    }

    [Fact]
    public async Task Recovery_ReplaysOrphanedBufferWithScope()
    {
        new DiskBufferStore(_dir).WriteBatch([Event()]);
        var (sp, cap) = TestLogging.Build(async: true, configure: s => s.AddSingleton(new DiskBufferStore(_dir)));

        // Previous-run files are replayed while the host runs (queue idle), not at stop: wait for delivery.
        var records = await TestLogging.RunAsync<DiskBufferTests>(sp, cap, _ =>
            System.Threading.SpinWait.SpinUntil(() => cap.Records.Any(r => r.Category == typeof(DiskBufferTests).FullName), TimeSpan.FromSeconds(6)));

        Assert.Equal("O-42", Assert.Single(records).Scope["order.id"]);
        Assert.Empty(Directory.GetFiles(_dir, "*.logbuffer"));
    }

    [Fact]
    public void CorruptLine_IsReportedNotSilent()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event()]);
        string file = Directory.GetFiles(_dir, "*.logbuffer").Single();
        File.AppendAllText(file, "{not json" + Environment.NewLine);

        Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events);
        Assert.Contains("[Muonroi.Logging] DiskBuffer.ReadLine:", _diagnostics.ToString());
    }

    [Fact]
    public async Task SinkFailure_IsReportedNotSilent()
    {
        var (sp, cap) = TestLogging.Build(
            async: true,
            configure: s => s.AddSingleton(new DiskBufferStore(_dir)),
            after: s => s.AddSingleton<ILoggerProvider>(new ThrowingProvider()));

        await TestLogging.RunAsync<DiskBufferTests>(sp, cap, log => log.Info("x"));

        Assert.Contains("[Muonroi.Logging] Processor.Write:", _diagnostics.ToString());
    }

    private static LogEvent Event() => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        Level = LogLevel.Error,
        CategoryName = typeof(DiskBufferTests).FullName!,
        MessageTemplate = "recovered {V}",
        Properties = [1],
        Exception = new InvalidOperationException("boom"),
        Scope = new Dictionary<string, object?> { ["order.id"] = "O-42" },
        IsPriority = true
    };

    private sealed class ThrowingProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ThrowingLogger();

        public void Dispose()
        {
        }

        private sealed class ThrowingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => throw new InvalidOperationException("sink down");
        }
    }
}
