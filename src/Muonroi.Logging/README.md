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
- **Disk Buffering (`DiskBufferStore`)**: priority records (error, critical, audit) that do not fit in the queue are spilled to disk and replayed while the app runs, as soon as the queue is idle. See [Disk spool](#disk-spool).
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

## Masking & payload limits

Every `IMLog` call is masked and detached on the calling thread, in sync and async mode, before any provider sees it:

- **Template text**: the literal text between placeholders is scanned too (`log.Info("Login failed password=hunter2")` writes `password=***`).
- **Message args**: the placeholder name is the key (`log.Info("login {Password}", pwd)` writes `login ***`). Strings are scanned for secrets; a string longer than `MaxStringLength` becomes `[OMITTED: string of N chars]`; a 13+ digit integer is scanned like text (card numbers). Any non-scalar arg (`{@User}`, a DTO) becomes masked, size-bounded JSON (`MLogJson`), so changing the object after the call does not change a queued record.
- **Scope values** from `BeginProperty`, `IMLogContext.PushProperties` and `ILogScopeFactory` are masked when pushed; object values become masked JSON, so any logger inside the scope (also plain `ILogger`) sees the masked value.
- **Request logging** (`RequestLoggingFilter`) logs a masked copy of the action arguments; the arguments the action receives are never modified.

Key-based masking, where keys are compared lower-case with `_ - . :` and spaces removed. A key is sensitive when it equals a configured key, contains a configured key of 5+ characters (`passwordConfirmation`, `Jwt:SecretKey`), or starts/ends with a shorter one (`dbPwd`, `otpCode`; `pin` only as a suffix, `pan` only exactly):

| Mode | Default keys | Output |
|---|---|---|
| Full | `password, passwd, pwd, secret, token, accesstoken, refreshtoken, idtoken, apikey, authorization, clientsecret, connectionstring, privatekey, otp, pin, cvv, cvc` | `***` |
| Partial | `cardnumber, pan, accountnumber, phone, phonenumber, mobile, email` | `***` + last 4 characters (`***` when shorter than 8) |

Content masking (`MaskContent = true`):

| Found in text | Output |
|---|---|
| JWT (`eyJ...`), `Bearer <token>`, `Basic <credentials>`, e-mail | `***JWT***`, `Bearer ***`, `Basic ***`, `***@***` |
| Sensitive `key=value` / `key: value` (quoted, or up to the next `;` `&` `,` or line end) | `key=***` |
| Sensitive JSON key, including JSON nested in a string at any escape depth (`\"`, `\\\"`, `\u0022`); string, number, boolean, array or object value | the value becomes `"***"` |
| A 13-19 digit run starting with 3-6, not inside an alphanumeric id, that passes the Luhn check | `****` + last 4 |

Each pattern runs only when its required literal is present and has a 1 s regex timeout with one retry; one `MaskText` call has a 2 s budget in total. If masking cannot finish, the text becomes `[MASKING_FAILED]`: it fails closed, never open.

Payload limits (`MLogPayloadOptions`):

| Option | Default | Effect |
|---|---|---|
| `SerializationLimit` | 65 536 | Bytes written before full serialization stops; the payload is written again as a sample |
| `SampleArrayItems` | 3 | Items kept per collection in a sample, followed by `"[+N more]"` |
| `MaxBytes` | 16 384 | Larger results become `{"_omitted":"payload exceeds limit","_type":"..."}` |
| `MaxStringLength` | 8 192 | Longer strings become `"[OMITTED: string of N chars]"` |
| `MaxDepth` | 64 | Maximum nesting depth |

Values that are never serialized: `byte[]`/`Memory<byte>` → `"[BINARY: N bytes]"`, `Type`/`MemberInfo` → `"[TYPE: X]"`, delegates → `"[DELEGATE]"`, `Stream` → `"[STREAM]"`, `Task` → `"[TASK]"`, `CancellationToken` → `"[CANCELLATION_TOKEN]"`, `IAsyncEnumerable<T>` → `"[ASYNC_ENUMERABLE: not enumerated]"`. When serialization fails (for example a getter throws), the result is `{"_error":"Serialization failed","_type":"...","_exception_type":"..."}` and never includes the exception message.

```csharp
builder.Services.Configure<MLogMaskingOptions>(o => o.FullMaskKeys.Add("nationalid"));
builder.Services.Configure<MLogPayloadOptions>(o => o.MaxBytes = 32_768);
```

Known limit: state passed straight to `ILogger.BeginScope(...)` (not through `IMLog`/`IMLogContext`) reaches providers unmasked in sync mode. In async mode it is masked when the record is queued.

## Admission & metrics

In async mode the writer first decides whether a record is priority (level Error or higher, or an `Audit` record) and reserves queue capacity. Only after a reservation succeeds does it mask, serialize and capture scopes. When the queue is full:
- **Normal records** are dropped and counted, without paying for capture.
- **Priority records** are captured and spilled to the disk buffer.

A scope whose `ToString()` throws is kept as a placeholder (`[scope ToString failed: <type>]`) and reported to stderr, so the record is still written. Any other capture failure is reported, counted (`capture_failed`) and gives its reservation back. The log call never throws.

The meter **`Muonroi.Logging`** is added to the OpenTelemetry metrics pipeline by `Muonroi.Observability`. Its tags come from fixed sets only.

| Instrument | Kind | Tags | Meaning |
|---|---|---|---|
| `muonroi.log.dropped` | counter | `level` (trace…fatal), `reason` (`queue_full`, `completed`, `spool_full` = disk buffer at its size cap, `spool_unavailable` = no disk buffer registered, `spool_failed` = disk write threw, `capture_failed`, `replay_failed` = a spool file failed every replay attempt) | Records lost by the pipeline |
| `muonroi.log.spilled` | counter | | Priority records written to the disk buffer because the queue was full |
| `muonroi.log.replayed` | counter | | Spilled records delivered to the providers on replay |
| `muonroi.log.delivery_failures` | counter | | Records a provider threw on |
| `muonroi.log.queue.pending` | gauge | | Records waiting in the queue |
| `muonroi.log.spool.bytes` | gauge | | Bytes held by the disk spool (pending and claimed files; `.failed` files excluded) |

## Disk spool

Priority records that do not fit in the queue are written to the disk buffer directory (default `AppContext.BaseDirectory/.logbuffer`), one NDJSON file per spill.

- **Replay while running.** When the queue is idle, the background processor replays one spool file, oldest first, then checks the queue again, so live records always go first. When the spool is empty it looks for new spill files every 2 seconds. Files left by an earlier run are replayed the same way after start. The spool is not replayed while the host stops; the files stay for the next start.
- **Claim, then delete after delivery.** A file is claimed by renaming it to `<name>.<pid>-<process start>.claimed`, so two processes sharing the directory never replay the same file. It is deleted only when every record in it was delivered. If a provider throws, the file goes back to the spool and is retried after 2 seconds, after the files behind it. After 3 failed replays the file is set aside as `<name>.logbuffer.failed` for inspection, no longer counts against the cap, and its records are counted as `muonroi.log.dropped{reason=replay_failed}`. At start, claims left by an earlier run go back to the spool, also when the new run has the same PID (a container restart).
- **At-least-once.** A replay that fails partway is retried from the start of the file, so the records before the failure can reach the providers twice.
- **"Delivered" means handed to the `ILogger` providers without an exception.** What a provider does next is outside this engine: an asynchronous sink (for example Serilog `WriteTo.Async`) can still drop a record after accepting it.
- **Size cap.** The spool holds at most 64 MiB by default (`new DiskBufferStore(directory, maxBytes)`), the new file included. A spill that would pass the cap is dropped, counted as `muonroi.log.dropped{reason=spool_full}`, and reported to stderr once until replay brings the spool back under the cap. A spill file is written whole (temporary name, then rename), so a failed write leaves no partial file.
- **What a spilled record keeps.** Its level, priority flag (audit records stay priority), scope, exception type and text, and property types: strings, booleans, integers and finite doubles stay native, and `MLogJson` payloads stay raw JSON. `float`, `decimal`, `ulong`, NaN/Infinity and other values are stored as invariant text, so no value is rounded; a value whose `ToString()` throws becomes a placeholder.

## ECS file sink (receipts)

By default "delivered" means handed to the MEL providers without an exception, and a provider that buffers (Serilog `WriteTo.Async`) can still drop a record afterwards. To get a real receipt, let Muonroi write the ECS file itself and have a shipper read it:

```csharp
builder.Logging
    .AddMuonroiLogging()                       // async queue (required)
    .AddMuonroiEcsFile(o =>
    {
        o.Directory = "/var/log/orders";       // default "logs"
        o.FilePrefix = "orders";               // default "muonroi"
        o.MaxFileBytes = 100 * 1024 * 1024;    // rotate at 100 MiB (default)
        o.RetainedFiles = 10;                  // keep the 10 newest files (default)
        o.ServiceName = "orders-api";          // service.name (default: entry assembly)
    });
```

- **Required sink and observers.** The ECS file is the required sink: a record counts as delivered once the file holds it. MEL providers (console, Serilog) keep receiving every record, but only as observers. When one throws, the failure is counted as `muonroi.log.delivery_failures{sink=observer}` and does not block delivery. A failure of the file is counted as `sink=required`.
- **Durability.** Records are written through a buffer and flushed once per batch: when the queue has nothing ready, or every 512 records. A batch that holds a priority record (Error or higher, or audit) is flushed to disk with fsync. A file closed by rotation is fsynced too. A disk-spool file is deleted only after its records were written to the ECS file and fsynced; if that fails, the spool file is kept and retried. An outage of the ECS file (disk full, directory removed) does not count against the spool file's 3 replay attempts, so it is never set aside as `.failed` for it. Stopping the host ends with an fsync.
- **Files.** Each file is named `<prefix>-<yyyyMMdd-HHmmss>-<seq>.ndjson` and holds one ECS document per line, the same document as the `muonroi-ecs` console formatter. Rotation starts a new file and never renames one. Files are opened so a shipper can read them while they are written; delete only rotated files. If the file being written is deleted anyway, the next fsync fails (`MTransientException`), the records written to it since the last fsync are reported lost, spool files stay for a retry, and the next record starts a new file. Retention only deletes this sink's own files (`<prefix>-<yyyyMMdd-HHmmss>-<seq>.ndjson`, never the current one); when a file cannot be deleted, this is reported to stderr and tried again at the next rotation. Use one writing process per `Directory` + `FilePrefix`: give each instance its own prefix or directory.
- **Priority records the file could not take.** When writing a live Error/Critical/audit record to the ECS file fails, the record is spilled to the disk spool (`redeliver_*.logbuffer`) and written once the file recovers. The MEL observers then see it a second time (at-least-once).
- **Options are checked at construction.** An empty `Directory` or `FilePrefix`, `MaxFileBytes < 1` or `RetainedFiles < 1` throws `MArgumentException` when the sink is created.
- **Async only.** `AddMuonroiEcsFile` throws `MConfigurationException` when `AddMuonroiLogging(useAsyncQueue: false)` is used, or when it is called before `AddMuonroiLogging`, instead of silently writing nothing.

### Kibana: Filebeat

```yaml
filebeat.inputs:
  - type: filestream
    id: orders-api
    paths: ["/var/log/orders/orders-*.ndjson"]
    parsers:
      - ndjson:
          target: ""            # ECS fields at the document root
          overwrite_keys: true
          expand_keys: true     # "log.level" -> log.level (input from an ECS logger)
          add_error_key: true
```

### Grafana Loki: Alloy

```alloy
local.file_match "orders" {
  path_targets = [{"__path__" = "/var/log/orders/orders-*.ndjson", "service_name" = "orders-api"}]
}

loki.source.file "orders" {
  targets    = local.file_match.orders.targets
  forward_to = [loki.process.orders.receiver]
}

loki.process "orders" {
  stage.json {
    expressions = {level = "\"log.level\""}
  }

  stage.labels {
    values = {level = ""}
  }

  forward_to = [loki.write.default.receiver]
}
```

Keep `level` as the only extracted label: everything else stays in the JSON line and is queried with `| json` in LogQL, which keeps Loki's label cardinality low.

## Exception policy & one owner per failure

`MExceptionLogPolicy.Decide(exception, cancellationExpected)` gives every exception one level, ECS outcome and kind. Single-inner `AggregateException` and `TargetInvocationException` wrappers are unwrapped first.

| Exception | Kind | Level | `event.outcome` |
|---|---|---|---|
| `OperationCanceledException` the caller asked for (client abort, host stopping), or an `IOException` while the caller is cancelling (client reset the connection) | `cancelled` | Information | `unknown` |
| `OperationCanceledException` nobody asked for (an HTTP client timeout) | `incident` | Error | `failure` |
| `MException` with category Validation or Domain and a status below 500, FluentValidation/DataAnnotations `ValidationException` | `expected` | Warning | `failure` |
| `MException` with category Security | `classified` | Error | `failure` |
| `MException` with category Infrastructure, any `MException` with status 500+ (`MInternalException` from `MGuard.State`/`Fail`), anything else | `incident` | Error | `failure` |

A boundary (HTTP request, consumed message, job run) opens a scope. Inside it, a failure is written **once**: the first `IMLog` write that carries the exception owns it, and later writes of the same exception (or a single-inner wrapper of it) at the same or a lower level are skipped. A later write at a higher level still gets through, so a Warning logged by an inner layer never hides the boundary's Error. This covers `IMLog.Error`, `ErrorContext`, `ReportException` and `ILogger` extension calls made on an `IMLog`. Outside any boundary nothing is deduplicated. Plain `ILogger<T>` instances from the host's factory, and framework logs, are not covered.

```csharp
using (MExceptionLogScope.BeginBoundary(() => httpContext.RequestAborted.IsCancellationRequested))
{
    try { await next(); }
    catch (Exception ex)
    {
        log.ReportException(ex, "Request failed");   // policy level; skipped if an inner layer already wrote ex
        throw;
    }
}
```

Every record that carries an exception gets `error.code`: `MException.ErrorCode`, `INF-NET-0001` for an HttpClient timeout, `SYS-CANCELLED` for other cancellation, otherwise the `IExceptionClassifier` code. A classifier that throws is reported to stderr and the record falls back to `SYS-UNK-9999`; the log call itself never throws for it. `ReportException` also adds `event.outcome` and `failure.kind`. In ECS output these are `error.code`, `event.outcome` and `extra.failure_kind`.

### Boundary options

`MLogBoundaryOptions.SlowCallThreshold` (default `null`, off) enables `MSlowCallMonitor`. `AddMuonroiLogging` registers it, and Muonroi.Mediator uses it for every mediator call. A tracked call past the threshold writes one Warning, `"{OperationName} still running after {ElapsedMs}ms"`, under the caller's execution context.

## ECS output (Kibana and Grafana)

Muonroi can write every log record as one [Elastic Common Schema](https://www.elastic.co/docs/reference/ecs) 9.6.0 JSON line. The writer is Muonroi's own (`MEcsDocumentWriter`, built on `Utf8JsonWriter` with no reflection serializer), so it stays trim/AOT safe and does not depend on `Elastic.CommonSchema`. Every field ECS defines is written under its ECS name. Everything Muonroi-specific, including rule-engine keys, goes under one custom object, `extra`.

```csharp
// MEL console → Filebeat / Elastic Agent / Promtail / Alloy (package Muonroi.Logging.Console)
builder.Logging.AddMuonroiLogging();
builder.Logging.AddMuonroiEcsConsole(o => o.ServiceName = "orders-api");
```

With Serilog (`Muonroi.Observability`), set `"Serilog": { "File": { "Path": "logs/app.log", "Format": "ecs" } }` and/or `"Serilog": { "Console": { "Format": "ecs" } }`.

| Muonroi | ECS output |
|---|---|
| call time (`event.created`) | `@timestamp` |
| level | `log.level`: `trace` / `debug` / `info` / `warn` / `error` / `fatal` |
| category | `log.logger` |
| rendered message (masked) | `message` |
| exception | `error.type`, `error.message` (masked), `error.stack_trace` (masked, includes inner exceptions) |
| `ErrorCode` (`ErrorContext`) | `error.code` |
| caller member / file / line | `log.origin.function`, `log.origin.file.name`, `log.origin.file.line` |
| `tenant.id` | `organization.id` |
| `user.id` | `user.id` |
| `trace.id` / `span.id` | `trace.id` / `span.id` |
| `Audit(...)` | `event.kind: event` (`audit` is not an allowed ECS value), `event.action`, `event.outcome: success` / `failure`, plus `extra.audit.{object_type, object_id, previous_status, new_status}` |
| service identity | `service.name`, `service.version`, `service.environment`, `host.name`, `process.pid`, `ecs.version` |
| message template | `extra.message_template` (groups records of the same kind) |
| `trace.correlation_id` | `extra.correlation_id` |
| audit `event.category` (`business` is not an allowed ECS value) | `extra.event_category` |
| any other scalar scope value or arg (`rule.code`) | `extra.<key>` as a string, with `.` turned into `_` (`extra.rule_code`) |
| arrays of scalars | `extra.<key>` as an array of strings |
| objects and arrays of objects (`{@Order}`, `request`/`result` payloads) | `extra.data.<key>` as JSON (masked) |

The rules keep the index mapping stable, because Elasticsearch rejects a whole document when a field changes type:
- A scalar and an object never share a path (`extra.<key>` vs `extra.data.<key>`).
- `extra.<key>` is always a string (numbers, booleans and dates as invariant text; `5` becomes `"5"`), so a key such as `Id` can be an int in one record and a Guid in another. For a numeric range query on an `extra` field in Kibana, define a runtime field.
- `extra.data.*` keeps the payload's own JSON types. If the same payload property carries different types in different records, map `extra.data` as `flattened` in your index template.
- A key that collides with an ECS field (`message`, `log.level`) never overwrites it; it is written under `extra`.
- A key that collides with a reserved `extra` name (`data`, `audit`, `message_template`, `correlation_id`) is written as `extra.<key>_value`.

### Kibana

Create a data view on the index (for example `logs-*`, timestamp field `@timestamp`), then query with KQL:

```text
organization.id : "T1" and log.level : "error"
extra.rule_code : "R1" and event.outcome : "failure"
event.action : "Approve" and extra.audit.object_type : "Order"
```

For "top error kinds", use a bar chart of the top values of `extra.message_template`, filtered on `log.level : "error"`.

### Grafana + Loki

Loki's `json` parser flattens nested keys and dotted names with `_` (`log.level` → `log_level`, `extra.rule_code` → `extra_rule_code`) and skips arrays:

```logql
{app="orders-api"} | json | organization_id="T1" | log_level="error"
{app="orders-api"} | json | extra_rule_code="R1"
sum by (extra_message_template) (count_over_time({app="orders-api"} | json | log_level="error" [5m]))
```

### Grafana + Elasticsearch data source

Use the same field names as in Kibana, in Lucene syntax: `organization.id:"T1" AND log.level:"error"`.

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
