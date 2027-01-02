# Muonroi.Auth.Abstractions

JWT token contracts for the Muonroi ecosystem: `ITokenSigner` and
`MAuthenticateTokenHelper<TPermission>`.

These types lived in `Muonroi.Core.Abstractions` up to 1.0.1 and moved here in
the core-purity split so worker/CLI consumers of the core no longer pull
`Microsoft.IdentityModel.Tokens` / `System.IdentityModel.Tokens.Jwt`. The
namespaces are unchanged (`Muonroi.Core.Abstractions.Interfaces` /
`Muonroi.Core.Abstractions.Helpers`), so migrating is adding this package
reference — no code changes.

```bash
dotnet add package Muonroi.Auth.Abstractions
```

See `docs/releases/Muonroi.Core.Abstractions@1.1.0.md` for the migration guide.
