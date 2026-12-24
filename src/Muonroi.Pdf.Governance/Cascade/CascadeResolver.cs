namespace Muonroi.Pdf.Governance.Cascade;

/// <summary>
/// Resolves one HTML element against a <see cref="CssRuleSet"/> into a complete CSS property map
/// for the Legacy Print-HTML Profile v1 surface.
///
/// <para>The 7-step algorithm (DESIGN §4.2):</para>
/// <list type="number">
///   <item>Match: filter rules by <c>element.Matches(selectorText)</c> (AngleSharp core — non-throwing).</item>
///   <item>Sort matched ascending by (Important, Specificity, SourceOrder); apply declarations last-wins.</item>
///   <item>Inline overlay: <c>style=""</c> attribute declarations on top of author rules.</item>
///   <item>Shorthand expansion: border, border-{side}, margin, padding, background, font, text-decoration.</item>
///   <item>UA defaults: HTML5 display map; th/h1–h6 bold; b/strong/i/em/u; hr.</item>
///   <item>Inheritance: copy inherited properties from parent's resolved map where still unset.</item>
///   <item>Unit resolution: em/rem → px; % left literal; px/pt/mm/cm pass through.</item>
/// </list>
///
/// <para>Does NOT call <c>IWindow.GetComputedStyle</c> or <c>ComputeCurrentStyle</c> anywhere.</para>
/// </summary>
internal sealed class CascadeResolver
{
    // -----------------------------------------------------------------------
    // Module tag for logging (No-Silent-Catch rule)
    // -----------------------------------------------------------------------
    private const string Module = "[CascadeResolver]";

    // Only tag selectors and an optional inline style are eligible. Other attributes
    // can change UA defaults (e.g. href or width). Scope all reuse to this cascade.
    private readonly Dictionary<(string Tag, string? Inline, IReadOnlyDictionary<string, string>? Parent), OwnedComputedStyle>? _tagStyles;
    private const int MaxTagStyles = 128;
    private readonly CssRuleSet _ruleSet;
    private readonly ILogger? _logger;

    internal CascadeResolver(CssRuleSet ruleSet, ILogger? logger = null)
    {
        _ruleSet = ruleSet;
        if (ruleSet.Rules.All(rule => rule.SelectorText == "*" || rule.SelectorText.All(char.IsAsciiLetterOrDigit)))
            _tagStyles = new();
        _logger = logger;
    }

