namespace Muonroi.Pdf.Internal.Layout;

/// <summary>Opt-in print checks on final page coordinates. Never include user text or image URLs.</summary>
internal static class PrintDiagnostics
{
    internal static IReadOnlyList<PolicyViolation> Collect(PdfRenderOptions options, IPositionedPageList pages,
        IReadOnlyList<PolicyViolation> existing)
    {
        if (!options.EnablePrintDiagnostics || pages is not PositionedPageList layout)
            return existing;

        var warnings = new List<PolicyViolation>(existing);
        var (width, height) = LayoutEngine.GetPageDimensions(options);
        var fonts = layout.EmbeddedFonts.DistinctBy(font => font.Family).ToDictionary(font => font.Family, StringComparer.Ordinal);
        foreach (var page in layout.Pages)
        {
            float zoom = PageZoom.Of(options, page);
            var labels = new List<(Rect Bounds, int Index)>();
            void Warn(int index, string id, string reason)
            {
                warnings.Add(new PolicyViolation(id, $"Page {page.PageIndex + 1}, element {index + 1}: {reason}",
                    PolicySeverity.Warning));
            }

            for (int i = 0; i < page.Elements.Count; i++)
            {
                var element = page.Elements[i];
                Rect box = element.Position;
                if (element.Source is ReplacedBox image)
                {
                    if (string.IsNullOrEmpty(image.Src) || !layout.Images.ContainsKey(image.Src))
                        Warn(i, "print.missing-image", "Image could not be resolved.");
                }
                else if (element.Source is InlineBox inline)
                {
                    string text = element.RenderedText ?? inline.Text ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (!fonts.TryGetValue(inline.FontFamily, out var font) ||
                        text.Any(c => !char.IsWhiteSpace(c) && (!font.CpToNewGid.TryGetValue(c, out var gid) || gid == 0)))
                        Warn(i, "print.missing-glyph", "Text contains an unavailable glyph.");
                    // Axis-aligned rectangles are invalid for rotated text, including watermarks.
                    if (inline.TransformGroup is not null) continue;
                    labels.Add((box, i));
                }
                else continue;

                if (element.Source.TransformGroup is null &&
                    (box.X < -0.5f || box.Y < -0.5f || box.Right > width / zoom + 0.5f || box.Bottom > height / zoom + 0.5f))
                    Warn(i, "print.page-overflow", "Content crosses the page boundary.");
            }

            labels.Sort((a, b) => a.Bounds.Y.CompareTo(b.Bounds.Y));
            for (int i = 0; i < labels.Count; i++)
            {
                var (a, first) = labels[i];
                for (int j = i + 1; j < labels.Count && labels[j].Bounds.Y < a.Bottom; j++)
                {
                    var (b, second) = labels[j];
                    float intersection = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
                    if (intersection <= 0.5f || Math.Min(a.Bottom, b.Bottom) - b.Y < Math.Min(a.Height, b.Height) * 0.5f)
                        continue;
                    Warn(first, "print.text-overlap", $"Text overlaps element {second + 1}.");
                    break;
                }
            }
        }
        return warnings;
    }
}
