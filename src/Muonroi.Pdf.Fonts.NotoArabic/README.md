# Muonroi.Pdf.Fonts.NotoArabic

> Optional embedded Noto Naskh Arabic Regular/Bold TrueType font pack (SIL OFL-1.1) for `Muonroi.Pdf`, exposed as an `IFontFallbackProvider`.

[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Why This Package Exists

The core `Muonroi.Pdf` engine bundles only Liberation (Latin) fonts, so Arabic text in an HTML
template would render as `.notdef` boxes and raise `font.missing-glyph` diagnostics. This package
opts a service into Arabic coverage without growing the core engine: the fallback faces are
consulted after the document's CSS `font-family` stack, and a face is subset and embedded only
when text actually resolves to it (an unused pack costs nothing in the output PDF).

## Usage

### With Dependency Injection

```csharp
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Extensions;
using Muonroi.Pdf.Fonts.NotoArabic;

services.AddPdf();
services.AddNotoArabicFonts();
```

`AddNotoArabicFonts()` only adds an `IFontFallbackProvider`; it does not replace the
`IFontResolver` or discard other registered fallback providers (providers merge in registration
order, so it composes with e.g. `AddNotoEmojiFonts()`).

### Per Render (No DI)

```csharp
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Fonts.NotoArabic;

var options = new PdfRenderOptions
{
    FontFallbackProvider = new NotoArabicFontFallbackProvider(),
};
```

## Included Faces & Unicode Ranges

| Family | Embedded Variants | Claimed Unicode Ranges |
|---|---|---|
| `Noto Naskh Arabic` | Regular (400), Bold (700) | U+0600–06FF Arabic, U+0750–077F Arabic Supplement, U+0870–089F Arabic Extended-B, U+08A0–08FF Arabic Extended-A, U+FB50–FDFF Presentation Forms-A, U+FE70–FEFF Presentation Forms-B |

## Font Provenance

Static instances from the upstream release archive (verified `glyf` outlines; no `CFF `, no
`fvar` variable-font table):

- Source: https://github.com/notofonts/arabic/releases/download/NotoNaskhArabic-v2.021/NotoNaskhArabic-v2.021.zip
  (`NotoNaskhArabic/full/ttf/` inside the archive)
- `Resources/NotoNaskhArabic-Regular.ttf` — 291,980 bytes —
  SHA-256 `c9a039ce48a477243c1eb7d561b13de115cfd651d8a83fa42e2f4d63c2e11b00`
- `Resources/NotoNaskhArabic-Bold.ttf` — 325,232 bytes —
  SHA-256 `d328b92b6bb762fd61d6438dddb7b00dd0663115afb292a358101808efe117b2`

## Licenses

- Package code: Apache-2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
- Embedded fonts: Noto Naskh Arabic © The Noto Project Authors — SIL Open Font License 1.1
  (OFL-1.1). The full license text ships in this package and repository directory as
  [OFL.txt](OFL.txt).
