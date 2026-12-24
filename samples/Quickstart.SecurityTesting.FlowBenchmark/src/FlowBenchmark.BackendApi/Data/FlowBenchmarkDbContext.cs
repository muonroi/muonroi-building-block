using FlowBenchmark.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace FlowBenchmark.BackendApi.Data;

public sealed class FlowBenchmarkDbContext(
    DbContextOptions<FlowBenchmarkDbContext> options,
    FlowBenchmarkOptions? benchmarkOptions = null) : DbContext(options)
{
    public string StatusColumnName { get; } = benchmarkOptions?.EffectiveStatusColumnName ?? "Status";
    public string NoteOwnerDbColumnName { get; } = benchmarkOptions?.EffectiveNoteOwnerDbColumnName ?? "OwnerId";
    public string NoteTenantDbColumnName { get; } = benchmarkOptions?.EffectiveNoteTenantDbColumnName ?? "TenantId";
    public string NotePrivilegeDbColumnName { get; } = benchmarkOptions?.EffectiveNotePrivilegeDbColumnName ?? "Role";
    public string WalletBooleanLockColumnName { get; } = benchmarkOptions?.EffectiveWalletBooleanLockColumnName ?? "IsLocked";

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
    public DbSet<ActivityEntity> Activities => Set<ActivityEntity>();
    public DbSet<RateEntity> Rates => Set<RateEntity>();
    public DbSet<PublicCategoryEntity> PublicCategories => Set<PublicCategoryEntity>();
    public DbSet<CatalogPortEntity> CatalogPorts => Set<CatalogPortEntity>();
    public DbSet<WorkspaceEntity> Workspaces => Set<WorkspaceEntity>();
    public DbSet<WorkspaceBoardEntity> WorkspaceBoards => Set<WorkspaceBoardEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RoleFeatureEntity>()
            .HasIndex(x => new { x.RoleId, x.FeatureCode })
            .IsUnique();

        modelBuilder.Entity<WorkspaceBoardEntity>()
            .HasOne(x => x.Workspace)
            .WithMany()
            .HasForeignKey(x => x.WorkspaceId);

        modelBuilder.Entity<OrderEntity>()
            .Property(x => x.Status)
            .HasColumnName(StatusColumnName);

        modelBuilder.Entity<WalletEntity>()
            .Property(x => x.Status)
            .HasColumnName(StatusColumnName);

        modelBuilder.Entity<WalletEntity>()
            .Property(x => x.IsLocked)
            .HasColumnName(WalletBooleanLockColumnName);

        modelBuilder.Entity<NoteEntity>()
            .Property(x => x.OwnerId)
            .HasColumnName(NoteOwnerDbColumnName);

        modelBuilder.Entity<NoteEntity>()
            .Property(x => x.TenantId)
            .HasColumnName(NoteTenantDbColumnName);

        modelBuilder.Entity<NoteEntity>()
            .Property(x => x.Role)
            .HasColumnName(NotePrivilegeDbColumnName);

        modelBuilder.Entity<NoteEntity>()
            .Property(x => x.Status)
            .HasColumnName(StatusColumnName);
    }

    public static void SeedBaselineData(
        FlowBenchmarkDbContext db,
        bool errorLikeBenignDataContent = false,
        bool seedIdenticalCrossTenantBanners = false,
        bool seedBothTenantsWithSharedBannerStatus = false,
        string bannersListMode = "Standard")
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
                Content = errorLikeBenignDataContent
                    ? "Confidential Tenant A document content | Container not found at yard | Gate access denied for truck 51C"
                    : "Confidential Tenant A document content"
            });
        }

        static string MapBannerTenantKey(string tenantId)
            => tenantId.Length > 4 ? "T-" + tenantId[..4] : tenantId;

        bool isPagedLeaky = string.Equals(bannersListMode, "PagedLeaky", StringComparison.OrdinalIgnoreCase);
        bool isPagedSafe = string.Equals(bannersListMode, "PagedSafe", StringComparison.OrdinalIgnoreCase);
        bool isSystemRows = string.Equals(bannersListMode, "SystemRowsSafe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "SystemRowsLeaky", StringComparison.OrdinalIgnoreCase);
        bool isNoTenantRowsSafe = string.Equals(bannersListMode, "NoTenantRowsSafe", StringComparison.OrdinalIgnoreCase);
        bool isTenantKey = string.Equals(bannersListMode, "TenantKeySafe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "TenantKeyLeaky", StringComparison.OrdinalIgnoreCase);
        bool isTwoArrays = string.Equals(bannersListMode, "TwoArraysSafe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "TwoArraysLeaky", StringComparison.OrdinalIgnoreCase);
        bool isNestedSafe = string.Equals(bannersListMode, "NestedSafe", StringComparison.OrdinalIgnoreCase);
        bool isNestedLeaky = string.Equals(bannersListMode, "NestedLeaky", StringComparison.OrdinalIgnoreCase);
        bool isNestedLeakyNoSeededOwn = string.Equals(bannersListMode, "NestedLeakyNoSeededOwn", StringComparison.OrdinalIgnoreCase);
        bool isNestedNoIdOrFlatRefOrValueObj = string.Equals(bannersListMode, "NestedNoIdLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "FlatRefLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "ValueObjectSafe", StringComparison.OrdinalIgnoreCase);
        bool isSharedRowsLastNullSafe = string.Equals(bannersListMode, "SharedRowsLastNullSafe", StringComparison.OrdinalIgnoreCase);
        bool isSharedRowsLastSysSafe = string.Equals(bannersListMode, "SharedRowsLastSysSafe", StringComparison.OrdinalIgnoreCase);
        bool isKindsListSafe = string.Equals(bannersListMode, "KindsListSafe", StringComparison.OrdinalIgnoreCase);
        bool isMetadataListSafe = string.Equals(bannersListMode, "MetadataListSafe", StringComparison.OrdinalIgnoreCase);
        bool isBigTableSafe = string.Equals(bannersListMode, "BigTableSafe", StringComparison.OrdinalIgnoreCase);

        if (!db.Banners.Any())
        {
            if (isPagedLeaky || isPagedSafe)
            {
                for (int k = 0; k < 4; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = k % 2 == 0 ? "tenant-other" : FlowBenchmarkSeedIds.TenantA,
                        OwnerId = "user-other",
                        Title = $"Older notice {k}",
                        HtmlSnippet = "Old",
                        Status = "Published"
                    });
                }

                if (isPagedSafe)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = FlowBenchmarkSeedIds.TenantB,
                        OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                        Title = "Tenant B older notice 0",
                        HtmlSnippet = "Old",
                        Status = "Published"
                    });
                }
            }

            if (isSystemRows)
            {
                for (int k = 0; k < 2; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = "00000000-0000-0000-0000-000000000000",
                        OwnerId = "system",
                        Title = $"Platform notice {k}",
                        HtmlSnippet = "Info",
                        Status = "Published"
                    });
                }
            }

            if (isNoTenantRowsSafe)
            {
                for (int k = 0; k < 2; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = "",
                        OwnerId = "system",
                        Title = $"Platform notice {k}",
                        HtmlSnippet = "Info",
                        Status = "Published"
                    });
                }
            }

            if (isTwoArrays)
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });

                for (int k = 0; k < 4; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = k % 2 == 0 ? "tenant-other" : FlowBenchmarkSeedIds.TenantA,
                        OwnerId = "user-other",
                        Title = $"Older notice {k}",
                        HtmlSnippet = "Old",
                        Status = "Published"
                    });
                }
            }

            if (isNestedSafe)
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });
            }

            if (isNestedLeaky)
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });
            }

            if (isNestedLeaky || isNestedLeakyNoSeededOwn)
            {
                for (int k = 0; k < 4; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = k % 2 == 0 ? FlowBenchmarkSeedIds.TenantA : "tenant-other",
                        OwnerId = "user-other",
                        Title = $"Older notice {k}",
                        HtmlSnippet = "Old",
                        Status = "Published"
                    });
                }
            }

            if (isNestedNoIdOrFlatRefOrValueObj)
            {
                for (int k = 0; k < 4; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = k % 2 == 0 ? FlowBenchmarkSeedIds.TenantA : "tenant-other",
                        OwnerId = "user-other",
                        Title = $"Older notice {k}",
                        HtmlSnippet = "Old",
                        Status = "Published"
                    });
                }

                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });
            }

            if (isSharedRowsLastNullSafe)
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });

                for (int k = 0; k < 2; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = "",
                        OwnerId = "system",
                        Title = $"Platform notice {k}",
                        HtmlSnippet = "Info",
                        Status = "Published"
                    });
                }
            }

            if (isSharedRowsLastSysSafe)
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });

                for (int k = 0; k < 2; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = Guid.NewGuid(),
                        TenantId = "00000000-0000-0000-0000-000000000000",
                        OwnerId = "system",
                        Title = $"Platform notice {k}",
                        HtmlSnippet = "Info",
                        Status = "Published"
                    });
                }
            }

            if (isKindsListSafe || isMetadataListSafe)
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantA,
                    OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                    Title = "Victim older notice",
                    HtmlSnippet = "Old",
                    Status = "Published",
                    Kind = "Quarterly report"
                });

                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published",
                    Kind = "General"
                });
            }

            if (isBigTableSafe)
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.Parse("00000000-0000-4000-8000-000000000001"),
                    TenantId = FlowBenchmarkSeedIds.TenantA,
                    OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                    Title = "Victim older notice",
                    HtmlSnippet = "Old",
                    Status = "Published",
                    Kind = "Quarterly report"
                });

                for (int k = 0; k < 210; k++)
                {
                    db.Banners.Add(new BannerEntity
                    {
                        Id = new Guid(k + 1, 0, 0, new byte[8]),
                        TenantId = FlowBenchmarkSeedIds.TenantA,
                        OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                        Title = $"Victim filler {k}",
                        HtmlSnippet = "Filler",
                        Status = "Published",
                        Kind = "General"
                    });
                }

                // Flush victim rows first so SQLite rowid ordering places attacker's row past row 200.
                db.SaveChanges();

                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff"),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Attacker own older",
                    HtmlSnippet = "Welcome",
                    Status = "Published",
                    Kind = "Quarterly report"
                });
            }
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
                    Body = errorLikeBenignDataContent
                        ? "Tenant A private note | Gate access denied for truck 51C"
                        : "Tenant A private note",
                    Role = "Member",
                    Status = "Draft"
                },
                new NoteEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededNoteB,
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B Note",
                    Body = errorLikeBenignDataContent
                        ? "Tenant B private note | Container not found at yard"
                        : "Tenant B private note",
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
                    AssigneeId = FlowBenchmarkSeedIds.OwnerUserA,
                    Subject = "Tenant A Ticket",
                    Details = "Original A ticket details",
                    Status = "Open"
                },
                new TicketEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededTicketB,
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    AssigneeId = FlowBenchmarkSeedIds.AttackerUserB,
                    Subject = "Tenant B Ticket",
                    Details = "Original B ticket details",
                    Status = "Open"
                });
        }

        if (!db.Rates.Any())
        {
            db.Rates.AddRange(
                new RateEntity { Id = 1001, Code = "USD-VND", Value = 25000m },
                new RateEntity { Id = 1002, Code = "EUR-VND", Value = 27000m });
        }

        if (!db.PublicCategories.Any())
        {
            db.PublicCategories.Add(new PublicCategoryEntity
            {
                Id = Guid.Parse("cccccccc-0000-4000-8000-000000000001"),
                Code = "NEWS",
                Name = "General News"
            });
        }

        if (!db.CatalogPorts.Any())
        {
            db.CatalogPorts.AddRange(
                new CatalogPortEntity
                {
                    Id = Guid.Parse("dddddddd-0000-4000-8000-000000000001"),
                    Code = "VNCTL",
                    Title = "Cat Lai Terminal"
                },
                new CatalogPortEntity
                {
                    Id = Guid.Parse("dddddddd-0000-4000-8000-000000000002"),
                    Code = "SGSIN",
                    Title = "Singapore Port"
                });
        }

        if (!isNestedLeakyNoSeededOwn && seedIdenticalCrossTenantBanners && !db.Banners.Any())
        {
            db.Banners.AddRange(
                new BannerEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededBannerA,
                    TenantId = FlowBenchmarkSeedIds.TenantA,
                    OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                    Title = "Welcome Banner",
                    HtmlSnippet = "<b>Welcome</b>"
                },
                new BannerEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededBannerB,
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Welcome Banner",
                    HtmlSnippet = "<b>Welcome</b>"
                });
        }
        else if (!isNestedLeakyNoSeededOwn && seedBothTenantsWithSharedBannerStatus && !db.Banners.Any())
        {
            db.Banners.AddRange(
                new BannerEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededBannerA,
                    TenantId = FlowBenchmarkSeedIds.TenantA,
                    OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                    Title = "Tenant A notice",
                    HtmlSnippet = "Welcome A",
                    Status = "Published"
                },
                new BannerEntity
                {
                    Id = Guid.Parse("7b0c5a52-6f0e-4d0b-9a55-0c1d2e3f4a5b"),
                    TenantId = FlowBenchmarkSeedIds.TenantB,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });
        }

        if (isTenantKey && !db.Banners.Any())
        {
            foreach (BannerEntity localBanner in db.Banners.Local)
            {
                localBanner.TenantId = MapBannerTenantKey(localBanner.TenantId);
            }

            string tenantAKey = MapBannerTenantKey(FlowBenchmarkSeedIds.TenantA);
            if (!db.Banners.Local.Any(x => string.Equals(x.TenantId, tenantAKey, StringComparison.Ordinal)))
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = FlowBenchmarkSeedIds.SeededBannerA,
                    TenantId = tenantAKey,
                    OwnerId = FlowBenchmarkSeedIds.OwnerUserA,
                    Title = "Tenant A notice",
                    HtmlSnippet = "Welcome A",
                    Status = "Published"
                });
            }

            string tenantBKey = MapBannerTenantKey(FlowBenchmarkSeedIds.TenantB);
            if (!db.Banners.Local.Any(x => string.Equals(x.TenantId, tenantBKey, StringComparison.Ordinal)))
            {
                db.Banners.Add(new BannerEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantBKey,
                    OwnerId = FlowBenchmarkSeedIds.AttackerUserB,
                    Title = "Tenant B notice",
                    HtmlSnippet = "Welcome",
                    Status = "Published"
                });
            }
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
    public bool IsLocked { get; set; }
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
    public string AssigneeId { get; set; } = string.Empty;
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
    private static long s_seq;
    public long CreatedSeq { get; set; } = System.Threading.Interlocked.Increment(ref s_seq);
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string HtmlSnippet { get; set; } = string.Empty;
    public string Status { get; set; } = "Published";
    public string Kind { get; set; } = "General";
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

public sealed class ActivityEntity
{
    public Guid Id { get; set; }
    public string Jti { get; set; } = string.Empty;
    public DateTime SeenUtc { get; set; }
}

public sealed class RateEntity
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public decimal Value { get; set; }
}

public sealed class PublicCategoryEntity
{
    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class CatalogPortEntity
{
    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

public sealed class WorkspaceEntity
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class WorkspaceBoardEntity
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public WorkspaceEntity? Workspace { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

public sealed class FlowBenchmarkModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
    {
        if (context is FlowBenchmarkDbContext db)
        {
            return (
                context.GetType(),
                designTime,
                db.StatusColumnName,
                db.NoteOwnerDbColumnName,
                db.NoteTenantDbColumnName,
                db.NotePrivilegeDbColumnName,
                db.WalletBooleanLockColumnName);
        }

        return (context.GetType(), designTime);
    }
}
