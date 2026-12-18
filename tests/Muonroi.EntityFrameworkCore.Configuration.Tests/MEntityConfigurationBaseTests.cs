namespace Muonroi.EntityFrameworkCore.Configuration.Tests;

/// <summary>
/// Tests for <see cref="MEntityConfigurationBase{TEntity}"/> template method lifecycle,
/// default virtual hooks, site override composition, and EF Core assembly discovery.
/// </summary>
public class MEntityConfigurationBaseTests
{
    [Fact]
    public void Configure_MinimalSubclass_ExecutesDefaultVirtualHooksWithoutError()
    {
        var options = new DbContextOptionsBuilder<MinimalConfigDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using var ctx = new MinimalConfigDbContext(options);
        var entityType = ctx.Model.FindEntityType(typeof(SampleConfigurableEntity))!;

        entityType.GetTableName().Should().Be("CORE_BOOKINGS");
        entityType.GetSchema().Should().Be("core");
        entityType.FindPrimaryKey()!.Properties.Select(p => p.Name)
            .Should().ContainSingle().Which.Should().Be(nameof(SampleConfigurableEntity.Id));
        entityType.FindProperty(nameof(SampleConfigurableEntity.BookingNo))!.GetColumnName().Should().Be("BOOKING_NO");
        entityType.FindProperty(nameof(SampleConfigurableEntity.BookingNo))!.GetMaxLength().Should().Be(20);
        entityType.GetIndexes().Should().BeEmpty();
    }

    [Fact]
    public void Configure_ExecutesTemplateMethodsInExactOrder()
    {
        var callOrder = new List<string>();
        var options = new DbContextOptionsBuilder<OrderTrackingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using var ctx = new OrderTrackingDbContext(options, callOrder);
        _ = ctx.Model.FindEntityType(typeof(SampleConfigurableEntity));

        callOrder.Should().Equal(
            "ConfigureTable",
            "ConfigureCoreColumns",
            "ConfigureCoreIndexes",
            "ConfigureSiteColumns",
            "ConfigureSiteIndexes");
    }

    [Fact]
    public void Configure_SiteSubclass_OverridesCoreColumnsAndAddsSiteIndexes()
    {
        var options = new DbContextOptionsBuilder<SiteOverrideDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using var ctx = new SiteOverrideDbContext(options);
        var entityType = ctx.Model.FindEntityType(typeof(SampleConfigurableEntity))!;

        entityType.GetTableName().Should().Be("CORE_BOOKINGS");
        // Core column remapped by ConfigureSiteColumns
        var bookingProp = entityType.FindProperty(nameof(SampleConfigurableEntity.BookingNo))!;
        bookingProp.GetColumnName().Should().Be("SITE_BOOKING_NUMBER");
        bookingProp.GetMaxLength().Should().Be(50);

        // Site-specific column configured in ConfigureSiteColumns
        var siteRefProp = entityType.FindProperty(nameof(SampleConfigurableEntity.SiteReference))!;
        siteRefProp.GetColumnName().Should().Be("SITE_REF");
        siteRefProp.IsNullable.Should().BeFalse();

        // Both core and site indexes exist
        var indexedProperties = entityType.GetIndexes()
            .Select(i => string.Join(",", i.Properties.Select(p => p.Name)))
            .ToList();
        indexedProperties.Should().Contain(nameof(SampleConfigurableEntity.BookingNo));
        indexedProperties.Should().Contain(nameof(SampleConfigurableEntity.SiteReference));
    }

    [Fact]
    public void ApplyConfigurationsFromAssembly_DiscoversMEntityConfigurationBaseImplementations()
    {
        var options = new DbContextOptionsBuilder<DiscoverableConfigDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using var ctx = new DiscoverableConfigDbContext(options);

        var entityType = ctx.Model.FindEntityType(typeof(DiscoverableEntity));
        entityType.Should().NotBeNull();
        entityType!.GetTableName().Should().Be("DISCOVERABLE_ITEMS");
        entityType.FindProperty(nameof(DiscoverableEntity.Code))!.GetColumnName().Should().Be("ITEM_CODE");
        entityType.GetIndexes().Should().ContainSingle(i =>
            i.Properties.Count == 1 && i.Properties[0].Name == nameof(DiscoverableEntity.Code));
    }

    // ===========================
    // Test entities & DbContexts (distinct types avoid EF Core IModel cache collision)
    // ===========================

    private sealed class SampleConfigurableEntity
    {
        public int Id { get; set; }
        public string? BookingNo { get; set; }
        public string? SiteReference { get; set; }
    }

