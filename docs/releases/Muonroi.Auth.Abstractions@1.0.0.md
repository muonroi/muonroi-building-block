# Muonroi.Auth.Abstractions 1.0.0 — Release Notes

New package (1.0.0): JWT token contracts `ITokenSigner` and `MAuthenticateTokenHelper<TPermission>`, moved unchanged (same namespaces) from `Muonroi.Core.Abstractions` in the core-purity split. Version starts at 1.0.0 because the package is new; the API itself is the mature 1.0.1 surface, carried over without signature changes.

## Breaking changes

- None within this package (first release). The corresponding removals from
  `Muonroi.Core.Abstractions` 1.1.0 are breaking for core consumers; see
  `Muonroi.Core.Abstractions@1.1.0.md` for the migration guide (add this
  package reference, recompile, no code/`using` changes).

## Deprecated (Obsolete) APIs

- None.
