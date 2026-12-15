namespace Muonroi.Logging.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Payload;
using Muonroi.Logging.Queueing;
using Xunit;

[Collection("LogMetrics")]
public sealed class SpoolReviewFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-review-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static LogEvent Event(string template = "m", object?[]? properties = null) =>
        new() { MessageTemplate = template, Level = LogLevel.Error, CategoryName = "c", Properties = properties ?? [], IsPriority = true };

    private static long SpoolBytes(string dir) =>
        Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length);

    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("no text");
    }

    [Fact]
    public void NonFiniteDoubles_AreSpooled_AsText()
    {
        var store = new DiskBufferStore(_dir);

        Assert.True(store.WriteBatch([Event(properties: [double.NaN, double.PositiveInfinity, 0.5])]));

        object?[] props = Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events).Properties;
        Assert.Equal("NaN", props[0]);
        Assert.Equal(double.PositiveInfinity.ToString(System.Globalization.CultureInfo.InvariantCulture), props[1]);
        Assert.Equal(0.5, props[2]);
    }

    [Fact]
    public void PropertyWhoseToStringThrows_KeepsRecord_WithPlaceholder()
    {
        var store = new DiskBufferStore(_dir);

        Assert.True(store.WriteBatch([Event(properties: [new ThrowingToString(), "after"])]));

        object?[] props = Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events).Properties;
        Assert.Contains("ToString failed", (string)props[0]!);
        Assert.Equal("after", props[1]);
    }

    [Fact]
    public void DecimalFloatAndULong_KeepTheirExactValue()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event(properties: [12345678901234567.89m, 1.1f, ulong.MaxValue])]);

        object?[] props = Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events).Properties;

        Assert.Equal("12345678901234567.89", props[0]);
        Assert.Equal("1.1", props[1]);
        Assert.Equal("18446744073709551615", props[2]);
    }

    [Fact]
    public void DefaultMLogJson_KeepsRecord()
    {
        var store = new DiskBufferStore(_dir);

        Assert.True(store.WriteBatch([Event(properties: [default(MLogJson)])]));

        Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events);
    }

    [Fact]
    public void Cap_IncludesTheNewFile()
    {
        var store = new DiskBufferStore(_dir, maxBytes: 1000);

        Assert.False(store.WriteBatch([Event(properties: [new string('x', 5000)])]));

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Cap_HoldsUnderConcurrentSpills()
    {
        var store = new DiskBufferStore(_dir, maxBytes: 1000);

        Parallel.For(0, 64, _ => store.WriteBatch([Event()]));

        Assert.True(SpoolBytes(_dir) <= 1000, $"spool is {SpoolBytes(_dir)} bytes");
    }

    [Fact]
    public void StaleClaim_SamePidOfAnEarlierRun_IsReclaimed()
    {
        // A container restart reuses the PID (often 1): the claim of the crashed run must still come back.
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event("crashed-run")]);
        SpoolClaim claim = Assert.IsType<SpoolClaim>(store.TryClaimNext());
        string earlierRun = Path.Combine(_dir, Path.GetFileName(claim.Path).Split('.')[0] + ".logbuffer." + Environment.ProcessId + "-1.claimed");
        File.Move(claim.Path, earlierRun);

        int reclaimed = new DiskBufferStore(_dir).ReclaimStaleClaims();

        Assert.Equal(1, reclaimed);
        Assert.Single(Directory.GetFiles(_dir, "*.logbuffer"));
    }

    [Fact]
    public void ReleasedFile_DoesNotBlockTheNextOne()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event("a")], "a");
        store.WriteBatch([Event("b")], "b");

        SpoolClaim first = Assert.IsType<SpoolClaim>(store.TryClaimNext());
        store.Release(first);
        SpoolClaim second = Assert.IsType<SpoolClaim>(store.TryClaimNext());

        Assert.Equal("a", Assert.Single(first.Events).MessageTemplate);
        Assert.Equal("b", Assert.Single(second.Events).MessageTemplate);
    }

    [Fact]
    public void PoisonFile_IsQuarantined_AfterMaxAttempts()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event("poison")]);

        for (int attempt = 0; attempt < DiskBufferStore.MaxReplayAttempts; attempt++)
        {
            store.Release(Assert.IsType<SpoolClaim>(store.TryClaimNext()));
        }

        Assert.Null(store.TryClaimNext());
        Assert.Single(Directory.GetFiles(_dir, "*.failed"));
        Assert.Empty(Directory.GetFiles(_dir, "*.logbuffer"));
    }
}
