# Versioning, tagging, and breaking-change policy

This is the authoritative policy for every Muonroi package published from
this repository. It applies from 1.0.0 onward, with no alpha exception.

## Per-package SemVer (independent versioning)

- Each package versions **independently** (like Microsoft.Extensions.* /
  Azure SDK). `build/PackageVersions.props` is the single source of truth:
  one `<VersionPrefix>` line per packable package. Bump **only** packages
  whose code changed; dependents do not bump unless they need new API.
- Internal dependencies are `ProjectReference` only (guard MUON1003) and
  pack as plain minimum-version ranges `>= x` — never exact `[x]` pins or
  upper bounds (guard MUON1005). NuGet then resolves the highest minimum
  when consumers mix package versions, with no NU1107/NU1608.
- **Never** pass global `-p:Version` / `-p:PackageVersion` to `dotnet pack`:
  MSBuild global properties flow into every ProjectReference and force all
  dependencies to one version. Prerelease/baseline selection is per-package
  pipe lists: `-p:MuonroiPrereleasePackages="|PkgA|"` with
  `-p:MuonroiVersionSuffix=alpha.1`, `-p:MuonroiBaselineVersions="|PkgA=1.0.1|"`.
- `AssemblyVersion` is fixed per MAJOR (`1.0.0.0` for all 1.x) so mixed
  versions never break binding; `FileVersion`/`PackageVersion` follow SemVer,
  `InformationalVersion` = PackageVersion + source revision.
- No `InternalsVisibleTo` between library packages (guard MUON1004; tests
  only). Shared cross-package types are public +
  `[EditorBrowsable(EditorBrowsableState.Never)]` so package validation
  protects their binary compatibility.
- `EnablePackageValidation=true` for every packable package; CI passes the
  latest stable feed version as `PackageValidationBaselineVersion`, so
  breaking changes fail at pack (CP0001/CP0002). CP0003 is suppressed
  globally: 1.0.1 assemblies carry `AssemblyVersion 1.0.1.0` (old lockstep
  default) and the fixed-per-MAJOR `1.0.0.0` policy would otherwise fail
  every package's first per-package bump exactly once.

## Releasing (delta batch)

- CI (`publish-all.yml`) packs only the **UNRELEASED batch**: packages whose
  PackageVersions.props version is not yet listed on NuGet.org
  (unlisted pre-1.0.0 versions do not count), in dependency
  order (`scripts/release-delta.py`). Pre-checks fail on: code changed since
  the baseline ref without a bump, version lower than feed, or skipping an
  unreleased patch/minor. Push has no `--skip-duplicate`; duplicates fail.
- Triggers: tag `release/YYYY-MM-DD` (batch snapshot) or
  `<PackageId>@<version>` (single package), or manual dispatch with
  `dry_run` / `packages` (force-pack sample) / `baseline_ref`.
- Release notes gate: `docs/releases/<tag>.md` for `release/*` tags,
  `docs/releases/<PackageId>@<version>.md` for package tags; every packed
  package also carries `PackageReleaseNotes`. No notes, no release.
- License-server assembly hashes register for the batch only.
- `Muonroi.BuildingBlock.All` is a metapackage snapshot: bump it only when
  publishing a new bundle. `Muonroi.RuleEngine.NRules` is FROZEN/excluded.
- Consumer guidance: Central Package Management +
  `CentralPackageTransitivePinningEnabled=true` lets apps raise transitive
  Muonroi versions without waiting for intermediate packages.

## Choosing the next version

| Bump | When |
|------|------|
| PATCH (`1.0.1`) | Bug fixes, performance, docs, packaging fixes. No new public API, no behavior change a consumer must adapt to. |
| MINOR (`1.1.0`) | New public API/features, new packages, new `[Obsolete]` markings. Existing code keeps compiling and behaving the same. |
| MAJOR (`2.0.0`) | Removing `[Obsolete]` APIs, or any unavoidable breaking change (see below). Requires migration notes in the release notes. |

When in doubt, bump higher. A release that mixes fixes and features is a
MINOR. A release that removes anything public is a MAJOR, however small.

### Prereleases

- Format: `X.Y.Z-alpha.N`, `-beta.N`, `-rc.N` (e.g. `1.1.0-beta.1`), with
  matching prerelease selection in PackageVersions.props (pipe list above).
- alpha = API may still change between alphas, but the breaking-change
  process below still applies (no alpha exception).
- beta = feature-complete, API frozen except fixes.
- rc = release candidate; only blocking fixes, then the same version without
  the suffix.
- Prereleases are never the default install; stable consumers are unaffected.

## Breaking-change policy

**Never delete or change the signature of a public API without going
through `[Obsolete]` first.** Downstream projects reference Muonroi
packages; deleting or renaming directly breaks their builds en masse.

### Required process

1. Mark the old API `[Obsolete]`; keep it fully working.
2. Add the new API alongside it.
3. Publish a release where old and new coexist (at least one MINOR).
4. Remove the old API only in the next MAJOR version.

### `[Obsolete]` rules

- The message **must** name the replacement and the removal version:
  `[Obsolete("Use NewMethod() instead. Will be removed in v2.0.0")]`
- The build warning is the migration reminder; do not suppress it in samples.
- Obsolete APIs keep their behavior and test coverage until removal.

### Per API kind

