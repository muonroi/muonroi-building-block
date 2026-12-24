# Muonroi.SecurityTesting.Testcontainers

Optional Apache-2.0 Testcontainers database provider for `Muonroi.SecurityTesting`.

## What It Provides

- `TestcontainersSecurityDatabaseProvider` implementing `ISecurityDatabaseContainerProvider` for:
  - `PostgreSql` (`Testcontainers.PostgreSql`)
  - `SqlServer` (`Testcontainers.MsSql`)

## Usage

Reference this package in your security test project alongside `Muonroi.SecurityTesting`. `MuonroiSecurityWebAppFactory<TEntryPoint>` automatically discovers `TestcontainersSecurityDatabaseProvider` when `MuonroiSecurityTestOptions.DatabaseProvider` is configured to `SecurityDatabaseProvider.PostgreSqlTestcontainer` or `SecurityDatabaseProvider.MsSqlTestcontainer`.

Core `Muonroi.SecurityTesting` stays free of Docker and Testcontainers dependencies for teams running in-memory SQLite or application-default database providers.
