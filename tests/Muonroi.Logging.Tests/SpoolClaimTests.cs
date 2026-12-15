namespace Muonroi.Logging.Tests;

using System;
using System.IO;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Queueing;
using Xunit;

[Collection("SelfDiagnostics")]
public sealed class SpoolClaimTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-claim-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static LogEvent Event(string template = "spilled") =>
        new() { MessageTemplate = template, Level = LogLevel.Error, CategoryName = "c", Properties = [], IsPriority = true };

    [Fact]
    public void Claim_ThenAck_DeletesFile()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event()]);

        SpoolClaim claim = Assert.IsType<SpoolClaim>(store.TryClaimNext());
        Assert.Equal("spilled", Assert.Single(claim.Events).MessageTemplate);
        Assert.Empty(Directory.GetFiles(_dir, "*.logbuffer"));

        store.Ack(claim);

        Assert.Empty(Directory.GetFiles(_dir));
        Assert.Null(store.TryClaimNext());
    }

    [Fact]
    public void Claim_ThenRelease_RestoresFile()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event()]);

        SpoolClaim claim = Assert.IsType<SpoolClaim>(store.TryClaimNext());
        store.Release(claim);

        Assert.Single(Directory.GetFiles(_dir, "*.logbuffer"));
        Assert.NotNull(store.TryClaimNext());
    }

    [Fact]
    public void Claim_IsExclusive_AcrossStores()
    {
        new DiskBufferStore(_dir).WriteBatch([Event()]);
        var first = new DiskBufferStore(_dir);
        var second = new DiskBufferStore(_dir);

        SpoolClaim? a = first.TryClaimNext();
        SpoolClaim? b = second.TryClaimNext();

        Assert.True(a is null ^ b is null);
    }

    [Fact]
    public void StaleClaim_FromDeadProcess_IsReclaimed_LiveOneIsNot()
    {
        var store = new DiskBufferStore(_dir);
        store.WriteBatch([Event("dead")]);
        SpoolClaim dead = Assert.IsType<SpoolClaim>(store.TryClaimNext());
        string deadClaimPath = dead.Path.Replace($".{Environment.ProcessId}.claimed", $".{int.MaxValue}.claimed", StringComparison.Ordinal);
        File.Move(dead.Path, deadClaimPath);
        store.WriteBatch([Event("live")]);
        SpoolClaim live = Assert.IsType<SpoolClaim>(store.TryClaimNext());

        int reclaimed = store.ReclaimStaleClaims();

        Assert.Equal(1, reclaimed);
        Assert.True(File.Exists(live.Path));
        Assert.Equal("dead", Assert.Single(Assert.IsType<SpoolClaim>(store.TryClaimNext()).Events).MessageTemplate);
    }
}
