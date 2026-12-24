namespace Muonroi.Pdf.Internal.Layout.Geometry;

/// <summary>
/// Validates <see cref="PdfRenderOptions.Zoom"/>. Layout runs on a virtual page of
/// (physical size / zoom); the writer scales the page content back by zoom. Both read the
/// value through here so they can never disagree.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal static class PageZoom
{
    internal const float Max = 10f;

    internal static float Of(PdfRenderOptions options)
    {
        float zoom = options.Zoom;
        if (!float.IsFinite(zoom) || zoom <= 0f || zoom > Max)
            throw new PdfFormatException("OPT-ZOOM-RANGE",
                $"PdfRenderOptions.Zoom must be in (0, {Max.ToString(CultureInfo.InvariantCulture)}]; got {zoom.ToString(CultureInfo.InvariantCulture)}.");
        return zoom;
    }

    internal static bool IsIdentity(float zoom) => MathF.Abs(zoom - 1f) < 1e-6f;
}
