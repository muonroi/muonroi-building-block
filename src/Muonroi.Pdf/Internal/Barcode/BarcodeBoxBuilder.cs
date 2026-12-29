namespace Muonroi.Pdf.Internal.Barcode;

/// <summary>
/// Builds the layout box for an <c>&lt;mr-barcode&gt;</c> element:
/// <c>&lt;mr-barcode type="qr|code128|ean13|upca|code39" value="..." size="120" ecc="m|q" text="true|false"&gt;</c>.
/// The symbol paints as vector rects through the existing inline-SVG path
/// (<see cref="SvgBox"/> + SvgPdfEmitter), so no writer changes are needed; the optional
/// human-readable line under one-dimensional codes is a normal centered text run.
/// <c>size</c> is the symbol width in CSS pixels (QR: square side; 1D: bar-area width
/// including quiet zones). CSS <c>width</c> overrides <c>size</c> (a percentage stretches
/// the symbol), CSS <c>height</c> sets the 1D bar height, and CSS <c>color</c> /
/// <c>background-color</c> recolor bars / quiet zone (default black on white).
/// Invalid attributes or values throw <see cref="PdfFormatException"/>; never a blank box.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal static class BarcodeBoxBuilder
{
    private const float DefaultQrSizePx = 120f;
    private const float DefaultLinearSizePx = 200f;
    private const float MinSizePx = 16f;
    private const float MaxSizePx = 2000f;

    public static BlockBox Build(IStyledNode node)
    {
        string? rawType = node.GetAttribute("type");
        if (!PdfBarcode.TryParseType(rawType ?? "qr", out PdfBarcodeType type))
            throw new PdfFormatException("BARCODE-TYPE",
                $"<mr-barcode> type '{rawType}' is not supported; use qr, code128, ean13, upca, or code39.");

        string? value = node.GetAttribute("value");
        if (string.IsNullOrEmpty(value))
            throw new PdfFormatException("BARCODE-VALUE",
                "<mr-barcode> requires a non-empty 'value' attribute.");

        PdfBarcodeEcc ecc = ParseEcc(node.GetAttribute("ecc"));
        bool showText = ParseText(node.GetAttribute("text"));
        float sizePx = ParseSize(node.GetAttribute("size"), type);

        BarcodeModules modules = BarcodeEncoder.Encode(type, value, ecc);
        bool isQr = type == PdfBarcodeType.QrCode;

        // CSS width (absolute) wins over size; a symbolic width (%/calc) stretches at layout.
        float? cssWidthPt = ParseCssLengthPt(node.Style.GetValue("width"));
        float widthPt = cssWidthPt ?? sizePx * Units.PxToPt;
        float? cssHeightPt = ParseCssLengthPt(node.Style.GetValue("height"));
        float heightPt = isQr
            ? widthPt
            : cssHeightPt ?? Math.Max(24f * Units.PxToPt, widthPt / 3f);

        string barColor = node.Style.GetValue("color") is { Length: > 0 } color ? color : "#000000";
        string bgColor = node.Style.GetValue("background-color") is { Length: > 0 } bg &&
                         !bg.Equals("transparent", StringComparison.OrdinalIgnoreCase) &&
                         !IsFullyTransparent(bg)
            ? bg
            : "#ffffff";

        // ViewBox in module units; 1D bar height expressed in module units so the
        // emitter's non-uniform scale maps it exactly onto heightPt.
        float viewHeight = isQr ? modules.Height : modules.Width * heightPt / widthPt;
        var svg = new SvgBox
        {
            Source = node,
            ViewBoxX = 0f,
            ViewBoxY = 0f,
            ViewBoxWidth = modules.Width,
            ViewBoxHeight = viewHeight,
            IntrinsicWidthPt = widthPt,
            IntrinsicHeightPt = heightPt,
            Width = widthPt,
            Height = heightPt,
            AltText = node.GetAttribute("alt") ?? node.GetAttribute("aria-label")
                      ?? $"{type} barcode: {modules.DisplayText}",
        };
        svg.Primitives.Add(new SvgRectPrimitive(
            0f, 0f, modules.Width, viewHeight, 0f, 0f, bgColor, null, 0f, 1f));
        foreach ((int x, int y, int length) in modules.Runs())
        {
            svg.Primitives.Add(new SvgRectPrimitive(
                x, isQr ? y : 0f, length, isQr ? 1f : viewHeight, 0f, 0f, barColor, null, 0f, 1f));
        }

        var wrapper = new BlockBox
        {
            Source = node,
            Width = widthPt,
            TextAlign = "center",
            PageBreakInside = "avoid",
        };
        wrapper.Children.Add(svg);

        if (!isQr && showText)
        {
            float fontSize = Math.Clamp(widthPt / (modules.DisplayText.Length * 0.62f), 6f, 13f);
            wrapper.Children.Add(new InlineBox
            {
                Source = node,
                Text = modules.DisplayText,
                FontFamily = "monospace",
                FontSize = fontSize,
                LineHeightFactor = 1.25f,
                Color = barColor,
                WhiteSpace = "nowrap",
            });
        }
        return wrapper;
    }

    /// <summary>
    /// Re-applies barcode sizing after BoxTreeBuilder.ResolveCssProperties, which resets
    /// Width/Height/PageBreakInside from the cascade. A symbolic CSS width (%/calc) keeps
    /// the wrapper fluid and stretches the symbol to the resolved content width.
    /// </summary>
    public static void ReapplyAfterCssResolve(BlockBox wrapper)
    {
        if (wrapper.Children.Count == 0 || wrapper.Children[0] is not SvgBox svg)
            return;

        wrapper.Height = -1f; // height lives on the symbol; the text line adds below it
        wrapper.PageBreakInside ??= "avoid";

        if (BoxTreeBuilder.IsSymbolicLength(wrapper.WidthRaw))
        {
            wrapper.Width = -1f;
            svg.Width = -1f;
            svg.Height = -1f;
            svg.StretchToContainer = true;
            return;
        }

        float width = svg.IntrinsicWidthPt;
        if (wrapper.MaxWidth >= 0f && width > wrapper.MaxWidth)
            width = wrapper.MaxWidth;
        if (wrapper.MinWidth > width)
            width = wrapper.MinWidth;
        if (width != svg.Width && svg.IntrinsicWidthPt > 0f)
        {
            svg.Height = svg.IntrinsicHeightPt * width / svg.IntrinsicWidthPt;
            svg.Width = width;
        }
        wrapper.Width = width;
    }

    private static bool IsFullyTransparent(string color)
    {
        string c = color.Replace(" ", string.Empty).ToLowerInvariant();
        return c.StartsWith("rgba(", StringComparison.Ordinal) && c.EndsWith(",0)", StringComparison.Ordinal);
    }

    private static PdfBarcodeEcc ParseEcc(string? raw)
    {
        return raw?.Trim().ToLowerInvariant() switch
        {
            null or "" or "m" => PdfBarcodeEcc.M,
            "q" => PdfBarcodeEcc.Q,
            _ => throw new PdfFormatException("BARCODE-ATTRIBUTE",
                $"<mr-barcode> ecc '{raw}' is not supported; use \"m\" or \"q\"."),
        };
    }

    private static bool ParseText(string? raw)
    {
        return raw?.Trim().ToLowerInvariant() switch
        {
            null or "" or "true" => true,
            "false" => false,
            _ => throw new PdfFormatException("BARCODE-ATTRIBUTE",
                $"<mr-barcode> text '{raw}' is not supported; use \"true\" or \"false\"."),
        };
    }

    private static float ParseSize(string? raw, PdfBarcodeType type)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return type == PdfBarcodeType.QrCode ? DefaultQrSizePx : DefaultLinearSizePx;
        string s = raw.Trim();
        if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            s = s[..^2];
        if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float size) ||
            size < MinSizePx || size > MaxSizePx)
            throw new PdfFormatException("BARCODE-ATTRIBUTE",
                $"<mr-barcode> size '{raw}' is invalid; use a pixel width between {MinSizePx} and {MaxSizePx}.");
        return size;
    }

    /// <summary>Absolute CSS length to points; null for auto/%/calc/unparseable.</summary>
    private static float? ParseCssLengthPt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string s = raw.Trim().ToLowerInvariant();
        if (s is "auto" || s.Contains('%') || s.Contains('('))
            return null;
        (string suffix, float factor)[] units =
            [("px", Units.PxToPt), ("pt", 1f), ("mm", Units.MmToPt), ("cm", Units.CmToPt), ("in", Units.InToPt)];
        foreach ((string suffix, float factor) in units)
        {
            if (s.EndsWith(suffix, StringComparison.Ordinal) &&
                float.TryParse(s[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && v > 0f)
                return v * factor;
        }
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float bare) && bare > 0f
            ? bare * Units.PxToPt
            : null;
    }
}
