using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Fast, provider-aware relational database reset helper used during extended nightly deep simulations
/// (<c>EnablePerFlowDatabaseReset = true</c>) to clear mutable entity tables between flow chains without
/// restarting the ephemeral database container. Supports preserving startup-seeded master tables
/// (<see cref="MuonroiSecurityTestOptions.PreservedTablesOnReset"/>), optional PostgreSQL
/// <c>CREATE DATABASE ... TEMPLATE</c> snapshot restore (<see cref="MuonroiSecurityTestOptions.UsePostgreSqlTemplateReset"/>),
/// and automatic <see cref="ISecurityDataSeeder"/> re-seeding.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal sealed class DatabaseStateResetter(
    MuonroiSecurityTestOptions? options = null,
    ILogger? logger = null)
{
    private readonly MuonroiSecurityTestOptions _options = options ?? new MuonroiSecurityTestOptions();
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly Dictionary<Type, (string DatabaseName, string TemplateName, string AdminConnectionString)> _pgTemplates = [];

    /// <summary>
    /// Captures PostgreSQL <c>TEMPLATE</c> database snapshots after startup seeding when
    /// <see cref="MuonroiSecurityTestOptions.UsePostgreSqlTemplateReset"/> is enabled.
    /// </summary>
    /// <param name="rootServices">Root service provider of the in-process test host.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task PrepareSnapshotsAsync(IServiceProvider rootServices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootServices);

        if (!_options.UsePostgreSqlTemplateReset)
        {
            return;
        }

        RegisteredHostServiceCatalog? catalog = rootServices.GetService<RegisteredHostServiceCatalog>();
        if (catalog is null || catalog.DbContextTypes.Count == 0)
        {
            return;
        }

        using IServiceScope scope = rootServices.CreateScope();
        foreach (Type ctxType in catalog.DbContextTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (scope.ServiceProvider.GetService(ctxType) is not DbContext dbContext
                    || !dbContext.Database.IsRelational()
                    || !(dbContext.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }

                await PreparePostgreSqlTemplateSnapshotAsync(ctxType, dbContext, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[DatabaseStateResetter] Failed capturing PostgreSQL TEMPLATE snapshot for '{DbContextType}'; will fall back to table truncation: {Message}",
                    ctxType.FullName,
                    ex.Message);
            }
        }
    }

    /// <summary>
    /// Restores PostgreSQL <c>TEMPLATE</c> snapshots (when prepared) or truncates/clears all EF Core mapped entity tables
    /// (excluding <c>__EFMigrationsHistory</c> and <see cref="MuonroiSecurityTestOptions.PreservedTablesOnReset"/>)
    /// across all discovered <see cref="DbContext"/> types in <paramref name="rootServices"/>, then re-runs any
    /// registered <see cref="ISecurityDataSeeder"/> when table truncation was used.
    /// </summary>
    /// <param name="rootServices">Root service provider of the in-process test host.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of tables/databases reset.</returns>
    public async Task<int> ResetAsync(IServiceProvider rootServices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootServices);

        RegisteredHostServiceCatalog? catalog = rootServices.GetService<RegisteredHostServiceCatalog>();
        if (catalog is null || catalog.DbContextTypes.Count == 0)
        {
            return 0;
        }

        HashSet<string> preservedTables = new(StringComparer.OrdinalIgnoreCase)
        {
            "__EFMigrationsHistory"
        };
        foreach (string preserved in _options.PreservedTablesOnReset)
        {
            if (!string.IsNullOrWhiteSpace(preserved))
            {
                preservedTables.Add(preserved.Trim());
            }
        }

        int totalReset = 0;
        bool usedTableTruncation = false;

        using IServiceScope scope = rootServices.CreateScope();
        foreach (Type ctxType in catalog.DbContextTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (scope.ServiceProvider.GetService(ctxType) is not DbContext dbContext
                    || !dbContext.Database.IsRelational())
                {
                    continue;
                }

                if (_pgTemplates.TryGetValue(ctxType, out (string DbName, string TemplateName, string AdminConnStr) pgInfo))
                {
                    await RestorePostgreSqlTemplateSnapshotAsync(dbContext, pgInfo.DbName, pgInfo.TemplateName, pgInfo.AdminConnStr, cancellationToken)
                        .ConfigureAwait(false);
                    totalReset++;
                    continue;
                }

                int cleared = await ResetRelationalContextAsync(dbContext, preservedTables, cancellationToken).ConfigureAwait(false);
                if (cleared > 0)
                {
                    usedTableTruncation = true;
                    totalReset += cleared;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[DatabaseStateResetter] Failed resetting DbContext '{DbContextType}': {Message}",
                    ctxType.FullName,
                    ex.Message);
            }
        }

        if (usedTableTruncation)
        {
            ISecurityDataSeeder? seeder = scope.ServiceProvider.GetService<ISecurityDataSeeder>();
            if (seeder is not null)
            {
                try
                {
                    _ = await seeder.SeedAsync(scope.ServiceProvider, "tenant-a", "user-a", cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "[DatabaseStateResetter] ISecurityDataSeeder re-seed failed after per-flow reset: {Message}",
                        ex.Message);
                }
            }
        }

        return totalReset;
    }

    private async Task PreparePostgreSqlTemplateSnapshotAsync(
        Type ctxType,
        DbContext dbContext,
        CancellationToken cancellationToken)
    {
        DbConnection appConn = dbContext.Database.GetDbConnection();
        string rawConnStr = appConn.ConnectionString;
        if (string.IsNullOrWhiteSpace(rawConnStr))
        {
            return;
        }

        (string dbName, string adminConnStr) = BuildPostgreSqlAdminConnectionString(rawConnStr);
        if (string.IsNullOrWhiteSpace(dbName) || string.Equals(dbName, "postgres", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string templateName = $"{dbName}_msec_tpl";
        await ClearNpgsqlPoolsIfAvailableAsync(appConn).ConfigureAwait(false);

        await using DbConnection adminConn = CreateClonedConnection(appConn, adminConnStr);
        await adminConn.OpenAsync(cancellationToken).ConfigureAwait(false);

        string safeDb = EscapeDoubleQuote(dbName);
        string safeTpl = EscapeDoubleQuote(templateName);

        await TerminatePostgreSqlConnectionsAsync(adminConn, dbName, cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(adminConn, $"DROP DATABASE IF EXISTS \"{safeTpl}\";", cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(adminConn, $"CREATE DATABASE \"{safeTpl}\" WITH TEMPLATE \"{safeDb}\";", cancellationToken).ConfigureAwait(false);

        _pgTemplates[ctxType] = (dbName, templateName, adminConnStr);
        _logger.LogInformation(
            "[DatabaseStateResetter] Captured PostgreSQL TEMPLATE snapshot '{TemplateName}' from '{DatabaseName}'.",
            templateName,
            dbName);
    }

    private async Task RestorePostgreSqlTemplateSnapshotAsync(
        DbContext dbContext,
        string dbName,
        string templateName,
        string adminConnStr,
        CancellationToken cancellationToken)
    {
        DbConnection appConn = dbContext.Database.GetDbConnection();
        await ClearNpgsqlPoolsIfAvailableAsync(appConn).ConfigureAwait(false);

        await using DbConnection adminConn = CreateClonedConnection(appConn, adminConnStr);
        await adminConn.OpenAsync(cancellationToken).ConfigureAwait(false);

        string safeDb = EscapeDoubleQuote(dbName);
        string safeTpl = EscapeDoubleQuote(templateName);

        await TerminatePostgreSqlConnectionsAsync(adminConn, dbName, cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(adminConn, $"DROP DATABASE IF EXISTS \"{safeDb}\";", cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(adminConn, $"CREATE DATABASE \"{safeDb}\" WITH TEMPLATE \"{safeTpl}\";", cancellationToken).ConfigureAwait(false);
    }

    private static async Task TerminatePostgreSqlConnectionsAsync(
        DbConnection adminConn,
        string targetDbName,
        CancellationToken cancellationToken)
    {
        await using DbCommand cmd = adminConn.CreateCommand();
        cmd.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid();";
        DbParameter param = cmd.CreateParameter();
        param.ParameterName = "db";
        param.Value = targetDbName;
        cmd.Parameters.Add(param);
        _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task ClearNpgsqlPoolsIfAvailableAsync(DbConnection connection)
    {
        MethodInfo? clearAll = connection.GetType().GetMethod("ClearAllPools", BindingFlags.Public | BindingFlags.Static);
        clearAll?.Invoke(null, null);
        return Task.CompletedTask;
    }

    private static DbConnection CreateClonedConnection(DbConnection prototype, string newConnectionString)
    {
        if (Activator.CreateInstance(prototype.GetType(), newConnectionString) is DbConnection created)
        {
            return created;
        }

        throw new InvalidOperationException($"Could not instantiate administrative connection of type '{prototype.GetType().FullName}'.");
    }

    internal static (string DatabaseName, string AdminConnectionString) BuildPostgreSqlAdminConnectionString(string connectionString)
    {
        string dbName = string.Empty;
        List<string> parts = [];

        foreach (string rawPart in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = rawPart.IndexOf('=');
            if (eq <= 0)
            {
                parts.Add(rawPart);
                continue;
            }

            string key = rawPart[..eq].Trim();
            string val = rawPart[(eq + 1)..].Trim();
            if (key.Equals("Database", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Initial Catalog", StringComparison.OrdinalIgnoreCase))
            {
                dbName = val;
                parts.Add($"{key}=postgres");
            }
            else
            {
                parts.Add(rawPart);
            }
        }

        return (dbName, string.Join(";", parts));
    }

    private async Task<int> ResetRelationalContextAsync(
        DbContext dbContext,
        HashSet<string> preservedTables,
        CancellationToken cancellationToken)
    {
        List<(string? Schema, string TableName)> tables = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<IEntityType> entityTypes;
        try
        {
            entityTypes = [.. dbContext.Model.GetEntityTypes()];
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[DatabaseStateResetter] DbContextUnavailable: {DbContextType}: {Message}",
                dbContext.GetType().Name,
                ex.Message);
            return 0;
        }

        foreach (IEntityType entityType in entityTypes)
        {
            if (entityType.IsOwned() || !string.IsNullOrWhiteSpace(entityType.GetViewName()))
            {
                continue;
            }

            string? tableName = entityType.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName) || preservedTables.Contains(tableName))
            {
                continue;
            }

            string? schema = entityType.GetSchema();
            string key = string.IsNullOrWhiteSpace(schema) ? tableName : $"{schema}.{tableName}";
            if (seen.Add(key))
            {
                tables.Add((schema, tableName));
            }
        }

        if (tables.Count == 0)
        {
            return 0;
        }

        string providerName = dbContext.Database.ProviderName ?? string.Empty;
        DbConnection connection = dbContext.Database.GetDbConnection();
        bool openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (providerName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
            {
                string tableList = string.Join(
                    ", ",
                    tables.Select(static t => QuotePostgresIdentifier(t.Schema, t.TableName)));
                await ExecuteNonQueryAsync(
                        connection,
                        $"TRUNCATE TABLE {tableList} RESTART IDENTITY CASCADE;",
                        cancellationToken)
                    .ConfigureAwait(false);
                return tables.Count;
            }

            if (providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
            {
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = OFF;", cancellationToken).ConfigureAwait(false);
                try
                {
                    foreach ((string? _, string tableName) in tables)
                    {
                        await ExecuteNonQueryAsync(
                                connection,
                                $"DELETE FROM \"{EscapeDoubleQuote(tableName)}\";",
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken).ConfigureAwait(false);
                }

                return tables.Count;
            }

            if (providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase))
            {
                foreach ((string? schema, string tableName) in tables)
                {
                    string quoted = QuoteSqlServerIdentifier(schema, tableName);
                    await ExecuteNonQueryAsync(connection, $"DELETE FROM {quoted};", cancellationToken).ConfigureAwait(false);
                }

                return tables.Count;
            }

            if (providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase)
                || providerName.Contains("Pomelo", StringComparison.OrdinalIgnoreCase))
            {
                await ExecuteNonQueryAsync(connection, "SET FOREIGN_KEY_CHECKS = 0;", cancellationToken).ConfigureAwait(false);
                try
                {
                    foreach ((string? _, string tableName) in tables)
                    {
                        await ExecuteNonQueryAsync(
                                connection,
                                $"TRUNCATE TABLE `{tableName.Replace("`", "``", StringComparison.Ordinal)}`;",
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    await ExecuteNonQueryAsync(connection, "SET FOREIGN_KEY_CHECKS = 1;", cancellationToken).ConfigureAwait(false);
                }

                return tables.Count;
            }

            // Generic ANSI SQL fallback
            foreach ((string? _, string tableName) in tables)
            {
                await ExecuteNonQueryAsync(
                        connection,
                        $"DELETE FROM \"{EscapeDoubleQuote(tableName)}\";",
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return tables.Count;
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task ExecuteNonQueryAsync(
        DbConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        _ = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string EscapeDoubleQuote(string identifier)
        => identifier.Replace("\"", "\"\"", StringComparison.Ordinal);

    private static string QuotePostgresIdentifier(string? schema, string tableName)
        => string.IsNullOrWhiteSpace(schema)
            ? $"\"{EscapeDoubleQuote(tableName)}\""
            : $"\"{EscapeDoubleQuote(schema)}\".\"{EscapeDoubleQuote(tableName)}\"";

    private static string QuoteSqlServerIdentifier(string? schema, string tableName)
    {
        string escapedTable = tableName.Replace("]", "]]", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(schema))
        {
            return $"[{escapedTable}]";
        }

        string escapedSchema = schema.Replace("]", "]]", StringComparison.Ordinal);
        return $"[{escapedSchema}].[{escapedTable}]";
    }
}
