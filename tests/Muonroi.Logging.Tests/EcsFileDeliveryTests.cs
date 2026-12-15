namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Diagnostics;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

[Collection("LogMetrics")]
public sealed class EcsFileDeliveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mlog-delivery-" + Guid.NewGuid().ToString("N"));
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<string?> _failureSinks = new();
    private long _replayed;

    public EcsFileDeliveryTests()
    {
        _listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == MLogMetrics.MeterName && instrument.Name is "muonroi.log.delivery_failures" or "muonroi.log.replayed")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == "muonroi.log.replayed")
            {
                Interlocked.Add(ref _replayed, value);
                return;
            }

            string? sink = null;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "sink")
                {
                    sink = tag.Value as string;
                }
            }

            _failureSinks.Enqueue(sink);
        });
        _listener.Start();
    }

    private string LogDir => Path.Combine(_root, "logs");

    private string SpoolDir => Path.Combine(_root, "spool");

    public void Dispose()
    {
        _listener.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private MEcsFileSink FileSink() =>
        new(new MEcsFileOptions { Directory = LogDir, ServiceName = "svc" }, new MLogMasker(new MLogMaskingOptions()));

    private string[] FileLines() => Directory.Exists(LogDir)
        ? Directory.GetFiles(LogDir, "*.ndjson").SelectMany(f =>
        {
            using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }).ToArray()
        : [];

    private static LogEvent Spilled(string template) =>
        new() { MessageTemplate = template, Level = LogLevel.Error, CategoryName = "c", Properties = [], IsPriority = true };

    private static async Task Start(IServiceProvider sp)
    {
        foreach (IHostedService hosted in sp.GetServices<IHostedService>())
        {
            await hosted.StartAsync(default);
        }
    }

    private static async Task Stop(IServiceProvider sp)
    {
        foreach (IHostedService hosted in sp.GetServices<IHostedService>())
        {
            await hosted.StopAsync(default);
        }
    }

    [Fact]
    public async Task LiveRecord_IsWrittenToEcsFile_BeforeStopReturns()
    {
        using MEcsFileSink sink = FileSink();
        var (sp, cap) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMLogRequiredSink>(sink));

        await TestLogging.RunAsync<EcsFileDeliveryTests>(sp, cap, log => log.Info("hello {Name}", "file"));

        Assert.Contains(FileLines(), line => line.Contains("\"message\":\"hello file\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ObserverFails_SpoolStillAcked()
    {
        new DiskBufferStore(SpoolDir).WriteBatch([Spilled("spilled-record")]);
        using MEcsFileSink sink = FileSink();
        var (sp, _) = TestLogging.Build(async: true,
            configure: s =>
            {
                s.AddSingleton(new DiskBufferStore(SpoolDir));
                s.AddSingleton<IMLogRequiredSink>(sink);
            },
            after: s => s.AddSingleton<ILoggerProvider>(new ThrowingProvider()));

        await Start(sp);
        bool acked = SpinWait.SpinUntil(() => Directory.GetFiles(SpoolDir, "*.logbuffer").Length == 0 && Directory.GetFiles(SpoolDir, "*.claimed").Length == 0, TimeSpan.FromSeconds(6));
        await Stop(sp);

        Assert.True(acked, "spool file was not acked although the required sink wrote it");
        Assert.Contains(FileLines(), line => line.Contains("spilled-record", StringComparison.Ordinal));
        Assert.Contains("observer", _failureSinks);
    }

    [Fact]
    public async Task RequiredSinkFails_SpoolFileKept()
    {
        new DiskBufferStore(SpoolDir).WriteBatch([Spilled("must-stay")]);
        var failing = new FlushFailingSink();
        var (sp, _) = TestLogging.Build(async: true, configure: s =>
        {
            s.AddSingleton(new DiskBufferStore(SpoolDir));
            s.AddSingleton<IMLogRequiredSink>(failing);
        });

        await Start(sp);
        bool attempted = SpinWait.SpinUntil(() => failing.FlushCalls > 0, TimeSpan.FromSeconds(6));
        await Stop(sp);

        Assert.True(attempted, "the replay never flushed the required sink");
        Assert.Single(Directory.GetFiles(SpoolDir, "*.logbuffer"));
        Assert.Contains("required", _failureSinks);
        Assert.Equal(0, Interlocked.Read(ref _replayed));
    }

    [Fact]
    public async Task RequiredSinkOutage_DoesNotQuarantineSpoolFiles()
    {
        new DiskBufferStore(SpoolDir).WriteBatch([Spilled("outage")]);
        var failing = new FlushFailingSink();
        var (sp, _) = TestLogging.Build(async: true, configure: s =>
        {
            s.AddSingleton(new DiskBufferStore(SpoolDir));
            s.AddSingleton<IMLogRequiredSink>(failing);
        });
        sp.GetServices<IHostedService>().OfType<LogBackgroundProcessor>().Single().ReplayIdleInterval = TimeSpan.FromMilliseconds(20);

        await Start(sp);
        bool retried = SpinWait.SpinUntil(() => failing.FlushCalls > DiskBufferStore.MaxReplayAttempts + 1, TimeSpan.FromSeconds(6));
        await Stop(sp);

        Assert.True(retried, $"flush calls: {failing.FlushCalls}");
        Assert.Empty(Directory.GetFiles(SpoolDir, "*.failed"));
        Assert.Single(Directory.GetFiles(SpoolDir, "*.logbuffer"));
    }

    [Fact]
    public async Task FailedFlush_KeepsThePriorityFsyncForTheNextFlush()
    {
        var sink = new RecordingSink(failFirstFlush: true);
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMLogRequiredSink>(sink));
        IMLog<EcsFileDeliveryTests> log = sp.GetRequiredService<IMLog<EcsFileDeliveryTests>>();
        log.Error(new InvalidOperationException("x"), "priority");

        await Start(sp);
        Assert.True(SpinWait.SpinUntil(() => sink.Flushes.Count >= 1, TimeSpan.FromSeconds(6)));
        log.Info("plain");
        Assert.True(SpinWait.SpinUntil(() => sink.Flushes.Count >= 2, TimeSpan.FromSeconds(6)));
        await Stop(sp);

        // The first (durable) flush failed: the priority bytes are still buffered, so the next flush must fsync.
        Assert.True(sink.Flushes.ToArray()[1], string.Join(",", sink.Flushes));
    }

    [Fact]
    public async Task Stop_FlushesFileDurably()
    {
        using MEcsFileSink sink = FileSink();
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMLogRequiredSink>(sink));
        IMLog<EcsFileDeliveryTests> log = sp.GetRequiredService<IMLog<EcsFileDeliveryTests>>();
        log.Info("one");
        log.Info("two");
        log.Info("three");

        await Start(sp);
        await Stop(sp);

        Assert.Equal(3, FileLines().Length);
        Assert.True(sink.DurableFlushCount >= 1, $"durable flushes: {sink.DurableFlushCount}");
    }

    [Fact]
    public async Task ErrorStorm_FsyncPerBatch()
    {
        using MEcsFileSink sink = FileSink();
        var (sp, _) = TestLogging.Build(async: true, configure: s =>
        {
            s.AddSingleton<IMuonroiLogQueue>(new MuonroiLogQueue(2000, 2000));
            s.AddSingleton<IMLogRequiredSink>(sink);
        });
        IMLog<EcsFileDeliveryTests> log = sp.GetRequiredService<IMLog<EcsFileDeliveryTests>>();
        for (int i = 0; i < 1000; i++)
        {
            log.Error(new InvalidOperationException("storm"), "storm {N}", i);
        }

        await Start(sp);
        await Stop(sp);

        Assert.Equal(1000, FileLines().Length);
        Assert.True(sink.DurableFlushCount <= 3, $"durable flushes: {sink.DurableFlushCount}");
    }

    private sealed class FlushFailingSink : IMLogRequiredSink
    {
        private int _flushCalls;

        public int FlushCalls => Volatile.Read(ref _flushCalls);

        public void Write(LogEvent logEvent)
        {
        }

        public void Flush(bool durable)
        {
            Interlocked.Increment(ref _flushCalls);
            throw new IOException("disk full");
        }
    }

    private sealed class RecordingSink(bool failFirstFlush) : IMLogRequiredSink
    {
        private int _calls;

        public ConcurrentQueue<bool> Flushes { get; } = new();

        public void Write(LogEvent logEvent)
        {
        }

        public void Flush(bool durable)
        {
            Flushes.Enqueue(durable);
            if (Interlocked.Increment(ref _calls) == 1 && failFirstFlush)
            {
                throw new IOException("transient");
            }
        }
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
                => throw new IOException("console down");
        }
    }
}
