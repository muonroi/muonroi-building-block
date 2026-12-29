# Muonroi.Pdf.Fonts.NotoSansJP

Optional **Noto Sans JP** Regular + Bold embedded font pack for
[Muonroi.Pdf](https://www.nuget.org/packages/Muonroi.Pdf), exposed as an
`IFontFallbackProvider`. Without it, Japanese kana renders as `.notdef` and
raises `font.missing-glyph` diagnostics; with it, kana falls back to real
glyphs. A face is subset and embedded into the PDF only when text actually
resolves to it.

```csharp
services.AddPdf(...);
services.AddNotoSansJpFonts();
```

Or per render: `new PdfRenderOptions { FontFallbackProvider = new NotoSansJpFontFallbackProvider() }`.

## Size — read before referencing

The two glyf-outline TTF statics total **~11 MB** (5,703,608 + 5,698,616
bytes), embedded in this package's assembly; reference this package only in
services that render Japanese. The Muonroi.Pdf core stays lean and never
embeds these fonts.

## Coverage

Claimed Unicode ranges: U+3000–303F, U+3040–309F (hiragana), U+30A0–30FF
(katakana), U+31F0–31FF, U+FF65–FF9F (halfwidth katakana). Kanji is
deliberately not claimed — pair with `Muonroi.Pdf.Fonts.NotoCjk` for Han
coverage (shared Han codepoints then render with SC variants). Rare
codepoints outside the font's cmap still warn `font.missing-glyph`.

## Provenance & license

Noto Sans JP © The Noto Project Authors, SIL Open Font License 1.1 — see
`OFL.txt` in this package. Reserved font names are unchanged.

| Face | Source | Bytes | SHA-256 |
|---|---|---:|---|
| Regular | https://fonts.gstatic.com/s/notosansjp/v57/-F6jfjtqLzI2JPCgQBnw7HFyzSD-AsregP8VFBEj75s.ttf | 5,703,608 | `f037d714109f22d57ce75fd9a6b9d23439c903061fb11106c070b2dcc03f2021` |
| Bold | https://fonts.gstatic.com/s/notosansjp/v57/-F6jfjtqLzI2JPCgQBnw7HFyzSD-AsregP8VFPYk75s.ttf | 5,698,616 | `59bb5d2915bba3a256950116e7a48a810bd8cde63793d5111b9e5726eec1e799` |

Verified 2026-12-29: `glyf` table present (no CFF), cmap covers hiragana and
katakana; GSUB script `kana` present.
