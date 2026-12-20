using System.Reflection;
using Muonroi.Messaging.Abstractions.Attributes;

namespace Muonroi.Messaging.Abstractions.Tests;

public class IdempotentAttributeTests
{
    [Idempotent]
    private sealed class SampleIdempotentConsumer;

    [Fact]
    public void IdempotentAttribute_Targets_Class_And_Is_Discoverable()
    {
        AttributeUsageAttribute? usage = typeof(IdempotentAttribute).GetCustomAttribute<AttributeUsageAttribute>();
        IdempotentAttribute? applied = typeof(SampleIdempotentConsumer).GetCustomAttribute<IdempotentAttribute>();

        usage.Should().NotBeNull();
        usage!.ValidOn.Should().Be(AttributeTargets.Class);
        applied.Should().NotBeNull();
    }
}
