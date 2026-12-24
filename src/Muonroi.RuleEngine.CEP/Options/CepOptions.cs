namespace Muonroi.RuleEngine.CEP.Options;

/// <summary>
/// Configures CEP persistence and schema options.
/// </summary>
public sealed class CepOptions
{
    /// <summary>
    /// Gets or sets an optional delegate used to configure the <see cref="DbContextOptionsBuilder"/>
    /// for CEP configuration persistence. When specified, this delegate takes precedence
    /// over <see cref="PostgresConnectionString"/> and <see cref="SqlServerConnectionString"/>.
    /// </summary>
    public Action<DbContextOptionsBuilder>? ConfigureDbContext { get; set; }

    /// <summary>
    /// Gets or sets the PostgreSQL connection string.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Gets or sets the SQL Server connection string.
    /// </summary>
    public string? SqlServerConnectionString { get; set; }

    /// <summary>
    /// Gets or sets the database schema.
    /// </summary>
    public string? Schema { get; set; } = "dbo";

    /// <summary>
    /// Gets or sets a value indicating whether the CEP database should be migrated on startup.
    /// </summary>
    public bool AutoMigrateDatabase { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether anonymous access to CEP Rule Studio endpoints
    /// is permitted when running in the <c>Development</c> environment.
    /// Defaults to <see langword="false"/> and is always ignored outside <c>Development</c>.
    /// </summary>
    public bool AllowAnonymousRuleStudioInDevelopment { get; set; }
}