    // -----------------------------------------------------------------------
    // Step 6 — Inherited property allow-list (CSS 2.1 inherited set ∩ Profile v1)
    // -----------------------------------------------------------------------
    private static readonly HashSet<string> InheritedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "color",
        "font-family",
        "font-size",
        "font-weight",
        "font-style",
        "font-variant",
        "line-height",
        "letter-spacing",
        "word-spacing",
        "text-align",
        "text-transform",
        "text-indent",
        "white-space",
        "word-break",
        "overflow-wrap",
        "word-wrap",
        "visibility",
        "list-style",
        "list-style-type",
        "list-style-position",
        "list-style-image",
        "cursor",
        "direction",
    };

    // -----------------------------------------------------------------------
    // Step 5 — UA display map for HTML5 table structural elements
    // -----------------------------------------------------------------------
    private static readonly Dictionary<string, string> UaDisplayMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["table"]   = "table",
            ["thead"]   = "table-header-group",
            ["tbody"]   = "table-row-group",
            ["tfoot"]   = "table-footer-group",
            ["tr"]      = "table-row",
            ["td"]      = "table-cell",
            ["th"]      = "table-cell",
            ["caption"] = "table-caption",
        };

    // -----------------------------------------------------------------------
    // Step 5 — UA display:none tags (non-rendered elements).
    // The HTML UA stylesheet hides these by default; AngleSharp's GetComputedStyle
    // supplied display:none for them, so the owned cascade must too — otherwise
    // their text content (e.g. raw CSS inside <style>) renders as visible page text.
    // Author CSS can still override (this layer only fills an unset display).
    // -----------------------------------------------------------------------
    private static readonly HashSet<string> UaNoneTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "head", "style", "script", "title", "meta", "link", "base",
        "noscript", "template", "datalist", "param", "source", "track", "area",
    };

    // -----------------------------------------------------------------------
    // Step 5 — UA inline tags (need not be listed in display map, just recorded)
    // -----------------------------------------------------------------------
    private static readonly HashSet<string> UaInlineTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "span", "img", "label", "a", "strong", "em", "b", "i", "u",
        "code", "kbd", "mark", "small", "sub", "sup", "time",
        "cite", "abbr", "q", "var", "samp", "dfn",
        "tt", "s", "del", "ins", "bdo", "bdi", "ruby", "rt",
    };

    // -----------------------------------------------------------------------
    // Step 5 — UA block tags not otherwise in the display map
    // -----------------------------------------------------------------------
    private static readonly HashSet<string> UaBlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "p", "section", "article", "aside", "main", "header", "footer", "nav",
        "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "li",
        "blockquote", "figure", "figcaption", "address", "pre", "hr",
        "form", "fieldset", "details", "summary",
    };

    // -----------------------------------------------------------------------
    // Step 5 — UA default box properties (margin/padding/font-size/list-style).
    // Values are the EXACT computed px AngleSharp's GetComputedStyle produced for the
    // default 16px root (probed against Configuration.Default.WithCss()). The owned
    // cascade must reproduce them so simple-doc goldens stay byte-identical. Each entry
    // is a list of (property, value) longhands applied only when the property is unset
    // (author CSS still wins). Margins are top/bottom only unless a side is listed.
    // -----------------------------------------------------------------------
    private static readonly Dictionary<string, (string Prop, string Val)[]> UaBoxDefaults =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["p"]          = new[] { ("margin-top", "17.92px"), ("margin-bottom", "17.92px") },
            ["h1"]         = new[] { ("margin-top", "10.72px"), ("margin-bottom", "10.72px"), ("font-size", "32px") },
            ["h2"]         = new[] { ("margin-top", "12px"),    ("margin-bottom", "12px"),    ("font-size", "24px") },
            ["h3"]         = new[] { ("margin-top", "13.28px"), ("margin-bottom", "13.28px"), ("font-size", "18.72px") },
            ["h4"]         = new[] { ("margin-top", "17.92px"), ("margin-bottom", "17.92px"), ("font-size", "16px") },
            ["h5"]         = new[] { ("margin-top", "24px"),    ("margin-bottom", "24px"),    ("font-size", "13.28px") },
            ["h6"]         = new[] { ("margin-top", "26.72px"), ("margin-bottom", "26.72px"), ("font-size", "12px") },
            ["ul"]         = new[] { ("margin-top", "17.92px"), ("margin-bottom", "17.92px"), ("padding-left", "40px") },
            ["ol"]         = new[] { ("margin-top", "17.92px"), ("margin-bottom", "17.92px"), ("padding-left", "40px"), ("list-style-type", "decimal") },
            ["blockquote"] = new[] { ("margin-top", "17.92px"), ("margin-bottom", "17.92px"), ("margin-left", "40px"), ("margin-right", "40px") },
            ["table"]      = new[] { ("border-spacing", "2px") },
        };

    // -----------------------------------------------------------------------
    // Root default font-size in px (CSS initial value)
    // -----------------------------------------------------------------------
    private const float RootFontSizePx = 16f;

    // -----------------------------------------------------------------------
    // Public resolve entry point
    // -----------------------------------------------------------------------

    /// <summary>
    /// Resolves the CSS property map for <paramref name="element"/> by running the full 7-step
    /// cascade algorithm against the <see cref="CssRuleSet"/> this resolver was built with.
    /// </summary>
    /// <param name="element">The DOM element to resolve styles for.</param>
    /// <param name="parentResolved">
    /// The already-resolved map of the parent element, used for inheritance in step 6.
    /// Pass <see langword="null"/> for the root element.
    /// </param>
    /// <returns>
    /// A case-insensitive dictionary mapping lowercased CSS property names to resolved values.
    /// </returns>
    internal Dictionary<string, string> Resolve(
        OwnedElement element,
        IReadOnlyDictionary<string, string>? parentResolved) =>
        ResolveStyle(element, parentResolved).Properties;

    internal OwnedComputedStyle ResolveStyle(
        OwnedElement element,
        IReadOnlyDictionary<string, string>? parentResolved)
    {
        string? inline = element.GetAttribute("style");
        if (_tagStyles is null || element.AttributeCount != (inline is null ? 0 : 1))
            return new OwnedComputedStyle(ResolveCore(element, parentResolved));

        var key = (element.LocalName, inline, parentResolved);
        lock (_tagStyles)
        {
            if (_tagStyles.TryGetValue(key, out var existing)) return existing;
            var result = new OwnedComputedStyle(ResolveCore(element, parentResolved));
            if (_tagStyles.Count < MaxTagStyles) _tagStyles.Add(key, result);
            return result;
        }
    }

    private Dictionary<string, string> ResolveCore(
        OwnedElement element,
        IReadOnlyDictionary<string, string>? parentResolved)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Step 1+2: Match rules via OwnedSelectorMatcher, sort, apply last-wins (expanding shorthands in-order).
        ApplyAuthorRules(element, map);

        // Step 3: Inline style= overlay (expanding shorthands in-order).
        ApplyInlineStyle(element, map);

        // Step 4: Normalize remaining shorthand/composite keys.
        ExpandShorthands(map);

        // Step 5: UA defaults (only for properties not yet set)
        // A paragraph in a table cell uses its own computed font size for
        // the default margins, including when the cell sets line-height:0.
        if (element.LocalName == "p" && parentResolved?.GetValueOrDefault("display") == "table-cell")
        {
            SetIfAbsent(map, "margin-top", "1em");
            SetIfAbsent(map, "margin-bottom", "1em");
        }
        ApplyUaDefaults(element, map);

        // Step 6: Inheritance
        ApplyInheritance(map, parentResolved);

        // Step 7: Unit resolution (em/rem → px string; % left as-is)
        ResolveUnits(map);

        return map;
    }

    // -----------------------------------------------------------------------
    // Step 1+2 — Match author rules; sort; apply into map (last-wins)
    // -----------------------------------------------------------------------

    private void ApplyAuthorRules(OwnedElement element, Dictionary<string, string> map)
    {
        var nonImportant = new List<(int Specificity, int SourceOrder, CssDeclaration Decl)>();
        var important    = new List<(int Specificity, int SourceOrder, CssDeclaration Decl)>();

        foreach (CssMatchableRule rule in _ruleSet.Rules)
        {
            if (!element.Matches(rule.SelectorText))
                continue;

            foreach (CssDeclaration decl in rule.Declarations)
            {
                if (decl.Important)
                    important.Add((rule.Specificity, rule.SourceOrder, decl));
                else
                    nonImportant.Add((rule.Specificity, rule.SourceOrder, decl));
            }
        }

        nonImportant.Sort(Compare);
        important.Sort(Compare);

        foreach (var (_, _, decl) in nonImportant)
            ApplyDeclaration(map, decl.Property, decl.Value);

        foreach (var (_, _, decl) in important)
            ApplyDeclaration(map, decl.Property, decl.Value);
    }

    private static int Compare(
        (int Specificity, int SourceOrder, CssDeclaration _) a,
        (int Specificity, int SourceOrder, CssDeclaration _) b)
    {
        int cmp = a.Specificity.CompareTo(b.Specificity);
        return cmp != 0 ? cmp : a.SourceOrder.CompareTo(b.SourceOrder);
    }

    // -----------------------------------------------------------------------
    // Step 3 — Inline style= overlay
    // -----------------------------------------------------------------------

    private void ApplyInlineStyle(OwnedElement element, Dictionary<string, string> map)
    {
        string? styleAttr = element.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(styleAttr))
            return;

        List<CssDeclaration> parsed = OwnedCssParser.ParseDeclarations(styleAttr);

        // Inline normal overlays author non-important.
        foreach (CssDeclaration decl in parsed)
        {
            if (!decl.Important)
                ApplyDeclaration(map, decl.Property, decl.Value);
        }

        // Inline important beats everything.
        foreach (CssDeclaration decl in parsed)
        {
            if (decl.Important)
                ApplyDeclaration(map, decl.Property, decl.Value);
        }
    }

    private static void ApplyDeclaration(Dictionary<string, string> map, string prop, string value)
    {
        switch (prop)
        {
            case "border":
                ExpandBorderShorthand(value, map, overwrite: true, "border-top", "border-right", "border-bottom", "border-left");
                break;
            case "border-top":
            case "border-right":
            case "border-bottom":
            case "border-left":
                ExpandBorderSideShorthand(prop, value, map, overwrite: true);
                break;
            case "border-width":
                ExpandFourBorderSides("width", value, map, overwrite: true);
                break;
            case "border-style":
                ExpandFourBorderSides("style", value, map, overwrite: true);
                break;
            case "border-color":
                ExpandFourBorderSides("color", value, map, overwrite: true);
                break;
            case "margin":
                ExpandFourSides("margin", value, map, overwrite: true);
                break;
            case "padding":
                ExpandFourSides("padding", value, map, overwrite: true);
                break;
            case "background":
                ExpandBackground(value, map, overwrite: true);
                break;
            case "font":
                ExpandFont(value, map, overwrite: true);
                break;
            case "display":
            {
                string dv = value.Trim().ToLowerInvariant();
                // Ignore vendor-prefixed / unknown display values (e.g. -webkit-box, -webkit-flex)
                // per CSS spec so UA display defaults (like table-cell on <td>) remain intact.
                if (ValidDisplayValues.Contains(dv))
                    map[prop] = dv;
                break;
            }
            default:
                map[prop] = value;
                break;
        }
    }

    private static readonly HashSet<string> ValidDisplayValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "block", "inline", "inline-block", "list-item",
        "table", "inline-table", "table-row-group", "table-header-group", "table-footer-group",
        "table-row", "table-cell", "table-column", "table-column-group", "table-caption",
        "flex", "inline-flex", "grid", "inline-grid", "contents", "flow-root",
    };

    // -----------------------------------------------------------------------
    // Step 4 — Shorthand expansion
    // -----------------------------------------------------------------------

    private static void ExpandShorthands(Dictionary<string, string> map)
    {
        // Process each shorthand if it is present in the map.
        // Each expansion method removes the shorthand key and writes longhands
        // only when the longhand is not already set (author longhands win).

        if (map.TryGetValue("border", out string? borderAll))
        {
            map.Remove("border");
            ExpandBorderShorthand(borderAll, map, overwrite: false,
                "border-top", "border-right", "border-bottom", "border-left");
        }

        // border-{side} shorthands
        foreach (string side in new[] { "border-top", "border-right", "border-bottom", "border-left" })
        {
            if (map.TryGetValue(side, out string? sideVal))
            {
                map.Remove(side);
                ExpandBorderSideShorthand(side, sideVal, map, overwrite: false);
            }
        }

        // margin
        if (map.TryGetValue("margin", out string? margin))
        {
            map.Remove("margin");
            ExpandFourSides("margin", margin, map, overwrite: false);
        }

        // padding
        if (map.TryGetValue("padding", out string? padding))
        {
            map.Remove("padding");
            ExpandFourSides("padding", padding, map, overwrite: false);
        }

        // background
        if (map.TryGetValue("background", out string? bg))
        {
            map.Remove("background");
            ExpandBackground(bg, map, overwrite: false);
        }

        // font
        if (map.TryGetValue("font", out string? font))
        {
            map.Remove("font");
            ExpandFont(font, map, overwrite: false);
        }

        // text-decoration
        if (map.TryGetValue("text-decoration", out string? td))
        {
            // text-decoration is treated as a longhand itself for our profile;
            // just normalize the value. Keep the key.
            map["text-decoration"] = td.Trim().ToLowerInvariant();
        }
    }

    private static void ExpandBorderShorthand(
        string value,
        Dictionary<string, string> map,
        bool overwrite,
        params string[] sides)
    {
        string v = value.Trim().ToLowerInvariant();

        if (v is "none" or "0" or "hidden")
        {
            foreach (string side in sides)
            {
                SetProp(map, $"{side}-width", "0", overwrite);
                SetProp(map, $"{side}-style", "none", overwrite);
            }
            return;
        }

        ParseBorderTokens(v, out string? width, out string? style, out string? color);

        foreach (string side in sides)
        {
            if (width is not null)  SetProp(map, $"{side}-width", width, overwrite);
            if (style is not null)  SetProp(map, $"{side}-style", style, overwrite);
            if (color is not null)  SetProp(map, $"{side}-color", color, overwrite);
        }
    }

    private static void ExpandBorderSideShorthand(
        string side,
        string value,
        Dictionary<string, string> map,
        bool overwrite)
    {
        string v = value.Trim().ToLowerInvariant();

        if (v is "none" or "0" or "hidden")
        {
            SetProp(map, $"{side}-width", "0", overwrite);
            SetProp(map, $"{side}-style", "none", overwrite);
            return;
        }

        ParseBorderTokens(v, out string? width, out string? style, out string? color);
        if (width is not null) SetProp(map, $"{side}-width", width, overwrite);
        if (style is not null) SetProp(map, $"{side}-style", style, overwrite);
        if (color is not null) SetProp(map, $"{side}-color", color, overwrite);
    }

    private static void ExpandFourBorderSides(string suffix, string value, Dictionary<string, string> map, bool overwrite)
    {
        List<string> tokens = SplitCssTokens(value);
        if (tokens.Count == 0) return;
        string top, right, bottom, left;
        switch (tokens.Count)
        {
            case 1: top = right = bottom = left = tokens[0]; break;
            case 2: top = bottom = tokens[0]; right = left = tokens[1]; break;
            case 3: top = tokens[0]; right = left = tokens[1]; bottom = tokens[2]; break;
            default: top = tokens[0]; right = tokens[1]; bottom = tokens[2]; left = tokens[3]; break;
        }
        SetProp(map, $"border-top-{suffix}", top, overwrite);
        SetProp(map, $"border-right-{suffix}", right, overwrite);
        SetProp(map, $"border-bottom-{suffix}", bottom, overwrite);
        SetProp(map, $"border-left-{suffix}", left, overwrite);
    }

    private static readonly HashSet<string> BorderStyles = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "hidden", "dotted", "dashed", "solid", "double",
        "groove", "ridge", "inset", "outset",
    };

    private static void ParseBorderTokens(
        string value,
        out string? width,
        out string? style,
        out string? color)
    {
        width = style = color = null;
        List<string> tokens = SplitCssTokens(value);
        foreach (string tok in tokens)
        {
            if (BorderStyles.Contains(tok))
                style ??= tok;
            else if (IsLengthValue(tok))
                width ??= tok;
            else
                color ??= tok;
        }
    }

    private static List<string> SplitCssTokens(string value)
    {
        var tokens = new List<string>();
        int depth = 0;
        int start = -1;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;

            if (char.IsWhiteSpace(c) && depth == 0)
            {
                if (start >= 0)
                {
                    tokens.Add(value.Substring(start, i - start));
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
        }
        if (start >= 0)
            tokens.Add(value[start..]);
        return tokens;
    }

    private static bool IsLengthValue(string tok)
    {
        return tok.EndsWith("px", StringComparison.OrdinalIgnoreCase)
            || tok.EndsWith("em", StringComparison.OrdinalIgnoreCase)
            || tok.EndsWith("rem", StringComparison.OrdinalIgnoreCase)
            || tok.EndsWith("pt", StringComparison.OrdinalIgnoreCase)
            || tok.EndsWith("mm", StringComparison.OrdinalIgnoreCase)
            || tok.EndsWith("cm", StringComparison.OrdinalIgnoreCase)
            || tok == "0"
            || tok == "thin"
            || tok == "medium"
            || tok == "thick";
    }

    private static void ExpandFourSides(string prefix, string value, Dictionary<string, string> map, bool overwrite)
    {
        string[] tokens = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return;
        string top, right, bottom, left;

        switch (tokens.Length)
        {
            case 1:
                top = right = bottom = left = tokens[0];
                break;
            case 2:
                top    = bottom = tokens[0];
                right  = left   = tokens[1];
                break;
            case 3:
                top    = tokens[0];
                right  = left  = tokens[1];
                bottom = tokens[2];
                break;
            default:
                top    = tokens[0];
                right  = tokens[1];
                bottom = tokens[2];
                left   = tokens[3];
                break;
        }

        SetProp(map, $"{prefix}-top",    top, overwrite);
        SetProp(map, $"{prefix}-right",  right, overwrite);
        SetProp(map, $"{prefix}-bottom", bottom, overwrite);
        SetProp(map, $"{prefix}-left",   left, overwrite);
    }

    private static void ExpandBackground(string value, Dictionary<string, string> map, bool overwrite)
    {
        string v = value.Trim();
        if (v.Contains("gradient", StringComparison.OrdinalIgnoreCase))
        {
            SetProp(map, "background-image", v, overwrite);
        }
        else if (v.Contains("url(", StringComparison.OrdinalIgnoreCase))
        {
            int urlIdx = v.IndexOf("url(", StringComparison.OrdinalIgnoreCase);
            int urlEnd = v.IndexOf(')', urlIdx);
            string urlVal = urlEnd > urlIdx ? v.Substring(urlIdx, urlEnd - urlIdx + 1) : v;
            SetProp(map, "background-image", urlVal, overwrite);
        }
        else
        {
            SetProp(map, "background-color", v, overwrite);
        }
    }

    private static void ExpandFont(string value, Dictionary<string, string> map, bool overwrite)
    {
        string[] tokens = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var styleKeywords  = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "italic", "oblique", "normal" };
        var weightKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "bold", "bolder", "lighter", "100", "200", "300", "400", "500", "600", "700", "800", "900" };
        var variantKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "small-caps" };

        var familyParts = new List<string>();
        bool sizeFound = false;

        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];

            if (!sizeFound && styleKeywords.Contains(tok))
            {
                SetProp(map, "font-style", tok, overwrite);
                continue;
            }
            if (!sizeFound && variantKeywords.Contains(tok))
                continue;

            if (!sizeFound && weightKeywords.Contains(tok))
            {
                SetProp(map, "font-weight", tok, overwrite);
                continue;
            }

            if (!sizeFound && (IsLengthValue(tok) || tok.Contains('/')))
            {
                string[] parts = tok.Split('/');
                SetProp(map, "font-size", parts[0], overwrite);
                if (parts.Length > 1)
                    SetProp(map, "line-height", parts[1], overwrite);
                sizeFound = true;
                continue;
            }

            if (sizeFound)
                familyParts.Add(tok.Trim(','));
        }

        if (familyParts.Count > 0)
            SetProp(map, "font-family", string.Join(" ", familyParts), overwrite);
    }

    private static void SetProp(Dictionary<string, string> map, string key, string value, bool overwrite)
    {
        if (overwrite || !map.ContainsKey(key))
            map[key] = value;
    }

    private static void SetIfAbsent(Dictionary<string, string> map, string key, string value)
    {
        if (!map.ContainsKey(key))
            map[key] = value;
    }

    private static string? PixelHint(OwnedElement element, string name) =>
        int.TryParse(element.GetAttribute(name), out int pixels) && pixels >= 0 ? $"{pixels}px" : null;

    private static void ApplyUaDefaults(OwnedElement element, Dictionary<string, string> map)
    {
        string tag = element.LocalName?.ToLowerInvariant() ?? "";

        // Display map for table structural elements and inline/block defaults.
        if (!map.ContainsKey("display"))
        {
            if (UaNoneTags.Contains(tag))
                map["display"] = "none";
            else if (UaDisplayMap.TryGetValue(tag, out string? displayVal))
                map["display"] = displayVal;
            else if (UaInlineTags.Contains(tag))
                map["display"] = "inline";
            else if (UaBlockTags.Contains(tag))
                map["display"] = "block";
        }

        // th → font-weight: bold + text-align: center
        if (tag == "th")
        {
            if (!map.ContainsKey("font-weight"))
                map["font-weight"] = "bold";
            if (!map.ContainsKey("text-align"))
                map["text-align"] = "center";
        }

        // h1–h6 → font-weight: bold
        if (tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
        {
            if (!map.ContainsKey("font-weight"))
                map["font-weight"] = "bold";
        }

        // b, strong → font-weight: bold
        if (tag is "b" or "strong")
        {
            if (!map.ContainsKey("font-weight"))
                map["font-weight"] = "bold";
        }

        // i, em → font-style: italic
        if (tag is "i" or "em")
        {
            if (!map.ContainsKey("font-style"))
                map["font-style"] = "italic";
        }

        // u → text-decoration: underline
        if (tag == "u")
        {
            if (!map.ContainsKey("text-decoration"))
                map["text-decoration"] = "underline";
        }

        // a[href] → text-decoration: underline (UA default `a:link`). AngleSharp's
        // GetComputedStyle supplied this; without it linked text loses its underline.
        if (tag == "a" && element.HasAttribute("href") && !map.ContainsKey("text-decoration"))
            map["text-decoration"] = "underline";

        // hr → display: block (if not already set)
        if (tag == "hr" && !map.ContainsKey("display"))
            map["display"] = "block";

        // HTML presentational hints override UA defaults, but never author CSS
        // (including an explicit zero). Only accept non-negative pixel counts.
        if (tag == "body")
        {
            foreach (string side in new[] { "top", "right", "bottom", "left" })
                SetIfAbsent(map, $"margin-{side}", PixelHint(element, side + "margin") ?? "8px");
        }
        if (tag == "table" && PixelHint(element, "cellspacing") is { } spacing)
            SetIfAbsent(map, "border-spacing", spacing);

        // Block/heading/list UA box defaults (margins, heading font-size, list margin/marker).
        if (UaBoxDefaults.TryGetValue(tag, out (string Prop, string Val)[]? boxDefaults))
        {
            foreach ((string prop, string val) in boxDefaults)
                SetIfAbsent(map, prop, val);
        }

        // li → display: list-item (UA default for list items).
        if (tag == "li" && !map.ContainsKey("display"))
            map["display"] = "list-item";
    }

    // -----------------------------------------------------------------------
    // Step 6 — Inheritance
    // -----------------------------------------------------------------------

    /// <summary>
    /// Computed style of a text node: a text node has no declarations of its own, so it carries
    /// exactly the inherited properties of its parent element (CSS 2.1 §6.2). Values in
    /// <paramref name="parentResolved"/> are already unit-resolved (em/rem → px).
    /// </summary>
    internal static Dictionary<string, string> ResolveTextNode(IReadOnlyDictionary<string, string>? parentResolved)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ApplyInheritance(map, parentResolved);
        return map;
    }

    private static void ApplyInheritance(
        Dictionary<string, string> map,
        IReadOnlyDictionary<string, string>? parentResolved)
    {
        if (parentResolved is null)
            return;

        foreach (string prop in InheritedProperties)
        {
            if (!map.ContainsKey(prop) && parentResolved.TryGetValue(prop, out string? parentVal)
                && !string.IsNullOrEmpty(parentVal))
            {
                map[prop] = parentVal;
            }
        }
    }

    // -----------------------------------------------------------------------
    // Step 7 — Unit resolution (em/rem → px string literal; % unchanged)
    // -----------------------------------------------------------------------

    // Properties that accept length values and need em/rem resolved.
    // % values are left as literal strings for layout to interpret.
    private static readonly string[] LengthProperties =
    [
        "width", "height", "min-width", "max-width",
        "margin-top", "margin-right", "margin-bottom", "margin-left",
        "padding-top", "padding-right", "padding-bottom", "padding-left",
        "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
        "font-size",
        "line-height",
        "top", "left", "right", "bottom",
        "border-spacing",
    ];

    private static void ResolveUnits(Dictionary<string, string> map)
    {
        // Determine effective font-size in px (for em resolution).
        float fontSizePx = RootFontSizePx;
        if (map.TryGetValue("font-size", out string? fsSrc) && !string.IsNullOrEmpty(fsSrc))
        {
            float parsed = ParseLengthToPx(fsSrc, RootFontSizePx);
            if (parsed > 0f) fontSizePx = parsed;
        }

        foreach (string prop in LengthProperties)
        {
            if (!map.TryGetValue(prop, out string? raw) || string.IsNullOrEmpty(raw))
                continue;

            string resolved = ResolveUnitValue(raw, fontSizePx);
            if (resolved != raw)
                map[prop] = resolved;
        }
    }

    /// <summary>
    /// Converts em/rem length values to px strings. Leaves %, px, pt, and other values unchanged.
    /// Returns the original value on any parse failure (defensive — no throw, T-12-05).
    /// </summary>
    private static string ResolveUnitValue(string value, float fontSizePx)
    {
        ReadOnlySpan<char> span = value.AsSpan().Trim();

        if (span.EndsWith("em", StringComparison.Ordinal)
            && !span.EndsWith("rem", StringComparison.Ordinal))
        {
            if (TryParseFloat(span[..^2], out float em))
                return $"{em * fontSizePx:0.####}px";
        }
        else if (span.EndsWith("rem", StringComparison.Ordinal))
        {
            if (TryParseFloat(span[..^3], out float rem))
                return $"{rem * RootFontSizePx:0.####}px";
        }

        // % and all other units pass through unchanged.
        return value;
    }

    /// <summary>
    /// Parses a CSS length value to px (for internal font-size resolution only).
    /// Returns 0 on failure or when the value is % (cannot resolve without containing block).
    /// </summary>
    private static float ParseLengthToPx(string value, float emBase)
    {
        ReadOnlySpan<char> span = value.AsSpan().Trim();
        if (span.IsEmpty || span.SequenceEqual("auto") || span.SequenceEqual("normal"))
            return 0f;

        if (span.EndsWith("%", StringComparison.Ordinal))
            return 0f; // Cannot resolve without a containing block — leave as literal.

        if (span.EndsWith("px", StringComparison.Ordinal))
            return TryParseFloat(span[..^2], out float px) ? px : 0f;

        if (span.EndsWith("pt", StringComparison.Ordinal))
            // 1pt ≈ 1.333px (96dpi screen: 1px = 0.75pt → 1pt = 1.333px)
            return TryParseFloat(span[..^2], out float pt) ? pt * 4f / 3f : 0f;

        if (span.EndsWith("em", StringComparison.Ordinal)
            && !span.EndsWith("rem", StringComparison.Ordinal))
            return TryParseFloat(span[..^2], out float em) ? em * emBase : 0f;

        if (span.EndsWith("rem", StringComparison.Ordinal))
            return TryParseFloat(span[..^3], out float rem) ? rem * RootFontSizePx : 0f;

        if (span.EndsWith("mm", StringComparison.Ordinal))
            // 1mm ≈ 3.7795px
            return TryParseFloat(span[..^2], out float mm) ? mm * 3.7795f : 0f;

        if (span.EndsWith("cm", StringComparison.Ordinal))
            return TryParseFloat(span[..^2], out float cm) ? cm * 37.795f : 0f;

        // Bare number — treat as px
        return TryParseFloat(span, out float bare) ? bare : 0f;
    }

    private static bool TryParseFloat(ReadOnlySpan<char> span, out float result)
    {
        return float.TryParse(
            span,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out result);
    }
}
