namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

[Collection("SelfDiagnostics")]
public sealed class SpoolReplayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-replay-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static LogEvent Event(string template) =>
        new() { MessageTemplate = template, Level = LogLevel.Error, CategoryName = typeof(SpoolReplayTests).FullName!, Properties = [], IsPriority = true };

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
    public async Task RuntimeSpill_DeliveredWhileRunning()
    {
        var (sp, cap) = TestLogging.Build(async: true, configure: s =>
        {
            s.AddSingleton<IMuonroiLogQueue>(new MuonroiLogQueue(normalCapacity: 10, priorityCapacity: 0));
            s.AddSingleton(new DiskBufferStore(_dir));
        });
        await Start(sp);

        sp.GetRequiredService<IMLog<SpoolReplayTests>>().Error(new InvalidOperationException("x"), "spilled-at-runtime");
        bool delivered = SpinWait.SpinUntil(() => cap.Records.Any(r => r.Message == "spilled-at-runtime"), TimeSpan.FromSeconds(6));
        await Stop(sp);

        Assert.True(delivered, "spilled record was not delivered while the app was running");
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Replay_DeliveryFailure_KeepsFile()
    {
        new DiskBufferStore(_dir).WriteBatch([Event("keep-me")]);
        var failing = new FailingProvider();
        var (sp, _) = TestLogging.Build(async: true,
            configure: s => s.AddSingleton(new DiskBufferStore(_dir)),
            after: s => s.AddSingleton<ILoggerProvider>(failing));

        await Start(sp);
        bool attempted = SpinWait.SpinUntil(() => failing.Calls > 0, TimeSpan.FromSeconds(6));
        await Stop(sp);

        Assert.True(attempted, "replay never reached the provider");
        Assert.Single(Directory.GetFiles(_dir, "*.logbuffer"));
    }

    [Fact]
    public async Task Replay_YieldsToLiveRecords()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event("spool-1")], "a");
        store.WriteBatch([Event("spool-2")], "b");
        var queue = new MuonroiLogQueue(10, 10);
        var hook = new HookProvider();
        var (sp, cap) = TestLogging.Build(async: true,
            configure: s =>
            {
                s.AddSingleton<IMuonroiLogQueue>(queue);
                s.AddSingleton(new DiskBufferStore(_dir));
            },
            after: s => s.AddSingleton<ILoggerProvider>(hook));
        IMLog<SpoolReplayTests> log = sp.GetRequiredService<IMLog<SpoolReplayTests>>();

        // A live record arrives while the first spool file is being replayed: it must go before the second file.
        hook.OnMessage = message =>
        {
            if (message == "spool-1")
            {
                // A busy thread pool (as under full-suite load) delays the reader's continuation: the queue must still
                // count as not idle once a record is published, whether or not the continuation has run.
                int workers = Environment.ProcessorCount * 2;
                for (int i = 0; i < workers; i++)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(_ => Thread.Sleep(300), null);
                }

                log.Error(new InvalidOperationException("x"), "live");
            }
        };

        await Start(sp);
        SpinWait.SpinUntil(() => cap.Records.Count(r => r.Message is "live" or "spool-1" or "spool-2") == 3, TimeSpan.FromSeconds(6));
        await Stop(sp);

        List<string> order = cap.Records.Select(r => r.Message).Where(m => m is "live" or "spool-1" or "spool-2").ToList();
        Assert.Equal(3, order.Count);
        Assert.True(order.IndexOf("live") < order.IndexOf("spool-2"), string.Join(",", order));
    }

    private sealed class FailingProvider : ILoggerProvider
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ILogger CreateLogger(string categoryName) => new FailingLogger(this);

        public void Dispose()
        {
        }

        private sealed class FailingLogger(FailingProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                Interlocked.Increment(ref owner._calls);
                throw new IOException("sink down");
            }
        }
    }

    private sealed class HookProvider : ILoggerProvider
    {
        public Action<string>? OnMessage { get; set; }

        public ILogger CreateLogger(string categoryName) => new HookLogger(this);

        public void Dispose()
        {
        }

        private sealed class HookLogger(HookProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.OnMessage?.Invoke(formatter(state, exception));
        }
    }
}
