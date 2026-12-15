namespace Muonroi.Logging.Tests;

using System;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class AdmissionTests
{
    private sealed class Probe
    {
        private static int _reads;

        public static int Reads => Volatile.Read(ref _reads);

        public static void Reset() => Interlocked.Exchange(ref _reads, 0);

        public string Value
        {
            get
            {
                Interlocked.Increment(ref _reads);
                return "v";
            }
        }
    }

    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("scope ToString failed");
    }

    private static (IServiceProvider Services, MuonroiLogQueue Queue) Build(int normal, int priority)
    {
        var queue = new MuonroiLogQueue(normalCapacity: normal, priorityCapacity: priority);
        var (sp, _) = TestLogging.Build(async: true, configure: s => s.AddSingleton<IMuonroiLogQueue>(queue));
        return (sp, queue);
    }

    [Fact]
    public void FullQueue_NormalRecord_SkipsCaptureWork()
    {
        var (sp, queue) = Build(normal: 1, priority: 1);
        IMLog<AdmissionTests> log = sp.GetRequiredService<IMLog<AdmissionTests>>();
        log.Info("fills the queue");
        Probe.Reset();

        log.Info("payload {@Probe}", new Probe());

        Assert.Equal(0, Probe.Reads);
        Assert.Equal(1, queue.DroppedCount);
    }

    [Fact]
    public void Audit_IsPriorityBeforeCapture()
    {
        var (sp, queue) = Build(normal: 0, priority: 1);

        sp.GetRequiredService<IMLog<AdmissionTests>>().Audit("Approve", "Order", "O-42");

        Assert.Equal(0, queue.DroppedCount);
        Assert.Single(queue.Drain());
    }

    [Fact]
    public void ThrowingScope_DoesNotThrow_AndRecordIsKept()
    {
        // A scope whose ToString() throws is degraded to a placeholder, so capture no longer fails on it.
        var (sp, queue) = Build(normal: 2, priority: 1);
        IMLog<AdmissionTests> log = sp.GetRequiredService<IMLog<AdmissionTests>>();
        ILogger plain = sp.GetRequiredService<ILogger<AdmissionTests>>();

        Exception? thrown;
        using (plain.BeginScope(new ThrowingToString()))
        {
            thrown = Record.Exception(() => log.Info("capture fails"));
        }

        log.Info("next");

        Assert.Null(thrown);
        Assert.Equal(new[] { "capture fails", "next" }, queue.Drain().Select(e => e.MessageTemplate).ToArray());
    }
}
