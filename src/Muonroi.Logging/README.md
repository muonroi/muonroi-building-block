# Muonroi.Logging

> High-performance asynchronous structured logging engine for Muonroi. Features zero-allocation log events via `ObjectPool<LogEvent>`, asynchronous processing via `System.Threading.Channels` (`MuonroiLogQueue`), and a `DiskBufferStore` for graceful shutdown and data loss prevention. 

[![NuGet](https://img.shields.io/nuget/v/Muonroi.Logging.svg)](https://www.nuget.org/packages/Muonroi.Logging/)
[![License: Apache 2.0](https://img.shields.io/badge/license-Apache%202.0-green.svg)](https://github.com/muonroi/muonroi-building-block/blob/main/LICENSE-APACHE)

`Muonroi.Logging` provides a robust, opinionated, high-throughput asynchronous logging layer on top of `Microsoft.Extensions.Logging`. It registers `IMLog<T>` — a structured logger with `Info`/`Warn`/`Error`/`Debug`/`InfoTrace` helpers — and automatically pushes `TenantId`, `UserId`, and `CorrelationId` from the ambient `ISystemExecutionContextAccessor` into every log scope. 

The package is powered by a custom asynchronous logging engine utilizing `System.Threading.Channels` (`MuonroiLogQueue`) to offload I/O operations from the calling thread. It utilizes an `ObjectPool<LogEvent>` to ensure zero-allocation during steady-state logging, and integrates a `DiskBufferStore` to gracefully handle host shutdown, fallback scenarios, and prevent log data loss. The engine routes log entries to the underlying `Microsoft.Extensions.Logging.ILogger`, allowing the host application to configure sinks independently.

It also provides `IMLogContext` for pushing arbitrary key-value properties, `IMLogFactory` for creating loggers by type or category name, and `ILogScopeFactory` for building scopes from property dictionaries.

## Installation

```bash
dotnet add package Muonroi.Logging --prerelease
```

## Quick Start

```csharp
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Register the high-performance Async Logging Engine: 
// IMLogContext, IMLog<T>, IMLogFactory, MuonroiLogQueue, and DiskBufferStore.
builder.Logging.AddMuonroiLogging();

// IMLog<T> auto-enriches log lines with TenantId/UserId/CorrelationId from the
// ambient execution context. AddCoreServices() provides this automatically;
// register the default accessor explicitly when using logging in isolation.
builder.Services.AddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();

builder.Services.AddControllers();
WebApplication app = builder.Build();
app.MapControllers();
 await app.RunAsync();
```

Inject `IMLog<T>` into any service or controller:

```csharp
using Muonroi.Logging.Abstractions;

public sealed class OrderService(IMLog<OrderService> log)
{
    public void Process(int orderId)
    {
        log.Debug("Starting order {OrderId}", orderId);

        using IMLogContextScope scope = log.BeginProperty("OrderId", orderId);
        log.Info("Processing order inside scoped property");

        try
        {
            // ...
        }
        catch (Exception ex)
        {
            log.Error(ex, "Order {OrderId} failed", orderId);
        }
    }
}
```

Create a logger for an arbitrary category name via `IMLogFactory`:

```csharp
public sealed class PaymentProcessor(IMLogFactory logFactory)
{
    public void Charge(string provider)
    {
        IMLog providerLog = logFactory.CreateLogger(provider);
        providerLog.Info("Charging via {Provider}", provider);
    }
}
```

## Features

- **Asynchronous Processing (`MuonroiLogQueue`)**: Offloads log formatting and emission from caller threads using `System.Threading.Channels` for maximum application throughput.
- **Zero-Allocation Logging**: Uses `ObjectPool<LogEvent>` to reuse log event objects and eliminate GC pressure during heavy logging.
- **Disk Buffering (`DiskBufferStore`)**: priority records (error, critical, audit) that do not fit in the queue are spilled to disk and replayed — with their scope and exception type — when the processor next starts.
- `IMLog<T>` — category-typed structured logger with `Info`, `Warn`, `Error`, `Debug`, and `InfoTrace` helper methods, all delegating to the inner `ILogger<T>`
- Automatic ambient enrichment — every helper (`Info`, `Warn`, `Error`, `Debug`, `InfoTrace`, `InfoContext`, `ErrorContext`, `Audit`) and every `ILogger.Log` call carries `tenant.id`, `user.id` and `trace.correlation_id` from `ISystemExecutionContextAccessor`
- `IMLogContext.PushProperty` / `PushProperties` — push arbitrary key-value pairs as structured log scopes that are removed on `Dispose`
- `IMLog.BeginProperty` — shorthand on `IMLog` for `IMLogContext.PushProperty`
- `IMLogFactory` — creates `IMLog<T>` or `IMLog` by category name; useful for dynamic or per-provider loggers
- `ILogScopeFactory` — creates scopes from `IReadOnlyDictionary<string, object?>` for bulk property injection
- `LogPropertyConventions` — well-known property key constants (`TenantId`, `UserId`, `CorrelationId`, `TraceSessionId`, `RuleCode`, `RequestName`, `EventKind`, `EventCategory`, `TraceId`, `SpanId`, `EventCreated`)
- Structured `ILogger` calls — `LogInformation("User {UserId}", id)` through `IMLog` keeps the template and arguments; payloads passed to `InfoContext`/`ErrorContext`/`Audit` serialize up to 64 levels deep
- Trace session integration — when `IMTraceContext` is present, `Info`/`Warn`/`Error`/`Debug`/`InfoTrace` also record messages to the active trace session

## Configuration

Call `AddMuonroiLogging()` on the `ILoggingBuilder` (typically `builder.Logging`):

```csharp
builder.Logging.AddMuonroiLogging();
```

This registers the high-performance async logging engine and the following singletons:

| Registration | Implementation |
|---|---|
| `IMLogContext` | `MLogContext` |
| `IMLog<>` (open generic) | `MLog<>` |
| `IMLogFactory` | `MLogFactory` |
| `ILogScopeFactory` | `MLogScopeFactory` |

No `appsettings.json` section is required for the engine itself. Log level filtering and routing are controlled by the standard `Microsoft.Extensions.Logging` configuration already present in your host (e.g. configuring the console sink, application insights, etc. independently).

`MLog<T>` requires `ISystemExecutionContextAccessor` to be registered. When using `Muonroi.Core` in the same host, `AddCoreServices()` registers it automatically. For isolated setups (tests, samples), register the default implementation manually:

```csharp
builder.Services.AddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();
```

## Architecture Details

- **Serilog Replacement**: Previous versions relied on Serilog internals. The package now utilizes a pure `Microsoft.Extensions.Logging` architecture combined with a custom high-performance async logging engine.
- **Context snapshot on the calling thread**: before a record is queued, its scope is captured — MEL scopes (via `MLogScopeCaptureProvider`), `IMLogContext`/`BeginProperty` properties, execution context, `Activity` `trace.id`/`span.id` and `event.created` (the original call time). `LogBackgroundProcessor` replays it with `BeginScope`. Properties pushed through `IMLogContext` survive even when the host replaces `ILoggerFactory` (for example Serilog), because Muonroi keeps its own AsyncLocal store.
- **MuonroiLogQueue**: one FIFO channel read by a single background reader, so records reach providers in call order. Capacity is tracked separately: 50,000 normal and 10,000 priority records by default. A full queue drops normal records (counted by `IMuonroiLogQueue.DroppedCount`) and spills priority records to disk. Register your own `IMuonroiLogQueue` or `DiskBufferStore` before `AddMuonroiLogging()` to change capacity or the buffer directory (default `AppContext.BaseDirectory/.logbuffer`).
- **Graceful shutdown**: records still queued when the host stops are flushed to the providers.
- **Self-diagnostics**: failures the engine must swallow (provider throws, disk buffer write/read, corrupt buffer line) are written to stderr as `[Muonroi.Logging] <Area.Operation>: <exception type>: <message>`; they never go back through the pipeline.

## API Reference

| Type | Purpose |
|------|---------|
| `IMLog` | Base structured logger: `Info`, `Warn`, `Error`, `Debug`, `InfoTrace`, `BeginProperty` |
| `IMLog<T>` | Category-typed variant of `IMLog`; extends `ILogger<T>` |
| `IMLogFactory` | Creates `IMLog<T>` or `IMLog` by category name |
| `IMLogContext` | Pushes properties into the ambient log scope via `PushProperty` / `PushProperties` |
| `IMLogContextScope` | Disposable scope returned by `PushProperty`; removes the property on `Dispose` |
| `ILogScopeFactory` | Creates scopes from a property dictionary via `BeginScope` |
| `LogPropertyConventions` | String constants for `TenantId`, `UserId`, `CorrelationId`, `TraceSessionId`, `RuleCode`, `RequestName` |
| `MLogServiceCollectionExtensions` | `ILoggingBuilder.AddMuonroiLogging()` extension method |

## Samples

- [Quickstart.Logging](../../samples/Quickstart.Logging/) — ASP.NET Core API demonstrating `IMLog<T>` emit, `BeginProperty` scoped logging, and `IMLogFactory` category-name creation

## Compatibility

- Target framework: `net8.0`
- License: Apache-2.0 (OSS)

## Related Packages

- [`Muonroi.Logging.Abstractions`](../Muonroi.Logging.Abstractions/) — contracts only (`IMLog`, `IMLog<T>`, `IMLogFactory`, `IMLogContext`, `IMLogContextScope`, `ILogScopeFactory`, `LogPropertyConventions`); reference this instead of `Muonroi.Logging` in library projects that only consume the interfaces
- [`Muonroi.Core.Abstractions`](../Muonroi.Core.Abstractions/) — provides `ISystemExecutionContextAccessor` and `ISystemExecutionContext` used for ambient context enrichment

## Ecosystem Combinations

### + Tenancy.Core → Tenant-Enriched Logs
`ContextMirrorScope` automatically enriches every log entry with `tenantId`, `userId`, `correlationId` from the ambient `ISystemExecutionContext` — no manual log scope setup:
```csharp
_log.Info("Order processed"); // automatically tagged with tenantId + traceId
```

### + Observability → Unified Logs + Traces + Metrics
When both packages are registered, log entries are correlated to OTel trace spans via `TraceId`/`SpanId`. Logs appear as events on their parent span in Jaeger/Grafana Tempo.

### + Mediator → Pipeline Behavior Logging
Request/response logging behavior wraps every `IMediator.Send()` with structured entry/exit logs including request type, duration, and success/failure.

### + Diagnostics → Logs Inside Trace Nodes
Log entries emitted within a diagnostic session are attached to the current trace node, creating a combined log+trace view.

### Full Logging Stack
```csharp
builder.Services
    .AddMuonroiLogging(config)             // IMLog<T> + structured Serilog
    .AddTenantContext(config)              // auto-enrich with tenantId
    .AddMuonroiObservability(config);      // correlate logs to OTel traces
```

## Samples
- [`Quickstart.Logging`](../../samples/Quickstart.Logging)
- [`Quickstart.Logging.Abstractions`](../../samples/Quickstart.Logging.Abstractions)

## License

Apache-2.0. See [LICENSE-APACHE](../../LICENSE-APACHE).
