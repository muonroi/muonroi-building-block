namespace Muonroi.Tenancy.SiteProfile.Web;

/// <summary>
/// Pure-BCL abstraction for resolving per-site database connection strings (write and read replica).
/// Registered as scoped by <see cref="SiteProfileDapperExtensions.AddSiteDapperInfrastructure"/>.
/// </summary>
public interface ISiteConnectionStringProvider
{
    /// <summary>
    /// Resolves the database connection string for the current site.
    /// </summary>
    /// <param name="connectionName">
    /// Logical connection name (names containing <c>"Read"</c> are treated as read-replica requests).
    /// </param>
    /// <param name="enableMasterSlave">
    /// Optional flag indicating whether master/slave routing is enabled by the caller.
    /// </param>
    /// <param name="readOnly">
    /// When <see langword="true"/>, prefers the configured read-replica connection string and falls back
    /// to the write connection string when no read replica is configured.
    /// </param>
    /// <returns>The resolved (and optionally transformed) connection string.</returns>
    string GetConnectionString(string connectionName, bool enableMasterSlave = false, bool readOnly = false);
}

/// <summary>
/// Pure-BCL abstraction for executing parameterized SQL queries and commands against a site database.
/// Hosts implement this interface with their chosen micro-ORM or ADO.NET driver (such as Dapper)
/// and register keyed scoped instances per site:
/// <code>
/// services.AddKeyedScoped&lt;ISiteSqlExecutor, MySiteSqlExecutor&gt;("SITE_CODE");
/// </code>
/// </summary>
public interface ISiteSqlExecutor
{
    /// <summary>
    /// Executes a SQL query and maps each row to <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The result row type.</typeparam>
    /// <param name="sql">The SQL query text.</param>
    /// <param name="param">Optional query parameters.</param>
    /// <param name="commandTimeout">Optional command timeout in seconds.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The sequence of mapped results.</returns>
    Task<IEnumerable<T>> QueryAsync<T>(
        string sql,
        object? param = null,
        int? commandTimeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a SQL query and returns the first mapped row, or the default value of
    /// <typeparamref name="T"/> when no rows are returned.
    /// </summary>
    /// <typeparam name="T">The result row type.</typeparam>
    /// <param name="sql">The SQL query text.</param>
    /// <param name="param">Optional query parameters.</param>
    /// <param name="commandTimeout">Optional command timeout in seconds.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The first mapped result, or default if no rows match.</returns>
    Task<T?> QueryFirstOrDefaultAsync<T>(
        string sql,
        object? param = null,
        int? commandTimeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a non-query SQL statement (such as INSERT, UPDATE, or DELETE) and returns the number of affected rows.
    /// </summary>
    /// <param name="sql">The SQL statement text.</param>
    /// <param name="param">Optional statement parameters.</param>
    /// <param name="commandTimeout">Optional command timeout in seconds.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The number of rows affected.</returns>
    Task<int> ExecuteAsync(
        string sql,
        object? param = null,
        int? commandTimeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a SQL query and returns the first column of the first row cast to <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The scalar result type.</typeparam>
    /// <param name="sql">The SQL query text.</param>
    /// <param name="param">Optional query parameters.</param>
    /// <param name="commandTimeout">Optional command timeout in seconds.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The scalar value, or default if the query returns no result.</returns>
    Task<T?> ExecuteScalarAsync<T>(
        string sql,
        object? param = null,
        int? commandTimeout = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Marker interface for read-only (read-replica) SQL execution.
/// Extends <see cref="ISiteSqlExecutor"/> — concrete implementations add this to signal read-only intent.
///
/// Usage in site profile registration:
/// <code>
/// services.AddKeyedScoped&lt;ISiteSqlReadExecutor, MySiteSqlReadExecutor&gt;("SITE_CODE");
/// </code>
/// </summary>
public interface ISiteSqlReadExecutor : ISiteSqlExecutor
{
}
