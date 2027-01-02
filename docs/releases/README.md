# Release notes

## The rule

**From 1.0.0 onward, every published Muonroi package version must have
release notes.** No notes, no release.

All Muonroi packages share one unified version per release (see
`.github/workflows/publish-all.yml`), so each version has exactly one notes
file covering every package in that release:

```
docs/releases/<version>.md      # e.g. docs/releases/1.0.0.md
```

- `<version>` is the exact package version — the git tag without the `v`
  prefix (`v1.0.0` → `1.0.0`), or the `version_override` input for manual
  runs. Prereleases keep their suffix (`1.1.0-beta.1.md`).
- Every package cluster that changed in the release (Pdf, RuleEngine,
  Tenancy, …) contributes its own section to the file. A cluster with no
  user-visible change says so explicitly instead of staying silent.
- The Pdf cluster pioneered this rule in [1.0.0](1.0.0.md); use that file as
  the quality bar.

## Enforcement

The rule is a hard gate in CI, not a convention:

1. `scripts/check-release-notes.sh` resolves the release version (tag →
   `version_override` → `Directory.Build.props` fallback) and fails if
   `docs/releases/<version>.md` is missing or empty.
2. The gate runs as the first step of the `validate` job and again at the
   start of `pack-and-push`, **including dry runs**, so a missing notes file
   is caught before anything is packed or pushed.
3. After a successful NuGet push (never on dry runs), the workflow creates
   the GitHub Release `v<version>` from the same file, so the notes users
   read on GitHub are exactly the notes that gated the release.

## Writing notes

Write in English first — the audience is developers evaluating the packages.
Be specific and honest: name the APIs, state the numbers you measured, and
list known limits plainly. "Various improvements" is not a release note.

Checklist before tagging:

- [ ] Highlights a new user should read first
- [ ] One section per changed package cluster, with new/changed APIs named
- [ ] Breaking changes and upgrade steps (or an explicit "none")
- [ ] New [Obsolete] APIs listed with replacement + removal version (or "none")
- [ ] Known limits, stated honestly
- [ ] Link to the live demo when behavior is visible there
      ([demo.muonroi.com](https://demo.muonroi.com))

## Template

Copy this into `docs/releases/<version>.md` and fill it in:

```markdown
# Muonroi Building Block <version> — Release Notes

<One-paragraph summary: what this release is and why it matters.>

Live showcase: [demo.muonroi.com](https://demo.muonroi.com)

## Highlights

- <The two or three things a new user should know first.>

## <Package cluster, e.g. Muonroi.Pdf>

### Added

- <New APIs/features, named precisely.>

### Changed

- <Behavior changes, performance work with measured numbers.>

### Fixed

- <Bug fixes worth knowing about.>

## <Next changed cluster>

- <…or "No user-visible changes in this release.">

## Breaking changes

- <Each breaking change with its migration step, or "None." See docs/VERSIONING.md.>

## Deprecated (Obsolete) APIs

- <Each new [Obsolete] with replacement and removal version, or "None.">

## Known limits (honest)

- <What this release deliberately does not do yet.>

## Upgrading

<Version pinning / migration guidance for existing users.>
```
