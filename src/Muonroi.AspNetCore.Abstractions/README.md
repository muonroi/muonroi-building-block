# Muonroi.AspNetCore.Abstractions

ASP.NET Core-coupled contracts for the Muonroi ecosystem:
`IRefreshTokenValidator`, `IMControllerExecutionContextResolver`,
`MResponse<T>`/`MVoidMethodResult` action-result conversion
(`GetActionResult()` extension), the ecosystem startup-capability log
(`AddEcosystemStartupLog()`), and `AddMuonroiCoreAspNetCore()` DI wiring
(HttpContext accessor + ProblemDetails + startup log).

These lived in `Muonroi.Core.Abstractions` / `Muonroi.Core` up to 1.0.1 and
moved here in the core-purity split so worker/CLI consumers of the core no
longer pull the `Microsoft.AspNetCore.App` shared framework. Namespaces are
unchanged, so migrating is adding this package reference — no code changes
for the moved types.

```bash
dotnet add package Muonroi.AspNetCore.Abstractions
```

See `docs/releases/Muonroi.Core.Abstractions@1.1.0.md` for the migration guide.
