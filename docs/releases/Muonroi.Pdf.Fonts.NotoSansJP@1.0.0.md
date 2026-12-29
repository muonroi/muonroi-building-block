# Muonroi.Pdf.Fonts.NotoSansJP 1.0.0 — Release Notes

Optional **Noto Sans JP** Regular + Bold embedded font pack (SIL OFL-1.1,
~11 MB) for Muonroi.Pdf, exposed as an `IFontFallbackProvider`. Japanese kana
(hiragana, katakana, halfwidth katakana, CJK punctuation) falls back to real
glyphs instead of `.notdef`; a face is subset and embedded only when text
actually resolves to it. Kanji is deliberately not claimed — pair with
`Muonroi.Pdf.Fonts.NotoCjk` for Han coverage.

```csharp
services.AddPdf(...);
services.AddNotoSansJpFonts();
```

Requires Muonroi.Pdf 1.3.0+. Provenance, SHA-256 and coverage are in the
package README; the OFL-1.1 license ships as `OFL.txt` in the package.

## Breaking changes

None — first release.
