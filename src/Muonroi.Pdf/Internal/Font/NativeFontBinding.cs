namespace Muonroi.Pdf.Internal.Font;

/// <summary>Bind each laid-out text run to the same face used for its metrics before GID collection.</summary>
internal static class NativeFontBinding
{
    public static Dictionary<string, TrueTypeFontFace> Bind(PositionedPageList pages, TrueTypeFontCollection fonts)
    {
        var faces = new Dictionary<string, TrueTypeFontFace>(StringComparer.Ordinal);
        // A box can be shared by words, split lines and repeated headers.
        foreach (var run in pages.Pages.SelectMany(p => p.Elements).Select(e => e.Source).OfType<InlineBox>().Distinct())
        {
            if (string.IsNullOrEmpty(run.Text)) continue;
            if (!fonts.TryGet(run.FontFamily, out var family) && !fonts.TryGet("serif", out family)) continue;
            var face = family.Resolve(run.Bold, run.Italic);
            if (face is null) continue;

            bool bold = face == family.Bold || face == family.BoldItalic;
            bool italic = face == family.Italic || face == family.BoldItalic;
            string suffix = (bold, italic) switch
            {
                (true, true) => "BoldItalic",
                (true, false) => "Bold",
                (false, true) => "Italic",
                _ => "Regular"
            };
            // Writer and merged-document resource tables are keyed by family name.
            run.FontFamily = $"{family.Name}-{suffix}";
            faces.TryAdd(run.FontFamily, face);
            run.Bold &= !bold;
            run.Italic &= !italic;
        }
        return faces;
    }
}
