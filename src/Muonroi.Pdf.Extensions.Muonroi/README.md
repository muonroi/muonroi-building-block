# Muonroi.Pdf.Extensions.Muonroi

> Thin integration bridge connecting standalone `Muonroi.Pdf` to the Muonroi platform (`Muonroi.Tenancy.Abstractions`, `Muonroi.Logging`, `Muonroi.Governance`).

[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Why This Package Exists

`Muonroi.Pdf`, `Muonroi.Pdf.Governance`, and `Muonroi.Pdf.Abstractions` are intentionally standalone packages with **zero third-party dependencies** and **zero non-PDF Muonroi dependencies**, so any .NET application can adopt them without pulling in the wider Muonroi platform.

Applications running on the Muonroi BuildingBlock stack install `Muonroi.Pdf.Extensions.Muonroi` to automatically bridge:

1. **Multi-Tenancy**: Registers `MuonroiPdfTenantResolver`, adapting `ITenantContext` to `IPdfTenantResolver` so every PDF render carries ambient tenant scoping without changing call sites.
2. **Telemetry Governance**: Provides `PdfTelemetryDescriptor` implementing `ITelemetryDescriptor` for `Muonroi.Governance` / `Muonroi.Logging` observability pipelines.

## Installation

```bash
dotnet add package Muonroi.Pdf.Extensions.Muonroi
```

## Usage

```csharp
using Muonroi.Pdf.Extensions.Muonroi;

builder.Services.AddMuonroiPdf(builder.Configuration);
```

Standalone .NET apps that do **not** use Muonroi BuildingBlock should reference `Muonroi.Pdf` directly and call either `services.AddPdf(config)` / `services.AddPdf(cfg => ...)` or `MPdf.RenderToBytesAsync(...)`.

## License

Apache 2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
