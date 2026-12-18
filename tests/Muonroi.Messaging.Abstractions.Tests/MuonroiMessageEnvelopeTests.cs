namespace Muonroi.Messaging.Abstractions.Tests;

public class MuonroiMessageEnvelopeTests
{
    [Fact]
    public void DefaultConstructor_Sets_CorrelationId_SentAt_And_NullOptionalFields()
    {
        DateTimeOffset before = DateTimeOffset.UtcNow.AddSeconds(-1);

        MuonroiMessageEnvelope envelope = new();
        MuonroiMessageEnvelope second = new();

        envelope.TenantId.Should().BeNull();
        envelope.UserId.Should().BeNull();
        envelope.Username.Should().BeNull();
        envelope.AccessToken.Should().BeNull();
        envelope.CorrelationId.Should().NotBeNullOrWhiteSpace();
        envelope.CorrelationId.Should().HaveLength(32);
        envelope.CorrelationId.Should().NotBe(second.CorrelationId);
        envelope.SentAt.Should().BeOnOrAfter(before);
        envelope.SentAt.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Initializer_Sets_All_Properties_Accessible_Via_Interface()
    {
        DateTimeOffset sentAt = new(2026, 4, 15, 10, 30, 0, TimeSpan.Zero);

        IMuonroiMessageEnvelope envelope = new MuonroiMessageEnvelope
        {
            TenantId = "tenant-42",
            UserId = "user-7",
            Username = "alice",
            CorrelationId = "corr-custom-123",
            AccessToken = "token-abc",
            SentAt = sentAt
        };

        envelope.TenantId.Should().Be("tenant-42");
        envelope.UserId.Should().Be("user-7");
        envelope.Username.Should().Be("alice");
        envelope.CorrelationId.Should().Be("corr-custom-123");
        envelope.AccessToken.Should().Be("token-abc");
        envelope.SentAt.Should().Be(sentAt);
    }
}
