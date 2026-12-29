# Muonroi.Data.EntityFrameworkCore 1.1.0 — Release Notes

Core-purity split follow-through. References the new `Muonroi.Auth.Abstractions` (`ITokenSigner`, `MAuthenticateTokenHelper<T>`) and `Muonroi.AspNetCore.Abstractions` (`IRefreshTokenValidator`), moved from `Muonroi.Core.Abstractions` with namespaces unchanged. Minimum dependency versions rise to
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
