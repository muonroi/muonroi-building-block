# Muonroi.Pdf.Fonts.Liberation

> Optional embedded Liberation Sans, Serif, and Mono TrueType font pack (SIL OFL-1.1) for `Muonroi.Pdf`.

[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Why This Package Exists

By default, `Muonroi.Pdf` embeds 10 Liberation TrueType font files (~3.8 MB) so HTML templates referencing `Arial`, `Helvetica`, `Times New Roman`, `Courier New`, `sans-serif`, `serif`, or `monospace` render out of the box without installing OS fonts.

For size-sensitive deployments (NativeAOT binaries, slim containers, or apps that supply their own custom `@font-face` fonts), you can strip those ~3.8 MB from `Muonroi.Pdf` at build time and optionally install `Muonroi.Pdf.Fonts.Liberation` only in services that need the bundled Liberation fallback pack.

## Dropping Bundled Fonts from `Muonroi.Pdf` (~3.8 MB Saved)

Set `<PdfEmbedBundledFonts>false</PdfEmbedBundledFonts>` in your project or pass it on the command line:

```xml
<PropertyGroup>
  <PdfEmbedBundledFonts>false</PdfEmbedBundledFonts>
</PropertyGroup>
```

Or at publish time:

```bash
dotnet publish -c Release -p:PdfEmbedBundledFonts=false
```

## Opting In via `Muonroi.Pdf.Fonts.Liberation`

### With Dependency Injection

```csharp
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Extensions;
using Muonroi.Pdf.Fonts.Liberation;

services.AddPdf();
services.AddLiberationFonts();
```

### Direct Usage (With Optional Fallback Resolver)

```csharp
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Fonts.Liberation;

IFontResolver resolver = new LiberationFontResolver(fallback: myCustomFontResolver);
ReadOnlyMemory<byte>? arialBold = await resolver.ResolveAsync(
    new FontRequest("Arial", FontWeight.Bold, FontStyle.Normal));
```

## Included Families & Aliases

| Canonical Family | Embedded Variants | CSS Aliases |
|---|---|---|
| `Liberation Sans` | Regular, Bold, Italic, BoldItalic | `sans-serif`, `Arial`, `Helvetica`, `Verdana` |
| `Liberation Serif` | Regular, Bold, Italic, BoldItalic | `serif`, `Times New Roman`, `Times`, `Georgia` |
| `Liberation Mono` | Regular, Bold | `monospace`, `Courier New`, `Courier` |

## Licenses

- Package code: Apache-2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
- Embedded fonts: Liberation Fonts © Red Hat, Inc. — SIL Open Font License 1.1 (OFL-1.1).