| Kind | Rule |
|------|------|
| Public method/function | `[Obsolete("Use NewMethod() instead. Will be removed in vX.0.0")]` + new method alongside |
| Public class | `[Obsolete("Use TNewClass instead. Will be removed in vX.0.0")]`, old class derives from / forwards to the new one |
| Public interface | Add new members with default implementations; never remove or change existing members outside a MAJOR |
| Public property | `[Obsolete]` + new property; old forwards to new |
| DI extension (`AddMuonroiXxx`) | Keep old and new overloads for at least one MINOR version |
| NuGet package rename | Keep the old package published as a forwarding shell depending on the new package for at least one MINOR; deprecate it (below), remove only at MAJOR |

### Behavior changes count too

Changing defaults, exception types, output formats, or strictness in a way
existing consumers would notice is a breaking change even if signatures are
unchanged. Ship it behind an opt-in option first, or save it for a MAJOR,
and always call it out in the release notes' Breaking changes section.

### Version policy

- `0.x-alpha` / `0.x` stable: `[Obsolete]` first, no exceptions.
- `1.0+`: strict backward compatibility; `[Obsolete]` APIs are removed only
  at a MAJOR bump.

## Deprecation and unlisting on NuGet

- Deprecate (Legacy, with alternate package/message where applicable) when a
  package or version is superseded but must remain installable for existing
  consumers. Deprecation is a warning, not a removal.
- Unlist only versions that should no longer be discovered for new installs
  (e.g. the pre-1.0.0 clean slate). Unlisted versions still restore for
  projects already referencing them.
- Never unlist or deprecate the current stable version. Keepers (the latest
  stable line) stay listed and not deprecated.
- Note: NuGet deprecation is UI-only (the API key scope covers
  push/unlist/relist, not deprecate), so plan deprecation as a manual step.

## Tags are immutable once published

- **Never move or delete a tag whose publish pushed anything** to NuGet,
  GitHub Packages, or the license server. Consumers and the license
  assembly-hash registry already reference that version; ship a new PATCH
  instead.
- The single exception: a publish run that failed **before pushing
  anything** (validate stage). Then the tag may be moved to the fix commit
  and re-pushed, as done for v1.0.1. Verify from the workflow run that no
  package was pushed before moving the tag, and say so in the PR/commit.
- Hotfixes branch from the release tag, land the fix on `develop` too, and
  publish as the next PATCH. No long-lived release branches by default.

## Consumer compatibility checks

- Before a MINOR/MAJOR release, build at least one real consumer (the demo
  at demo.muonroi.com) against the candidate packages from a clean restore.
- Automated: EnablePackageValidation against the feed baseline (above).
  Still recommended: public API surface snapshots
  (Microsoft.CodeAnalysis.PublicApiAnalyzers) per package.
- Every release-notes file states Breaking changes explicitly, or "None.",
  and lists every new `[Obsolete]` with its replacement and removal version.

## Core purity split (P4, executed in Core 1.1.0)

Audit (2026-12-29): `Muonroi.Core.Abstractions` referenced
Microsoft.AspNetCore.App, Microsoft.IdentityModel.Tokens,
System.IdentityModel.Tokens.Jwt, Muonroi.Logging.Abstractions and
Muonroi.SecurityTesting.Abstractions; `Muonroi.Core` referenced
Microsoft.AspNetCore.App and Muonroi.Logging (implementation).

Executed split (branch `muse/core-purity`, Core/Core.Abstractions 1.1.0):

1. JWT/token types (`ITokenSigner`, `MAuthenticateTokenHelper<T>`) moved to
   new `Muonroi.Auth.Abstractions` 1.0.0, namespaces unchanged.
2. ASP.NET Core-coupled abstractions (`IRefreshTokenValidator`,
   `IMControllerExecutionContextResolver`, `GetActionResult()` as extension
   methods, ecosystem startup filter / `AddEcosystemStartupLog()`) moved to
   new `Muonroi.AspNetCore.Abstractions` 1.0.0, namespaces unchanged.
3. SecurityTesting dependency inverted: core no longer references or
   type-forwards `Muonroi.SecurityTesting.Abstractions`; consumers reference
   it directly.
4. `Muonroi.Core` no longer references the Muonroi.Logging implementation or
   ASP.NET Core; `AddCoreServices()` registers host-agnostic services only,
   web wiring lives in `Muonroi.AspNetCore` / `AddMuonroiCoreAspNetCore()`.
5. End state: Core.Abstractions = BCL + Microsoft.Extensions abstractions
   (Caching/Configuration/DependencyInjection/Logging) + Configuration.Binder
   + Muonroi.Logging.Abstractions; `net8.0` only (netstandard2.0 assessed
   infeasible without large polyfill churn).

Compatibility honesty: type forwards / [Obsolete] shims in the core are
impossible without re-introducing the removed dependencies (bridges depend
on the core), so this is binary-breaking and source-breaking only in that
consumers must add the bridge package references and recompile. It ships as
a MINOR (1.1.0) as a deliberate, documented exception to the MAJOR rule
above, recorded in `docs/releases/Muonroi.Core.Abstractions@1.1.0.md` with
explicit ApiCompat suppressions against the 1.0.1 baseline; without explicit
approval of that exception the batch must be renumbered 2.0.0 before
publishing.
