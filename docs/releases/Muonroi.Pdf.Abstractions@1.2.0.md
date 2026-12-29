# Muonroi.Pdf.Abstractions 1.2.0 — Release Notes

Signing API surface for Muonroi.Pdf 1.2.0: signature options, Vietnamese
Unicode appearance types, external HSM/cloud signing seams
(`IExternalSignature`, two-phase prepare/complete), DocMDP certification and
field-lock options, and signature verification result types. See
`docs/releases/Muonroi.Pdf@1.2.0.md` for the full feature notes.

## Breaking changes

None. All additions are new types or new init-only properties with defaults
preserving previous behaviour.

## Upgrading

Bump `Muonroi.Pdf.Abstractions` to 1.2.0 together with `Muonroi.Pdf` 1.2.0.
No code changes required.
