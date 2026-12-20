namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class MSagaDbContextTests
{
    public class TestSaga : IMuonroiSaga
    {
        public long Id { get; set; }
        public Guid CorrelationId { get; set; }
        public string? TenantId { get; set; } = string.Empty;
        public DateTime CreationTime { get; set; }
        public DateTime? LastModificationTime { get; set; }
    }

    public class TestSagaDbContext(
        DbContextOptions options,
        IMediator mediator,
        IMDateTimeService? dateTimeService = null,
        ISystemExecutionContextAccessor? executionContextAccessor = null)
        : MSagaDbContext(options, mediator, dateTimeService: dateTimeService, executionContextAccessor: executionContextAccessor)
    {
        public DbSet<TestSaga> TestSagas { get; set; }
    }

    [Fact]
    public async Task SaveChangesAsync_AutoInjects_TenantId_And_Timestamps()
    {
        // Arrange
        DbContextOptions options = new DbContextOptionsBuilder<TestSagaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        IMediator mediator = Substitute.For<IMediator>();
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext executionContext = Substitute.For<ISystemExecutionContext>();

        string expectedTenant = "tenant-saga-1";
        executionContext.TenantId.Returns(expectedTenant);
        accessor.Get().Returns(executionContext);

        using TestSagaDbContext db = new(options, mediator, executionContextAccessor: accessor);

        TestSaga saga = new() { CorrelationId = Guid.NewGuid() };

        // Act
        db.TestSagas.Add(saga);
        await db.SaveChangesAsync();

        // Assert
        Assert.Equal(expectedTenant, saga.TenantId);
        Assert.NotEqual(default, saga.CreationTime);
        Assert.NotNull(saga.LastModificationTime);
    }

    [Fact]
    public async Task SaveChangesAsync_Uses_Injected_DateTimeService_Preserves_TenantId_And_Updates_On_Modify()
    {
        DbContextOptions options = new DbContextOptionsBuilder<TestSagaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        IMediator mediator = Substitute.For<IMediator>();
        IMDateTimeService dateTimeService = Substitute.For<IMDateTimeService>();
        DateTime t1 = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        DateTime t2 = new(2026, 2, 1, 11, 0, 0, DateTimeKind.Utc);
        dateTimeService.UtcNow().Returns(t1, t2);

        using TestSagaDbContext db = new(options, mediator, dateTimeService: dateTimeService, executionContextAccessor: null);

        TestSaga saga = new()
        {
            CorrelationId = Guid.NewGuid(),
            TenantId = "explicit-tenant"
        };

        db.TestSagas.Add(saga);
        await db.SaveChangesAsync();

        saga.TenantId.Should().Be("explicit-tenant");
        saga.CreationTime.Should().Be(t1);
        saga.LastModificationTime.Should().Be(t1);

        // Modify existing saga
        db.Entry(saga).State = EntityState.Modified;
        await db.SaveChangesAsync();

        saga.CreationTime.Should().Be(t1);
        saga.LastModificationTime.Should().Be(t2);
    }

    [Fact]
    public async Task SaveChangesAsync_Null_Accessor_Sets_Empty_TenantId()
    {
        DbContextOptions options = new DbContextOptionsBuilder<TestSagaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using TestSagaDbContext db = new(options, Substitute.For<IMediator>(), dateTimeService: null, executionContextAccessor: null);

        TestSaga saga = new() { CorrelationId = Guid.NewGuid(), TenantId = null };
        db.TestSagas.Add(saga);
        await db.SaveChangesAsync();

        saga.TenantId.Should().Be(string.Empty);
    }
}
