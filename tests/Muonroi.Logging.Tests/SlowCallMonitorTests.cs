namespace Muonroi.Logging.Tests;

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Exceptions;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class SlowCallMonitorTests
{
    private static MSlowCallMonitor Monitor(TimeSpan? threshold) =>
        new(Options.Create(new MLogBoundaryOptions { SlowCallThreshold = threshold })) { SweepInterval = TimeSpan.FromMilliseconds(20) };

    private static (IMLog<SlowCallMonitorTests> Log, CapturingLoggerProvider Capture) Logging()
    {
        var (sp, cap) = TestLogging.Build(async: false);
        return (sp.GetRequiredService<IMLog<SlowCallMonitorTests>>(), cap);
    }

    private static int Warnings(CapturingLoggerProvider capture, string operation) =>
        capture.Records.Count(r => r.Message.Contains("still running", StringComparison.Ordinal) && r.Message.StartsWith(operation + " ", StringComparison.Ordinal));

    [Fact]
    public async Task SlowCall_PastThreshold_WarnsOnce()
    {
        var (log, capture) = Logging();
        using MSlowCallMonitor monitor = Monitor(TimeSpan.FromMilliseconds(100));

        using (monitor.Track("GetOrder", log))
        {
            await Task.Delay(400);
        }

        Assert.Equal(1, Warnings(capture, "GetOrder"));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, capture.Records.Single(r => r.Message.Contains("still running", StringComparison.Ordinal)).Level);
    }

    [Fact]
    public async Task SlowCall_FastCall_NoWarning()
    {
        var (log, capture) = Logging();
        using MSlowCallMonitor monitor = Monitor(TimeSpan.FromMilliseconds(100));

        monitor.Track("Fast", log).Dispose();
        await Task.Delay(250);

        Assert.Equal(0, Warnings(capture, "Fast"));
    }

    [Fact]
    public void SlowCall_Disabled_NoTimer()
    {
        var (log, _) = Logging();
        using MSlowCallMonitor monitor = Monitor(null);

        using IDisposable handle = monitor.Track("Any", log);

        Assert.False(monitor.IsSweeping);
        Assert.Equal(0, monitor.TrackedCount);
    }

    [Fact]
    public async Task SlowCall_Warning_CarriesCallerContext()
    {
        var (log, capture) = Logging();
        using MSlowCallMonitor monitor = Monitor(TimeSpan.FromMilliseconds(50));

        using (log.BeginProperty("order.id", "O-42"))
        using (monitor.Track("Approve", log))
        {
            await Task.Delay(300);
        }

        CapturedLog warning = capture.Records.Single(r => r.Message.StartsWith("Approve still running", StringComparison.Ordinal));
        Assert.Equal("O-42", warning.Scope["order.id"]);
        Assert.Equal("TENANT-1", warning.Scope["tenant.id"]);
    }

    [Fact]
    public async Task SlowCall_RaceWithCompletion_WarnsAtMostOnce()
    {
        var (log, capture) = Logging();
        using MSlowCallMonitor monitor = Monitor(TimeSpan.FromMilliseconds(30));

        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
        {
            IDisposable handle = monitor.Track("op-" + i, log);
            await Task.Delay(20 + (i % 30));
            handle.Dispose();
            handle.Dispose();
        })));
        await Task.Delay(100);

        Assert.All(Enumerable.Range(0, 200), i => Assert.True(Warnings(capture, "op-" + i) <= 1));
        Assert.Equal(0, monitor.TrackedCount);
    }
}
