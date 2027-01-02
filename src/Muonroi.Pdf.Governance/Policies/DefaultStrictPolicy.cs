namespace Muonroi.Pdf.Governance.Policies;

/// <summary>
/// The default strict CSS policy for PDF rendering. Blocks all CSS features that are
/// unsafe or unsupported in the print renderer: external <c>@import</c>, <c>@keyframes</c>,
/// CSS transitions, <c>display:flex/grid</c>, <c>float</c>, <c>position:absolute/fixed/sticky</c>,
/// <c>border-collapse:collapse</c>, <c>&lt;script&gt;</c> elements, and non-http(s)/mailto
/// link schemes. Enforces <see cref="PdfPolicyLimits.Strict"/> structural limits.
/// </summary>
public sealed class DefaultStrictPolicy : IPdfCssPolicy
{
    /// <inheritdoc />
    public string Id => "default-strict-v1";

    /// <inheritdoc />
    public PdfPolicyLimits Limits => PdfPolicyLimits.Strict;

    /// <inheritdoc />
    public ValueTask<PolicyValidationResult> ValidateAsync(
        IPdfDocumentContext context,
        CancellationToken ct = default)
    {
        var violations = new List<PolicyViolation>();

        CheckLimits(context, violations);

        if (context is AngleSharpStyledDocument styledDoc)
            CheckCssFeatures(styledDoc, violations);

        return ValueTask.FromResult(violations.Count == 0
            ? PolicyValidationResult.Ok
            : new PolicyValidationResult(false, violations));
    }

    private void CheckLimits(IPdfDocumentContext context, List<PolicyViolation> violations)
    {
        if (context.ElementCount > Limits.MaxElementCount)
            violations.Add(new PolicyViolation(
                "limit.max-element-count",
                $"Element count {context.ElementCount} exceeds limit {Limits.MaxElementCount}."));

        if (context.MaxDepth > Limits.MaxDomDepth)
            violations.Add(new PolicyViolation(
                "limit.max-dom-depth",
                $"DOM depth {context.MaxDepth} exceeds limit {Limits.MaxDomDepth}."));

        if (context.SourceHtmlBytes > Limits.MaxHtmlBytes)
            violations.Add(new PolicyViolation(
                "limit.max-html-bytes",
                $"Source HTML {context.SourceHtmlBytes} bytes exceeds limit {Limits.MaxHtmlBytes}."));
    }

