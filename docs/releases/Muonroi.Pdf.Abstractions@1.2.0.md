# Muonroi.Pdf.Abstractions 1.2.0 — Release Notes

Signing and standards API surface for Muonroi.Pdf 1.2.0: signature options, Vietnamese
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

## Standards API surface

- `PdfAConformance.PdfA4` / `PdfA4e` / `PdfA4f` (ISO 19005-4:2020).
- `PdfUaConformance` (`None`/`PdfUa1`/`PdfUa2`, ISO 14289-1/-2) and
  `PdfXConformance` (`None`/`PdfX4`, ISO 15930-7), exposed as
  `PdfRenderOptions.UaConformance` / `PdfRenderOptions.XConformance`
  (`EnableTaggedPdf` remains as the legacy PDF/UA-1 switch).
- Validation types for `Muonroi.Pdf.PdfValidator`: `PdfValidationProfile`,
  `PdfValidationSeverity`, `PdfValidationIssue`, `PdfValidationReport`.

See `docs/releases/Muonroi.Pdf@1.2.0.md` for the full standards notes,
including veraPDF verification results and the PDF/X-4 limits.
