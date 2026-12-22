namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Diagnostics;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

/// <summary>Regression tests for the minor findings deferred by the C1–C3 whole-branch reviews.</summary>
[Collection("LogMetrics")]
public sealed class DeferredMinorFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-minor-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static LogEvent Spilled(string template) =>
        new() { MessageTemplate = template, Level = LogLevel.Error, CategoryName = typeof(DeferredMinorFixTests).FullName!, Properties = [], IsPriority = true };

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

    // C1 review M6: the pending gauge read above capacity while rejected reservations were rolled back.
    [Fact]
    public async Task QueuePending_NeverExceedsCapacity_UnderContention()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 0, priorityCapacity: 1);
        Assert.True(queue.TryReserve(isPriority: true));
        long max = 0;
        bool stop = false;
        TaskCompletionSource samplerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task sampler = Task.Run(() =>
        {
            samplerStarted.TrySetResult();
            do
            {
                long pending = queue.Pending;
                if (pending > max)
                {
                    max = pending;
                }
            }
            while (!Volatile.Read(ref stop));
        });

        await samplerStarted.Task;
        Parallel.For(0, 8, worker =>
        {
            for (int i = 0; i < 200_000; i++)
            {
                _ = queue.TryReserve(isPriority: true);
            }
        });
        Volatile.Write(ref stop, true);
        await sampler;

        Assert.Equal(1, max);
    }

    // C1 review M3: every queue ever created stayed in the metrics list.
    [Fact]
    public void Metrics_ForgetCollectedQueues()
    {
        CreateQueues(1); // the list holds whatever earlier tests left; start from a collected state
        CollectGarbage();
        int before = MLogMetrics.TrackedQueueCount;

        CreateQueues(200);
        CollectGarbage();

        Assert.True(MLogMetrics.TrackedQueueCount - before < 50, $"before={before} after={MLogMetrics.TrackedQueueCount}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateQueues(int count)
    {
        for (int i = 0; i < count; i++)
        {
            _ = new MuonroiLogQueue(1, 1);
        }
    }

    private static void CollectGarbage()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    // C1 review M7: a queue written before the reservation members existed must keep working.
    [Fact]
    public async Task LegacyQueue_WithoutReservationMembers_StillDelivers()
    {
        var legacy = new LegacyQueue();
        var (sp, cap) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMuonroiLogQueue>(legacy));

        var records = await TestLogging.RunAsync<DeferredMinorFixTests>(sp, cap, log => log.Info("via legacy queue"));

        Assert.Contains(records, r => r.Message == "via legacy queue");
    }

    // C2 review M3: one spool file was replayed while the host stopped.
    [Fact]
    public async Task Stop_DoesNotReplayTheSpool()
    {
        var store = new DiskBufferStore(_dir);
        var (sp, cap) = TestLogging.Build(async: true, configure: s => s.AddSingleton(store));
        sp.GetServices<IHostedService>().OfType<LogBackgroundProcessor>().Single().ReplayIdleInterval = TimeSpan.FromMinutes(1);
        IMLog<DeferredMinorFixTests> log = sp.GetRequiredService<IMLog<DeferredMinorFixTests>>();
        await Start(sp);

        // Wait deterministically until the initial empty-spool check has completed and set _nextReplayAt:
        // ConsumeAsync is single-threaded, so delivering a live record after ListingCount >= 1 guarantees
        // TryReplayOne() has returned and armed the 1-minute idle backoff before we write spool files.
        Assert.True(SpinWait.SpinUntil(() => store.ListingCount >= 1, TimeSpan.FromSeconds(10)));
        log.Info("processor-ready");
        Assert.True(SpinWait.SpinUntil(() => cap.Records.Any(r => r.Message == "processor-ready"), TimeSpan.FromSeconds(10)));

        for (int i = 0; i < 20; i++)
        {
            store.WriteBatch([Spilled("spool-" + i)]);
        }

        await Stop(sp);

        Assert.DoesNotContain(cap.Records, r => r.Message.StartsWith("spool-", StringComparison.Ordinal));
        Assert.Equal(20, Directory.GetFiles(_dir, "*.logbuffer").Length);
    }

    // C2 review M4: the spool directory was listed on every empty-queue moment.
    [Fact]
    public async Task EmptySpool_IsNotListedOnEveryIdleMoment()
    {
        var store = new DiskBufferStore(_dir);
        var (sp, cap) = TestLogging.Build(async: true, configure: s => s.AddSingleton(store));
        IMLog<DeferredMinorFixTests> log = sp.GetRequiredService<IMLog<DeferredMinorFixTests>>();
        await Start(sp);

        for (int i = 0; i < 50; i++)
        {
            string message = "tick " + i;
            log.Info(message);
            Assert.True(SpinWait.SpinUntil(() => cap.Records.Any(r => r.Message == message), TimeSpan.FromSeconds(5)));
        }

        await Stop(sp);

        Assert.True(store.ListingCount <= 5, $"listings: {store.ListingCount}");
    }

    // C2 review M5: files were replayed in name order (prefix first), not oldest first.
    [Fact]
    public void Claim_TakesTheOldestFile_RegardlessOfPrefix()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Spilled("older")], "zzz");
        string older = Assert.Single(Directory.GetFiles(_dir, "*.logbuffer"));
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-1));
        store.WriteBatch([Spilled("newer")], "aaa");

        SpoolClaim first = Assert.IsType<SpoolClaim>(store.TryClaimNext());

        Assert.Equal("older", Assert.Single(first.Events).MessageTemplate);
    }

    // C2 review M7: the cached spool size never saw files removed from outside the process.
    [Fact]
    public void SpoolBytes_Resync_AfterExternalDelete()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Spilled("gone")]);
        File.Delete(Assert.Single(Directory.GetFiles(_dir, "*.logbuffer")));

        Assert.Null(store.TryClaimNext());

        Assert.Equal(0, store.SpoolBytes);
    }

    // C3 review M10: invalid file options failed late (every write) or were silently changed.
    [Theory]
    [InlineData("", "muonroi", 1024L, 1)]
    [InlineData("logs", "", 1024L, 1)]
    [InlineData("logs", "muonroi", 0L, 1)]
    [InlineData("logs", "muonroi", 1024L, 0)]
    public void EcsFileOptions_Invalid_FailAtConstruction(string directory, string prefix, long maxFileBytes, int retained)
    {
        var options = new MEcsFileOptions { Directory = directory, FilePrefix = prefix, MaxFileBytes = maxFileBytes, RetainedFiles = retained };

        Assert.ThrowsAny<ArgumentException>(() => new MEcsFileSink(options, new MLogMasker(new MLogMaskingOptions())));
    }

    // C3 review (declined to judge, now fixed): a live priority record the file could not take was lost.
    [Fact]
    public async Task LivePriorityRecord_RequiredWriteFails_IsSpilledAndRedelivered()
    {
        var sink = new FailFirstWriteSink();
        var (sp, _) = TestLogging.Build(async: true, configure: s =>
        {
            s.AddSingleton(new DiskBufferStore(_dir));
            s.AddSingleton<IMLogRequiredSink>(sink);
        });
        sp.GetServices<IHostedService>().OfType<LogBackgroundProcessor>().Single().ReplayIdleInterval = TimeSpan.FromMilliseconds(50);
        IMLog<DeferredMinorFixTests> log = sp.GetRequiredService<IMLog<DeferredMinorFixTests>>();

        await Start(sp);
        log.Audit("Approve", "Order", "O-42");
        bool redelivered = SpinWait.SpinUntil(() => sink.Written.Any(t => t.StartsWith("Audit:", StringComparison.Ordinal)), TimeSpan.FromSeconds(6));
        await Stop(sp);

        Assert.True(redelivered, "the audit record the file rejected was never written later");
        Assert.Empty(Directory.GetFiles(_dir, "*.logbuffer"));
    }

    private sealed class FailFirstWriteSink : IMLogRequiredSink
    {
        private int _writes;

        public ConcurrentQueue<string> Written { get; } = new();

        public void Write(LogEvent logEvent)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                throw new IOException("disk briefly full");
            }

            Written.Enqueue(logEvent.MessageTemplate);
        }

        public void Flush(bool durable)
        {
        }
    }

    private sealed class LegacyQueue : IMuonroiLogQueue
    {
        private readonly System.Threading.Channels.Channel<LogEvent> _channel = System.Threading.Channels.Channel.CreateUnbounded<LogEvent>();

        public long DroppedCount => 0;

        public bool TryEnqueue(LogEvent logEvent) => _channel.Writer.TryWrite(logEvent);

        public IAsyncEnumerable<LogEvent> ReadAllAsync(CancellationToken cancellationToken = default) => _channel.Reader.ReadAllAsync(cancellationToken);

        public IEnumerable<LogEvent> Drain()
        {
            while (_channel.Reader.TryRead(out LogEvent? logEvent))
            {
                yield return logEvent;
            }
        }

        public void Complete() => _channel.Writer.TryComplete();
    }
}
