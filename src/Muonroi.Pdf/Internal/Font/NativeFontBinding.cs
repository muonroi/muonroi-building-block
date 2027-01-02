namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Bind each laid-out text segment to the same face used for its metrics before GID collection.
/// Binding is per element (not per shared box) because fallback itemization can send segments
/// of one box to different families, each with its own native bold/italic availability.
/// </summary>
internal static class NativeFontBinding
{
    public static Dictionary<string, TrueTypeFontFace> Bind(PositionedPageList pages, TrueTypeFontCollection fonts)
    {
        var faces = new Dictionary<string, TrueTypeFontFace>(StringComparer.Ordinal);
        foreach (PositionedElement element in pages.Pages.SelectMany(p => p.Elements))
        {
            if (element.Source is not InlineBox run || string.IsNullOrEmpty(run.Text))
                continue;
            string familyName = element.ResolvedFontFamily(run);
            if (!fonts.TryGet(familyName, out var family) && !fonts.TryGet("serif", out family))
                continue;
            var face = family.Resolve(run.Bold, run.Italic);
            if (face is null) continue;

            var (bold, italic) = family.StyleOf(face);
            string suffix = (bold, italic) switch
            {
                (true, true) => "BoldItalic",
                (true, false) => "Bold",
                (false, true) => "Italic",
                _ => "Regular"
            };
            // Writer and merged-document resource tables are keyed by family name.
            element.FontFamily = $"{family.Name}-{suffix}";
            faces.TryAdd(element.FontFamily, face);
            // Synthetic styling only for what the bound face does not already provide,
            // decided per segment so a native-bold Latin run does not clear synthetic
            // bold for a regular-only Arabic fallback run of the same box.
            element.Bold = run.Bold && !bold;
            element.Italic = run.Italic && !italic;
        }
        return faces;
    }
}
