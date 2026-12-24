using System.Reflection;
using Microsoft.Extensions.Hosting;
using Muonroi.Data.EntityFrameworkCore.Entity;
using Muonroi.Tenancy.SiteProfile.Generated;
using Muonroi.Tenancy.SiteProfile.Web.DataAccess;

namespace Muonroi.Tenancy.SiteProfile.Generated
{
    /// <summary>
    /// Test double matching the source-generated SiteDbContextTypeRegistry discovered via reflection
    /// by EfColumnSyncHostedService and SiteMigrationRunner.
    /// </summary>
    public static class SiteDbContextTypeRegistry
    {
        public static Func<IReadOnlyList<Type>>? TypeProvider { get; set; }

        public static IReadOnlyList<Type> GetAllSiteDbContextTypes()
            => TypeProvider?.Invoke() ?? [];
    }
}

namespace Muonroi.Tenancy.SiteProfile.Web.Tests.DataAccess
{
    [CollectionDefinition("SiteDbContextRegistry", DisableParallelization = true)]
    public sealed class SiteDbContextRegistryCollection
    {
    }

    [Collection("SiteDbContextRegistry")]
    public class SiteDataAccessTests
    {
        // -------------------------------------------------------------------
        // Test entities & DbContexts
        // -------------------------------------------------------------------

        private sealed class OrderRecord
        {
            public int Id { get; set; }
            public string BookingNo { get; set; } = string.Empty;
            public string? Notes { get; set; }
            public AddressInfo? Address { get; set; }
        }

        private sealed class AddressInfo
        {
            public string City { get; set; } = string.Empty;
        }

        private sealed class KeylessSummary
        {
            public string Summary { get; set; } = string.Empty;
        }

        private sealed class DataAccessTestDbContext(DbContextOptions<DataAccessTestDbContext> options)
            : MDbContext(options)
        {
            public int SaveChangesCallCount { get; private set; }
            public DbSet<OrderRecord> Orders => Set<OrderRecord>();

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                modelBuilder.Entity<OrderRecord>(b =>
                {
                    b.ToTable("ORDERS", "dbo");
                    b.HasKey(x => x.Id);
                    b.Property(x => x.BookingNo).HasColumnName("CUSTOM_BOOKING_NO").HasMaxLength(50).IsRequired();
                    b.Property(x => x.Notes).HasColumnName("ORDER_NOTES").HasMaxLength(200);
                    b.Property<DateTime>("ShadowAuditAt");
                    b.OwnsOne(x => x.Address);
                });

                modelBuilder.Entity<KeylessSummary>(b =>
                {
                    b.HasNoKey();
                    b.ToView(null);
                });
            }

            public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            {
                SaveChangesCallCount++;
                return Task.FromResult(1);
            }
        }

