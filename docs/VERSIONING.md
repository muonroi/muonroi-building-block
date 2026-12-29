# Versioning, tagging, and breaking-change policy

This is the authoritative policy for every Muonroi package published from
this repository. It applies from 1.0.0 onward, with no alpha exception.

## One version for all packages (lockstep)

- All packages share **one unified version per release** (OSS and commercial),
  packed and published by `.github/workflows/publish-all.yml`. There is no
  per-package version drift.
- The version is SemVer: `MAJOR.MINOR.PATCH[-prerelease]`.
- The git tag is `v<version>` (e.g. `v1.0.1`). Pushing a `v*` tag triggers
  publish-all; a manual `workflow_dispatch` run may pass `version_override`
  (dry runs included).
- **Release notes are a hard gate**: `docs/releases/<version>.md` must exist
  and be non-empty before tagging, enforced by
  `scripts/check-release-notes.sh` as the first CI step, including dry runs.
  No notes, no release. See `docs/releases/README.md` for the template.
  The GitHub Release is created from the same file after a successful push.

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
  matching tag `v1.1.0-beta.1` and notes `docs/releases/1.1.0-beta.1.md`.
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
- Recommended, to automate over time: public API surface snapshots
  (e.g. Microsoft.CodeAnalysis.PublicApiAnalyzers) per package, so an
  accidental signature removal fails CI instead of a consumer build; and a
  compatibility test project pinned to the previous stable version.
- Every release-notes file states Breaking changes explicitly, or "None.",
  and lists every new `[Obsolete]` with its replacement and removal version.
