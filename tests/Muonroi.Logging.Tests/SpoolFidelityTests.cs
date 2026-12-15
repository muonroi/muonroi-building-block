namespace Muonroi.Logging.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Diagnostics;
using Muonroi.Logging.Payload;
using Muonroi.Logging.Queueing;
using Xunit;

[Collection("LogMetrics")]
public sealed class SpoolFidelityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-fidelity-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static LogEvent Event(object?[]? properties = null, bool isPriority = true, LogLevel level = LogLevel.Error) =>
        new() { MessageTemplate = "m", Level = level, CategoryName = "c", Properties = properties ?? [], IsPriority = isPriority };

    [Fact]
    public void Spool_AtCap_DropsAndCounts()
    {
        var store = new DiskBufferStore(_dir, maxBytes: 1);
        store.WriteBatch([Event()]);
        int filesAfterFirst = Directory.GetFiles(_dir).Length;

        long dropped = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == MLogMetrics.MeterName && instrument.Name == "muonroi.log.dropped")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "reason" && (string?)tag.Value == "spool_full")
                {
                    dropped += value;
                }
            }
        });
        listener.Start();

        bool kept = store.WriteBatch([Event()]);

        Assert.False(kept);
        Assert.Equal(filesAfterFirst, Directory.GetFiles(_dir).Length);
        Assert.Equal(1, dropped);
    }

    [Fact]
    public void Spool_KeepsAuditPriority()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event(isPriority: true, level: LogLevel.Information)]);

        LogEvent recovered = Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events);

        Assert.True(recovered.IsPriority);
    }

    [Fact]
    public void Spool_KeepsPropertyTypes()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event([42, true, "x", new MLogJson("{\"a\":1}"), null])]);

        object?[] props = Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events).Properties;

        Assert.Equal(42L, Convert.ToInt64(props[0]));
        Assert.True(props[0] is int or long);
        Assert.Equal(true, props[1]);
        Assert.Equal("x", props[2]);
        Assert.Equal("{\"a\":1}", Assert.IsType<MLogJson>(props[3]).Json);
        Assert.Null(props[4]);
    }
}
