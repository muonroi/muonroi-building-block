# Muonroi.Logging.Core

> Standalone, zero-third-party-dependency, NativeAOT-compatible structured logging engine with Elastic Common Schema (ECS) output, fail-closed PII masking, bounded payload serialization, and async priority channel queueing.

[![License: Apache 2.0](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

`Muonroi.Logging.Core` extracts the complete logging engine from `Muonroi.Logging` with **zero third-party dependencies** and **zero dependency on `Muonroi.Core.Abstractions`**, making it usable in any .NET 8+ application, CLI tool, background worker, or NativeAOT service.

## Features

- **Fail-Closed PII Masking (`MLogMasker`)** — Masks sensitive keys (`password`, `token`, `secret`, `apiKey`, `email`, `phone`, `cardNumber`, etc.) and scans free text for JWTs, Bearer/Basic headers, emails, JSON key/value pairs, and Luhn-valid card numbers with a strict per-call time budget.
- **Bounded Payload Serialization (`MLogPayloadSerializer`)** — Serializes arbitrary objects into masked, UTF-8 byte-bounded JSON with automatic collection sampling and cycle protection.
- **Elastic Common Schema (`MEcsDocumentWriter`, `MEcsFileSink`)** — Writes ECS 9.6.0 single-line NDJSON documents via `Utf8JsonWriter` (zero reflection serializer) with atomic rotating files and retention.
- **Async Priority Channel Queue & Disk Spool (`MuonroiLogQueue`, `DiskBufferStore`, `LogBackgroundProcessor`)** — Decouples callers from sink I/O with separate normal and priority (`Error`/`Critical`/Audit) capacities and durable disk spillover.
- **Boundary Exception Deduplication (`MExceptionLogScope`, `MExceptionLogPolicy`)** — One diagnostic owner per failure across async call trees.
- **Zero-DI & DI Entry Points** — `builder.AddMuonroiStandaloneLogging()` for Microsoft DI, or `MLogger.Create<T>(innerLogger)` / `MLogger.CreateEcsFactory()` without a container.

## Quick Start (DI)

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Logging;
using Muonroi.Logging.Ecs;

var services = new ServiceCollection();
services.AddLogging(logging =>
{
    logging.AddMuonroiStandaloneLogging(useAsyncQueue: true);
    logging.AddMuonroiStandaloneEcsFile(o =>
    {
        o.Directory = "logs";
        o.ServiceName = "orders-worker";
    });
    // Optional: pair with Muonroi.Logging.Console
    // logging.AddMuonroiEcsConsole(o => o.ServiceName = "orders-worker");
});
```

## Quick Start (Zero-DI)

```csharp
using Microsoft.Extensions.Logging;
using Muonroi.Logging;
using Muonroi.Logging.Abstractions;

using ILoggerFactory factory = MLogger.CreateEcsFactory(b => b.SetMinimumLevel(LogLevel.Information));
IMLog<Program> log = MLogger.Create(factory.CreateLogger<Program>());

log.Info("Signed in user {Email} with token {Token}", "alice@example.com", "secret-token-value");
```

## License

Apache-2.0. See [LICENSE-APACHE](../../LICENSE-APACHE) for details.
