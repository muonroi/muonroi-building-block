namespace Muonroi.Pdf.Governance.Policies;

/// <summary>
/// Profile v1 gate for Legacy Print-HTML rendering.
/// Allows <c>float:left/right</c>, <c>position:absolute</c>, <c>border-collapse:collapse</c>,
/// linear/radial gradients, affine transforms, and (when <c>AllowModernLayout=true</c>) Flexbox/Grid.
/// </summary>
public sealed class LegacyPrintPolicy : IPdfCssPolicy
{
    private static readonly HashSet<string> FlexGridSubProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "flex-grow", "flex-shrink", "flex-basis", "flex-direction", "flex-wrap",
        "justify-content", "align-items", "align-content", "align-self",
        "gap", "row-gap", "column-gap",
        "grid-template-columns", "grid-template-rows", "grid-template-areas", "grid-template",
        "grid-column", "grid-row", "grid-column-start", "grid-column-end",
        "grid-row-start", "grid-row-end", "grid-area",
        "grid-auto-columns", "grid-auto-rows", "grid-auto-flow", "grid"
    };

    private static readonly Lazy<Counter<long>> _softDegradeCounter = new(() =>
    {
        var meter = new Meter(PdfTelemetryNames.ActivitySourceName);
        return meter.CreateCounter<long>(
            PdfTelemetryNames.PolicySoftDegradeMetric,
            unit: "{page}",
            description: "Counts pages where LegacyPrintPolicy soft-degrade substituted flex/grid as block.");
    });

    private readonly bool _softDegrade;
    private readonly bool _allowModernLayout;
    private readonly string _id = "legacy-print-v1";

    /// <summary>Initializes a new <see cref="LegacyPrintPolicy"/> with default strict settings.</summary>
    public LegacyPrintPolicy() : this(softDegrade: false, allowModernLayout: false) { }

    /// <summary>Initializes a new <see cref="LegacyPrintPolicy"/> bound to <see cref="PdfConfigs"/>.</summary>
    public LegacyPrintPolicy(IOptions<PdfConfigs> options)
        : this(options?.Value?.Policy?.SoftDegradeUnknownDisplay ?? false,
               options?.Value?.Policy?.AllowModernLayout ?? false)
    {
        if (options?.Value is { } config)
        {
            var limits = config.Limits;
            Limits = PdfPolicyLimits.Strict with
            {
                MaxPages = limits.MaxPages,
                MaxHtmlBytes = config.Policy.UseConfiguredDocumentLimits ? limits.MaxHtmlBytes : PdfPolicyLimits.Strict.MaxHtmlBytes,
                MaxElementCount = config.Policy.UseConfiguredDocumentLimits ? limits.MaxElementCount : PdfPolicyLimits.Strict.MaxElementCount
            };
        }
    }

    private LegacyPrintPolicy(bool softDegrade, bool allowModernLayout = false, string id = "legacy-print-v1")
    {
        _softDegrade = softDegrade;
        _allowModernLayout = allowModernLayout;
        _id = id;
    }

    internal static LegacyPrintPolicy ForDesigner() =>
        new(softDegrade: false, allowModernLayout: true, id: "designer-print-v1");

    /// <inheritdoc />
    public string Id => _id;

    /// <inheritdoc />
    public PdfPolicyLimits Limits { get; } = PdfPolicyLimits.Strict;

    /// <inheritdoc />
    public ValueTask<PolicyValidationResult> ValidateAsync(
        IPdfDocumentContext context,
        CancellationToken ct = default)
    {
        var violations = new List<PolicyViolation>();

        CheckLimits(context, violations);

        if (context is AngleSharpStyledDocument styledDoc)
            CheckCssFeatures(styledDoc, violations, _softDegrade, _allowModernLayout);

        bool accepted = violations.All(v => v.Severity == PolicySeverity.Warning);
        return ValueTask.FromResult(accepted && violations.Count == 0
            ? PolicyValidationResult.Ok
            : new PolicyValidationResult(accepted, violations));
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

    private static void CheckCssFeatures(
        AngleSharpStyledDocument styledDoc,
        List<PolicyViolation> violations,
        bool softDegrade,
        bool allowModernLayout)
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

        // Pass 2: Resolved style per element.
        bool flexSubPropSeen = false;
        bool gridSubPropSeen = false;
        bool softDegradeFlexTriggered = false;
        bool softDegradeGridTriggered = false;

        foreach (OwnedElement element in document.AllElements)
        {
            Dictionary<string, string> style = resolver.Resolve(element, parentResolved: null);
            string selector = element.GetSelector();
            string display = style.GetValueOrDefault("display")?.Trim().ToLowerInvariant() ?? string.Empty;
            string position = style.GetValueOrDefault("position")?.Trim().ToLowerInvariant() ?? string.Empty;

            if ((display is "flex" or "inline-flex") && !allowModernLayout)
            {
                if (softDegrade)
                {
                    violations.Add(SoftDegradeViolationFor("soft-degrade.display.flex", "display", display, selector));
                    softDegradeFlexTriggered = true;
                }
                else
                    violations.Add(ViolationFor("forbidden.display.flex", "display", display, selector, "display:block"));
            }

            if ((display is "grid" or "inline-grid") && !allowModernLayout)
            {
                if (softDegrade)
                {
                    violations.Add(SoftDegradeViolationFor("soft-degrade.display.grid", "display", display, selector));
                    softDegradeGridTriggered = true;
                }
                else
                    violations.Add(ViolationFor("forbidden.display.grid", "display", display, selector, "display:table"));
            }

            // position:fixed prints like wkhtmltopdf: out of flow, repeated on every page.
            if (position is "sticky")
                violations.Add(ViolationFor("forbidden.position.sticky", "position", position, selector, "position:static"));

            if (softDegrade)
            {
                foreach (string propName in style.Keys)
                {
                    if (!FlexGridSubProperties.Contains(propName)) continue;

                    bool isGrid = propName.StartsWith("grid", StringComparison.OrdinalIgnoreCase);
                    if (isGrid)
                    {
                        if (!gridSubPropSeen && !allowModernLayout)
                        {
                            gridSubPropSeen = true;
                            violations.Add(new PolicyViolation(
                                "soft-degrade.grid-subproperty",
                                "Grid sub-properties (grid-template-*, grid-column*, grid-row*, etc.) are not supported and will be ignored. Element will render as block.",
                                Severity: PolicySeverity.Warning,
                                PropertyName: propName,
                                CssSelector: selector,
                                SuggestedAlternative: "Remove grid sub-properties or set PdfConfigs:Policy:SoftDegradeUnknownDisplay=false to fail-loud"));
                        }
                    }
                    else
                    {
                        if (!flexSubPropSeen && !allowModernLayout)
                        {
                            flexSubPropSeen = true;
                            violations.Add(new PolicyViolation(
                                "soft-degrade.flex-subproperty",
                                "Flex sub-properties (flex-grow, flex-shrink, justify-content, align-items, gap, etc.) are not supported and will be ignored. Element will render as block.",
                                Severity: PolicySeverity.Warning,
                                PropertyName: propName,
                                CssSelector: selector,
                                SuggestedAlternative: "Remove flex sub-properties or set PdfConfigs:Policy:SoftDegradeUnknownDisplay=false to fail-loud"));
                        }
                    }
                }
            }

            CheckTransformAndGradient(
                style.GetValueOrDefault("transform"),
                style.GetValueOrDefault("background"),
                style.GetValueOrDefault("background-image"),
                selector, violations);
        }

        if (softDegradeFlexTriggered)
            _softDegradeCounter.Value.Add(1, new TagList { { "kind", "flex" } });
        if (softDegradeGridTriggered)
            _softDegradeCounter.Value.Add(1, new TagList { { "kind", "grid" } });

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

        // <mr-barcode> is whitelisted with a fixed attribute set (see MrBarcodePolicyCheck).
        MrBarcodePolicyCheck.Check(document, violations);
    }

    private static readonly HashSet<string> AllowedAffineFunctions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "translate", "translateX", "translateY",
            "scale", "scaleX", "scaleY",
            "rotate",
            "skew", "skewX", "skewY",
            "matrix"
        };

    private static readonly System.Text.RegularExpressions.Regex AffineFunctionTokenRegex = new(
        @"(\w+)\(([^)]*)\)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
        | System.Text.RegularExpressions.RegexOptions.CultureInvariant
        | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsAffineTransform(string transform)
    {
        if (string.IsNullOrWhiteSpace(transform)) return false;
        var matches = AffineFunctionTokenRegex.Matches(transform);
        if (matches.Count == 0) return false;
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            if (!AllowedAffineFunctions.Contains(m.Groups[1].Value)) return false;
            if (!AreNumericArgs(m.Groups[2].Value)) return false;
        }
        return true;
    }

    private static bool AreNumericArgs(string args)
    {
        if (string.IsNullOrWhiteSpace(args)) return true;
        foreach (string part in args.Split(','))
        {
            string raw = part.Trim();
            if (raw.Length == 0) continue;
            foreach (string unit in new[] { "deg", "grad", "turn", "rad", "px", "%" })
            {
                if (raw.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
                {
                    raw = raw[..^unit.Length].TrimEnd();
                    break;
                }
            }
            if (!double.TryParse(raw, System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                return false;
        }
        return true;
    }

    private static void CheckTransformAndGradient(
        string? transform, string? background, string? backgroundImage,
        string selector, List<PolicyViolation> violations)
    {
        transform ??= string.Empty;
        background ??= string.Empty;
        backgroundImage ??= string.Empty;

        if (!string.IsNullOrEmpty(transform) && !IsAffineTransform(transform))
        {
            violations.Add(ViolationFor("forbidden.transform.geometric", "transform", transform, selector,
                "Only affine transform functions (translate, scale, rotate, skew, matrix) are supported; " +
                "perspective/filter and unknown functions are rejected."));
        }

        string gradientSource = background.Contains("gradient", StringComparison.OrdinalIgnoreCase)
            ? background
            : backgroundImage;
        if (gradientSource.Contains("gradient", StringComparison.OrdinalIgnoreCase))
        {
            bool isAllowedGradient =
                (gradientSource.Contains("linear-gradient(", StringComparison.OrdinalIgnoreCase)
                 || gradientSource.Contains("radial-gradient(", StringComparison.OrdinalIgnoreCase))
                && !gradientSource.Contains("conic-gradient", StringComparison.OrdinalIgnoreCase)
                && !gradientSource.Contains("repeating-", StringComparison.OrdinalIgnoreCase);
            if (!isAllowedGradient)
            {
                violations.Add(ViolationFor("forbidden.background.gradient", "background",
                    gradientSource, selector,
                    "Use linear-gradient or radial-gradient; other gradient functions are not supported."));
            }
        }
    }

    private static PolicyViolation ViolationFor(
        string ruleId, string property, string value, string selector, string alternative) =>
        new(ruleId,
            $"CSS property '{property}' with value '{value}' is not allowed.",
            PropertyName: property,
            RejectedValue: value,
            CssSelector: selector,
            SuggestedAlternative: alternative);

    private static PolicyViolation SoftDegradeViolationFor(
        string ruleId, string property, string value, string selector) =>
        new(ruleId,
            $"CSS property '{property}' with value '{value}' is not supported by the engine. Element will be rendered as display:block (soft-degrade mode).",
            Severity: PolicySeverity.Warning,
            PropertyName: property,
            RejectedValue: value,
            CssSelector: selector,
            SuggestedAlternative: "Remove display:flex/grid or set PdfConfigs:Policy:SoftDegradeUnknownDisplay=false to fail-loud");

    private static bool IsExternalUri(string? href) =>
        href is not null &&
        (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         href.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
         href.StartsWith("//", StringComparison.Ordinal));
}
