namespace Muonroi.RuleEngine.CEP.Tests;

public sealed class EfCoreCepConfigRepositoryTests
{
    [Fact]
    public async Task SaveAndGet_RoundTripsConfig_WithSqlite()
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext("tenant-a", null, null, "corr-a", null, null, false, [], "test"));

        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();
        await using CepConfigDbContext dbContext = CreateDbContext(connection);
        await dbContext.Database.EnsureCreatedAsync();

        EfCoreCepConfigRepository repository = new(
            dbContext,
            new StubDateTimeService(new DateTime(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc)),
            new MJsonSerializeService(),
            accessor);

        CepConfig saved = await repository.SaveAsync(new CepConfig
        {
            Id = "fraud",
            Name = "Fraud",
            WindowType = WindowType.Sliding,
            WindowSize = TimeSpan.FromSeconds(30),
            TimeToLive = TimeSpan.FromMinutes(5),
            CorrelationKey = "cardId",
            Metadata = new Dictionary<string, string> { ["threshold"] = "3" }
        });

        CepConfig? loaded = await repository.GetAsync("fraud");

        Assert.NotNull(loaded);
        Assert.Equal("tenant-a", saved.TenantId);
        Assert.Equal("Fraud", loaded!.Name);
        Assert.Equal("cardId", loaded.CorrelationKey);
        Assert.Equal("3", loaded.Metadata["threshold"]);
    }

    [Fact]
    public async Task ListAndDelete_AreTenantScoped_WithSqlite()
    {
        SystemExecutionContextAccessor accessor = new();
        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();
        await using CepConfigDbContext dbContext = CreateDbContext(connection);
        await dbContext.Database.EnsureCreatedAsync();

        EfCoreCepConfigRepository repository = new(
            dbContext,
            new StubDateTimeService(new DateTime(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc)),
            new MJsonSerializeService(),
            accessor);

        accessor.Set(new SystemExecutionContext("tenant-a", null, null, "corr-a", null, null, false, [], "test"));
        await repository.SaveAsync(new CepConfig { Id = "shared", Name = "Tenant A", WindowSize = TimeSpan.FromSeconds(10), TimeToLive = TimeSpan.FromSeconds(30) });

        accessor.Set(new SystemExecutionContext("tenant-b", null, null, "corr-b", null, null, false, [], "test"));
        await repository.SaveAsync(new CepConfig { Id = "shared", Name = "Tenant B", WindowSize = TimeSpan.FromSeconds(10), TimeToLive = TimeSpan.FromSeconds(30) });

        IReadOnlyList<CepConfig> tenantBItems = await repository.ListAsync();
        bool removed = await repository.DeleteAsync("shared");
        CepConfig? tenantBConfig = await repository.GetAsync("shared");

        accessor.Set(new SystemExecutionContext("tenant-a", null, null, "corr-a", null, null, false, [], "test"));
        CepConfig? tenantAConfig = await repository.GetAsync("shared");

        Assert.Single(tenantBItems);
        Assert.Equal("tenant-b", tenantBItems[0].TenantId);
        Assert.True(removed);
        Assert.Null(tenantBConfig);
        Assert.NotNull(tenantAConfig);
    }

    [Fact]
    public void AddCepWeb_UsesEfRepository_WhenConnectionStringConfigured()
    {
        ServiceCollection services = new();

        services.AddSingleton<Mediator.Mediator.Interfaces.IMediator, StubMediator>();
        services.AddCepWeb(options => options.PostgresConnectionString = "Host=localhost;Database=cep;Username=test;Password=test");

        ServiceDescriptor descriptor = Assert.Single(
            services, x => x.ServiceType == typeof(ICepConfigRepository));

        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        Assert.Equal("EfCoreCepConfigRepository", descriptor.ImplementationType?.Name);
    }

    [Fact]
    public async Task SaveUpdateDeleteAndFallbacks_WorkCorrectly_WithSqlite()
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(null, null, null, "corr-global", null, null, false, [], "test"));

        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();
        await using CepConfigDbContext dbContext = CreateDbContext(connection);
        await dbContext.Database.EnsureCreatedAsync();

        DateTime localTime = new(2026, 3, 9, 10, 0, 0, DateTimeKind.Local);
        NonUtcDateTimeService clock = new(localTime);
        EfCoreCepConfigRepository repository = new(
            dbContext,
            clock,
            new MJsonSerializeService(),
            accessor);

        CepConfig created = await repository.SaveAsync(new CepConfig
        {
            Id = "fraud",
            Name = "Fraud v1",
            Description = "  Initial  ",
            WindowType = WindowType.Tumbling,
            WindowSize = TimeSpan.FromSeconds(15),
            TimeToLive = TimeSpan.FromSeconds(45),
            CorrelationKey = "   "
        });

        Assert.Equal("_global", created.TenantId);
        Assert.Equal("Initial", created.Description);
        Assert.Equal("default", created.CorrelationKey);
        Assert.Equal(DateTimeKind.Utc, created.CreatedAtUtc.Kind);

        // Update existing entity preserves CreatedAtUtc
        clock.Current = new DateTime(2026, 3, 9, 11, 0, 0, DateTimeKind.Utc);
        CepConfig updated = await repository.SaveAsync(new CepConfig
        {
            Id = "fraud",
            Name = "Fraud v2",
            Description = "  ",
            WindowType = WindowType.Sliding,
            WindowSize = TimeSpan.FromSeconds(20),
            TimeToLive = TimeSpan.FromSeconds(60),
            CorrelationKey = "cardId"
        });

        Assert.Equal(created.CreatedAtUtc, updated.CreatedAtUtc);
        Assert.Equal("Fraud v2", updated.Name);
        Assert.Null(updated.Description);

        // Save with explicit non-global tenant
        CepConfig explicitTenant = await repository.SaveAsync(new CepConfig
        {
            Id = "explicit",
            TenantId = "tenant-explicit",
            Name = "Explicit Tenant",
            WindowSize = TimeSpan.FromSeconds(10),
            TimeToLive = TimeSpan.FromSeconds(30)
        });
        Assert.Equal("tenant-explicit", explicitTenant.TenantId);

        // Delete missing entity returns false
        Assert.False(await repository.DeleteAsync("does-not-exist"));

        // Direct row with invalid WindowType and null MetadataJson falls back gracefully
        dbContext.Configs.Add(new CepConfigEntity
        {
            Id = "corrupt",
            TenantId = "_global",
            Name = "Corrupt Row",
            WindowType = "InvalidWindowType",
            WindowSizeSeconds = 10,
            TimeToLiveSeconds = 30,
            CorrelationKey = "k",
            MetadataJson = "null",
            CreatedAtUtc = new DateTime(2026, 3, 9, 10, 0, 0, DateTimeKind.Local),
            UpdatedAtUtc = new DateTime(2026, 3, 9, 10, 5, 0, DateTimeKind.Unspecified)
        });
        await dbContext.SaveChangesAsync();

        CepConfig? mapped = await repository.GetAsync("corrupt");
        Assert.NotNull(mapped);
        Assert.Equal(WindowType.Sliding, mapped!.WindowType);
        Assert.Empty(mapped.Metadata);
        Assert.Equal(DateTimeKind.Utc, mapped.CreatedAtUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, mapped.UpdatedAtUtc.Kind);
    }

    [Fact]
    public void CepConfigDbContext_UsesExplicitSchema_WhenConfigured()
    {
        DbContextOptions<CepConfigDbContext> options = new DbContextOptionsBuilder<CepConfigDbContext>()
            .UseSqlite("DataSource=:memory:")
            .EnableServiceProviderCaching(false)
            .Options;

        using CepConfigDbContext dbContext = new(
            options,
            new StubMediator(),
            Microsoft.Extensions.Options.Options.Create(new CepOptions { Schema = "cep_custom" }));

        Assert.Equal("cep_custom", dbContext.Model.GetDefaultSchema());
    }

    private sealed class NonUtcDateTimeService(DateTime current) : IMDateTimeService
    {
        public DateTime Current { get; set; } = current;
        public DateTime Now() => Current;
        public DateTime UtcNow() => Current;
        public DateTime Today() => Current.Date;
        public DateTime UtcToday() => Current.Date;
        public double NowTs() => new DateTimeOffset(Current).ToUnixTimeSeconds();
        public double UtcNowTs() => new DateTimeOffset(Current).ToUnixTimeSeconds();
    }

    private static CepConfigDbContext CreateDbContext(SqliteConnection connection)
    {
        DbContextOptions<CepConfigDbContext> options = new DbContextOptionsBuilder<CepConfigDbContext>()
            .UseSqlite(connection)
            .Options;

        return new CepConfigDbContext(
            options,
            new StubMediator(),
            Microsoft.Extensions.Options.Options.Create(new CepOptions { Schema = null }));
    }
}
