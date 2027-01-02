# Muonroi.Pdf.Fonts.NotoSansKR

Optional **Noto Sans KR** Regular + Bold embedded font pack for
[Muonroi.Pdf](https://www.nuget.org/packages/Muonroi.Pdf), exposed as an
`IFontFallbackProvider`. Without it, Korean hangul renders as `.notdef` and
raises `font.missing-glyph` diagnostics; with it, hangul falls back to real
glyphs. A face is subset and embedded into the PDF only when text actually
resolves to it.

```csharp
services.AddPdf(...);
services.AddNotoSansKrFonts();
```

Or per render: `new PdfRenderOptions { FontFallbackProvider = new NotoSansKrFontFallbackProvider() }`.

## Size — read before referencing

The two glyf-outline TTF statics total **~12 MB** (6,170,740 + 6,168,800
bytes), embedded in this package's assembly; reference this package only in
services that render Korean. The Muonroi.Pdf core stays lean and never
embeds these fonts.

## Coverage

Claimed Unicode ranges: U+1100–11FF (jamo), U+3130–318F (compatibility jamo),
U+A960–A97F, U+AC00–D7A3 (hangul syllables), U+D7B0–D7FF, U+FFA0–FFDC
(halfwidth). Jamo sequences compose through GSUB ljmo/vjmo/tjmo shaping.
Rare codepoints outside the font's cmap still warn `font.missing-glyph`.

## Provenance & license

Noto Sans KR © The Noto Project Authors, SIL Open Font License 1.1 — see
`OFL.txt` in this package. Reserved font names are unchanged.

| Face | Source | Bytes | SHA-256 |
|---|---|---:|---|
| Regular | https://fonts.gstatic.com/s/notosanskr/v40/PbyxFmXiEBPT4ITbgNA5Cgms3VYcOA-vvnIzzuoyeLQ.ttf | 6,170,740 | `84e2b8acadd0a01af9f0de6b0a2d29117fb5b0eabd7c2f8353d9d2da0461d5fa` |
| Bold | https://fonts.gstatic.com/s/notosanskr/v40/PbyxFmXiEBPT4ITbgNA5Cgms3VYcOA-vvnIzzg01eLQ.ttf | 6,168,800 | `7c81aeacbc15d1a18de6928dddf66cf272fa1dcc401715cfd8325def9390533f` |

Verified 2026-12-29: `glyf` table present (no CFF), cmap covers hangul
syllables and jamo; GSUB features ljmo/vjmo/tjmo present.
