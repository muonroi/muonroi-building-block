# Muonroi.AspNetCore 1.1.0 — Release Notes

Core-purity split follow-through. References the new `Muonroi.AspNetCore.Abstractions`, `Muonroi.Auth.Abstractions` and (explicitly) `Muonroi.Logging`; `AddInfrastructure()` now explicitly registers the Muonroi.Logging implementation, HTTP context accessor, ProblemDetails and ecosystem startup log that `AddCoreServices()`/`GetOrCreateRegistry()` registered implicitly before the core-purity split. Minimum dependency versions rise to
`Muonroi.Core.Abstractions >= 1.1.0` / `Muonroi.Core >= 1.1.0` where
applicable. See `Muonroi.Core.Abstractions@1.1.0.md` for the full migration
guide.

## Breaking changes

- No public API of this package was removed or changed. Transitive
  dependency graph changes as described above; consumers must recompile
  against the 1.1.0 core (moved types live in the new bridge assemblies).
  If you used moved core APIs directly, add the bridge package references
  from the core migration guide.

## Deprecated (Obsolete) APIs

- None.
