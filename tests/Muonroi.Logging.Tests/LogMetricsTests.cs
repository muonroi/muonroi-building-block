namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Diagnostics;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LogMetricsCollection
{
    public const string Name = "LogMetrics";
}

[Collection(LogMetricsCollection.Name)]
public sealed class LogMetricsTests : IDisposable
{
    private static readonly HashSet<string> Levels = ["trace", "debug", "info", "warn", "error", "fatal", "none"];
    private static readonly HashSet<string> Reasons = ["queue_full", "completed", "spool_full", "spool_unavailable", "spool_failed", "capture_failed", "replay_failed"];

    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<(string Instrument, long Value, Dictionary<string, string?> Tags)> _measurements = new();

    public LogMetricsTests()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == MLogMetrics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var map = new Dictionary<string, string?>();
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                map[tag.Key] = tag.Value?.ToString();
            }

            _measurements.Enqueue((instrument.Name, value, map));
        });
        _listener.Start();
    }

    public void Dispose() => _listener.Dispose();

    private long Sum(string instrument, string? level = null, string? reason = null) => _measurements
        .Where(m => m.Instrument == instrument
            && (level == null || m.Tags.GetValueOrDefault("level") == level)
            && (reason == null || m.Tags.GetValueOrDefault("reason") == reason))
        .Sum(m => m.Value);

    [Fact]
    public void NormalDrop_CountedWithLevelAndReason()
    {
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMuonroiLogQueue>(new MuonroiLogQueue(0, 10)));

        sp.GetRequiredService<IMLog<LogMetricsTests>>().Info("dropped");

        Assert.Equal(1, Sum("muonroi.log.dropped", "info", "queue_full"));
    }

    [Fact]
    public void CompletedQueueDrop_CountedAsCompleted()
    {
        var queue = new MuonroiLogQueue(10, 10);
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMuonroiLogQueue>(queue));
        queue.Complete();

        sp.GetRequiredService<IMLog<LogMetricsTests>>().Warn("late");

        Assert.Equal(1, Sum("muonroi.log.dropped", "warn", "completed"));
    }

    [Fact]
    public void PriorityRejected_SpilledAndCounted()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mlog-metrics-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (sp, _) = TestLogging.Build(async: true, configure: s =>
            {
                s.AddSingleton<IMuonroiLogQueue>(new MuonroiLogQueue(10, 0));
                s.AddSingleton(new DiskBufferStore(dir));
            });

            sp.GetRequiredService<IMLog<LogMetricsTests>>().Error(new InvalidOperationException("x"), "spilled");

            Assert.Equal(1, Sum("muonroi.log.spilled"));
            Assert.Equal(0, Sum("muonroi.log.dropped"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PriorityRejected_WithoutSpool_CountedAsSpoolUnavailable()
    {
        var queue = new MuonroiLogQueue(10, 0);
        var pool = new Microsoft.Extensions.ObjectPool.DefaultObjectPool<Muonroi.Logging.Abstractions.Models.LogEvent>(
            new LogEventPooledObjectPolicy());
        var writer = new InterceptedLogWriter(queue, pool, diskBufferStore: null);
        ILogger logger = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(new CapturingLoggerProvider())).CreateLogger("t");

        writer.Write("t", LogLevel.Error, logger, new InvalidOperationException("x"), "no spool");

        Assert.Equal(1, Sum("muonroi.log.dropped", "error", "spool_unavailable"));
    }

    [Fact]
    public async Task DeliveryFailure_Counted()
    {
        var (sp, cap) = TestLogging.Build(async: true, after: s => s.AddSingleton<ILoggerProvider>(new ThrowingProvider()));

        await TestLogging.RunAsync<LogMetricsTests>(sp, cap, log => log.Info("to a broken provider"));

        Assert.Equal(1, Sum("muonroi.log.delivery_failures"));
        // Without a required sink the MEL providers are the delivery: their failure is a required-sink failure.
        Assert.All(_measurements.Where(m => m.Instrument == "muonroi.log.delivery_failures"),
            m => Assert.Equal("required", m.Tags["sink"]));
    }

    [Fact]
    public void QueuePending_IsObservable()
    {
        var queue = new MuonroiLogQueue(10, 10);
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMuonroiLogQueue>(queue));
        sp.GetRequiredService<IMLog<LogMetricsTests>>().Info("pending");

        _listener.RecordObservableInstruments();

        Assert.Equal(1, queue.Pending);
        Assert.True(Sum("muonroi.log.queue.pending") >= 1);
    }

    [Fact]
    public void SpoolBytes_IsObservable()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mlog-gauge-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DiskBufferStore(dir);
            _listener.RecordObservableInstruments();
            long before = Sum("muonroi.log.spool.bytes");
            _measurements.Clear();

            store.WriteBatch([new Muonroi.Logging.Abstractions.Models.LogEvent
            {
                MessageTemplate = "spilled", Level = LogLevel.Error, CategoryName = "c", Properties = [], IsPriority = true
            }]);
            _listener.RecordObservableInstruments();

            long written = Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length);
            Assert.True(written > 0);
            Assert.Equal(written, Sum("muonroi.log.spool.bytes") - before);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Metrics_TagsAreFromFixedSets()
    {
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMuonroiLogQueue>(new MuonroiLogQueue(0, 0)));
        IMLog<LogMetricsTests> log = sp.GetRequiredService<IMLog<LogMetricsTests>>();
        log.Debug("d");
        log.Info("i tenant-specific text {Tenant}", "T-42");
        log.Warn("w");

        Assert.NotEmpty(_measurements);
        Assert.All(_measurements.Where(m => m.Instrument == "muonroi.log.dropped"), m =>
        {
            Assert.Equal(new[] { "level", "reason" }, m.Tags.Keys.OrderBy(k => k).ToArray());
            Assert.Contains(m.Tags["level"]!, Levels);
            Assert.Contains(m.Tags["reason"]!, Reasons);
        });
    }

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
