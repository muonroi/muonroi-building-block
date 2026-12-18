using Muonroi.Core.Abstractions.SeedWorks;
using CoreNotification = Muonroi.Core.Abstractions.SeedWorks.INotification;
using MediatorNotification = Muonroi.Mediator.Mediator.Interfaces.INotification;
using Internal = Muonroi.Messaging.Abstractions.InternalEvents;

namespace Muonroi.Messaging.Abstractions.Tests;

public class InternalNotificationEventsTests
{
    private sealed class SampleEntity : MEntity
    {
        public string Label { get; set; } = string.Empty;
    }

    [Fact]
    public void MEntityCreatedEvent_Stores_And_Mutates_Entity()
    {
        SampleEntity initial = new() { Label = "created-1" };
        SampleEntity updated = new() { Label = "created-2" };

        Internal.MEntityCreatedEvent<SampleEntity> evt = new(initial);

        evt.Should().BeAssignableTo<CoreNotification>();
        evt.Data.Should().BeSameAs(initial);

        evt.Data = updated;
        evt.Data.Should().BeSameAs(updated);
    }

    [Fact]
    public void MEntityChangedEvent_Stores_And_Mutates_Entity()
    {
        SampleEntity initial = new() { Label = "changed-1" };
        SampleEntity updated = new() { Label = "changed-2" };

        Internal.MEntityChangedEvent<SampleEntity> evt = new(initial);

        evt.Should().BeAssignableTo<MediatorNotification>();
        evt.Data.Should().BeSameAs(initial);

        evt.Data = updated;
        evt.Data.Should().BeSameAs(updated);
    }

    [Fact]
    public void MEntityDeletedEvent_Stores_And_Mutates_Entity()
    {
        SampleEntity initial = new() { Label = "deleted-1" };
        SampleEntity updated = new() { Label = "deleted-2" };

        Internal.MEntityDeletedEvent<SampleEntity> evt = new(initial);

        evt.Should().BeAssignableTo<CoreNotification>();
        evt.Data.Should().BeSameAs(initial);

        evt.Data = updated;
        evt.Data.Should().BeSameAs(updated);
    }

    [Fact]
    public void MEntitiesCreatedEvent_Stores_And_Mutates_Collection()
    {
        List<SampleEntity> initial = [new() { Label = "a" }, new() { Label = "b" }];
        List<SampleEntity> updated = [new() { Label = "c" }];

        Internal.MEntitiesCreatedEvent<SampleEntity> evt = new(initial);

        evt.Should().BeAssignableTo<CoreNotification>();
        evt.Data.Should().BeSameAs(initial);

        evt.Data = updated;
        evt.Data.Should().BeSameAs(updated);
    }

    [Fact]
    public void MEntitiesChangedEvent_Stores_And_Mutates_Collection()
    {
        List<SampleEntity> initial = [new() { Label = "a" }];
        List<SampleEntity> updated = [new() { Label = "b" }, new() { Label = "c" }];

        Internal.MEntitiesChangedEvent<SampleEntity> evt = new(initial);

        evt.Should().BeAssignableTo<CoreNotification>();
        evt.Data.Should().BeSameAs(initial);

        evt.Data = updated;
        evt.Data.Should().BeSameAs(updated);
    }

    [Fact]
    public void MEntitiesDeletedEvent_Stores_And_Mutates_Collection()
    {
        List<SampleEntity> initial = [new() { Label = "d1" }, new() { Label = "d2" }];
        List<SampleEntity> updated = [new() { Label = "d3" }];

        Internal.MEntitiesDeletedEvent<SampleEntity> evt = new(initial);

        evt.Should().BeAssignableTo<MediatorNotification>();
        evt.Data.Should().BeSameAs(initial);

        evt.Data = updated;
        evt.Data.Should().BeSameAs(updated);
    }
}
