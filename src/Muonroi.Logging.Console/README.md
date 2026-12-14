# Muonroi.Logging.Console

The `muonroi-ecs` console formatter for Microsoft.Extensions.Logging. It writes every record as one [Elastic Common Schema](https://www.elastic.co/docs/reference/ecs) JSON line that Kibana and Grafana (Loki or Elasticsearch) can query by standard field names. The field mapping, the `extra` object and query examples are in the `Muonroi.Logging` README, section "ECS output".

## Installation

```bash
dotnet add package Muonroi.Logging.Console
```

## Quick Start

```csharp
builder.Logging.AddMuonroiLogging();
builder.Logging.AddMuonroiEcsConsole(o =>
{
    o.ServiceName = "orders-api";
    o.ServiceEnvironment = builder.Environment.EnvironmentName;
});
```

`AddMuonroiEcsConsole()` adds the console logger with `FormatterName = "muonroi-ecs"`. Messages, exception text and string values are masked with `MLogMaskingOptions`.

## Why a separate package

`Microsoft.Extensions.Logging.Console` 10.x brings `System.Text.Json` 10 to `net8.0` applications. Keeping the formatter here means `Muonroi.Logging` does not add that dependency to every application.

## License

See the repository root.
