namespace Muonroi.Logging.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

public class QueueOrderingTests
{
    [Fact]
    public async Task Async_Output_PreservesCallOrder()
    {
        var (sp, cap) = TestLogging.Build(async: true);

        var records = await TestLogging.RunAsync<QueueOrderingTests>(sp, cap, log =>
        {
            log.Info("a");
            log.Audit("b", "Order", "1");
            log.Error(new InvalidOperationException("boom"), "c");
            log.Warn("d");
            log.Info("e");
        });

        Assert.Equal(5, records.Count);
        Assert.Equal("a", records[0].Message);
        Assert.StartsWith("Audit: b ", records[1].Message);
        Assert.Equal("c", records[2].Message);
        Assert.Equal("d", records[3].Message);
        Assert.Equal("e", records[4].Message);
    }

    [Fact]
    public void TryEnqueue_NormalFull_ReturnsFalseAndCountsDrop()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 2, priorityCapacity: 2);

        Assert.True(queue.TryEnqueue(Normal()));
        Assert.True(queue.TryEnqueue(Normal()));
        Assert.False(queue.TryEnqueue(Normal()));
        Assert.Equal(1, queue.DroppedCount);
    }

    [Fact]
    public void TryEnqueue_AfterComplete_NormalIsCountedAsDropped()
    {
        var queue = new MuonroiLogQueue();
        queue.Complete();

        Assert.False(queue.TryEnqueue(Normal()));
        Assert.Equal(1, queue.DroppedCount);
    }

    [Fact]
    public void TryEnqueue_NormalFull_PriorityStillAccepted()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 1, priorityCapacity: 1);
        Assert.True(queue.TryEnqueue(Normal()));
        Assert.False(queue.TryEnqueue(Normal()));

        Assert.True(queue.TryEnqueue(new LogEvent { Level = LogLevel.Error, IsPriority = true }));
    }

    [Fact]
    public async Task ReadAllAsync_ReleasesCapacity()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 1, priorityCapacity: 1);
        Assert.True(queue.TryEnqueue(Normal()));
        Assert.False(queue.TryEnqueue(Normal()));

        await using var reader = queue.ReadAllAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());

        Assert.True(queue.TryEnqueue(Normal()));
    }

    [Fact]
    public void Writer_PriorityRejected_SpillsToDisk()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mlog-spill-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (sp, _) = TestLogging.Build(async: true, configure: s =>
            {
                s.AddSingleton<IMuonroiLogQueue>(new MuonroiLogQueue(normalCapacity: 10, priorityCapacity: 0));
                s.AddSingleton(new DiskBufferStore(dir));
            });

            // Hosted services are not started: the processor would recover (and delete) the spilled file.
            sp.GetRequiredService<IMLog<QueueOrderingTests>>().Error(new InvalidOperationException("x"), "spill");

            Assert.Single(Directory.GetFiles(dir, "*.logbuffer"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Async_ImmediateStop_DeliversRecordToSinks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mlog-imm-" + Guid.NewGuid().ToString("N"));
        try
        {
            int missing = 0;
            for (int i = 0; i < 50; i++)
            {
                var (sp, cap) = TestLogging.Build(async: true, configure: s => s.AddSingleton(new DiskBufferStore(dir)));
                var records = await TestLogging.RunAsync<QueueOrderingTests>(sp, cap, log => log.Info("one"));
                missing += 1 - records.Count;
            }

            Assert.Equal(0, missing);
            Assert.Empty(Directory.GetFiles(dir, "*.logbuffer"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static LogEvent Normal() => new() { Level = LogLevel.Information, MessageTemplate = "n" };
}
