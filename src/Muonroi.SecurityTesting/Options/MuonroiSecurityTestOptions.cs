namespace Muonroi.SecurityTesting.Options;

/// <summary>
/// Specifies how the security test host provisions relational database storage for EF Core contexts.
/// </summary>
public enum SecurityDatabaseProvider
{
    /// <summary>
    /// Replaces registered EF Core database providers with a shared, open relational SQLite <c>DataSource=:memory:</c> connection.
    /// </summary>
    SqliteInMemory = 0,

    /// <summary>
    /// Provisions an ephemeral PostgreSQL Testcontainer for the lifetime of the test host.
    /// </summary>
    PostgreSqlTestcontainer = 1,

    /// <summary>
    /// Provisions an ephemeral Microsoft SQL Server Testcontainer for the lifetime of the test host.
    /// </summary>
    MsSqlTestcontainer = 2,

    /// <summary>
    /// Retains the target application's existing database provider registrations unchanged.
    /// </summary>
    UseApplicationDefault = 3
}

/// <summary>
/// Configures runtime API security scanning, static policy evaluation, 1-at-a-time boundary mutation execution,
/// baseline suppression, and SARIF v2.1.0 report generation.
/// </summary>
public sealed class MuonroiSecurityTestOptions
{
    /// <summary>
    /// Gets or sets the relational database provider strategy used by <c>MuonroiSecurityWebAppFactory&lt;TEntryPoint&gt;</c>.
    /// Defaults to <see cref="SecurityDatabaseProvider.SqliteInMemory"/>.
    /// </summary>
    public SecurityDatabaseProvider DatabaseProvider { get; set; } = SecurityDatabaseProvider.SqliteInMemory;

    /// <summary>
    /// Gets or sets an optional host environment name override (for example <c>Production</c> or <c>Staging</c>)
    /// applied to the web host before startup. When <see langword="null"/>, the host's default environment is preserved.
    /// </summary>
    public string? EnvironmentName { get; set; }

    /// <summary>
    /// Gets or sets the optional file path to <c>security-baseline.json</c> for suppressing eligible static findings.
    /// </summary>
    public string? BaselineFilePath { get; set; }

    /// <summary>
    /// Gets or sets the optional file path where the consolidated SARIF v2.1.0 JSON report will be written.
    /// </summary>
    public string? SarifOutputPath { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the 1-at-a-time validation boundary HTTP mutation runner executes.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableBoundaryValidationRunner { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether an optional <see cref="ISecuritySuiteEnterprisePlugin"/> registered
    /// in DI (or discovered via <c>Muonroi.SecurityTesting.Enterprise</c>) is automatically invoked.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableEnterprisePluginIfRegistered { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of 1-at-a-time boundary mutations executed per endpoint.
    /// Defaults to <c>30</c>.
    /// </summary>
    public int MaxBoundaryMutationsPerEndpoint { get; set; } = 30;

    /// <summary>
    /// Gets or sets default HTTP request headers attached to clients created by the security test host.
    /// </summary>
    public IReadOnlyDictionary<string, string> DefaultHeaders { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the Docker image used when <see cref="DatabaseProvider"/> is <see cref="SecurityDatabaseProvider.PostgreSqlTestcontainer"/>.
    /// Defaults to <c>postgres:16-alpine</c>.
    /// </summary>
    public string PostgreSqlContainerImage { get; set; } = "postgres:16-alpine";

    /// <summary>
    /// Gets or sets the Docker image used when <see cref="DatabaseProvider"/> is <see cref="SecurityDatabaseProvider.MsSqlTestcontainer"/>.
    /// Defaults to <c>mcr.microsoft.com/mssql/server:2022-latest</c>.
    /// </summary>
    public string MsSqlContainerImage { get; set; } = "mcr.microsoft.com/mssql/server:2022-latest";

    /// <summary>
    /// Gets or sets an optional explicit <see cref="ISecurityDatabaseContainerProvider"/> used when
    /// <see cref="DatabaseProvider"/> is <see cref="SecurityDatabaseProvider.PostgreSqlTestcontainer"/> or
    /// <see cref="SecurityDatabaseProvider.MsSqlTestcontainer"/>. When <see langword="null"/>, the host attempts
    /// to auto-discover a provider from <c>Muonroi.SecurityTesting.Testcontainers</c>.
    /// </summary>
    public ISecurityDatabaseContainerProvider? DatabaseContainerProvider { get; set; }

    /// <summary>
    /// Gets the list of explicit <see cref="ISecurityHostCustomizer"/> instances applied to the in-process
    /// test host during <c>ConfigureTestServices</c>.
    /// </summary>
    public IList<ISecurityHostCustomizer> HostCustomizers { get; } = [];
}
