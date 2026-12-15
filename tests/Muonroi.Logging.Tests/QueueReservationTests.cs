namespace Muonroi.Logging.Tests;

using System.Linq;
using Microsoft.Extensions.Logging;
using Muonroi.Logging.Abstractions.Models;
using Muonroi.Logging.Queueing;
using Xunit;

public class QueueReservationTests
{
    private static LogEvent Event(string template, bool priority = false) =>
        new() { MessageTemplate = template, Level = priority ? LogLevel.Error : LogLevel.Information, IsPriority = priority };

    [Fact]
    public void Reserve_ThenPublish_DeliversInOrder()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 10, priorityCapacity: 10);

        Assert.True(queue.TryReserve(isPriority: false));
        Assert.True(queue.TryReserve(isPriority: true));
        Assert.True(queue.Publish(Event("a")));
        Assert.True(queue.Publish(Event("b", priority: true)));

        Assert.Equal(new[] { "a", "b" }, queue.Drain().Select(e => e.MessageTemplate).ToArray());
    }

    [Fact]
    public void Reserve_AtCapacity_ReturnsFalse_CountsNormalDrop()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 1, priorityCapacity: 0);

        Assert.True(queue.TryReserve(isPriority: false));
        Assert.False(queue.TryReserve(isPriority: false));
        Assert.False(queue.TryReserve(isPriority: true));

        Assert.Equal(1, queue.DroppedCount);
    }

    [Fact]
    public void CancelReservation_ReturnsCapacity()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 1, priorityCapacity: 1);
        Assert.True(queue.TryReserve(isPriority: false));
        Assert.True(queue.TryReserve(isPriority: true));

        queue.CancelReservation(isPriority: false);
        queue.CancelReservation(isPriority: true);

        Assert.True(queue.TryReserve(isPriority: false));
        Assert.True(queue.TryReserve(isPriority: true));
    }

    [Fact]
    public void PublishAfterComplete_ReleasesAndCounts()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 1, priorityCapacity: 0);
        Assert.True(queue.TryReserve(isPriority: false));
        queue.Complete();

        Assert.False(queue.Publish(Event("late")));

        Assert.Equal(1, queue.DroppedCount);
        Assert.Empty(queue.Drain());
    }

    [Fact]
    public void Reserve_AfterComplete_IsRejected()
    {
        var queue = new MuonroiLogQueue(normalCapacity: 5, priorityCapacity: 5);
        queue.Complete();

        Assert.False(queue.TryReserve(isPriority: false));
        Assert.False(queue.TryReserve(isPriority: true));
        Assert.Equal(1, queue.DroppedCount);
    }
}
