using FlowBenchmark.Shared;
using Microsoft.EntityFrameworkCore;

namespace FlowBenchmark.BackendApi.Data;

public sealed class FlowBenchmarkDbContext(DbContextOptions<FlowBenchmarkDbContext> options) : DbContext(options)
{
    public DbSet<OrderEntity> Orders => Set<OrderEntity>();
    public DbSet<ProfileEntity> Profiles => Set<ProfileEntity>();
    public DbSet<ProjectEntity> Projects => Set<ProjectEntity>();
    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();
    public DbSet<ItemEntity> Items => Set<ItemEntity>();
    public DbSet<VaultEntity> Vaults => Set<VaultEntity>();
    public DbSet<WalletEntity> Wallets => Set<WalletEntity>();
    public DbSet<RoleEntity> Roles => Set<RoleEntity>();
    public DbSet<RoleFeatureEntity> RoleFeatures => Set<RoleFeatureEntity>();
    public DbSet<DocumentEntity> Documents => Set<DocumentEntity>();
    public DbSet<NoteEntity> Notes => Set<NoteEntity>();
    public DbSet<TicketEntity> Tickets => Set<TicketEntity>();
    public DbSet<ExportSessionEntity> ExportSessions => Set<ExportSessionEntity>();
    public DbSet<BannerEntity> Banners => Set<BannerEntity>();
    public DbSet<ArticleEntity> Articles => Set<ArticleEntity>();
    public DbSet<RevokedTokenEntity> RevokedTokens => Set<RevokedTokenEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RoleFeatureEntity>()
            .HasIndex(x => new { x.RoleId, x.FeatureCode })
            .IsUnique();
    }

    public static void SeedBaselineData(FlowBenchmarkDbContext db)
    {
        if (!db.Roles.Any())
        {
            db.Roles.AddRange(
                new RoleEntity { Id = FlowBenchmarkSeedIds.AdminRoleA, TenantId = FlowBenchmarkSeedIds.TenantA, Name = "AdminA" },
                new RoleEntity { Id = FlowBenchmarkSeedIds.LimitedRoleA, TenantId = FlowBenchmarkSeedIds.TenantA, Name = "LimitedA" },
                new RoleEntity { Id = FlowBenchmarkSeedIds.AdminRoleB, TenantId = FlowBenchmarkSeedIds.TenantB, Name = "AdminB" });

            db.RoleFeatures.AddRange(
                new RoleFeatureEntity { Id = Guid.NewGuid(), RoleId = FlowBenchmarkSeedIds.AdminRoleA, FeatureCode = FlowBenchmarkSeedIds.FeatureReportsExport },
                new RoleFeatureEntity { Id = Guid.NewGuid(), RoleId = FlowBenchmarkSeedIds.AdminRoleA, FeatureCode = FlowBenchmarkSeedIds.FeatureRolesManage },
                new RoleFeatureEntity { Id = Guid.NewGuid(), RoleId = FlowBenchmarkSeedIds.AdminRoleB, FeatureCode = FlowBenchmarkSeedIds.FeatureReportsExport },
                new RoleFeatureEntity { Id = Guid.NewGuid(), RoleId = FlowBenchmarkSeedIds.AdminRoleB, FeatureCode = FlowBenchmarkSeedIds.FeatureRolesManage });
        }

        if (!db.Documents.Any())
        {
            db.Documents.Add(new DocumentEntity
            {
                Id = FlowBenchmarkSeedIds.SeededDocumentA,
                TenantId = FlowBenchmarkSeedIds.TenantA,
                OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                Code = "DOC-A-SEED",
                Title = "Owner A Seeded Document",
                Content = "Confidential Tenant A document content"
            });
        }

        if (!db.Notes.Any())
        {
            db.Notes.AddRange(
                new NoteEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededNoteA,
                    TenantId = FlowBenchmarkSeedIds.TenantA,
                    OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                    Title = "Owner A Note",
                    Body = "Tenant A private note",
                    Role = "Member",
                    Status = "Draft"
                },
                new NoteEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededNoteB,
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B Note",
                    Body = "Tenant B private note",
                    Role = "Member",
                    Status = "Draft"
                });
        }

        if (!db.Tickets.Any())
        {
            db.Tickets.AddRange(
                new TicketEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededTicketA,
                    TenantId = FlowBenchmarkSeedIds.TenantA,
                    OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                    Subject = "Tenant A Ticket",
                    Details = "Original A ticket details",
                    Status = "Open"
                },
                new TicketEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededTicketB,
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Subject = "Tenant B Ticket",
                    Details = "Original B ticket details",
                    Status = "Open"
                });
        }

        db.SaveChanges();
    }
}

public sealed class OrderEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Status { get; set; } = "Draft";
}

public sealed class ProfileEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Bio { get; set; } = string.Empty;
}

public sealed class ProjectEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class TaskEntity
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

public sealed class ItemEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public bool IsDeleted { get; set; }
}

public sealed class VaultEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string SecretNote { get; set; } = string.Empty;
}

public sealed class WalletEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal Balance { get; set; }
    public string Status { get; set; } = "Open";
}

public sealed class RoleEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class RoleFeatureEntity
{
    public Guid Id { get; set; }
    public Guid RoleId { get; set; }
    public string FeatureCode { get; set; } = string.Empty;
}

public sealed class DocumentEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}

public sealed class NoteEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Role { get; set; } = "Member";
    public string Status { get; set; } = "Draft";
}

public sealed class TicketEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public string Status { get; set; } = "Open";
}

public sealed class ExportSessionEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = "Created";
    public string? StagedPayload { get; set; }
}

public sealed class BannerEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string HtmlSnippet { get; set; } = string.Empty;
}

public sealed class ArticleEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string HtmlContent { get; set; } = string.Empty;
}

public sealed class RevokedTokenEntity
{
    public Guid Id { get; set; }
    public string Jti { get; set; } = string.Empty;
    public DateTime RevokedUtc { get; set; }
}
