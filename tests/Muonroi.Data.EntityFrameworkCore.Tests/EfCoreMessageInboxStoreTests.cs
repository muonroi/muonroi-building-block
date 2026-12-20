using Muonroi.Data.EntityFrameworkCore.Events;

namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class EfCoreMessageInboxStoreTests
{
    private static MEventOutboxDbContext CreateDb()
    {
        DbContextOptions<MEventOutboxDbContext> options = new DbContextOptionsBuilder<MEventOutboxDbContext>()
            .UseInMemoryDatabase("InboxDb_" + Guid.NewGuid())
            .Options;
        return new MEventOutboxDbContext(options, new NoMediator(), new TestLicenseGuard());
    }

    [Fact]
    public async Task HasBeenProcessedAsync_Returns_False_When_Not_Recorded()
    {
        using MEventOutboxDbContext db = CreateDb();
        EfCoreMessageInboxStore store = new(db);

        bool processed = await store.HasBeenProcessedAsync(Guid.NewGuid(), "OrderConsumer");

        processed.Should().BeFalse();
    }

    [Fact]
    public async Task RecordProcessedAsync_Adds_Entry_And_HasBeenProcessedAsync_Returns_True_After_Save()
    {
        using MEventOutboxDbContext db = CreateDb();
        EfCoreMessageInboxStore store = new(db);
        Guid messageId = Guid.NewGuid();

        await store.RecordProcessedAsync(messageId, "OrderConsumer");
        await db.SaveChangesAsync();

        (await store.HasBeenProcessedAsync(messageId, "OrderConsumer")).Should().BeTrue();
        (await store.HasBeenProcessedAsync(messageId, "OtherConsumer")).Should().BeFalse();

        MessageInbox saved = await db.MessageInbox.FirstAsync();
        saved.MessageId.Should().Be(messageId);
        saved.ConsumerName.Should().Be("OrderConsumer");
        saved.ProcessedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void MessageInbox_Default_Properties_Are_Initialized()
    {
        MessageInbox inbox = new();
        inbox.MessageId.Should().Be(Guid.Empty);
        inbox.ConsumerName.Should().BeEmpty();
        inbox.ProcessedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }
}
