// Public only as cross-package internal contract.
#pragma warning disable CS1591
namespace Muonroi.Pdf.Governance.Cascade;

/// <summary>
/// A CSS declaration extracted from a style rule: property name (lowercased), value, and the
/// !important flag.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record CssDeclaration(string Property, string Value, bool Important);

/// <summary>
/// A single CSS rule entry ready for cascade matching: one simple selector, its specificity (packed
/// as ids*10000 + classes*100 + tags), its position in document order, and the declarations.
/// </summary>
internal sealed record CssMatchableRule(
    string SelectorText,
    int Specificity,
    int SourceOrder,
    IReadOnlyList<CssDeclaration> Declarations);

/// <summary>
/// Document-level CSS rule index, built once per document from <see cref="OwnedDocument.StyleSheets"/>.
/// Grouped selectors (e.g. <c>.a, .b { }</c>) are split into individual <see cref="CssMatchableRule"/>
/// entries so each carries its own specificity and source order.
/// </summary>
internal sealed class CssRuleSet
{
    private CssRuleSet(IReadOnlyList<CssMatchableRule> rules) => Rules = rules;

    /// <summary>All matchable rules in document order (split, one per simple selector).</summary>
    public IReadOnlyList<CssMatchableRule> Rules { get; }

    public static CssRuleSet FromDocument(OwnedDocument document)
    {
        var result = new List<CssMatchableRule>();
        int sourceOrder = 0;

        foreach (OwnedStyleSheet sheet in document.StyleSheets)
        {
            foreach (OwnedCssRule rule in sheet.Rules)
            {
                if (rule is not OwnedStyleRule styleRule)
                    continue;

                string[] simpleSelectors = SplitGroupedSelector(styleRule.SelectorText);
                foreach (string simpleSelector in simpleSelectors)
                {
                    string selectorKey = simpleSelector.Trim();
                    if (selectorKey.Length == 0)
                        continue;

                    int specificity = OwnedSelectorMatcher.ComputeSpecificity(selectorKey);
                    result.Add(new CssMatchableRule(
                        SelectorText: selectorKey,
                        Specificity: specificity,
                        SourceOrder: sourceOrder++,
                        Declarations: styleRule.Declarations));
                }
            }
        }

        return new CssRuleSet(result);
    }

    private static string[] SplitGroupedSelector(string selectorText)
    {
        var parts = new List<string>();
        int depth = 0;
        char quote = '\0';
        int start = 0;

        for (int i = 0; i < selectorText.Length; i++)
        {
            char c = selectorText[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c is '(' or '[') { depth++; continue; }
            if (c is ')' or ']') { if (depth > 0) depth--; continue; }
            if (c == ',' && depth == 0)
            {
                string part = selectorText.Substring(start, i - start).Trim();
                if (!string.IsNullOrEmpty(part))
                    parts.Add(part);
                start = i + 1;
            }
        }

        string last = selectorText.Substring(start).Trim();
        if (!string.IsNullOrEmpty(last))
            parts.Add(last);

        return parts.Count > 0 ? parts.ToArray() : [selectorText.Trim()];
    }
}
