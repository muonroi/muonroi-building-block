using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Internal;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Fast, provider-aware relational database reset helper used during extended nightly deep simulations
/// (<c>EnablePerFlowDatabaseReset = true</c>) to clear mutable entity tables between flow chains without
/// restarting the ephemeral database container.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal sealed class DatabaseStateResetter(ILogger? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    /// <summary>
    /// Truncates or clears all EF Core mapped entity tables (excluding <c>__EFMigrationsHistory</c>)
    /// across all discovered <see cref="DbContext"/> types in <paramref name="rootServices"/>.
    /// </summary>
    /// <param name="rootServices">Root service provider of the in-process test host.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of tables cleared.</returns>
    public async Task<int> ResetAsync(IServiceProvider rootServices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootServices);

        RegisteredHostServiceCatalog? catalog = rootServices.GetService<RegisteredHostServiceCatalog>();
        if (catalog is null || catalog.DbContextTypes.Count == 0)
        {
            return 0;
        }

        int totalTablesCleared = 0;

        using IServiceScope scope = rootServices.CreateScope();
        foreach (Type ctxType in catalog.DbContextTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (scope.ServiceProvider.GetService(ctxType) is not DbContext dbContext)
                {
                    continue;
                }

                if (!dbContext.Database.IsRelational())
                {
                    continue;
                }

                totalTablesCleared += await ResetRelationalContextAsync(dbContext, cancellationToken).ConfigureAwait(false);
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

        return totalTablesCleared;
    }

    private async Task<int> ResetRelationalContextAsync(DbContext dbContext, CancellationToken cancellationToken)
    {
        List<(string? Schema, string TableName)> tables = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
        {
            if (entityType.IsOwned() || !string.IsNullOrWhiteSpace(entityType.GetViewName()))
            {
                continue;
            }

            string? tableName = entityType.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName)
                || string.Equals(tableName, "__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase))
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
