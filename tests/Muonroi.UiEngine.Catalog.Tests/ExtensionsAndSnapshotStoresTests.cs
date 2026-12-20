using System.Data;
using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Mediator.Mediator.Interfaces;
using Muonroi.UiEngine.Catalog.Extensions;
using Muonroi.UiEngine.Catalog.Models;
using Muonroi.UiEngine.Catalog.Options;
using Muonroi.UiEngine.Catalog.Services;
using NSubstitute;

namespace Muonroi.UiEngine.Catalog.Tests;

public sealed class ExtensionsAndSnapshotStoresTests
{
    private static readonly Assembly CatalogAssembly = typeof(UiEngineCatalogExtensions).Assembly;

    [Fact]
    public void AddUiEngineCatalog_DefaultWithoutConnectionStrings_RegistersInMemoryStore()
    {
        ServiceCollection services = new();
        services.AddUiEngineCatalog();

        using ServiceProvider sp = services.BuildServiceProvider();
        ICatalogSnapshotStore store = sp.GetRequiredService<ICatalogSnapshotStore>();
        IOptions<UiEngineCatalogOptions> opts = sp.GetRequiredService<IOptions<UiEngineCatalogOptions>>();

        store.GetType().Name.Should().Be("InMemoryCatalogSnapshotStore");
        opts.Value.Schema.Should().Be("dbo");
        opts.Value.AutoMigrateDatabase.Should().BeTrue();
        sp.GetServices<IHostedService>().Should().NotContain(s => s.GetType().Name == "UiEngineCatalogDatabaseMigrator");
    }

