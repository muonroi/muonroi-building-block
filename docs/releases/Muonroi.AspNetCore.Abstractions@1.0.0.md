# Muonroi.AspNetCore.Abstractions 1.0.0 — Release Notes

New package (1.0.0): ASP.NET Core-coupled contracts moved from `Muonroi.Core.Abstractions`/`Muonroi.Core` in the core-purity split — `IRefreshTokenValidator`, `IMControllerExecutionContextResolver`, `GetActionResult()` extensions for `MVoidMethodResult`/`MResponse<T>`, `AddEcosystemStartupLog()`, and new `AddMuonroiCoreAspNetCore()` DI wiring. Namespaces unchanged. Version starts at 1.0.0 because the package is new; the moved API is the mature 1.0.1 surface.

## Breaking changes

- None within this package (first release). The corresponding removals from
  `Muonroi.Core.Abstractions` 1.1.0 are breaking for core consumers; see
  `Muonroi.Core.Abstractions@1.1.0.md` for the migration guide (add this
  package reference, recompile, no code/`using` changes).

## Deprecated (Obsolete) APIs

- None.
