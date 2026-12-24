using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.DecisionTable;

/// <summary>
/// Configuration options for the decision table engine and storage.
/// </summary>
public sealed class DecisionTableEngineOptions
{
    /// <summary>SQL Server connection string for persistence.</summary>
    public string? SqlServerConnectionString { get; set; }
    /// <summary>PostgreSQL connection string for persistence.</summary>
    public string? PostgresConnectionString { get; set; }
    /// <summary>
    /// Optional custom <see cref="DbContextOptionsBuilder"/> configuration callback for EF Core persistence.
    /// When provided, takes precedence over <see cref="PostgresConnectionString"/> and <see cref="SqlServerConnectionString"/>.
    /// </summary>
    public Action<DbContextOptionsBuilder>? ConfigureDbContext { get; set; }
    /// <summary>Database schema name used for decision table tables.</summary>
    public string Schema { get; set; } = "dbo";
    /// <summary>Automatically migrates or creates the database on startup.</summary>
    public bool AutoMigrateDatabase { get; set; } = true;
    /// <summary>
    /// Resource limits for table execution (timeout, max cell steps, max
    /// input facts, max expression length). <c>null</c> applies
    /// <see cref="RuleExecutionLimits.Default"/>.
    /// </summary>
    public RuleExecutionLimits? ExecutionLimits { get; set; }
}
