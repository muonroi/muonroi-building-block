using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore.Migrations;
using Muonroi.Core.Abstractions.Ecosystem;
using Muonroi.Core.Abstractions.Security;
using Muonroi.Data.EntityFrameworkCore.Entity.DataSample;

namespace Muonroi.Data.EntityFrameworkCore.Tests;

public enum SampleSyncPermission
{
    None = 0,
    ReadItem = 1,
    WriteItem = 2
}

public class PermissionSyncAndDataSampleTests
{
    private sealed class DataSampleTestDbContext(DbContextOptions<DataSampleTestDbContext> options)
        : MDbContext(options, new NoMediator(), new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    private sealed class MigratedSqliteDbContext(DbContextOptions<MigratedSqliteDbContext> options)
        : MDbContext(options, new NoMediator(), new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    [DbContext(typeof(MigratedSqliteDbContext))]
    [Migration("20260101000001_InitialTestTable")]
    private sealed class InitialTestMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("CREATE TABLE IF NOT EXISTS __TestMigratedDummy (Id INTEGER PRIMARY KEY);");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS __TestMigratedDummy;");
        }
    }

    private sealed class FailingMigrationDbContext(DbContextOptions<FailingMigrationDbContext> options)
        : MDbContext(options, new NoMediator(), new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    [DbContext(typeof(FailingMigrationDbContext))]
    [Migration("20260101000002_FailingMigration")]
    private sealed class FailingTestMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("INVALID SQL SYNTAX THAT FAILS;");
        }
    }

    private sealed class CustomPermissionProvider(IEnumerable<PermissionDefinition> definitions) : IPermissionProvider
    {
        public IEnumerable<PermissionDefinition> GetPermissions() => definitions;
    }

    [Fact]
    public async Task PermissionSyncService_Syncs_Enums_Providers_Groups_And_Is_Idempotent()
    {
        DbContextOptions<DataSampleTestDbContext> options = new DbContextOptionsBuilder<DataSampleTestDbContext>()
            .UseInMemoryDatabase("PermSync_" + Guid.NewGuid())
            .Options;

        using DataSampleTestDbContext db = new(options);
        db.Permissions.Add(new MPermission { Name = "PreExistingNoUiKey", UiKey = "", IsGranted = true });
        db.Permissions.Add(new MPermission { Name = "PreExistingWithUiKey", UiKey = "custom.key", IsGranted = true });
        await db.SaveChangesAsync();

        CustomPermissionProvider provider = new(
        [
            new PermissionDefinition
            {
                GroupName = "Orders",
                GroupDisplayName = "Orders Group",
                Permissions = ["Orders.View", "Orders.Create", "PreExistingNoUiKey"]
            },
            new PermissionDefinition
            {
                GroupName = "Orders",
                GroupDisplayName = "Orders Group",
                Permissions = ["Orders.Delete", "Orders.View"]
            },
            new PermissionDefinition
            {
                GroupName = "",
                GroupDisplayName = "No Group",
                Permissions = ["Global.Ping"]
            }
        ]);

        PermissionSyncService<DataSampleTestDbContext> service = new(db, [provider]);

        await service.SyncPermissionsAsync();

        List<MPermission> synced = await db.Permissions.ToListAsync();
        synced.Should().Contain(p => p.Name == nameof(SampleSyncPermission.ReadItem));
        synced.Should().Contain(p => p.Name == nameof(SampleSyncPermission.WriteItem));
        synced.Should().Contain(p => p.Name == "Orders.View");
        synced.Should().Contain(p => p.Name == "Orders.Create");
        synced.Should().Contain(p => p.Name == "Orders.Delete");
        synced.Should().Contain(p => p.Name == "Global.Ping");
        synced.First(p => p.Name == "PreExistingNoUiKey").UiKey.Should().Be("PreExistingNoUiKey");
        synced.First(p => p.Name == "PreExistingWithUiKey").UiKey.Should().Be("custom.key");
        (await db.PermissionGroups.CountAsync()).Should().Be(1);

        int countAfterFirst = synced.Count;

        // Second run is idempotent (newPermissions.Count == 0)
        await service.SyncPermissionsAsync();
        (await db.Permissions.CountAsync()).Should().Be(countAfterFirst);
    }

    [Fact]
    public void DefaultLanguagesCreator_Seeds_And_Is_Idempotent()
    {
        DbContextOptions<DataSampleTestDbContext> options = new DbContextOptionsBuilder<DataSampleTestDbContext>()
            .UseInMemoryDatabase("LangSeed_" + Guid.NewGuid())
            .Options;

        using DataSampleTestDbContext db = new(options);
        DefaultLanguagesCreator<DataSampleTestDbContext> creator = new(db, new MDateTimeService());

        creator.Create();
        db.Languages.IgnoreQueryFilters().Count().Should().Be(2);

        creator.Create();
        db.Languages.IgnoreQueryFilters().Count().Should().Be(2);
    }

    [Fact]
    public void PermissionDataMigrator_Updates_Blank_UiKey_And_Preserves_Existing()
    {
        DbContextOptions<DataSampleTestDbContext> options = new DbContextOptionsBuilder<DataSampleTestDbContext>()
            .UseInMemoryDatabase("PermMigrator_" + Guid.NewGuid())
            .Options;

        using DataSampleTestDbContext db = new(options);
        db.Permissions.Add(new MPermission { Name = "P1", UiKey = "" });
        db.Permissions.Add(new MPermission { Name = "P2", UiKey = "keep.me" });
        db.SaveChanges();

        new PermissionDataMigrator<DataSampleTestDbContext>(db).Migrate();

        db.Permissions.First(p => p.Name == "P1").UiKey.Should().Be("P1");
        db.Permissions.First(p => p.Name == "P2").UiKey.Should().Be("keep.me");
    }

    [Fact]
    public void HostRoleAndUserCreator_Validates_Env_Password_And_Seeds_Idempotently()
    {
        string? originalEnv = Environment.GetEnvironmentVariable("MUONROI_SEED_ADMIN_PASSWORD");
        try
        {
            DbContextOptions<DataSampleTestDbContext> options = new DbContextOptionsBuilder<DataSampleTestDbContext>()
                .UseInMemoryDatabase("HostSeed_" + Guid.NewGuid())
                .Options;

            IMEcosystemRegistry registry = Substitute.For<IMEcosystemRegistry>();
            registry.Has(MCapability.Auth).Returns(true);
            registry.Has(MCapability.Logging).Returns(true);

            // Weak env password fails fast
            Environment.SetEnvironmentVariable("MUONROI_SEED_ADMIN_PASSWORD", "short");
            using (DataSampleTestDbContext dbFail = new(options))
            {
                HostRoleAndUserCreator<DataSampleTestDbContext> failCreator = new(dbFail, new MDateTimeService(), registry);
                Action act = () => failCreator.Create();
                act.Should().Throw<MConfigurationException>();
            }

            // Valid env password seeds user, role, permission, role-permission, user-role
            Environment.SetEnvironmentVariable("MUONROI_SEED_ADMIN_PASSWORD", "StrongPass!123");
            using DataSampleTestDbContext db = new(options);
            HostRoleAndUserCreator<DataSampleTestDbContext> creator = new(db, new MDateTimeService(), registry);
            creator.Create();

            db.Users.Count().Should().Be(1);
            db.Roles.Count().Should().Be(1);
            db.Permissions.Count().Should().Be(1);
            db.RolePermissions.Count().Should().Be(1);
            db.UserRoles.Count().Should().Be(1);

            // Second run skips everything idempotently
            creator.Create();
            db.Users.Count().Should().Be(1);
            db.Roles.Count().Should().Be(1);
            db.RolePermissions.Count().Should().Be(1);
            db.UserRoles.Count().Should().Be(1);

            // Random password path (no env var, no registry)
            Environment.SetEnvironmentVariable("MUONROI_SEED_ADMIN_PASSWORD", null);
            DbContextOptions<DataSampleTestDbContext> options2 = new DbContextOptionsBuilder<DataSampleTestDbContext>()
                .UseInMemoryDatabase("HostSeedRandom_" + Guid.NewGuid())
                .Options;
            using DataSampleTestDbContext db2 = new(options2);
            new InitialHostDbBuilder<DataSampleTestDbContext>(db2, new MDateTimeService()).Create();
            db2.Users.Count().Should().Be(1);
            db2.Languages.IgnoreQueryFilters().Count().Should().Be(2);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_SEED_ADMIN_PASSWORD", originalEnv);
        }
    }

    [Fact]
    public void MigrationManager_Sqlite_NoMigrations_Uses_EnsureCreated_And_Seeds()
    {
        using SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddSingleton(new DatabaseConfigs { DbType = "Sqlite" });
        builder.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
        builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
        builder.Services.AddDbContext<DataSampleTestDbContext>(opt => opt.UseSqlite(connection));
        builder.Services.AddScoped<IPermissionSyncService>(sp =>
            new PermissionSyncService<DataSampleTestDbContext>(sp.GetRequiredService<DataSampleTestDbContext>(), []));

        using WebApplication app = builder.Build();
        WebApplication returned = app.MigrateDatabase<DataSampleTestDbContext>();

        returned.Should().BeSameAs(app);
        using IServiceScope scope = app.Services.CreateScope();
        DataSampleTestDbContext db = scope.ServiceProvider.GetRequiredService<DataSampleTestDbContext>();
        db.Users.IgnoreQueryFilters().Count().Should().Be(1);
    }

    [Fact]
    public void MigrationManager_Relational_NonSqlite_Creates_Tables_When_Empty_And_Skips_When_Present()
    {
        using SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddSingleton(new DatabaseConfigs { DbType = "SqlServer" });
        builder.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
        builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
        builder.Services.AddDbContext<DataSampleTestDbContext>(opt => opt.UseSqlite(connection));
        builder.Services.AddScoped<IPermissionSyncService>(sp =>
            new PermissionSyncService<DataSampleTestDbContext>(sp.GetRequiredService<DataSampleTestDbContext>(), []));

        using WebApplication app = builder.Build();
        // First call: !HasTables() -> EnsureCreated
        app.MigrateDatabase<DataSampleTestDbContext>();
        // Second call: HasTables() == true -> skips EnsureCreated
        app.MigrateDatabase<DataSampleTestDbContext>();

        using IServiceScope scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<DataSampleTestDbContext>().Users.IgnoreQueryFilters().Count().Should().Be(1);
    }

    [Fact]
    public void MigrationManager_Sqlite_With_Pending_And_Applied_Migrations()
    {
        using SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddSingleton(new DatabaseConfigs { DbType = "Sqlite" });
        builder.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
        builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
        builder.Services.AddDbContext<MigratedSqliteDbContext>(opt => opt.UseSqlite(connection));
        IPermissionSyncService mockSync = Substitute.For<IPermissionSyncService>();
        mockSync.SyncPermissionsAsync().Returns(Task.CompletedTask);
        builder.Services.AddSingleton(mockSync);

        using WebApplication app = builder.Build();
        // First call: applies pending migration (20260101000001_InitialTestTable)
        app.MigrateDatabase<MigratedSqliteDbContext>();
        // Second call: 0 pending migrations, allMigrations.Count > 0
        app.MigrateDatabase<MigratedSqliteDbContext>();

        mockSync.Received(2).SyncPermissionsAsync();
    }

    [Fact]
    public void MigrationManager_Relational_With_Pending_Migration_Applies_Migrate()
    {
        using SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddSingleton(new DatabaseConfigs { DbType = "PostgreSql" });
        builder.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
        builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
        builder.Services.AddDbContext<MigratedSqliteDbContext>(opt => opt.UseSqlite(connection));
        IPermissionSyncService mockSync = Substitute.For<IPermissionSyncService>();
        mockSync.SyncPermissionsAsync().Returns(Task.CompletedTask);
        builder.Services.AddSingleton(mockSync);

        using WebApplication app = builder.Build();
        app.MigrateDatabase<MigratedSqliteDbContext>();

        mockSync.Received(1).SyncPermissionsAsync();
    }

    [Fact]
    public void MigrationManager_Sqlite_Failing_Migration_Checks_HasRequiredTables_Both_Branches()
    {
        // Branch 1: Migration fails after EF creates __EFMigrationsHistory -> HasRequiredTables returns true -> continues gracefully
        using (SqliteConnection emptyConn = new("DataSource=:memory:"))
        {
            emptyConn.Open();
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Services.AddSingleton(new DatabaseConfigs { DbType = "Sqlite" });
            builder.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
            builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
            builder.Services.AddDbContext<FailingMigrationDbContext>(opt => opt.UseSqlite(emptyConn));
            IPermissionSyncService mockSync = Substitute.For<IPermissionSyncService>();
            mockSync.SyncPermissionsAsync().Returns(Task.CompletedTask);
            builder.Services.AddSingleton(mockSync);

            using WebApplication app = builder.Build();
            app.MigrateDatabase<FailingMigrationDbContext>().Should().BeSameAs(app);
            mockSync.Received(1).SyncPermissionsAsync();
        }

        // Branch 2: Migration fails BUT tables already exist -> HasRequiredTables returns true -> continues without throwing
        using (SqliteConnection existingConn = new("DataSource=:memory:"))
        {
            existingConn.Open();
            using (SqliteCommand cmd = existingConn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE ExistingTable (Id INTEGER PRIMARY KEY);";
                cmd.ExecuteNonQuery();
            }

            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Services.AddSingleton(new DatabaseConfigs { DbType = "Sqlite" });
            builder.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
            builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
            builder.Services.AddDbContext<FailingMigrationDbContext>(opt => opt.UseSqlite(existingConn));
            IPermissionSyncService failingSync = Substitute.For<IPermissionSyncService>();
            failingSync.SyncPermissionsAsync().Returns<Task>(_ => throw new InvalidOperationException("sync boom"));
            builder.Services.AddSingleton(failingSync);

            using WebApplication app = builder.Build();
            // Should not throw — both migration catch (HasTables=true) and sync catch handle errors gracefully
            app.MigrateDatabase<FailingMigrationDbContext>().Should().BeSameAs(app);
        }
    }

    [Fact]
    public void MigrationManager_Handles_InMemory_Fallback_And_Double_Failure_Gracefully()
    {
        // InMemory provider: EnsureRelationalSchema throws because IRelationalDatabaseCreator is missing -> fallback EnsureCreated runs
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
        builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
        builder.Services.AddDbContext<DataSampleTestDbContext>(opt => opt.UseInMemoryDatabase("MigFallback_" + Guid.NewGuid()));
        IPermissionSyncService mockSync = Substitute.For<IPermissionSyncService>();
        mockSync.SyncPermissionsAsync().Returns(Task.CompletedTask);
        builder.Services.AddSingleton(mockSync);

        using WebApplication app = builder.Build();
        app.MigrateDatabase<DataSampleTestDbContext>().Should().BeSameAs(app);

        // Closed/disposed sqlite connection causes both primary and fallback EnsureCreated to fail (hits inner catch)
        SqliteConnection badConn = new("Data Source=invalid:\\/\\/:badpath/never.db");
        WebApplicationBuilder builder2 = WebApplication.CreateBuilder();
        builder2.Services.AddSingleton(new DatabaseConfigs { DbType = "Sqlite" });
        builder2.Services.AddSingleton(Substitute.For<IMLog<MDbContext>>());
        builder2.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
        builder2.Services.AddDbContext<DataSampleTestDbContext>(opt => opt.UseSqlite(badConn));
        builder2.Services.AddSingleton(mockSync);

        using WebApplication app2 = builder2.Build();
        app2.MigrateDatabase<DataSampleTestDbContext>().Should().BeSameAs(app2);
        badConn.Dispose();
    }
}
