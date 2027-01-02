# Muonroi.Pdf.Fonts.NotoCjk

Optional **Noto Sans SC** Regular + Bold embedded font pack for
[Muonroi.Pdf](https://www.nuget.org/packages/Muonroi.Pdf), exposed as an
`IFontFallbackProvider`. Without it, CJK text renders as `.notdef` and raises
`font.missing-glyph` diagnostics; with it, Simplified Chinese / common CJK
text falls back to real glyphs. A face is subset and embedded into the PDF
only when text actually resolves to it.

```csharp
services.AddPdf(...);
services.AddNotoCjkFonts();
```

Or per render: `new PdfRenderOptions { FontFallbackProvider = new NotoCjkFontFallbackProvider() }`.

## Size — read before referencing

The two glyf-outline TTF statics total **~21 MB** (10,540,644 + 10,530,408
bytes), embedded in this package's assembly. That is the price of full
coverage (~30k glyphs); reference this package only in services that render
CJK. The Muonroi.Pdf core stays lean and never embeds these fonts.

`PdfPolicyLimits.MaxFontFileBytes` (default 4 MiB) is currently unenforced;
these faces exceed it. The intended trust boundary is that the limit applies
to template-supplied `@font-face` resources, not to faces supplied by
application code via DI / `PdfRenderOptions.FontFallbackProvider`.

## Coverage

Claimed Unicode ranges: U+2E80–2FFF, U+3000–303F, U+31C0–31EF, U+3300–33FF,
U+3400–4DBF, U+4E00–9FFF, U+F900–FAFF, U+FE30–FE6F, U+FF00–FFEF,
U+20000–2FA1F.

This is **Simplified Chinese first**. Shared Han codepoints render with SC
glyph variants, which can differ from Traditional Chinese, Japanese, or
Korean conventions for the same codepoint. Kana and hangul are not claimed;
TC/JP/KR would be sibling packages. Rare codepoints outside the font's cmap
still warn `font.missing-glyph`.

## Provenance & license

Noto Sans SC © The Noto Project Authors, SIL Open Font License 1.1 — see
`OFL.txt` in this package. Reserved font names are unchanged.

| Face | Source | Bytes | SHA-256 |
|---|---|---:|---|
| Regular | https://fonts.gstatic.com/s/notosanssc/v41/k3kCo84MPvpLmixcA63oeAL7Iqp5IZJF9bmaG9_FnYw.ttf | 10,540,644 | `450625c8d46ab3df97b7904ded955ec2746d17ec76740cb1e91d1ba63a0f89af` |
| Bold | https://fonts.gstatic.com/s/notosanssc/v41/k3kCo84MPvpLmixcA63oeAL7Iqp5IZJF9bmaGzjCnYw.ttf | 10,530,408 | `0066a522a1ac007c1d72bc4fccb114f80ff7294641c78cead9715bd14d43b9ea` |

Verified 2026-12-29: `glyf` table present (no CFF), cmap format 12 covers
U+4E2D, U+6587, U+62A5, U+FF1A, U+3002.
