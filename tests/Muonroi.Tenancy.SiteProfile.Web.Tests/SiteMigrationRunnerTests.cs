using System.Reflection;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Hosting;
using Muonroi.Tenancy.SiteProfile.Generated;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests;

[Collection("SiteDbContextRegistry")]
public class SiteMigrationRunnerTests
{
    private sealed class MigrationTestDbContext(DbContextOptions<MigrationTestDbContext> options)
        : DbContext(options)
    {
    }

    private sealed class SecondMigrationTestDbContext(DbContextOptions<SecondMigrationTestDbContext> options)
        : DbContext(options)
    {
    }

    private static class FakeMigrationState
    {
        public static bool ThrowOnMigrate { get; set; }
        public static bool ThrowOnGetApplied { get; set; }
        public static List<string> AppliedMigrations { get; set; } = [];
        public static List<string> AllMigrations { get; set; } = [];
        public static int MigrateCalls;
    }

    private sealed class FakeMigrator : IMigrator
    {
        public void Migrate(string? targetMigration = null)
        {
            if (FakeMigrationState.ThrowOnMigrate)
                throw new MInternalException("Migrate failed");
            Interlocked.Increment(ref FakeMigrationState.MigrateCalls);
        }

        public Task MigrateAsync(string? targetMigration = null, CancellationToken cancellationToken = default)
        {
            if (FakeMigrationState.ThrowOnMigrate)
                throw new MInternalException("MigrateAsync failed");
            Interlocked.Increment(ref FakeMigrationState.MigrateCalls);
            return Task.CompletedTask;
        }

        public string GenerateScript(string? fromMigration = null, string? toMigration = null, MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default)
            => string.Empty;
    }

    private sealed class FakeMigrationsAssembly : IMigrationsAssembly
    {
        public IReadOnlyDictionary<string, TypeInfo> Migrations
            => FakeMigrationState.AllMigrations.ToDictionary(m => m, _ => typeof(FakeMigrationsAssembly).GetTypeInfo());

        public ModelSnapshot? ModelSnapshot => null;
        public Assembly Assembly => typeof(FakeMigrationsAssembly).Assembly;

        public Migration CreateMigration(TypeInfo migrationClass, string activeProvider)
            => throw new NotImplementedException();

        public string? FindMigrationId(string nameOrId) => nameOrId;
    }

    private sealed class FakeHistoryRepository : IHistoryRepository
    {
        public bool Exists() => true;
        public Task<bool> ExistsAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public IReadOnlyList<HistoryRow> GetAppliedMigrations()
        {
            if (FakeMigrationState.ThrowOnGetApplied)
                throw new MInternalException("History failed");
            return FakeMigrationState.AppliedMigrations.Select(m => new HistoryRow(m, "8.0.0")).ToList();
        }

        public Task<IReadOnlyList<HistoryRow>> GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)
        {
            if (FakeMigrationState.ThrowOnGetApplied)
                return Task.FromException<IReadOnlyList<HistoryRow>>(new MInternalException("HistoryAsync failed"));
            IReadOnlyList<HistoryRow> rows = FakeMigrationState.AppliedMigrations.Select(m => new HistoryRow(m, "8.0.0")).ToList();
            return Task.FromResult(rows);
        }

