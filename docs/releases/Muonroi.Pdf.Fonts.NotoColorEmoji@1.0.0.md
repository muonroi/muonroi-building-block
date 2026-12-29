# Muonroi.Pdf.Fonts.NotoColorEmoji 1.0.0 — Release Notes

Optional **Noto Color Emoji** CBDT/CBLC embedded font pack (SIL OFL-1.1,
~11 MB, single Regular face) for Muonroi.Pdf, exposed as an
`IFontFallbackProvider`. Emoji render **in color**: ZWJ sequences, flags,
skin tones, keycaps and VS16 presentation shape to single glyphs and paint
as image XObjects with `/ActualText` for extraction. Only used glyphs are
embedded into each PDF. Register before the monochrome
`Muonroi.Pdf.Fonts.NotoEmoji` provider to prefer color.

```csharp
services.AddPdf(...);
services.AddNotoColorEmojiFonts();
```

Requires Muonroi.Pdf 1.3.0+ (CBDT rendering). Provenance, SHA-256 and
coverage are in the package README; the OFL-1.1 license ships as `OFL.txt`
in the package.

## Breaking changes

None — first release.
