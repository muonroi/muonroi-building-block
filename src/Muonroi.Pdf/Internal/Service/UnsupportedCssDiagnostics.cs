namespace Muonroi.Pdf.Internal.Service;

/// <summary>
/// Opt-in diagnostics for CSS properties the engine does not consume. Without this,
/// an unsupported declaration is silently ignored (the parser preserves every
/// declaration); with EnablePrintDiagnostics each distinct unsupported property is
/// reported once as a css.unsupported-property warning. The list mirrors the
/// not-supported rows of docs/pdf/css-support.md - keep them in sync.
/// </summary>
internal static class UnsupportedCssDiagnostics
{
    private static readonly string[] UnsupportedProperties =
    [
        "hyphens", "tab-size", "text-shadow", "text-rendering", "quotes",
        "counter-reset", "counter-increment", "text-indent", "letter-spacing",
        "word-spacing", "font-variant", "font-stretch", "font-kerning",
        "font-feature-settings", "font-optical-sizing", "writing-mode",
        "text-orientation", "object-fit", "object-position", "caption-side",
        "empty-cells", "outline", "outline-width", "outline-style", "outline-color",
        "border-image", "transform-origin", "transform-box",
        "filter", "backdrop-filter", "clip-path", "-webkit-clip-path", "mix-blend-mode",
        "mask", "mask-image", "shape-outside", "image-rendering",
        "background-clip", "background-origin", "background-attachment",
        "list-style-image", "list-style-position",
        "grid", "grid-template", "place-items", "place-content", "place-self",
        "margin-inline", "margin-block", "padding-inline", "padding-block",
        "border-inline", "border-block", "columns", "column-count", "column-width",
        "cursor", "user-select", "pointer-events", "resize", "appearance",
        "accent-color", "caret-color", "scroll-behavior", "touch-action",
        "will-change", "contain", "container-type", "isolation",
    ];

    private static bool IsNoOpValue(string value)
    {
        string v = value.Trim().ToLowerInvariant();
        return v is "" or "none" or "normal" or "initial" or "inherit"
            or "unset" or "visible" or "fill" or "manual" or "static" or "0" or "0px";
    }

    internal static IReadOnlyList<PolicyViolation> Collect(IStyledDocument styled, string? userStyleSheet = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<PolicyViolation>();
        var unsupported = new HashSet<string>(UnsupportedProperties, StringComparer.OrdinalIgnoreCase);

        void Check(string property, string value)
        {
            property = property.Trim().ToLowerInvariant();
            if (!unsupported.Contains(property) || seen.Contains(property) || IsNoOpValue(value))
                return;
            seen.Add(property);
            warnings.Add(new PolicyViolation(
                "css.unsupported-property",
                $"CSS property '{property}: {value.Trim()}' is not supported by Muonroi.Pdf " +
                "and was ignored. See docs/pdf/css-support.md.",
                PolicySeverity.Warning,
                PropertyName: property,
                RejectedValue: value.Trim()));
        }

        void ScanCssText(string? css)
        {
            if (string.IsNullOrEmpty(css)) return;
            foreach (System.Text.RegularExpressions.Match m in
                System.Text.RegularExpressions.Regex.Matches(css, @"(?<![-\w])(-?[a-zA-Z][a-zA-Z-]*)\s*:\s*([^;{}]+)"))
            {
                if (warnings.Count >= 50) return;
                Check(m.Groups[1].Value, m.Groups[2].Value);
            }
        }

        ScanCssText(userStyleSheet);
        var stack = new Stack<IStyledNode>();
        stack.Push(styled.Root);
        while (stack.Count > 0 && warnings.Count < 50)
        {
            IStyledNode node = stack.Pop();
            if (node.IsElement)
            {
                // Computed style drops unknown properties, so scan authored
                // declarations: inline style and <style> element text.
                ScanCssText(node.GetAttribute("style"));
                if (string.Equals(node.LocalName, "style", StringComparison.OrdinalIgnoreCase))
                    ScanCssText(node.TextContent);
                foreach (string property in UnsupportedProperties)
                {
                    string? value = node.Style.GetValue(property);
                    if (value is not null) Check(property, value);
                }
            }
            foreach (IStyledNode child in node.Children)
                stack.Push(child);
        }
        return warnings;
    }
}