        public string GetCreateScript() => string.Empty;
        public string GetCreateIfNotExistsScript() => string.Empty;
        public string GetInsertScript(HistoryRow row) => string.Empty;
        public string GetDeleteScript(string migrationId) => string.Empty;
        public string GetBeginIfNotExistsScript(string migrationId) => string.Empty;
        public string GetBeginIfExistsScript(string migrationId) => string.Empty;
        public string GetEndIfScript() => string.Empty;
    }

    private static MigrationTestDbContext CreateMigrationDbContext()
    {
        var opts = new DbContextOptionsBuilder<MigrationTestDbContext>()
            .UseSqlServer("Server=.;Database=MigTest;")
            .ReplaceService<IMigrator, FakeMigrator>()
            .ReplaceService<IMigrationsAssembly, FakeMigrationsAssembly>()
            .ReplaceService<IHistoryRepository, FakeHistoryRepository>()
            .Options;
        return new MigrationTestDbContext(opts);
    }

    private static SecondMigrationTestDbContext CreateSecondMigrationDbContext()
    {
        var opts = new DbContextOptionsBuilder<SecondMigrationTestDbContext>()
            .UseSqlServer("Server=.;Database=MigTest2;")
            .ReplaceService<IMigrator, FakeMigrator>()
            .ReplaceService<IMigrationsAssembly, FakeMigrationsAssembly>()
            .ReplaceService<IHistoryRepository, FakeHistoryRepository>()
            .Options;
        return new SecondMigrationTestDbContext(opts);
    }

    private static void ResetFakeState()
    {
        FakeMigrationState.ThrowOnMigrate = false;
        FakeMigrationState.ThrowOnGetApplied = false;
        FakeMigrationState.AppliedMigrations = [];
        FakeMigrationState.AllMigrations = [];
        FakeMigrationState.MigrateCalls = 0;
        SiteDbContextTypeRegistry.TypeProvider = null;
    }

    private static IHostedService ResolveRunner(ServiceProvider sp)
        => sp.GetServices<IHostedService>().Single(s => s.GetType().Name == "SiteMigrationRunner");

    private static void RegisterMockRunnerLog(IServiceCollection services)
    {
        services.AddSingleton(typeof(IMLog<>), typeof(NullMLog<>));
    }

    private sealed class NullScope : IMLogContextScope
    {
        public void Dispose() { }
    }

    private sealed class NullMLog<T> : IMLog<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => new NullScope();
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        public IMLogContextScope BeginProperty(string key, object? value) => new NullScope();
        public void Info(string messageTemplate, params object?[] args) { }
        public void Warn(string messageTemplate, params object?[] args) { }
        public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
        public void Debug(string messageTemplate, params object?[] args) { }
        public void InfoTrace(string messageTemplate, params object?[] args) { }
        public void InfoContext(string message, object? request = null, object? result = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
        public void ErrorContext(Exception ex, string message, object? request = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
        public void Audit(string action, string objectType, string objectId, bool isSuccess = true, string? previousStatus = null, string? newStatus = null, object? extraData = null, string memberName = "", string filePath = "", int lineNumber = 0) { }
    }

    [Fact]
    public async Task SiteMigrationRunner_EmptyProviderAndEmptyReflectionRegistry_CompletesGracefully()
    {
        ResetFakeState();
        try
        {
            // 1. Explicit provider returns empty
            var services1 = new ServiceCollection();
            RegisterMockRunnerLog(services1);
            services1.AddSiteMigrationRunner(o => o.DbContextTypeProvider = () => []);

            using (var sp1 = services1.BuildServiceProvider())
            {
                var runner = ResolveRunner(sp1);
                await runner.StartAsync(CancellationToken.None);
                await runner.StopAsync(CancellationToken.None);
            }

            // 2. Reflection discovery (DbContextTypeProvider = null) returns empty
            SiteDbContextTypeRegistry.TypeProvider = () => [];
            var services2 = new ServiceCollection();
            RegisterMockRunnerLog(services2);
            services2.AddSiteMigrationRunner();

            using (var sp2 = services2.BuildServiceProvider())
            {
                var runner = ResolveRunner(sp2);
                await runner.StartAsync(CancellationToken.None);
            }
        }
        finally
        {
            ResetFakeState();
        }
    }

    [Fact]
    public async Task SiteMigrationRunner_AutoMigrate_SucceedsViaReflectionAndExplicitProvider()
    {
        ResetFakeState();
        try
        {
            // Reflection discovery with MaxParallelism = 0 (unbounded -> ProcessorCount)
            SiteDbContextTypeRegistry.TypeProvider = () => [typeof(MigrationTestDbContext), typeof(SecondMigrationTestDbContext)];
            var services = new ServiceCollection();
            RegisterMockRunnerLog(services);
            services.AddScoped(_ => CreateMigrationDbContext());
            services.AddScoped(_ => CreateSecondMigrationDbContext());
            services.AddSiteMigrationRunner(o =>
            {
                o.Strategy = MigrationStrategy.AutoMigrate;
                o.MaxParallelism = 0;
            });

            using var sp = services.BuildServiceProvider();
            var runner = ResolveRunner(sp);
            await runner.StartAsync(CancellationToken.None);

            FakeMigrationState.MigrateCalls.Should().Be(2);
        }
        finally
        {
            ResetFakeState();
        }
    }

    [Fact]
    public async Task SiteMigrationRunner_AutoMigrate_NonDbContextAndMigrateException_ThrowsAggregateException()
    {
        ResetFakeState();
        try
        {
            FakeMigrationState.ThrowOnMigrate = true;
            var services = new ServiceCollection();
            RegisterMockRunnerLog(services);
            services.AddScoped(_ => CreateMigrationDbContext());
            services.AddScoped<string>(_ => "not-a-dbcontext");
            services.AddSiteMigrationRunner(o =>
            {
                o.Strategy = MigrationStrategy.AutoMigrate;
                o.MaxParallelism = 2;
                o.DbContextTypeProvider = () => [typeof(MigrationTestDbContext), typeof(string)];
            });

            using var sp = services.BuildServiceProvider();
            var runner = ResolveRunner(sp);

            Func<Task> act = () => runner.StartAsync(CancellationToken.None);
            var agg = (await act.Should().ThrowAsync<AggregateException>()).Which;
            agg.InnerExceptions.Should().HaveCount(2);
        }
        finally
        {
            ResetFakeState();
        }
    }

    [Fact]
    public async Task SiteMigrationRunner_ValidateOnly_NoPendingMigrations_Succeeds()
    {
        ResetFakeState();
        try
        {
            FakeMigrationState.AllMigrations = ["20260101_Init"];
            FakeMigrationState.AppliedMigrations = ["20260101_Init"];

            var services = new ServiceCollection();
            RegisterMockRunnerLog(services);
            services.AddScoped(_ => CreateMigrationDbContext());
            services.AddSiteMigrationRunner(o =>
            {
                o.Strategy = MigrationStrategy.ValidateOnly;
                o.MaxParallelism = 1;
                o.DbContextTypeProvider = () => [typeof(MigrationTestDbContext)];
            });

            using var sp = services.BuildServiceProvider();
            var runner = ResolveRunner(sp);
            await runner.StartAsync(CancellationToken.None);
        }
        finally
        {
            ResetFakeState();
        }
    }

    [Fact]
    public async Task SiteMigrationRunner_ValidateOnly_PendingMigrationsNonDbContextAndErrors_ThrowsMException()
    {
        ResetFakeState();
        try
        {
            // 1. Pending migrations + non-DbContext
            FakeMigrationState.AllMigrations = ["20260101_Init", "20260102_AddCol"];
            FakeMigrationState.AppliedMigrations = ["20260101_Init"];

            var services1 = new ServiceCollection();
            RegisterMockRunnerLog(services1);
            services1.AddScoped(_ => CreateMigrationDbContext());
            services1.AddScoped<string>(_ => "not-a-dbcontext");
            services1.AddSiteMigrationRunner(o =>
            {
                o.Strategy = MigrationStrategy.ValidateOnly;
                o.DbContextTypeProvider = () => [typeof(MigrationTestDbContext), typeof(string)];
            });

            using (var sp1 = services1.BuildServiceProvider())
            {
                var runner = ResolveRunner(sp1);
                Func<Task> act = () => runner.StartAsync(CancellationToken.None);
                await act.Should().ThrowAsync<MException>()
                    .WithMessage("*20260102_AddCol*");
            }

            // 2. Exception during GetPendingMigrationsAsync
            FakeMigrationState.ThrowOnGetApplied = true;
            var services2 = new ServiceCollection();
            RegisterMockRunnerLog(services2);
            services2.AddScoped(_ => CreateMigrationDbContext());
            services2.AddSiteMigrationRunner(o =>
            {
                o.Strategy = MigrationStrategy.ValidateOnly;
                o.DbContextTypeProvider = () => [typeof(MigrationTestDbContext)];
            });

            using (var sp2 = services2.BuildServiceProvider())
            {
                var runner = ResolveRunner(sp2);
                Func<Task> act = () => runner.StartAsync(CancellationToken.None);
                await act.Should().ThrowAsync<MException>()
                    .WithMessage("*HistoryAsync failed*");
            }
        }
        finally
        {
            ResetFakeState();
        }
    }
}