    private static void CheckCssFeatures(AngleSharpStyledDocument styledDoc, List<PolicyViolation> violations)
    {
        OwnedDocument document = styledDoc.Document;
        CascadeResolver resolver = styledDoc.Resolver;

        // Pass 1: Stylesheet AST walk — @import external, @keyframes, transition
        foreach (OwnedStyleSheet sheet in document.StyleSheets)
        {
            foreach (OwnedCssRule rule in sheet.Rules)
            {
                if (rule is OwnedImportRule importRule && IsExternalUri(importRule.Href))
                {
                    violations.Add(new PolicyViolation(
                        "forbidden.import.external",
                        $"External @import is not allowed: {importRule.Href}",
                        PropertyName: "@import",
                        CssSelector: "@import",
                        RejectedValue: importRule.Href,
                        SuggestedAlternative: "Inline the stylesheet"));
                }
                else if (rule is OwnedKeyframesRule keyframesRule)
                {
                    violations.Add(new PolicyViolation(
                        "forbidden.css-animation",
                        $"CSS animations (@keyframes) are not supported: {keyframesRule.Name}",
                        PropertyName: "animation",
                        CssSelector: $"@keyframes {keyframesRule.Name}",
                        RejectedValue: $"@keyframes {keyframesRule.Name}",
                        SuggestedAlternative: "Remove animation properties"));
                }
                else if (rule is OwnedStyleRule styleRule)
                {
                    foreach (CssDeclaration decl in styleRule.Declarations)
                    {
                        if (decl.Property == "transition" && !string.IsNullOrEmpty(decl.Value))
                        {
                            violations.Add(new PolicyViolation(
                                "forbidden.css-transition",
                                "CSS transitions are not supported.",
                                PropertyName: "transition",
                                CssSelector: styleRule.SelectorText,
                                RejectedValue: decl.Value,
                                SuggestedAlternative: "Remove transition properties"));
                        }
                    }
                }
            }
        }

        // Pass 2: Resolved style per element — display, float, position, border-collapse
        foreach (OwnedElement element in document.AllElements)
        {
            Dictionary<string, string> style = resolver.Resolve(element, parentResolved: null);
            string selector = element.GetSelector();

            string display = style.GetValueOrDefault("display")?.Trim().ToLowerInvariant() ?? string.Empty;
            string floatVal = style.GetValueOrDefault("float")?.Trim().ToLowerInvariant() ?? string.Empty;
            string position = style.GetValueOrDefault("position")?.Trim().ToLowerInvariant() ?? string.Empty;
            string borderCollapse = style.GetValueOrDefault("border-collapse")?.Trim().ToLowerInvariant() ?? string.Empty;

            if (display is "flex" or "inline-flex")
                violations.Add(ViolationFor("forbidden.display.flex", "display", display, selector, "display:block"));
            if (display is "grid" or "inline-grid")
                violations.Add(ViolationFor("forbidden.display.grid", "display", display, selector, "display:table"));
            if (floatVal is "left" or "right")
                violations.Add(ViolationFor("forbidden.float", "float", floatVal, selector, "Use display:table layout"));
            if (position is "absolute")
                violations.Add(ViolationFor("forbidden.position.absolute", "position", position, selector, "position:static"));
            if (position is "fixed")
                violations.Add(ViolationFor("forbidden.position.fixed", "position", position, selector, "position:static"));
            if (position is "sticky")
                violations.Add(ViolationFor("forbidden.position.sticky", "position", position, selector, "position:static"));
            if (borderCollapse is "collapse")
                violations.Add(ViolationFor("forbidden.border-collapse.collapse", "border-collapse", borderCollapse, selector, "border-collapse:separate"));
        }

        // Pass 3: HTML element security — reject <script> elements (SEC-05)
        foreach (OwnedElement element in document.AllElements)
        {
            if (element.LocalName.Equals("script", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(new PolicyViolation(
                    "forbidden.script-element",
                    "<script> elements are not permitted in PDF templates.",
                    PropertyName: "script",
                    CssSelector: "script",
                    RejectedValue: "script",
                    SuggestedAlternative: "Remove all <script> elements from the HTML template before rendering"));
                break;
            }
        }

        // Pass 3 (continued): dangerous href schemes
        foreach (OwnedElement element in document.AllElements)
        {
            if (!element.LocalName.Equals("a", StringComparison.OrdinalIgnoreCase))
                continue;

            string href = element.GetAttribute("href") ?? "";
            if (string.IsNullOrEmpty(href))
                continue;

            string scheme = "";
            if (Uri.TryCreate(href, UriKind.Absolute, out var uri))
                scheme = uri.Scheme;

            bool allowed = scheme is "" or "http" or "https" or "mailto";
            if (!allowed)
            {
                violations.Add(new PolicyViolation(
                    "forbidden.link.scheme",
                    $"<a> href scheme '{scheme}' is not allowed. Only http, https, and mailto URIs are permitted as link annotations.",
                    RejectedValue: href,
                    PropertyName: "href",
                    CssSelector: "a",
                    SuggestedAlternative: "Use an http or https URI."));
            }
        }

        // Pass 4 (C4 fail-loud): scan for unsupported visual properties.
        ScanForUnsupportedVisualProperties(document, violations);

        // Pass 5: <mr-barcode> is whitelisted with a fixed attribute set (see MrBarcodePolicyCheck).
        MrBarcodePolicyCheck.Check(document, violations);
    }

    private static readonly HashSet<string> UnsupportedVisualProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "filter", "clip-path", "-webkit-clip-path", "backdrop-filter", "mix-blend-mode",
    };

    private static void ScanForUnsupportedVisualProperties(OwnedDocument document, List<PolicyViolation> violations)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (OwnedStyleSheet sheet in document.StyleSheets)
        {
            foreach (OwnedCssRule rule in sheet.Rules)
            {
                if (rule is not OwnedStyleRule styleRule) continue;
                foreach (CssDeclaration decl in styleRule.Declarations)
                    CheckUnsupportedDecl(decl.Property, decl.Value, "<style>", seen, violations);
            }
        }

        foreach (OwnedElement el in document.AllElements)
        {
            string? inline = el.GetAttribute("style");
            if (string.IsNullOrWhiteSpace(inline)) continue;
            string sel = el.GetSelector();
            foreach (CssDeclaration decl in OwnedCssParser.ParseDeclarations(inline))
                CheckUnsupportedDecl(decl.Property, decl.Value, sel, seen, violations);
        }
    }

    private static void CheckUnsupportedDecl(
        string property, string value, string selector, HashSet<string> seen, List<PolicyViolation> violations)
    {
        if (!UnsupportedVisualProperties.Contains(property) || seen.Contains(property))
            return;

        string v = value.Trim().ToLowerInvariant();
        if (v.Length == 0 || v is "none" or "normal" or "initial" or "inherit" or "unset" or "revert")
            return;

        seen.Add(property);
        violations.Add(new PolicyViolation(
            $"unsupported.{property.ToLowerInvariant()}",
            $"CSS property '{property}' is not supported by the PDF renderer and would be silently dropped.",
            PropertyName: property.ToLowerInvariant(),
            RejectedValue: value.Trim(),
            CssSelector: selector,
            SuggestedAlternative: "Remove the property, or pre-rasterize the affected element into an image."));
    }

    private static PolicyViolation ViolationFor(
        string ruleId, string property, string value, string selector, string alternative) =>
        new(ruleId,
            $"CSS property '{property}' with value '{value}' is not allowed.",
            PropertyName: property,
            RejectedValue: value,
            CssSelector: selector,
            SuggestedAlternative: alternative);

    private static bool IsExternalUri(string? href) =>
        href is not null &&
        (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         href.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
         href.StartsWith("//", StringComparison.Ordinal));
}
