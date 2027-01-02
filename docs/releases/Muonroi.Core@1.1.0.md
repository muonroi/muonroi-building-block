# Muonroi.Core 1.1.0 — Release Notes

Core-purity split (see `Muonroi.Core.Abstractions@1.1.0.md` for the full
guide): `Muonroi.Core` no longer references the `Microsoft.AspNetCore.App`
shared framework or the `Muonroi.Logging` implementation, so worker/CLI
hosts can use it without a web stack. Remaining dependencies are
`Muonroi.Core.Abstractions` plus `Microsoft.Extensions.*`
(Configuration/DependencyInjection abstractions, Configuration.Binder,
Logging, Options).

## Breaking changes

- `AddCoreServices()` keeps its signature but no longer registers:
  the Muonroi.Logging implementation (`AddMuonroiLogging`), the HTTP context
  accessor (`AddHttpContextAccessor`), or ProblemDetails
  (`AddProblemDetails`). It still calls `AddLogging()` and registers the
  JSON/datetime/context/config services as before.
  Migration for web hosts that called only `AddCoreServices()`:
  `services.AddMuonroiCoreAspNetCore()` (`Muonroi.AspNetCore.Abstractions`)
  plus `services.AddLogging(b => b.AddMuonroiLogging())`
  (`Muonroi.Logging`). Hosts using `Muonroi.AspNetCore`'s
  `AddInfrastructure()` / `AddApplication()` already get this wiring.
- Binary/source notes for the moved core-abstractions surface are in
  `Muonroi.Core.Abstractions@1.1.0.md` (breaking MINOR exception, recompile
  required, add bridge package references).
- Consumers relying on transitive ASP.NET Core / Muonroi.Logging references
  through `Muonroi.Core` must declare them directly.

## Deprecated (Obsolete) APIs

- None.
