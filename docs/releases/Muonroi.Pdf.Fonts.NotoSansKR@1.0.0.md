# Muonroi.Pdf.Fonts.NotoSansKR 1.0.0 — Release Notes

Optional **Noto Sans KR** Regular + Bold embedded font pack (SIL OFL-1.1,
~12 MB) for Muonroi.Pdf, exposed as an `IFontFallbackProvider`. Korean hangul
syllables and jamo fall back to real glyphs instead of `.notdef`; jamo
sequences compose through GSUB `ljmo`/`vjmo`/`tjmo` shaping. A face is subset
and embedded only when text actually resolves to it.

```csharp
services.AddPdf(...);
services.AddNotoSansKrFonts();
```

Requires Muonroi.Pdf 1.3.0+. Provenance, SHA-256 and coverage are in the
package README; the OFL-1.1 license ships as `OFL.txt` in the package.

## Breaking changes

None — first release.
