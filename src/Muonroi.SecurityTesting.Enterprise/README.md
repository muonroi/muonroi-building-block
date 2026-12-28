# Muonroi.SecurityTesting.Enterprise

Commercial extension for `Muonroi.SecurityTesting` gated by `security.runtime_audit`. Provides 7-persona JWT minting, stateful producer-consumer CRUD BOLA/BFLA verification, Mass Assignment database state inspection, IAST sink interceptors (`MSEC101`–`MSEC110`), and SHA-256 hash-chained compliance evidence export.

This package carries **zero** NuGet dependencies on shared `Muonroi.*` runtime or abstraction packages (`Muonroi.Core*`, `Muonroi.Logging*`, `Muonroi.Tenancy*`, `Muonroi.Governance*`), so installing the scanner never lifts a target application's pinned dependencies.

## License Setup in Test Harnesses

### Non-Muonroi ASP.NET Core apps
Call `services.AddMuonroiSecurityTestingLicense(configuration)` (or `services.AddLicenseProtection(configuration)`) and provide `LicenseConfigs:ActivationProofPath` in configuration. Do **not** register `IMJsonSerializeService` or reference `Muonroi.Core.Abstractions`.

### Muonroi-based apps on an older `Muonroi.Governance` version (e.g. `alpha.15`)
Keep the application's **own** license configuration (`LicenseConfigs:LicenseFilePath` and `LicenseConfigs:PublicKeyPath`, matching production) so the application's own `ILicenseGuard` stays valid and does not fall back to `Free`. Activate the scanner's license independently through `services.AddMuonroiSecurityTestingLicense(scannerConfiguration, cfg => { cfg.ActivationProofPath = "..."; })`.