        private sealed class BrokenModelDbContext(DbContextOptions<BrokenModelDbContext> options)
            : MDbContext(options)
        {
            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                throw new MInternalException("Simulated broken EF model");
            }
        }

        private sealed class ManualOverrideColumnMap : ISiteColumnMap
        {
            private readonly DefaultSiteColumnMap _default = new();

            public string Column(string propertyName) => propertyName switch
            {
                "BookingNo" => "MANUAL_BOOKING_COL",
                _ => _default.Column(propertyName)
            };

            public string Column(string propertyName, string tableName) => (propertyName, tableName) switch
            {
                ("BookingNo", "ORDERS") => "MANUAL_TBL_BOOKING",
                _ => _default.Column(propertyName)
            };

            public bool HasColumn(string propertyName) => propertyName != "ExcludedProp";

            public IReadOnlyList<SiteExtraColumn> ExtraColumns { get; } =
            [
                new SiteExtraColumn("ExtraCol", "EXTRA_COL", typeof(string), IsNullable: false)
            ];
        }

        private static DataAccessTestDbContext CreateTestContext()
        {
            var opts = new DbContextOptionsBuilder<DataAccessTestDbContext>()
                .UseSqlServer("Server=.;Database=FakeDataAccess;")
                .Options;
            return new DataAccessTestDbContext(opts);
        }

        // -------------------------------------------------------------------
        // AddSiteDataAccess, SiteQueryExecutor, MSiteDataAccess
        // -------------------------------------------------------------------

        [Fact]
        public async Task AddSiteDataAccess_ExercisesEfWritesAndSqlReadsWithMarkerInterpolation()
        {
            var sqlReadExecutor = Substitute.For<ISiteSqlReadExecutor>();
            sqlReadExecutor
                .QueryAsync<string>("SELECT BOOKING_NO FROM ORDERS", Arg.Any<object?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IEnumerable<string>>(new List<string> { "B1", "B2" }));
            sqlReadExecutor
                .QueryFirstOrDefaultAsync<string>("SELECT TOP 1 BOOKING_NO FROM ORDERS", Arg.Any<object?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>("B1"));
            sqlReadExecutor
                .ExecuteAsync("UPDATE ORDERS SET BOOKING_NO = @v", Arg.Any<object?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(3));

            var services = new ServiceCollection();
            services.AddScoped(_ => CreateTestContext());
            services.AddSingleton<ISiteColumnMap>(new DefaultSiteColumnMap());
            services.AddScoped<SiteSqlBuilder>();
            services.AddScoped(_ => sqlReadExecutor);
            services.AddSiteDataAccess<DataAccessTestDbContext>();

            using var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();

            var dataAccess = scope.ServiceProvider.GetRequiredService<IMSiteDataAccess<DataAccessTestDbContext>>();
            dataAccess.Context.Should().NotBeNull();
            dataAccess.Sql.Should().NotBeNull();

            // Write surface
            var order1 = new OrderRecord { Id = 1, BookingNo = "BK-1" };
            var order2 = new OrderRecord { Id = 2, BookingNo = "BK-2" };
            var order3 = new OrderRecord { Id = 3, BookingNo = "BK-3" };

            await dataAccess.WriteAsync(order1);
            await dataAccess.WriteManyAsync([order2, order3]);
            await dataAccess.UpdateAsync(order1);
            await dataAccess.DeleteAsync(order3);
            int saved = await dataAccess.SaveChangesAsync();

            saved.Should().Be(1);
            dataAccess.Context.SaveChangesCallCount.Should().Be(1);

            // Read surface (auto-interpolates [[BookingNo]] -> BOOKING_NO)
            var list = (await dataAccess.QueryAsync<string>("SELECT [[BookingNo]] FROM ORDERS")).ToList();
            list.Should().Equal("B1", "B2");

            var first = await dataAccess.QueryFirstOrDefaultAsync<string>("SELECT TOP 1 [[BookingNo]] FROM ORDERS");
            first.Should().Be("B1");

            var affected = await dataAccess.ExecuteAsync("UPDATE ORDERS SET [[BookingNo]] = @v", new { v = "X" });
            affected.Should().Be(3);

            // Null marker SQL guards on SiteQueryExecutor
            var executor = scope.ServiceProvider.GetRequiredService<ISiteQueryExecutor>();
            await ((Func<Task>)(() => executor.QueryAsync<string>(null!))).Should().ThrowAsync<MArgumentException>();
            await ((Func<Task>)(() => executor.QueryFirstOrDefaultAsync<string>(null!))).Should().ThrowAsync<MArgumentException>();
            await ((Func<Task>)(() => executor.ExecuteAsync(null!))).Should().ThrowAsync<MArgumentException>();
        }

        // -------------------------------------------------------------------
        // EfColumnSyncOptions, SyncedColumnInfo, AddEfColumnSync, EfColumnSyncHostedService, EfSyncedColumnMap
        // -------------------------------------------------------------------

        [Fact]
        public void AddEfColumnSync_WhenDisabled_IsNoOp()
        {
            var services = new ServiceCollection();
            services.AddSingleton<ISiteColumnMap, DefaultSiteColumnMap>();

            services.AddEfColumnSync<DataAccessTestDbContext>(o =>
            {
                o.SyncColumnMappingFromEfModel = false;
            });

            services.Should().NotContain(d => d.ServiceType == typeof(IHostedService));
        }

        [Fact]
        public async Task AddEfColumnSync_AndHostedService_SyncsEfColumnsAndManualOverrideWins()
        {
            try
            {
                // 1. Test empty registry branch
                SiteDbContextTypeRegistry.TypeProvider = () => [];
                var emptyServices = new ServiceCollection();
                emptyServices.AddLogging();
                emptyServices.AddEfColumnSync<DataAccessTestDbContext>(o => o.SyncColumnMappingFromEfModel = true);
                using (var emptySp = emptyServices.BuildServiceProvider())
                {
                    var hosted = emptySp.GetRequiredService<IHostedService>();
                    await hosted.StartAsync(CancellationToken.None);
                    await hosted.StopAsync(CancellationToken.None);
                }

                // 2. Test unregistered DbContext type + valid DbContext type (ImplementationFactory descriptor)
                SiteDbContextTypeRegistry.TypeProvider = () => [typeof(BrokenModelDbContext), typeof(DataAccessTestDbContext)];
                var services = new ServiceCollection();
                services.AddLogging();
                // Register DataAccessTestDbContext, intentionally DO NOT register BrokenModelDbContext (covers skip-unregistered branch)
                services.AddScoped(_ => CreateTestContext());
                services.AddScoped<ISiteColumnMap>(_ => new ManualOverrideColumnMap());
                services.AddEfColumnSync<DataAccessTestDbContext>(o => o.SyncColumnMappingFromEfModel = true);

                using (var sp = services.BuildServiceProvider())
                {
                    var hosted = sp.GetRequiredService<IHostedService>();
                    await hosted.StartAsync(CancellationToken.None);

                    using var scope = sp.CreateScope();
                    var map = scope.ServiceProvider.GetRequiredService<ISiteColumnMap>();

                    // Manual override wins over EF synced CUSTOM_BOOKING_NO
                    map.Column("BookingNo").Should().Be("MANUAL_BOOKING_COL");
                    map.Column("BookingNo", "ORDERS").Should().Be("MANUAL_TBL_BOOKING");

                    // Inner returns convention default ("NOTES"), EF sync overrides to "ORDER_NOTES"
                    map.Column("Notes").Should().Be("ORDER_NOTES");
                    map.Column("Notes", "ORDERS").Should().Be("ORDER_NOTES");

                    // No manual override and no synced entry -> convention fallback
                    map.Column("UnknownField").Should().Be("UNKNOWN_FIELD");
                    map.Column("UnknownField", "ORDERS").Should().Be("UNKNOWN_FIELD");

                    // Delegated members
                    map.HasColumn("Notes").Should().BeTrue();
                    map.HasColumn("ExcludedProp").Should().BeFalse();
                    map.ExtraColumns.Should().ContainSingle(c => c.PropertyName == "ExtraCol");

                    // Invoke public GetSyncedInfo on internal EfSyncedColumnMap via reflection
                    MethodInfo? getSyncedInfo = map.GetType().GetMethod("GetSyncedInfo");
                    getSyncedInfo.Should().NotBeNull();
                    var notesInfo = (SyncedColumnInfo?)getSyncedInfo!.Invoke(map, ["Notes"]);
                    notesInfo.Should().NotBeNull();
                    notesInfo!.ColumnName.Should().Be("ORDER_NOTES");
                    notesInfo.MaxLength.Should().Be(200);
                    notesInfo.IsNullable.Should().BeTrue();

                    var missingInfo = (SyncedColumnInfo?)getSyncedInfo.Invoke(map, ["NoSuchProp"]);
                    missingInfo.Should().BeNull();
                }

                // 3. Test ResolveFromDescriptor with ImplementationType and ImplementationInstance
                var typeServices = new ServiceCollection();
                typeServices.AddScoped<ISiteColumnMap, DefaultSiteColumnMap>();
                typeServices.AddEfColumnSync<DataAccessTestDbContext>(o => o.SyncColumnMappingFromEfModel = true);
                using (var sp = typeServices.BuildServiceProvider())
                using (var scope = sp.CreateScope())
                {
                    var map = scope.ServiceProvider.GetRequiredService<ISiteColumnMap>();
                    map.Column("Notes").Should().Be("ORDER_NOTES");
                }

                var instanceServices = new ServiceCollection();
                instanceServices.AddSingleton<ISiteColumnMap>(new DefaultSiteColumnMap());
                instanceServices.AddEfColumnSync<DataAccessTestDbContext>(o => o.SyncColumnMappingFromEfModel = true);
                using (var sp = instanceServices.BuildServiceProvider())
                using (var scope = sp.CreateScope())
                {
                    var map = scope.ServiceProvider.GetRequiredService<ISiteColumnMap>();
                    map.Column("Notes").Should().Be("ORDER_NOTES");
                }

                // 4. Test fail-fast exception when DbContext model building throws
                SiteDbContextTypeRegistry.TypeProvider = () => [typeof(BrokenModelDbContext)];
                var failServices = new ServiceCollection();
                failServices.AddLogging();
                failServices.AddScoped(_ =>
                {
                    var opts = new DbContextOptionsBuilder<BrokenModelDbContext>()
                        .UseSqlServer("Server=.;Database=Broken;")
                        .Options;
                    return new BrokenModelDbContext(opts);
                });
                failServices.AddEfColumnSync<BrokenModelDbContext>(o => o.SyncColumnMappingFromEfModel = true);

                using (var sp = failServices.BuildServiceProvider())
                {
                    var hosted = sp.GetRequiredService<IHostedService>();
                    Func<Task> act = () => hosted.StartAsync(CancellationToken.None);
                    await act.Should().ThrowAsync<MInternalException>();
                }
            }
            finally
            {
                SiteDbContextTypeRegistry.TypeProvider = null;
            }
        }
    }
}
