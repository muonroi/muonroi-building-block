namespace Muonroi.Pdf.Governance.Policies;

/// <summary>
/// Deliberate whitelist for the <c>&lt;mr-barcode&gt;</c> element, shared by
/// <see cref="DefaultStrictPolicy"/> and <see cref="LegacyPrintPolicy"/>. The policies have
/// no general unknown-element whitelist (only <c>&lt;script&gt;</c> and dangerous link
/// schemes are rejected), so this check explicitly admits <c>mr-barcode</c> with a fixed
/// attribute set and validates attribute domains and value-length caps. Semantic checks
/// that need the encoders (check digits, charsets, QR capacity) run at layout time in
/// Muonroi.Pdf and throw a typed <c>PdfFormatException</c>; Governance cannot reference
/// the encoders without a circular dependency.
/// </summary>
internal static class MrBarcodePolicyCheck
{
    private static readonly HashSet<string> AllowedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "type", "value", "size", "ecc", "text",
        // Global HTML attributes that are inert in print rendering.
        "class", "id", "style", "title", "lang", "dir", "hidden", "tabindex", "role", "alt",
    };

    // Mirrors BarcodeEncoder.MaxValueLength in Muonroi.Pdf (keep in sync).
    private static int MaxValueLength(string type) => type switch
    {
        "qr" => 2331,
        "code128" or "code39" => 200,
        "ean13" => 13,
        "upca" => 12,
        _ => 0,
    };

    public static void Check(OwnedDocument document, List<PolicyViolation> violations)
    {
        foreach (OwnedElement element in document.AllElements)
        {
            if (!element.LocalName.Equals("mr-barcode", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (string attribute in element.AttributeNames)
            {
                if (AllowedAttributes.Contains(attribute) ||
                    attribute.StartsWith("data-", StringComparison.OrdinalIgnoreCase) ||
                    attribute.StartsWith("aria-", StringComparison.OrdinalIgnoreCase))
                    continue;
                violations.Add(new PolicyViolation(
                    "forbidden.mr-barcode.attribute",
                    $"<mr-barcode> attribute '{attribute}' is not allowed.",
                    PropertyName: attribute,
                    CssSelector: "mr-barcode",
                    SuggestedAlternative: "Use only type, value, size, ecc, and text attributes."));
            }

            string type = (element.GetAttribute("type") ?? "qr").Trim().ToLowerInvariant();
            if (type is not ("qr" or "code128" or "ean13" or "upca" or "code39"))
            {
                violations.Add(new PolicyViolation(
                    "invalid.mr-barcode.type",
                    "<mr-barcode> type must be qr, code128, ean13, upca, or code39.",
                    PropertyName: "type",
                    RejectedValue: type,
                    CssSelector: "mr-barcode",
                    SuggestedAlternative: "Use a supported barcode type."));
                continue;
            }

            string? value = element.GetAttribute("value");
            if (string.IsNullOrEmpty(value))
            {
                violations.Add(new PolicyViolation(
                    "invalid.mr-barcode.value",
                    "<mr-barcode> requires a non-empty 'value' attribute.",
                    PropertyName: "value",
                    CssSelector: "mr-barcode"));
            }
            else if (value.Length > MaxValueLength(type))
            {
                violations.Add(new PolicyViolation(
                    "invalid.mr-barcode.value",
                    $"<mr-barcode> value length {value.Length} exceeds the {MaxValueLength(type)}-character limit for type '{type}'.",
                    PropertyName: "value",
                    CssSelector: "mr-barcode",
                    SuggestedAlternative: "Shorten the barcode value."));
            }
            else if (type is "ean13" or "upca" && !IsValidDigitShape(value, type))
            {
                violations.Add(new PolicyViolation(
                    "invalid.mr-barcode.value",
                    type == "ean13"
                        ? "<mr-barcode> ean13 value must be 12 or 13 digits."
                        : "<mr-barcode> upca value must be 11 or 12 digits.",
                    PropertyName: "value",
                    CssSelector: "mr-barcode"));
            }

            string? ecc = element.GetAttribute("ecc")?.Trim().ToLowerInvariant();
            if (ecc is not (null or "" or "m" or "q"))
                violations.Add(new PolicyViolation(
                    "invalid.mr-barcode.ecc",
                    "<mr-barcode> ecc must be \"m\" or \"q\".",
                    PropertyName: "ecc",
                    RejectedValue: ecc,
                    CssSelector: "mr-barcode"));

            string? text = element.GetAttribute("text")?.Trim().ToLowerInvariant();
            if (text is not (null or "" or "true" or "false"))
                violations.Add(new PolicyViolation(
                    "invalid.mr-barcode.text",
                    "<mr-barcode> text must be \"true\" or \"false\".",
                    PropertyName: "text",
                    RejectedValue: text,
                    CssSelector: "mr-barcode"));

            string? size = element.GetAttribute("size")?.Trim();
            if (!string.IsNullOrEmpty(size) && !IsValidSize(size))
                violations.Add(new PolicyViolation(
                    "invalid.mr-barcode.size",
                    "<mr-barcode> size must be a pixel width between 16 and 2000.",
                    PropertyName: "size",
                    RejectedValue: size,
                    CssSelector: "mr-barcode"));
        }
    }

    private static bool IsValidDigitShape(string value, string type)
    {
        int body = type == "ean13" ? 12 : 11;
        if (value.Length != body && value.Length != body + 1)
            return false;
        foreach (char c in value)
            if (c < '0' || c > '9')
                return false;
        return true;
    }

    private static bool IsValidSize(string size)
    {
        string s = size.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? size[..^2] : size;
        return float.TryParse(s, System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out float v) &&
               v >= 16f && v <= 2000f;
    }
}