    private sealed class DiscoverableEntity
    {
        public int Id { get; set; }
        public string? Code { get; set; }
    }

    private sealed class MinimalConfigDbContext(DbContextOptions<MinimalConfigDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyConfiguration(new MinimalCoreEntityConfiguration());
        }
    }

    private sealed class OrderTrackingDbContext(
        DbContextOptions<OrderTrackingDbContext> options,
        List<string> callOrder) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyConfiguration(new OrderTrackingEntityConfiguration(callOrder));
        }
    }

    private sealed class SiteOverrideDbContext(DbContextOptions<SiteOverrideDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyConfiguration(new SiteOverrideEntityConfiguration());
        }
    }

    private sealed class DiscoverableConfigDbContext(DbContextOptions<DiscoverableConfigDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyConfigurationsFromAssembly(
                typeof(DiscoverableEntityConfiguration).Assembly,
                t => t == typeof(DiscoverableEntityConfiguration));
        }
    }

    /// <summary>
    /// Overrides only abstract members so default virtual methods on MEntityConfigurationBase run.
    /// </summary>
    private sealed class MinimalCoreEntityConfiguration : MEntityConfigurationBase<SampleConfigurableEntity>
    {
        protected override void ConfigureTable(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            builder.ToTable("CORE_BOOKINGS", "core");
            builder.HasKey(e => e.Id);
        }

        protected override void ConfigureCoreColumns(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            builder.Property(e => e.BookingNo).HasColumnName("BOOKING_NO").HasMaxLength(20);
        }
    }

    /// <summary>
    /// Base core configuration with core columns and core indexes, extendable by site subclasses.
    /// </summary>
    private class CoreWithIndexesEntityConfiguration : MEntityConfigurationBase<SampleConfigurableEntity>
    {
        protected override void ConfigureTable(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            builder.ToTable("CORE_BOOKINGS", "core");
            builder.HasKey(e => e.Id);
        }

        protected override void ConfigureCoreColumns(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            builder.Property(e => e.BookingNo).HasColumnName("BOOKING_NO").HasMaxLength(20);
        }

        protected override void ConfigureCoreIndexes(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            builder.HasIndex(e => e.BookingNo);
        }
    }

    /// <summary>
    /// Site subclass overriding site columns and site indexes on top of core configuration.
    /// </summary>
    private sealed class SiteOverrideEntityConfiguration : CoreWithIndexesEntityConfiguration
    {
        protected override void ConfigureSiteColumns(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            builder.Property(e => e.BookingNo).HasColumnName("SITE_BOOKING_NUMBER").HasMaxLength(50);
            builder.Property(e => e.SiteReference).HasColumnName("SITE_REF").IsRequired();
        }

        protected override void ConfigureSiteIndexes(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            builder.HasIndex(e => e.SiteReference);
        }
    }

    /// <summary>
    /// Records the exact call order of all 5 template methods.
    /// </summary>
    private sealed class OrderTrackingEntityConfiguration(List<string> calls)
        : MEntityConfigurationBase<SampleConfigurableEntity>
    {
        protected override void ConfigureTable(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            calls.Add(nameof(ConfigureTable));
            builder.HasKey(e => e.Id);
        }

        protected override void ConfigureCoreColumns(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            calls.Add(nameof(ConfigureCoreColumns));
        }

        protected override void ConfigureCoreIndexes(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            calls.Add(nameof(ConfigureCoreIndexes));
        }

        protected override void ConfigureSiteColumns(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            calls.Add(nameof(ConfigureSiteColumns));
        }

        protected override void ConfigureSiteIndexes(EntityTypeBuilder<SampleConfigurableEntity> builder)
        {
            calls.Add(nameof(ConfigureSiteIndexes));
        }
    }

    /// <summary>
    /// Configuration used to verify ApplyConfigurationsFromAssembly discovery.
    /// </summary>
    private sealed class DiscoverableEntityConfiguration : MEntityConfigurationBase<DiscoverableEntity>
    {
        protected override void ConfigureTable(EntityTypeBuilder<DiscoverableEntity> builder)
        {
            builder.ToTable("DISCOVERABLE_ITEMS");
            builder.HasKey(e => e.Id);
        }

        protected override void ConfigureCoreColumns(EntityTypeBuilder<DiscoverableEntity> builder)
        {
            builder.Property(e => e.Code).HasColumnName("ITEM_CODE");
        }

        protected override void ConfigureCoreIndexes(EntityTypeBuilder<DiscoverableEntity> builder)
        {
            builder.HasIndex(e => e.Code).IsUnique();
        }
    }
}
