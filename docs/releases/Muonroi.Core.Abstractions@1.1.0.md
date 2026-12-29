# Muonroi.Core.Abstractions 1.1.0 — Release Notes

Core-purity split: `Muonroi.Core.Abstractions` (and `Muonroi.Core`, see its
notes) no longer reference the `Microsoft.AspNetCore.App` shared framework,
`Microsoft.IdentityModel.Tokens` / `System.IdentityModel.Tokens.Jwt`, or
`Muonroi.SecurityTesting.Abstractions`. Worker/CLI (non-web) hosts can now
take the core with only `Microsoft.Extensions.*.Abstractions`-level
dependencies (Caching/Configuration/DependencyInjection/Logging abstractions
+ Configuration.Binder + `Muonroi.Logging.Abstractions`).

The coupled surface moved to two new packages, keeping the original
namespaces so source code compiles unchanged once the package is referenced:

| Moved API | New package | Namespace (unchanged) |
|---|---|---|
| `ITokenSigner`, `MAuthenticateTokenHelper<TPermission>` | `Muonroi.Auth.Abstractions` 1.0.0 | `Muonroi.Core.Abstractions.Interfaces` / `.Helpers` |
| `IRefreshTokenValidator`, `IMControllerExecutionContextResolver` | `Muonroi.AspNetCore.Abstractions` 1.0.0 | `Muonroi.Core.Abstractions.Interfaces` |
| `MVoidMethodResult.GetActionResult()`, `MResponse<T>.GetActionResult()` | `Muonroi.AspNetCore.Abstractions` 1.0.0 (now extension methods, same name/behaviour) | `Muonroi.Core.Abstractions.Response` |
| `AddEcosystemStartupLog()` + startup filter | `Muonroi.AspNetCore.Abstractions` 1.0.0 | `Muonroi.Core.Abstractions.Ecosystem` |
| SecurityTesting type forwards (25 types) | `Muonroi.SecurityTesting.Abstractions` (unchanged, reference it directly) | `Muonroi.Core.Abstractions.SecurityTesting` |

## Breaking changes

This is a **breaking** release shipped as a MINOR (1.1.0) — a deliberate,
documented exception to the MAJOR rule in `docs/VERSIONING.md`, taken so the
whole 1.x line can adopt the pure core without a flag-day major across every
dependent package. It must be called out in the batch release notes and
approved explicitly before publishing; if that approval is not given, this
batch must be renumbered to 2.0.0 instead. Package validation against the
1.0.1 baseline is kept on, with the removals below recorded as explicit
ApiCompat suppressions (`CompatibilitySuppressions.xml`) rather than silently
disabling validation.

- **Binary breaking**: the moved types now live in different assemblies
  (`Muonroi.Auth.Abstractions` / `Muonroi.AspNetCore.Abstractions`).
  Already-compiled consumers must recompile; type forwards cannot be kept in
  the core without re-introducing the dependencies this split removes
  (the bridges depend on the core, so a forward would be circular).
- **Source breaking (package reference only)**: consumers using any moved API
  must add the new package reference from the table above. No code or
  `using` changes are needed — namespaces are unchanged, and
  `GetActionResult()` / `AddEcosystemStartupLog()` keep their names as
  extension methods.
- `EcosystemServiceCollectionExtensions.GetOrCreateRegistry()` no longer
  auto-registers the ASP.NET Core startup-capability log (`IStartupFilter`).
  Web hosts restore it with `services.AddEcosystemStartupLog()`
  (`Muonroi.AspNetCore.Abstractions`); `Muonroi.AspNetCore`'s
  `AddInfrastructure()` already does. It also no longer builds a temporary
  service provider when `IMEcosystemRegistry` was registered via
  factory/type: that registration shape now throws `MInternalException`
  (via `MGuard.Fail`) with guidance to register an instance singleton.
- Consumers that relied on transitive dependencies of the old core
  (ASP.NET Core shared framework, IdentityModel/JWT, SecurityTesting
  contracts, DI implementation, `Microsoft.Extensions.Logging.Debug`, …)
  must now declare those references themselves.

## Deprecated (Obsolete) APIs

- None. No `[Obsolete]` shim can exist in the pure core for the moved APIs:
  a shim signature would itself reference `HttpContext` / `IActionResult` /
  `SigningCredentials`, defeating the split. The extension-method
  replacements above are the migration path.

## Migration guide

1. Web/API hosts: add `Muonroi.AspNetCore.Abstractions`; if you mint tokens
   or implement `ITokenSigner`, also add `Muonroi.Auth.Abstractions`. If you
   use SecurityTesting contract types, reference
   `Muonroi.SecurityTesting.Abstractions` directly. Recompile — no code
   changes expected.
2. Worker/CLI hosts: nothing to add; the core restore graph shrinks and no
   longer requires the ASP.NET Core shared framework at runtime.
3. If you called only `AddCoreServices()` in a web host, also call
   `services.AddMuonroiCoreAspNetCore()` and
   `services.AddLogging(b => b.AddMuonroiLogging())` (see
   `Muonroi.Core@1.1.0` notes). `AddInfrastructure()` / `AddApplication()`
   hosts already get this wiring.
4. Mixed versions: old packages depending on `Muonroi.Core.Abstractions
   >= 1.0.1` keep resolving 1.0.1 until they are bumped; do not force
   1.1.0 into an app whose other Muonroi packages were compiled against the
   moved types in the old assembly without also referencing the bridges and
   recompiling.

## Known limits (honest)

- Still `net8.0` only. Multi-targeting `netstandard2.0` is not feasible
  without large churn: the core uses primary constructors, collection
  expressions, `required`/init-only members and `System.Text.Json` APIs that
  would need polyfill packages and a second dependency graph; revisit only
  if a concrete netstandard consumer appears.
- `Muonroi.Core.Abstractions` still references
  `Microsoft.Extensions.Configuration.Binder` (for `Bind`/`GetValue` in
  public config helpers) and `Microsoft.Extensions.Caching.Abstractions`
  (`DistributedCacheEntryOptions` in `DistributedRedisOptions`), so the
  end state is "BCL + Microsoft.Extensions abstractions", not BCL-only.
