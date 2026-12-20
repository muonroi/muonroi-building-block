using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Core.Helpers;
using Muonroi.Mediator.Mediator.Interfaces;
using NSubstitute;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests.Stores;

public sealed class EfCoreDecisionTableStoreTests
{
    private static readonly Assembly DtAssembly = typeof(DecisionTableExecutor).Assembly;
    private static readonly Type DbContextType = DtAssembly.GetType("Muonroi.RuleEngine.DecisionTable.Stores.Persistence.DecisionTableDbContext")!;
    private static readonly Type StoreType = DtAssembly.GetType("Muonroi.RuleEngine.DecisionTable.Stores.EfCoreDecisionTableStore")!;
    private static readonly Type MigratorType = DtAssembly.GetType("Muonroi.RuleEngine.DecisionTable.Stores.Persistence.DecisionTableDatabaseMigrator")!;

    private sealed class SqliteDateTimeOffsetModelCustomizer(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            DateTimeOffsetToBinaryConverter converter = new();
            foreach (IMutableEntityType entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (IMutableProperty prop in entityType.GetProperties())
                {
                    if (prop.ClrType == typeof(DateTimeOffset) || prop.ClrType == typeof(DateTimeOffset?))
                    {
                        prop.SetValueConverter(converter);
                    }
                }
            }
        }
    }

    private sealed class SqliteTestHarness : IDisposable
    {
        public SqliteConnection Connection { get; }
        public DbContext DbContext { get; }
        public IDecisionTableStore Store { get; }
        public ServiceProvider Provider { get; }

        public SqliteTestHarness(DecisionTableEngineOptions? engineOptions = null, bool ensureCreated = true)
        {
            Connection = new SqliteConnection("Data Source=:memory:");
            Connection.Open();

            DecisionTableEngineOptions opts = engineOptions ?? new DecisionTableEngineOptions
            {
                SqlServerConnectionString = "Data Source=:memory:",
                Schema = "dbo",
                AutoMigrateDatabase = true
            };

            Type builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(DbContextType);
            DbContextOptionsBuilder builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
            builder.UseSqlite(Connection);
            builder.ReplaceService<IModelCustomizer, SqliteDateTimeOffsetModelCustomizer>();

            IMediator mediator = Substitute.For<IMediator>();
            IOptions<DecisionTableEngineOptions> optionsAccessor = Options.Create(opts);

            DbContext = (DbContext)Activator.CreateInstance(
                DbContextType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: [builder.Options, mediator, optionsAccessor, null, null],
                culture: null)!;

            if (ensureCreated)
            {
                DbContext.Database.EnsureCreated();
            }

            IMJsonSerializeService json = new MJsonSerializeService();
            IMDateTimeService clock = Substitute.For<IMDateTimeService>();
            DateTime tick = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            clock.UtcNow().Returns(_ =>
            {
                tick = tick.AddSeconds(1);
                return tick;
            });

            Store = (IDecisionTableStore)Activator.CreateInstance(
                StoreType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: [DbContext, json, clock],
                culture: null)!;

            ServiceCollection sc = new();
            sc.AddSingleton(DbContextType, DbContext);
            sc.AddSingleton(optionsAccessor);
            Provider = sc.BuildServiceProvider();
        }

        public void Dispose()
        {
            Provider.Dispose();
            DbContext.Dispose();
            Connection.Dispose();
        }
    }

    private static DecisionTableModel CreateTable(
        string id,
        string name,
        string? tenantId = null,
        HitPolicy policy = HitPolicy.First,
        string description = "desc")
    {
        return new DecisionTableModel
        {
            Id = id,
            Name = name,
            Description = description,
            TenantId = tenantId,
            HitPolicy = policy,
            InputColumns = [new DecisionTableColumn { Name = "Age", DataType = "number" }],
            OutputColumns = [new DecisionTableColumn { Name = "Res", DataType = "string" }],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = $"{id}-r1",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = ">= 18" }],
                    OutputCells = [new DecisionTableCell { Expression = "A" }]
                },
                new DecisionTableRow
                {
                    Id = $"{id}-r2",
                    Order = 2,
                    InputCells = [new DecisionTableCell { Expression = "< 18" }],
                    OutputCells = [new DecisionTableCell { Expression = "B" }]
                }
            ]
        };
    }

    [Fact]
    public async Task EfCoreStore_CrudQueryBulkReorderVersionAndAudit_WorkEndToEnd()
    {
        using SqliteTestHarness harness = new();
        IDecisionTableStore store = harness.Store;

        // Save (create) & GetById
        DecisionTableModel t1 = CreateTable("t1", "AlphaPricing", "tenant-1", HitPolicy.First, "alpha desc");
        t1.CreatedAt = default; // exercise fallback timestamp
        await store.SaveAsync(t1, actor: "alice", reason: "init");

        DecisionTableModel? loaded = await store.GetByIdAsync("t1");
        loaded.Should().NotBeNull();
        loaded!.Name.Should().Be("AlphaPricing");
        loaded.Version.Should().Be(1);

        (await store.GetByIdAsync("missing")).Should().BeNull();

        // Save (update)
        t1.Name = "AlphaPricingV2";
        await store.SaveAsync(t1, actor: "bob", reason: "update");
        DecisionTableModel? updated = await store.GetByIdAsync("t1");
        updated!.Version.Should().Be(2);
        updated.Name.Should().Be("AlphaPricingV2");

        // BulkUpsert
        DecisionTableModel t2 = CreateTable("t2", "BetaRules", "tenant-2", HitPolicy.Unique, "beta rules");
        t2.CreatedAt = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.FromHours(2)); // non-default CreatedAt
        DecisionTableModel t3 = CreateTable("t3", "GammaRules", "tenant-1", HitPolicy.Collect, "gamma");

        DecisionTableBulkResult bulkUpsert = await store.BulkUpsertAsync([t2, t3], actor: "carol", reason: "seed");
        bulkUpsert.ProcessedCount.Should().Be(2);
        bulkUpsert.Ids.Should().Equal("t2", "t3");

        // GetAllAsync
        IReadOnlyList<DecisionTableModel> all = await store.GetAllAsync(1, 10);
        all.Should().HaveCount(3);

        // QueryAsync with all filters (search, tenantId, hitPolicy, paging)
        DecisionTablePageResult filtered = await store.QueryAsync(new DecisionTableQuery
        {
            Page = 0,
            PageSize = 500,
            Search = "Beta",
            TenantId = "tenant-2",
            HitPolicy = HitPolicy.Unique
        });
        filtered.Page.Should().Be(1);
        filtered.PageSize.Should().Be(200);
        filtered.Total.Should().Be(1);
        filtered.Items.Should().ContainSingle(x => x.Id == "t2");

        // ReorderRowsAsync: missing id, invalid row list, valid reorder
        (await store.ReorderRowsAsync("missing", ["a"])).Should().BeFalse();
        (await store.ReorderRowsAsync("t1", ["t1-r1"])).Should().BeFalse();
        (await store.ReorderRowsAsync("t1", ["t1-r1", "wrong-id"])).Should().BeFalse();

        bool reordered = await store.ReorderRowsAsync("t1", ["t1-r2", "t1-r1"], actor: "dave", reason: "swap");
        reordered.Should().BeTrue();
        DecisionTableModel? afterReorder = await store.GetByIdAsync("t1");
        afterReorder!.Rows.Select(r => r.Id).Should().Equal("t1-r2", "t1-r1");
        afterReorder.Version.Should().Be(3);

        // Version history & GetVersion
        IReadOnlyList<DecisionTableVersionSnapshot> history = await store.GetVersionHistoryAsync("t1", page: 1, pageSize: 10);
        history.Should().HaveCount(3);
        history[0].Version.Should().Be(3);
        history[0].ChangeType.Should().Be("reorder");

        DecisionTableVersionSnapshot? v2 = await store.GetVersionAsync("t1", 2);
        v2.Should().NotBeNull();
        v2!.ChangeType.Should().Be("update");
        (await store.GetVersionAsync("t1", 99)).Should().BeNull();

        // Audit trail (filtered and unfiltered)
        IReadOnlyList<DecisionTableAuditEntry> t1Audits = await store.GetAuditTrailAsync("t1");
        t1Audits.Should().NotBeEmpty();
        IReadOnlyList<DecisionTableAuditEntry> allAudits = await store.GetAuditTrailAsync();
        allAudits.Count.Should().BeGreaterThan(t1Audits.Count);

        // BulkDelete empty/whitespace ids
        DecisionTableBulkResult emptyDel = await store.BulkDeleteAsync(["", "  "]);
        emptyDel.ProcessedCount.Should().Be(0);

        // DeleteAsync & BulkDeleteAsync
        await store.DeleteAsync("t3");
        (await store.GetByIdAsync("t3")).Should().BeNull();

        DecisionTableBulkResult bulkDel = await store.BulkDeleteAsync(["t2", "t2", "non-existent"], actor: "eve", reason: "cleanup");
        bulkDel.ProcessedCount.Should().Be(1);
        bulkDel.Ids.Should().Equal("t2");

        // IncludeDeleted query
        DecisionTablePageResult withDeleted = await store.QueryAsync(new DecisionTableQuery { IncludeDeleted = true });
        withDeleted.Total.Should().Be(3);

        DecisionTablePageResult activeOnly = await store.QueryAsync(new DecisionTableQuery { IncludeDeleted = false });
        activeOnly.Total.Should().Be(1);
    }

    [Fact]
    public async Task DecisionTableDatabaseMigrator_CoversDisabledEmptyExistingTablesAndStopAsync()
    {
        // 1. Disabled / missing connection string -> no-op
        using (SqliteTestHarness harness = new(
                   new DecisionTableEngineOptions { AutoMigrateDatabase = false, SqlServerConnectionString = "x" },
                   ensureCreated: false))
        {
            IHostedService migrator = (IHostedService)Activator.CreateInstance(
                MigratorType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [harness.Provider, Options.Create(new DecisionTableEngineOptions { AutoMigrateDatabase = false, SqlServerConnectionString = "x" })],
                null)!;

            await migrator.StartAsync(CancellationToken.None);
            await migrator.StopAsync(CancellationToken.None);
        }

        // 2. Empty DB with information_schema attached -> EnsureCreatedAsync path
        using (SqliteTestHarness harness = new(
                   new DecisionTableEngineOptions { SqlServerConnectionString = "Data Source=:memory:", Schema = "", AutoMigrateDatabase = true },
                   ensureCreated: false))
        {
            AttachInfoSchema(harness.Connection, insertExistingTable: false, createOtherTableInMain: false);
            IHostedService migrator = (IHostedService)Activator.CreateInstance(
                MigratorType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [harness.Provider, Options.Create(new DecisionTableEngineOptions { SqlServerConnectionString = "Data Source=:memory:", Schema = "", AutoMigrateDatabase = true })],
                null)!;

            await migrator.StartAsync(CancellationToken.None);
            // Tables now exist — verify we can save a table
            await harness.Store.SaveAsync(CreateTable("m1", "Migrated"));
            (await harness.Store.GetByIdAsync("m1")).Should().NotBeNull();
        }

        // 3. DB already has another table (HasTablesAsync == true) but context tables not in information_schema -> CreateTablesAsync path
        using (SqliteTestHarness harness = new(
                   new DecisionTableEngineOptions { PostgresConnectionString = "Host=mem", Schema = "dbo", AutoMigrateDatabase = true },
                   ensureCreated: false))
        {
            AttachInfoSchema(harness.Connection, insertExistingTable: false, createOtherTableInMain: true);
            IHostedService migrator = (IHostedService)Activator.CreateInstance(
                MigratorType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [harness.Provider, Options.Create(new DecisionTableEngineOptions { PostgresConnectionString = "Host=mem", Schema = "dbo", AutoMigrateDatabase = true })],
                null)!;

            await migrator.StartAsync(CancellationToken.None);
            await harness.Store.SaveAsync(CreateTable("m2", "CreatedTables"));
            (await harness.Store.GetByIdAsync("m2")).Should().NotBeNull();
        }

        // 4. Context tables already exist in information_schema -> early return path
        using (SqliteTestHarness harness = new(
                   new DecisionTableEngineOptions { PostgresConnectionString = "Host=mem", Schema = "dbo", AutoMigrateDatabase = true },
                   ensureCreated: false))
        {
            AttachInfoSchema(harness.Connection, insertExistingTable: true, createOtherTableInMain: false);
            IHostedService migrator = (IHostedService)Activator.CreateInstance(
                MigratorType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [harness.Provider, Options.Create(new DecisionTableEngineOptions { PostgresConnectionString = "Host=mem", Schema = "dbo", AutoMigrateDatabase = true })],
                null)!;

            await migrator.StartAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task InMemoryStore_CoversRemainingEdgeCases()
    {
        InMemoryDecisionTableStore store = new(new MJsonSerializeService());

        // Missing id / deleted id / non-existent version history & version
        (await store.GetByIdAsync("missing")).Should().BeNull();
        (await store.GetVersionHistoryAsync("missing")).Should().BeEmpty();
        (await store.GetVersionAsync("missing", 1)).Should().BeNull();
        (await store.ReorderRowsAsync("missing", ["r1"])).Should().BeFalse();
        (await store.BulkDeleteAsync(["", "missing"])).ProcessedCount.Should().Be(0);

        DecisionTableModel table = CreateTable("im1", "MemTable", "t1", HitPolicy.First);
        table.CreatedAt = default;
        await store.SaveAsync(table);
        await store.SaveAsync(table); // update existing

        (await store.GetVersionAsync("im1", 99)).Should().BeNull();
        (await store.ReorderRowsAsync("im1", ["im1-r1"])).Should().BeFalse();
        (await store.ReorderRowsAsync("im1", ["im1-r1", "wrong"])).Should().BeFalse();

        IReadOnlyList<DecisionTableModel> all = await store.GetAllAsync(1, 10);
        all.Should().ContainSingle(x => x.Id == "im1");

        await store.DeleteAsync("im1");
        (await store.GetByIdAsync("im1")).Should().BeNull();
        (await store.ReorderRowsAsync("im1", ["im1-r1", "im1-r2"])).Should().BeFalse();

        DecisionTablePageResult deletedQuery = await store.QueryAsync(new DecisionTableQuery
        {
            IncludeDeleted = true,
            Search = "MemTable",
            TenantId = "t1",
            HitPolicy = HitPolicy.First
        });
        deletedQuery.Total.Should().Be(1);
    }

    private static void AttachInfoSchema(SqliteConnection connection, bool insertExistingTable, bool createOtherTableInMain)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "ATTACH DATABASE ':memory:' AS information_schema; CREATE TABLE information_schema.tables (table_schema TEXT, table_name TEXT);";
        cmd.ExecuteNonQuery();

        if (insertExistingTable)
        {
            using SqliteCommand ins = connection.CreateCommand();
            ins.CommandText = "INSERT INTO information_schema.tables (table_schema, table_name) VALUES ('dbo', 'DecisionTables');";
            ins.ExecuteNonQuery();
        }

        if (createOtherTableInMain)
        {
            using SqliteCommand other = connection.CreateCommand();
            other.CommandText = "CREATE TABLE OtherExistingTable (Id INTEGER PRIMARY KEY);";
            other.ExecuteNonQuery();
        }
    }
}
