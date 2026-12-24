namespace Muonroi.Tenancy.SiteProfile.Web.DataAccess;

/// <summary>
/// Internal implementation of <see cref="ISiteQueryExecutor"/>.
/// Auto-interpolates <c>[[PropertyName]]</c> markers via <see cref="SiteSqlBuilder.InterpolateMarkers"/>
/// before delegating to <see cref="ISiteSqlReadExecutor"/> for SQL execution.
///
/// <para>
/// This class is <c>internal sealed</c> — consumers resolve <see cref="ISiteQueryExecutor"/>
/// through DI only. Registered automatically by <c>AddSiteDataAccess&lt;TContext&gt;()</c>.
/// </para>
/// </summary>
internal sealed class SiteQueryExecutor(
    SiteSqlBuilder sqlBuilder,
    ISiteSqlReadExecutor sqlReadExecutor) : ISiteQueryExecutor
{
    private readonly SiteSqlBuilder _sqlBuilder = sqlBuilder;
    private readonly ISiteSqlReadExecutor _sqlReadExecutor = sqlReadExecutor;

    /// <inheritdoc />
    public async Task<IEnumerable<T>> QueryAsync<T>(string markerSql, object? param = null, CancellationToken ct = default)
    {
        MGuard.NotNull(markerSql);
        string resolvedSql = _sqlBuilder.InterpolateMarkers(markerSql);
        return await _sqlReadExecutor.QueryAsync<T>(resolvedSql, param, cancellationToken: ct);
    }

    /// <inheritdoc />
    public async Task<T?> QueryFirstOrDefaultAsync<T>(string markerSql, object? param = null, CancellationToken ct = default)
    {
        MGuard.NotNull(markerSql);
        string resolvedSql = _sqlBuilder.InterpolateMarkers(markerSql);
        return await _sqlReadExecutor.QueryFirstOrDefaultAsync<T>(resolvedSql, param, cancellationToken: ct);
    }

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(string markerSql, object? param = null, CancellationToken ct = default)
    {
        MGuard.NotNull(markerSql);
        string resolvedSql = _sqlBuilder.InterpolateMarkers(markerSql);
        return await _sqlReadExecutor.ExecuteAsync(resolvedSql, param, cancellationToken: ct);
    }
}