    [Fact]
    public void AddUiEngineCatalog_WithPostgresConnectionString_RegistersEfCoreAndNpgsql()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IMediator>());
        services.AddUiEngineCatalog(opt =>
        {
            opt.PostgresConnectionString = "Host=localhost;Database=catalog_test;Username=postgres;Password=secret";
            opt.Schema = "custom_pg";
        });

        using ServiceProvider sp = services.BuildServiceProvider();
        using IServiceScope scope = sp.CreateScope();

        ICatalogSnapshotStore store = scope.ServiceProvider.GetRequiredService<ICatalogSnapshotStore>();
        store.GetType().Name.Should().Be("EfCoreCatalogSnapshotStore");

        Type dbContextType = GetInternalType("Muonroi.UiEngine.Catalog.Persistence.UiEngineCatalogDbContext");
        DbContext dbContext = (DbContext)scope.ServiceProvider.GetRequiredService(dbContextType);
        dbContext.Database.ProviderName.Should().Contain("Npgsql");

        sp.GetServices<IHostedService>().Should().Contain(s => s.GetType().Name == "UiEngineCatalogDatabaseMigrator");
    }

    [Fact]
    public void AddUiEngineCatalog_WithSqlServerConnectionString_RegistersEfCoreAndSqlServer()
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IMediator>());
        services.AddUiEngineCatalog(opt =>
        {
            opt.SqlServerConnectionString = "Server=(localdb)\\mssqllocaldb;Database=catalog_test;Trusted_Connection=True;";
            opt.Schema = "   ";
        });

        using ServiceProvider sp = services.BuildServiceProvider();
        using IServiceScope scope = sp.CreateScope();

        ICatalogSnapshotStore store = scope.ServiceProvider.GetRequiredService<ICatalogSnapshotStore>();
        store.GetType().Name.Should().Be("EfCoreCatalogSnapshotStore");

        Type dbContextType = GetInternalType("Muonroi.UiEngine.Catalog.Persistence.UiEngineCatalogDbContext");
        DbContext dbContext = (DbContext)scope.ServiceProvider.GetRequiredService(dbContextType);
        dbContext.Database.ProviderName.Should().Contain("SqlServer");

        sp.GetServices<IHostedService>().Should().Contain(s => s.GetType().Name == "UiEngineCatalogDatabaseMigrator");
    }

    [Fact]
    public async Task InMemoryCatalogSnapshotStore_SavesListsGetsLatestClonesAndNormalizesTenants()
    {
        IMDateTimeService clock = Substitute.For<IMDateTimeService>();
        DateTime t1 = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        DateTime t2 = new(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);
        clock.UtcNow().Returns(t1, t2, t2);

        ServiceCollection services = new();
        services.AddSingleton(clock);
        services.AddUiEngineCatalog();

        using ServiceProvider sp = services.BuildServiceProvider();
        ICatalogSnapshotStore store = sp.GetRequiredService<ICatalogSnapshotStore>();

        // Empty tenant returns null / empty list
        (await store.GetLatestSnapshotAsync("unknown")).Should().BeNull();
        (await store.ListSnapshotsAsync("unknown")).Should().BeEmpty();

        // Cancellation honored on all operations
        using CancellationTokenSource cts = new();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.SaveSnapshotAsync("t1", new MUiEngineCatalogGraph(), cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.GetLatestSnapshotAsync("t1", cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.ListSnapshotsAsync("t1", 10, cts.Token));

        MUiEngineCatalogGraph graph1 = CreateSampleGraph(endpointCount: 2, ruleCount: 3, triggerCount: 2);
        MUiEngineCatalogSnapshot snap1 = await store.SaveSnapshotAsync("  TenantA  ", graph1);
        snap1.TenantId.Should().Be("TenantA");
        snap1.CapturedAt.Should().Be(t1);
        snap1.ApiCount.Should().Be(2);
        snap1.RuleCount.Should().Be(3);
        snap1.BindingCount.Should().Be(2);

        // Mutating original graph and returned snapshot must not affect stored snapshot
        graph1.Nodes.Clear();
        snap1.Graph.Nodes.Clear();

        MUiEngineCatalogSnapshot? latestAfter1 = await store.GetLatestSnapshotAsync("tenanta");
        latestAfter1.Should().NotBeNull();
        latestAfter1!.Graph.Nodes.Should().HaveCount(6); // 2 endpoints + 3 rules + 1 other

        // Save two more snapshots at the same later timestamp (tests AddOrUpdate update path and tie-breaker)
        MUiEngineCatalogSnapshot snap2 = await store.SaveSnapshotAsync("TenantA", CreateSampleGraph(1, 1, 1));
        MUiEngineCatalogSnapshot snap3 = await store.SaveSnapshotAsync("TenantA", CreateSampleGraph(1, 2, 1));

        MUiEngineCatalogSnapshot? latest = await store.GetLatestSnapshotAsync("TenantA");
        latest.Should().NotBeNull();
        Guid expectedLatestId = snap2.SnapshotId.CompareTo(snap3.SnapshotId) > 0 ? snap2.SnapshotId : snap3.SnapshotId;
        latest!.SnapshotId.Should().Be(expectedLatestId);

        // ListSnapshots respects ordering and limit clamping
        IReadOnlyList<CatalogSnapshotSummary> all = await store.ListSnapshotsAsync("TenantA", limit: 500);
        all.Should().HaveCount(3);
        all[0].SnapshotId.Should().Be(expectedLatestId);
        all[2].SnapshotId.Should().Be(snap1.SnapshotId);
        all[2].ApiCount.Should().Be(2);
        all[2].RuleCount.Should().Be(3);
        all[2].BindingCount.Should().Be(2);
        all[2].TenantId.Should().Be("TenantA");
        all[2].CapturedAt.Should().Be(t1);

        IReadOnlyList<CatalogSnapshotSummary> clampedMin = await store.ListSnapshotsAsync("TenantA", limit: 0);
        clampedMin.Should().HaveCount(1);

        // Blank tenant normalizes to "_global"
        MUiEngineCatalogSnapshot globalSnap = await store.SaveSnapshotAsync("   ", new MUiEngineCatalogGraph());
        globalSnap.TenantId.Should().Be("_global");
        (await store.GetLatestSnapshotAsync("")).Should().NotBeNull();
    }

    [Fact]
    public async Task InMemoryCatalogSnapshotStore_WhenDeserializerReturnsNull_FallsBackToEmptyModels()
    {
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        json.Serialize(Arg.Any<object>()).Returns("{}");
        json.Deserialize<MUiEngineCatalogGraph>(Arg.Any<string>()).Returns((MUiEngineCatalogGraph?)null);
        json.Deserialize<MUiEngineCatalogSnapshot>(Arg.Any<string>()).Returns((MUiEngineCatalogSnapshot?)null);

        ServiceCollection services = new();
        services.AddSingleton(json);
        services.AddUiEngineCatalog();

        using ServiceProvider sp = services.BuildServiceProvider();
        ICatalogSnapshotStore store = sp.GetRequiredService<ICatalogSnapshotStore>();

        MUiEngineCatalogSnapshot saved = await store.SaveSnapshotAsync("t1", CreateSampleGraph(1, 1, 1));
        saved.Should().NotBeNull();
        saved.Graph.Nodes.Should().BeEmpty();
    }

    [Fact]
    public async Task EfCoreCatalogSnapshotStore_PersistsQueriesListsAndHandlesNullGraphJson()
    {
        await using SqliteConnection connection = new("DataSource=:memory:");
        await connection.OpenAsync();

        IMDateTimeService clock = Substitute.For<IMDateTimeService>();
        DateTime t1 = new(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        DateTime t2 = new(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc);
        clock.UtcNow().Returns(t1, t2, t2);

        using ServiceProvider sp = BuildEfCoreProvider(connection, schema: "custom_schema", clock: clock);

        using (IServiceScope initScope = sp.CreateScope())
        {
            DbContext db = ResolveDbContext(initScope.ServiceProvider);
            await db.Database.EnsureCreatedAsync();
            db.Model.GetDefaultSchema().Should().NotBeNullOrWhiteSpace();
        }

        using (IServiceScope scope = sp.CreateScope())
        {
            ICatalogSnapshotStore store = scope.ServiceProvider.GetRequiredService<ICatalogSnapshotStore>();

            // Empty tenant
            (await store.GetLatestSnapshotAsync("tenant-x")).Should().BeNull();
            (await store.ListSnapshotsAsync("tenant-x")).Should().BeEmpty();

            MUiEngineCatalogSnapshot s1 = await store.SaveSnapshotAsync("  tenant-x  ", CreateSampleGraph(2, 1, 1));
            MUiEngineCatalogSnapshot s2 = await store.SaveSnapshotAsync("tenant-x", CreateSampleGraph(1, 2, 1));
            MUiEngineCatalogSnapshot s3 = await store.SaveSnapshotAsync("tenant-y", CreateSampleGraph(3, 3, 2));

            s1.TenantId.Should().Be("tenant-x");
            s1.ApiCount.Should().Be(2);
            s1.RuleCount.Should().Be(1);
            s1.BindingCount.Should().Be(1);

            MUiEngineCatalogSnapshot? latestX = await store.GetLatestSnapshotAsync("tenant-x");
            latestX.Should().NotBeNull();
            latestX!.SnapshotId.Should().Be(s2.SnapshotId);
            latestX.Graph.Nodes.Should().HaveCount(4); // 1 endpoint + 2 rules + 1 other
            latestX.ApiCount.Should().Be(1);
            latestX.RuleCount.Should().Be(2);
            latestX.BindingCount.Should().Be(1);

            IReadOnlyList<CatalogSnapshotSummary> listX = await store.ListSnapshotsAsync("tenant-x", limit: 10);
            listX.Should().HaveCount(2);
            listX[0].SnapshotId.Should().Be(s2.SnapshotId);
            listX[1].SnapshotId.Should().Be(s1.SnapshotId);

            IReadOnlyList<CatalogSnapshotSummary> listXClamped = await store.ListSnapshotsAsync("tenant-x", limit: -5);
            listXClamped.Should().HaveCount(1);

            IReadOnlyList<CatalogSnapshotSummary> listY = await store.ListSnapshotsAsync("tenant-y", limit: 500);
            listY.Should().ContainSingle().Which.SnapshotId.Should().Be(s3.SnapshotId);

            // Corrupt GraphJson to "null" to exercise EfCoreCatalogSnapshotStore.Map null-graph branch
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE UiEngineCatalogSnapshots SET GraphJson = 'null' WHERE TenantId = 'tenant-y'";
            await cmd.ExecuteNonQueryAsync();

            (await store.GetLatestSnapshotAsync("tenant-y")).Should().BeNull();
        }
    }

    [Fact]
    public async Task UiEngineCatalogDatabaseMigrator_SkipsWhenNoConnectionStringOrAutoMigrateDisabled()
    {
        Type migratorType = GetInternalType("Muonroi.UiEngine.Catalog.Persistence.UiEngineCatalogDatabaseMigrator");
        IServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        // No connection strings
        IHostedService migratorNoConn = (IHostedService)(Activator.CreateInstance(
            migratorType,
            sp,
            Microsoft.Extensions.Options.Options.Create(new UiEngineCatalogOptions()))
            ?? throw new InvalidOperationException("Failed to create migrator."));
        await migratorNoConn.StartAsync(CancellationToken.None);
        await migratorNoConn.StopAsync(CancellationToken.None);

        // Postgres set, AutoMigrateDatabase = false
        IHostedService migratorPgDisabled = (IHostedService)(Activator.CreateInstance(
            migratorType,
            sp,
            Microsoft.Extensions.Options.Options.Create(new UiEngineCatalogOptions
            {
                PostgresConnectionString = "Host=localhost;Database=db",
                AutoMigrateDatabase = false
            }))
            ?? throw new InvalidOperationException("Failed to create migrator."));
        await migratorPgDisabled.StartAsync(CancellationToken.None);

        // SqlServer set, AutoMigrateDatabase = false
        IHostedService migratorSqlDisabled = (IHostedService)(Activator.CreateInstance(
            migratorType,
            sp,
            Microsoft.Extensions.Options.Options.Create(new UiEngineCatalogOptions
            {
                SqlServerConnectionString = "Server=localhost;Database=db",
                AutoMigrateDatabase = false
            }))
            ?? throw new InvalidOperationException("Failed to create migrator."));
        await migratorSqlDisabled.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task UiEngineCatalogDatabaseMigrator_CreatesTablesAcrossEmptyExistingAndPresentSchemaStates()
    {
        // Case 1: Empty database -> EnsureCreatedAsync path (connection already open -> shouldClose == false)
        await using (SqliteConnection emptyConn = new("DataSource=:memory:"))
        {
            await emptyConn.OpenAsync();
            await AttachInformationSchemaAsync(emptyConn, includeCatalogTable: false);

            using ServiceProvider sp = BuildEfCoreProvider(emptyConn, schema: "dbo", autoMigrate: true);
            IHostedService migrator = ResolveMigrator(sp);

            await migrator.StartAsync(CancellationToken.None);
            await migrator.StopAsync(CancellationToken.None);

            (await TableExistsInSqliteMainAsync(emptyConn, "UiEngineCatalogSnapshots")).Should().BeTrue();
        }

        // Case 2: Database already has another table, but NOT catalog table -> CreateTablesAsync path
        await using (SqliteConnection existingOtherConn = new("DataSource=:memory:"))
        {
            await existingOtherConn.OpenAsync();
            await AttachInformationSchemaAsync(existingOtherConn, includeCatalogTable: false);
            await ExecuteNonQueryAsync(existingOtherConn, "CREATE TABLE OtherTable (Id INTEGER PRIMARY KEY);");

            using ServiceProvider sp = BuildEfCoreProvider(existingOtherConn, schema: "", autoMigrate: true, useSqlServerOption: true);
            IHostedService migrator = ResolveMigrator(sp);

            await migrator.StartAsync(CancellationToken.None);

            (await TableExistsInSqliteMainAsync(existingOtherConn, "UiEngineCatalogSnapshots")).Should().BeTrue();
        }

        // Case 3: information_schema reports catalog table already exists -> returns early
        // Use a CLOSED temp-file SqliteConnection with StateChange hook to cover shouldClose == true (OpenAsync + CloseAsync)
        string tempDbPath = Path.Combine(Path.GetTempPath(), $"uiengine_catalog_test_{Guid.NewGuid():N}.db");
        try
        {
            await using SqliteConnection closedConn = new($"DataSource={tempDbPath};Pooling=False");
            closedConn.StateChange += (_, args) =>
            {
                if (args.CurrentState == ConnectionState.Open)
                {
                    using SqliteCommand cmd = closedConn.CreateCommand();
                    cmd.CommandText = """
                        ATTACH DATABASE ':memory:' AS information_schema;
                        CREATE TABLE IF NOT EXISTS information_schema.tables (table_schema TEXT, table_name TEXT);
                        INSERT INTO information_schema.tables (table_schema, table_name) VALUES ('dbo', 'UiEngineCatalogSnapshots');
                        """;
                    cmd.ExecuteNonQuery();
                }
            };

            using ServiceProvider sp = BuildEfCoreProvider(closedConn, schema: "dbo", autoMigrate: true);
            IHostedService migrator = ResolveMigrator(sp);

            closedConn.State.Should().Be(ConnectionState.Closed);
            await migrator.StartAsync(CancellationToken.None);
            closedConn.State.Should().Be(ConnectionState.Closed);
        }
        finally
        {
            if (File.Exists(tempDbPath))
            {
                File.Delete(tempDbPath);
            }
        }
    }

    private static ServiceProvider BuildEfCoreProvider(
        SqliteConnection connection,
        string schema = "dbo",
        bool autoMigrate = false,
        bool useSqlServerOption = false,
        IMDateTimeService? clock = null)
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IMediator>());
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddUiEngineCatalog(opt =>
        {
            if (useSqlServerOption)
            {
                opt.SqlServerConnectionString = "Server=unused;Database=test";
            }
            else
            {
                opt.PostgresConnectionString = "Host=unused;Database=test";
            }

            opt.Schema = schema;
            opt.AutoMigrateDatabase = autoMigrate;
        });

        Type dbContextType = GetInternalType("Muonroi.UiEngine.Catalog.Persistence.UiEngineCatalogDbContext");
        Type dbContextOptionsType = typeof(DbContextOptions<>).MakeGenericType(dbContextType);

        for (int i = services.Count - 1; i >= 0; i--)
        {
            Type st = services[i].ServiceType;
            if (st == dbContextOptionsType ||
                st == typeof(DbContextOptions) ||
                (st.IsGenericType && st.GetGenericArguments().Contains(dbContextType)))
            {
                services.RemoveAt(i);
            }
        }

        Type optionsBuilderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(dbContextType);
        DbContextOptionsBuilder optionsBuilder = (DbContextOptionsBuilder)(Activator.CreateInstance(optionsBuilderType)
            ?? throw new InvalidOperationException("Could not create DbContextOptionsBuilder."));
        optionsBuilder.UseSqlite(connection);

        object dbOptions = optionsBuilderType.GetProperty(
                nameof(DbContextOptionsBuilder.Options),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            ?.GetValue(optionsBuilder)
            ?? throw new InvalidOperationException("Could not read DbContextOptions.");

        services.AddSingleton(dbContextOptionsType, dbOptions);
        services.AddSingleton(typeof(DbContextOptions), dbOptions);

        return services.BuildServiceProvider();
    }

    private static DbContext ResolveDbContext(IServiceProvider sp)
    {
        Type dbContextType = GetInternalType("Muonroi.UiEngine.Catalog.Persistence.UiEngineCatalogDbContext");
        return (DbContext)sp.GetRequiredService(dbContextType);
    }

    private static IHostedService ResolveMigrator(IServiceProvider sp)
    {
        return sp.GetServices<IHostedService>().Single(s => s.GetType().Name == "UiEngineCatalogDatabaseMigrator");
    }

    private static Type GetInternalType(string fullName)
    {
        return CatalogAssembly.GetType(fullName)
            ?? throw new InvalidOperationException($"Type '{fullName}' not found in catalog assembly.");
    }

    private static async Task AttachInformationSchemaAsync(SqliteConnection connection, bool includeCatalogTable)
    {
        await ExecuteNonQueryAsync(connection, """
            ATTACH DATABASE ':memory:' AS information_schema;
            CREATE TABLE information_schema.tables (table_schema TEXT, table_name TEXT);
            """);

        if (includeCatalogTable)
        {
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO information_schema.tables (table_schema, table_name)
                VALUES ('dbo', 'UiEngineCatalogSnapshots');
                """);
        }
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<bool> TableExistsInSqliteMainAsync(SqliteConnection connection, string tableName)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name;";
        cmd.Parameters.AddWithValue("@name", tableName);
        object? result = await cmd.ExecuteScalarAsync();
        return result is not null && result is not DBNull;
    }

    private static MUiEngineCatalogGraph CreateSampleGraph(int endpointCount, int ruleCount, int triggerCount)
    {
        MUiEngineCatalogGraph graph = new();
        for (int i = 0; i < endpointCount; i++)
        {
            graph.Nodes.Add(new MUiEngineCatalogGraphNode
            {
                Id = $"endpoint:GET:/api/v1/e{i}",
                Type = i % 2 == 0 ? "endpoint" : "ENDPOINT",
                Label = $"GET /api/v1/e{i}"
            });
        }

        for (int i = 0; i < ruleCount; i++)
        {
            graph.Nodes.Add(new MUiEngineCatalogGraphNode
            {
                Id = $"rule:r{i}",
                Type = "rule",
                Label = $"R{i}"
            });
        }

        graph.Nodes.Add(new MUiEngineCatalogGraphNode
        {
            Id = "other:o1",
            Type = "other",
            Label = "Other"
        });

        for (int i = 0; i < triggerCount; i++)
        {
            graph.Edges.Add(new MUiEngineCatalogGraphEdge
            {
                From = "endpoint:GET:/api/v1/e0",
                To = $"rule:r{i}",
                EdgeType = "triggers"
            });
        }

        graph.Edges.Add(new MUiEngineCatalogGraphEdge
        {
            From = "rule:r0",
            To = "endpoint:GET:/api/v1/e0",
            EdgeType = "part-of"
        });

        return graph;
    }
}
