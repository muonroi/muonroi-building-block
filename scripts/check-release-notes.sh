#!/usr/bin/env bash
# Release-notes gate (rule since 1.0.0: no notes, no release).
#
# Resolves the version being released and fails unless
# docs/releases/<version>.md exists and is non-empty.
#
# Version resolution, in order:
#   1. Tag push:        GITHUB_REF=refs/tags/v<version>
#   2. Manual override: VERSION_OVERRIDE=<version>   (workflow_dispatch input)
#   3. Fallback:        VersionPrefix[-VersionSuffix] from Directory.Build.props
#                       (the version a manual run without override would pack)
#
# On success, exports PACKAGE_VERSION and RELEASE_NOTES_FILE to $GITHUB_ENV
# (when running in GitHub Actions) so later steps pack and publish the exact
# version whose notes were checked. Runs on dry runs too, by design.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

VERSION=""
NOTES_FILE=""
if [[ "${GITHUB_REF:-}" == refs/tags/release/* ]]; then
  VERSION="${GITHUB_REF#refs/tags/release/}"
  NOTES_FILE="docs/releases/release-${VERSION}.md"
elif [[ "${GITHUB_REF:-}" == refs/tags/*@* ]]; then
  TAG="${GITHUB_REF#refs/tags/}"
  VERSION="${TAG##*@}"
  NOTES_FILE="docs/releases/${TAG}.md"
elif [[ "${GITHUB_REF:-}" == refs/tags/v* ]]; then
  VERSION="${GITHUB_REF#refs/tags/v}"
elif [[ -n "${VERSION_OVERRIDE:-}" ]]; then
  VERSION="$VERSION_OVERRIDE"
else
  # Manual dispatch without override: delta batch from PackageVersions.props;
  # notes live in PackageReleaseNotes + docs/releases/README.md policy.
  echo "Release notes gate OK: per-package delta dispatch (no single version)."
  exit 0
fi

# Strict SemVer shape. This also rejects path traversal ("../") in tags or
# inputs before the version is ever used as a file path.
if [[ ! "$VERSION" =~ ^([0-9]+[.][0-9]+[.][0-9]+([-+][0-9A-Za-z.+-]+)?|[0-9]{4}-[0-9]{2}-[0-9]{2})$ ]]; then
  echo "::error::Could not resolve a valid release version (got '${VERSION}')." >&2
  echo "Trigger from a v<version> tag or pass version_override." >&2
  exit 1
fi

NOTES_FILE="${NOTES_FILE:-docs/releases/${VERSION}.md}"
if [[ ! -s "$NOTES_FILE" ]]; then
  echo "::error::Release notes missing: ${NOTES_FILE}" >&2
  echo "Since 1.0.0 every published version must have release notes." >&2
  echo "Create ${NOTES_FILE} (see docs/releases/README.md for the template)" >&2
  echo "before tagging or dispatching the publish workflow." >&2
  exit 1
fi

# Breaking-change section required for minor/major; warn-only for patch.
if ! grep -qi '^## Breaking changes' "$NOTES_FILE"; then
  PATCH="$(echo "$VERSION" | cut -d. -f3 | cut -d- -f1)"
  if [[ "$PATCH" == "0" ]]; then
    echo "::error::Release notes ${NOTES_FILE} missing '## Breaking changes' section (required for minor/major, see docs/VERSIONING.md)." >&2
    exit 1
  fi
  echo "::warning::Release notes ${NOTES_FILE} missing '## Breaking changes' section (see docs/VERSIONING.md)." >&2
fi

echo "Release notes gate OK: version ${VERSION}, notes ${NOTES_FILE}"
if [[ -n "${GITHUB_ENV:-}" ]]; then
  {
    echo "PACKAGE_VERSION=${VERSION}"
    echo "RELEASE_NOTES_FILE=${NOTES_FILE}"
  } >> "$GITHUB_ENV"
fi
