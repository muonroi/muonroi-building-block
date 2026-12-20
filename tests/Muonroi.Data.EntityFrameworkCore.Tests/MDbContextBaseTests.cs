using Muonroi.Data.Abstractions.Entities;

namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class MDbContextBaseTests
{
    private sealed class AuditableItem : IAuditable
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public DateTime? CreatedDate { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime? UpdatedDate { get; set; }
        public string? UpdatedBy { get; set; }
    }

    private sealed class TestBaseDbContext : MDbContextBase<TestBaseDbContext>
    {
        public bool SiteSpecificCalled { get; private set; }
        public DbSet<AuditableItem> Items => Set<AuditableItem>();

        public TestBaseDbContext(DbContextOptions<TestBaseDbContext> options) : base(options)
        {
        }

        public TestBaseDbContext()
        {
        }

        protected override void ConfigureSharedConventions(ModelBuilder modelBuilder)
        {
            base.ConfigureSharedConventions(modelBuilder);
        }

        protected override void ConfigureTenantFilters(ModelBuilder modelBuilder)
        {
            base.ConfigureTenantFilters(modelBuilder);
        }

        protected override void ConfigureSiteSpecific(ModelBuilder modelBuilder)
        {
            SiteSpecificCalled = true;
            modelBuilder.Entity<AuditableItem>().HasKey(x => x.Id);
        }
    }

    [Fact]
    public void Parameterless_Constructor_Creates_Instance()
    {
        using TestBaseDbContext ctx = new();
        ctx.Should().NotBeNull();
    }

    [Fact]
    public async Task SaveChangesAsync_Applies_Audit_Rules_For_Add_Modify_And_Delete()
    {
        DbContextOptions<TestBaseDbContext> options = new DbContextOptionsBuilder<TestBaseDbContext>()
            .UseInMemoryDatabase("BaseCtx_" + Guid.NewGuid())
            .Options;

        using TestBaseDbContext ctx = new(options);

        AuditableItem autoCreated = new() { Id = 1, Title = "Auto" };
        DateTime presetCreated = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        AuditableItem presetItem = new() { Id = 2, Title = "Preset", CreatedDate = presetCreated };

        ctx.Items.AddRange(autoCreated, presetItem);
        int added = await ctx.SaveChangesAsync();

        added.Should().Be(2);
        ctx.SiteSpecificCalled.Should().BeTrue();
        autoCreated.CreatedDate.Should().NotBeNull();
        autoCreated.UpdatedDate.Should().BeNull();
        presetItem.CreatedDate.Should().Be(presetCreated);

        // Modify using overload with acceptAllChangesOnSuccess
        autoCreated.Title = "Updated";
        ctx.Items.Update(autoCreated);
        int modified = await ctx.SaveChangesAsync(acceptAllChangesOnSuccess: true);

        modified.Should().Be(1);
        autoCreated.UpdatedDate.Should().NotBeNull();

        // Delete (hits default/unmatched switch case)
        ctx.Items.Remove(presetItem);
        int deleted = await ctx.SaveChangesAsync();
        deleted.Should().Be(1);
    }
}
