namespace Muonroi.Messaging.Abstractions.Tests;

public class RoutingTableEntryTests
{
    [Fact]
    public void Constructor_Uses_IsActive_True_By_Default_And_Exposes_Properties()
    {
        RoutingTableEntry entry = new(
            MessageType: "Acme.Orders.OrderCreated",
            TenantId: "tenant-a",
            RuleCode: "VIP_ROUTE",
            Order: 1,
            TargetAddress: "rabbitmq://broker/vip-orders",
            FeelExpression: "amount > 1000");

        entry.MessageType.Should().Be("Acme.Orders.OrderCreated");
        entry.TenantId.Should().Be("tenant-a");
        entry.RuleCode.Should().Be("VIP_ROUTE");
        entry.Order.Should().Be(1);
        entry.TargetAddress.Should().Be("rabbitmq://broker/vip-orders");
        entry.FeelExpression.Should().Be("amount > 1000");
        entry.IsActive.Should().BeTrue();
    }

    [Fact]
    public void Constructor_Accepts_Null_FeelExpression_And_IsActive_False()
    {
        RoutingTableEntry entry = new(
            MessageType: "Acme.Orders.OrderCancelled",
            TenantId: "tenant-b",
            RuleCode: "FALLBACK",
            Order: 99,
            TargetAddress: "kafka://broker/orders-dlq",
            FeelExpression: null,
            IsActive: false);

        entry.FeelExpression.Should().BeNull();
        entry.IsActive.Should().BeFalse();
    }

    [Fact]
    public void Record_Supports_Equality_WithExpression_And_Deconstruction()
    {
        RoutingTableEntry original = new("Msg", "t1", "R1", 5, "queue://a", "x = 1", true);
        RoutingTableEntry copy = new("Msg", "t1", "R1", 5, "queue://a", "x = 1", true);
        RoutingTableEntry modified = original with { Order = 10, IsActive = false };

        original.Should().Be(copy);
        original.Should().NotBe(modified);
        modified.Order.Should().Be(10);
        modified.IsActive.Should().BeFalse();

        (string messageType, string tenantId, string ruleCode, int order, string targetAddress, string? feelExpression, bool isActive) = modified;
        messageType.Should().Be("Msg");
        tenantId.Should().Be("t1");
        ruleCode.Should().Be("R1");
        order.Should().Be(10);
        targetAddress.Should().Be("queue://a");
        feelExpression.Should().Be("x = 1");
        isActive.Should().BeFalse();
    }
}
