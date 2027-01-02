# Muonroi.Pdf.Fonts.NotoColorEmoji

Optional **Noto Color Emoji** (CBDT/CBLC bitmap) embedded font pack for
[Muonroi.Pdf](https://www.nuget.org/packages/Muonroi.Pdf), exposed as an
`IFontFallbackProvider`. With it, emoji render **in color**: ZWJ sequences
(family, professions), flags, skin tones, keycaps and VS16 presentation shape
to single glyphs and paint as image XObjects, wrapped in `/ActualText` so
text extraction yields the logical emoji sequence. Without it, emoji fall
back to the monochrome `Muonroi.Pdf.Fonts.NotoEmoji` pack or `.notdef`.

```csharp
services.AddPdf(...);
services.AddNotoColorEmojiFonts();
```

Or per render: `new PdfRenderOptions { FontFallbackProvider = new NotoColorEmojiFontFallbackProvider() }`.

Register it **before** the monochrome NotoEmoji provider to prefer color.

## Size — read before referencing

The single CBDT TTF is **~11 MB** (11,260,748 bytes), embedded in this
package's assembly; reference this package only in services that render
color emoji. Only the PNG strikes of glyphs actually used are embedded into
each PDF. The Muonroi.Pdf core stays lean and never embeds these fonts.

## Coverage

Claimed Unicode ranges match the monochrome NotoEmoji pack (astral emoji
blocks U+1F000–1FAFF plus BMP symbol ranges). Keycap bases (`#`, `*`,
digits) are not claimed on their own; keycap sequences resolve to this
provider as a whole. There is no bold face — bold emoji render with the same
color glyphs. COLR/CPAL fonts are not rendered by Muonroi.Pdf; this pack is
the CBDT build specifically.

## Provenance & license

Noto Color Emoji © Google LLC, SIL Open Font License 1.1 — see `OFL.txt` in
this package. Reserved font names are unchanged.

| Face | Source | Bytes | SHA-256 |
|---|---|---:|---|
| Regular (CBDT) | https://deb.debian.org/debian/pool/main/f/fonts-noto-color-emoji/fonts-noto-color-emoji_2.051-0+deb13u1_all.deb (`usr/share/fonts/truetype/noto/NotoColorEmoji.ttf`, upstream googlefonts/noto-emoji v2.051) | 11,260,748 | `dac5c27651082d6c53dab5081f50d2022ddf6877d730fa919cf6a4fc2af22de0` |

Verified 2026-12-29: CBDT/CBLC tables present (no `glyf`), GSUB `ccmp`
ligatures shape ZWJ family/profession, flag, keycap and skin-tone sequences
to single glyphs.
