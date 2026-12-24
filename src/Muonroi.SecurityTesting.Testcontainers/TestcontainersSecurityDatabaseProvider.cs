using System.Diagnostics.CodeAnalysis;
using Muonroi.Core.Abstractions.SecurityTesting;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;

namespace Muonroi.SecurityTesting.Testcontainers;

/// <summary>
/// Ephemeral database container provider backed by Testcontainers for PostgreSQL, Microsoft SQL Server, and MySQL.
/// Automatically discovered by <c>MuonroiSecurityWebAppFactory&lt;TEntryPoint&gt;</c> when this package is referenced.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone optional Testcontainers provider does not reference Muonroi.Core.Abstractions; uses standard BCL validation exceptions.")]
public sealed class TestcontainersSecurityDatabaseProvider : ISecurityDatabaseContainerProvider
{
    /// <summary>Canonical provider key for PostgreSQL containers.</summary>
    public const string PostgreSqlProviderName = "PostgreSql";

    /// <summary>Canonical provider key for Microsoft SQL Server containers.</summary>
    public const string SqlServerProviderName = "SqlServer";

    /// <summary>Canonical provider key for MySQL containers.</summary>
    public const string MySqlProviderName = "MySql";

    /// <summary>
    /// Initializes a new instance of the <see cref="TestcontainersSecurityDatabaseProvider"/> class.
    /// </summary>
    public TestcontainersSecurityDatabaseProvider()
    {
    }

    /// <inheritdoc />
    public bool CanHandle(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            return false;
        }

        return string.Equals(providerName, PostgreSqlProviderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerName, SqlServerProviderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerName, MySqlProviderName, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public ISecurityDatabaseContainerHandle Start(string providerName, string imageName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new ArgumentException("Database provider name cannot be null or whitespace.", nameof(providerName));
        }

        if (string.IsNullOrWhiteSpace(imageName))
        {
            throw new ArgumentException("Container image name cannot be null or whitespace.", nameof(imageName));
        }

        if (string.Equals(providerName, PostgreSqlProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return StartPostgreSql(imageName);
        }

        if (string.Equals(providerName, SqlServerProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return StartSqlServer(imageName);
        }

        if (string.Equals(providerName, MySqlProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return StartMySql(imageName);
        }

        throw new NotSupportedException(
            $"Database provider '{providerName}' is not supported by {nameof(TestcontainersSecurityDatabaseProvider)}. " +
            $"Supported providers: '{PostgreSqlProviderName}', '{SqlServerProviderName}', '{MySqlProviderName}'.");
    }

    private static ISecurityDatabaseContainerHandle StartPostgreSql(string imageName)
    {
        PostgreSqlContainer container = new PostgreSqlBuilder(imageName).Build();
        bool started = false;

        try
        {
            container.StartAsync().GetAwaiter().GetResult();
            string connectionString = container.GetConnectionString();
            started = true;
            return new TestcontainersDatabaseHandle(container, connectionString);
        }
        finally
        {
            if (!started)
            {
                container.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private static ISecurityDatabaseContainerHandle StartSqlServer(string imageName)
    {
        MsSqlContainer container = new MsSqlBuilder(imageName).Build();
        bool started = false;

        try
        {
            container.StartAsync().GetAwaiter().GetResult();
            string connectionString = container.GetConnectionString();
            started = true;
            return new TestcontainersDatabaseHandle(container, connectionString);
        }
        finally
        {
            if (!started)
            {
                container.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private static ISecurityDatabaseContainerHandle StartMySql(string imageName)
    {
        MySqlContainer container = new MySqlBuilder(imageName).Build();
        bool started = false;

        try
        {
            container.StartAsync().GetAwaiter().GetResult();
            string connectionString = container.GetConnectionString();
            started = true;
            return new TestcontainersDatabaseHandle(container, connectionString);
        }
        finally
        {
            if (!started)
            {
                container.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private sealed class TestcontainersDatabaseHandle : ISecurityDatabaseContainerHandle
    {
        private IAsyncDisposable? _container;

        public TestcontainersDatabaseHandle(IAsyncDisposable container, string connectionString)
        {
            _container = container;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public void Dispose()
        {
            IAsyncDisposable? container = Interlocked.Exchange(ref _container, null);
            if (container is not null)
            {
                container.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            IAsyncDisposable? container = Interlocked.Exchange(ref _container, null);
            if (container is not null)
            {
                await container.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
