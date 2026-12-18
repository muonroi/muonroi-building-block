using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class MigrationsAndSnapshotTests
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    [Fact]
    public void AllMigrations_UpDownAndTargetModel_ProduceValidOperationsAndModel()
    {
        Assembly assembly = typeof(RuleEngineDbContext).Assembly;
        List<Type> migrationTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(Migration).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        migrationTypes.Should().NotBeEmpty("RuleEngineDbContext assembly must contain EF Core migrations");

        MethodInfo upMethod = typeof(Migration).GetMethod("Up", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo downMethod = typeof(Migration).GetMethod("Down", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo buildTargetModelMethod = typeof(Migration).GetMethod("BuildTargetModel", BindingFlags.Instance | BindingFlags.NonPublic)!;

        foreach (Type migrationType in migrationTypes)
        {
            Migration migration = (Migration)Activator.CreateInstance(migrationType, nonPublic: true)!;

            MigrationBuilder upBuilder = new(NpgsqlProvider);
            upMethod.Invoke(migration, [upBuilder]);
            upBuilder.Operations.Should().NotBeEmpty($"{migrationType.Name}.Up should emit migration operations");

            MigrationBuilder downBuilder = new(NpgsqlProvider);
            downMethod.Invoke(migration, [downBuilder]);
            downBuilder.Operations.Should().NotBeEmpty($"{migrationType.Name}.Down should emit rollback operations");

            ModelBuilder modelBuilder = new();
            buildTargetModelMethod.Invoke(migration, [modelBuilder]);

            bool overridesTargetModel = migrationType
                .GetMethod("BuildTargetModel", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                is not null;
            if (overridesTargetModel)
            {
                modelBuilder.Model.GetEntityTypes().Should().NotBeEmpty(
                    $"{migrationType.Name}.BuildTargetModel should define entity types");
            }
        }
    }

    [Fact]
    public void AllModelSnapshots_BuildModel_DefinesExpectedEntities()
    {
        Assembly assembly = typeof(RuleEngineDbContext).Assembly;
        List<Type> snapshotTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ModelSnapshot).IsAssignableFrom(t))
            .ToList();

        snapshotTypes.Should().ContainSingle("RuleEngineDbContext assembly should define one ModelSnapshot");

        MethodInfo buildModelMethod = typeof(ModelSnapshot).GetMethod("BuildModel", BindingFlags.Instance | BindingFlags.NonPublic)!;

        foreach (Type snapshotType in snapshotTypes)
        {
            ModelSnapshot snapshot = (ModelSnapshot)Activator.CreateInstance(snapshotType, nonPublic: true)!;
            ModelBuilder modelBuilder = new();
            buildModelMethod.Invoke(snapshot, [modelBuilder]);

            var entityTypes = modelBuilder.Model.GetEntityTypes().ToList();
            entityTypes.Should().NotBeEmpty($"{snapshotType.Name}.BuildModel should define entities");
            entityTypes.Select(e => e.Name).Should().Contain(name => name.EndsWith("RuleSetRecord", StringComparison.Ordinal));
            entityTypes.Select(e => e.Name).Should().Contain(name => name.EndsWith("OutboundSyncJobRecord", StringComparison.Ordinal));
            entityTypes.Select(e => e.Name).Should().Contain(name => name.EndsWith("IngestedSourceDocumentRecord", StringComparison.Ordinal));
        }
    }
}
