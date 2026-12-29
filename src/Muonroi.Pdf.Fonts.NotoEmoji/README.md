# Muonroi.Pdf.Fonts.NotoEmoji

> Optional embedded Noto Emoji (monochrome) Regular/Bold TrueType font pack (SIL OFL-1.1) for `Muonroi.Pdf`, exposed as an `IFontFallbackProvider`.

[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Why This Package Exists

The core `Muonroi.Pdf` engine bundles only Liberation (Latin) fonts, so emoji in an HTML template
would render as `.notdef` boxes and raise `font.missing-glyph` diagnostics. This package opts a
service into emoji coverage without growing the core engine: the fallback faces are consulted
after the document's CSS `font-family` stack, and a face is subset and embedded only when text
actually resolves to it (an unused pack costs nothing in the output PDF).

Glyphs are **monochrome outlines** — this is Noto Emoji, not the color Noto Color Emoji
(CBDT/COLR bitmap/color tables are not supported by the engine's subsetter).

## Usage

### With Dependency Injection

```csharp
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Extensions;
using Muonroi.Pdf.Fonts.NotoEmoji;

services.AddPdf();
services.AddNotoEmojiFonts();
```

`AddNotoEmojiFonts()` only adds an `IFontFallbackProvider`; it does not replace the
`IFontResolver` or discard other registered fallback providers (providers merge in registration
order, so it composes with e.g. `AddNotoArabicFonts()`).

### Per Render (No DI)

```csharp
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Fonts.NotoEmoji;

var options = new PdfRenderOptions
{
    FontFallbackProvider = new NotoEmojiFontFallbackProvider(),
};
```

## Included Faces & Unicode Ranges

| Family | Embedded Variants | Claimed Unicode Ranges |
|---|---|---|
| `Noto Emoji` | Regular (400), Bold (700) | Astral emoji blocks U+1F000–1FAFF (emoticons, transport, supplemental pictographs, regional indicators, …) plus BMP symbol ranges U+2600–27BF (Miscellaneous Symbols + Dingbats), U+2B00–2BFF, and assorted single emoji codepoints (U+203C, U+2049, U+2122, U+2139, U+3030, U+303D, U+3297, U+3299, …). See `NotoEmojiFontFallbackProvider.UnicodeRanges` for the exact list. |

Keycap bases (`#`, `*`, digits) are deliberately not claimed, so ordinary digits stay in the
document font.

## Font Provenance

Static instances served by the Google Fonts css2 API (verified `glyf` outlines; no `CFF `, no
`fvar` variable-font table, no `CBDT`/`COLR` color tables). Upstream project:
https://github.com/google/fonts/tree/main/ofl/notoemoji

- `Resources/NotoEmoji-Regular.ttf` — 885,544 bytes —
  https://fonts.gstatic.com/s/notoemoji/v65/bMrnmSyK7YY-MEu6aWjPDs-ar6uWaGWuob-r0jwv.ttf —
  SHA-256 `988621dc5c9a75eb6144f28faae30317a8e3421b68b28740747b3d739e2326b8`
- `Resources/NotoEmoji-Bold.ttf` — 884,120 bytes —
  https://fonts.gstatic.com/s/notoemoji/v65/bMrnmSyK7YY-MEu6aWjPDs-ar6uWaGWuob9M1Twv.ttf —
  SHA-256 `f75fe5a4c83b9115b86374069fe60bc88e29e0adb4d9daf93b53581f856e787d`

## Licenses

- Package code: Apache-2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
- Embedded fonts: Noto Emoji © Google LLC — SIL Open Font License 1.1 (OFL-1.1). The full
  license text ships in this package and repository directory as [OFL.txt](OFL.txt).
