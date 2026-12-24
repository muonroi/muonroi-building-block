using Muonroi.Pdf.Governance.Dom;

namespace Muonroi.Pdf.Internal.Export;

/// <summary>
/// Walks the owned HTML DOM (the exact parser the PDF engine uses) and extracts a
/// format-neutral block model: headings, paragraphs, lists and tables.
/// CSS layout is ignored by design — Excel/Word reflow content natively.
/// </summary>
internal static class HtmlDocumentModelBuilder
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "head", "title", "meta", "link", "base", "template",
    };

    private static readonly HashSet<string> Containers = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "section", "article", "main", "header", "footer", "nav", "aside",
        "figure", "figcaption", "form", "fieldset", "body", "html", "details", "summary",
        "address", "center",
    };

    internal static DocumentModel Build(OwnedDocument document)
    {
        var model = new DocumentModel();
        OwnedElement? title = document.GetElementsByTagName("title").FirstOrDefault();
        string titleText = Normalize(title?.TextContent);
        model.Title = titleText.Length > 0 ? titleText : null;

        var inlineBuffer = new List<DocumentRun>();
        WalkChildren(document.Body, model, inlineBuffer, new InlineStyle());
        FlushParagraph(model, inlineBuffer);
        return model;
    }

    private readonly record struct InlineStyle(bool Bold = false, bool Italic = false, bool Underline = false);

    private static void WalkChildren(
        OwnedElement parent, DocumentModel model, List<DocumentRun> inlineBuffer, InlineStyle style)
    {
        foreach (OwnedNode child in parent.ChildNodes)
        {
            switch (child)
            {
                case OwnedTextNode text:
                    AppendText(inlineBuffer, text.TextContent, style);
                    break;
                case OwnedElement el:
                    WalkElement(el, model, inlineBuffer, style);
                    break;
            }
        }
    }

    private static void WalkElement(
        OwnedElement el, DocumentModel model, List<DocumentRun> inlineBuffer, InlineStyle style)
    {
        string tag = el.LocalName;
        if (Skipped.Contains(tag))
            return;

        switch (tag)
        {
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                FlushParagraph(model, inlineBuffer);
                var headingRuns = CollectRuns(el, style with { Bold = true });
                if (!DocumentRuns.IsBlank(headingRuns))
                    model.Blocks.Add(new HeadingBlock(tag[1] - '0', headingRuns));
                break;

            case "p":
                FlushParagraph(model, inlineBuffer);
                var runs = CollectRuns(el, style);
                if (!DocumentRuns.IsBlank(runs))
                    model.Blocks.Add(new ParagraphBlock(runs));
                break;

            case "blockquote":
                FlushParagraph(model, inlineBuffer);
                var quote = CollectRuns(el, style with { Italic = true });
                if (!DocumentRuns.IsBlank(quote))
                    model.Blocks.Add(new ParagraphBlock(quote));
                break;

            case "ul" or "ol":
                FlushParagraph(model, inlineBuffer);
                foreach (OwnedElement li in el.ElementChildren.Where(c => c.LocalName == "li"))
                {
                    var itemRuns = CollectRuns(li, style, stopAtNestedList: true);
                    if (!DocumentRuns.IsBlank(itemRuns))
                        model.Blocks.Add(new ParagraphBlock(itemRuns, IsListItem: true, OrderedList: tag == "ol"));
                    // Nested lists become following items (flattened).
                    foreach (OwnedElement nested in li.ElementChildren.Where(c => c.LocalName is "ul" or "ol"))
                        WalkElement(nested, model, inlineBuffer, style);
                }
                break;

            case "table":
                FlushParagraph(model, inlineBuffer);
                TableBlock table = BuildTable(el, style);
                if (table.AllRows.Any())
                    model.Blocks.Add(table);
                break;

            case "hr":
                FlushParagraph(model, inlineBuffer);
                break;

            case "br":
                inlineBuffer.Add(new DocumentRun("\n", style.Bold, style.Italic, style.Underline));
                break;

            case "img":
                string alt = Normalize(el.GetAttribute("alt"));
                if (alt.Length > 0)
                    AppendText(inlineBuffer, alt, style with { Italic = true });
                break;

            default:
                if (Containers.Contains(tag))
                {
                    FlushParagraph(model, inlineBuffer);
                    WalkChildren(el, model, inlineBuffer, style);
                    FlushParagraph(model, inlineBuffer);
                }
                else
                {
                    // Inline element (span, a, b, strong, …): fold into the current paragraph.
                    CollectRunsInto(el, inlineBuffer, style);
                }
                break;
        }
    }

    private static TableBlock BuildTable(OwnedElement table, InlineStyle style)
    {
        IReadOnlyList<DocumentRun>? caption = null;
        var headerRows = new List<IReadOnlyList<DocumentCell>>();
        var dataRows = new List<IReadOnlyList<DocumentCell>>();
        var footerRows = new List<IReadOnlyList<DocumentCell>>();
        var looseRows = new List<(IReadOnlyList<DocumentCell> Cells, bool AllHeaderCells)>();

        foreach (OwnedElement child in table.ElementChildren)
        {
            switch (child.LocalName)
            {
                case "caption":
                    var captionRuns = CollectRuns(child, style with { Bold = true });
                    if (!DocumentRuns.IsBlank(captionRuns))
                        caption = captionRuns;
                    break;
                case "thead":
                    headerRows.AddRange(RowsOf(child, style));
                    break;
                case "tbody":
                    dataRows.AddRange(RowsOf(child, style));
                    break;
                case "tfoot":
                    footerRows.AddRange(RowsOf(child, style));
                    break;
                case "tr":
                    looseRows.Add(ReadRow(child, style));
                    break;
                // colgroup/col carry no content.
            }
        }

        // Rows directly under <table>: a leading all-<th> row is the header when no <thead>.
        for (int i = 0; i < looseRows.Count; i++)
        {
            if (i == 0 && headerRows.Count == 0 && looseRows[i].AllHeaderCells && looseRows.Count > 1)
                headerRows.Add(looseRows[i].Cells);
            else
                dataRows.Add(looseRows[i].Cells);
        }

        return new TableBlock(caption, headerRows, dataRows, footerRows);
    }

    private static IEnumerable<IReadOnlyList<DocumentCell>> RowsOf(OwnedElement section, InlineStyle style) =>
        section.ElementChildren
            .Where(c => c.LocalName == "tr")
            .Select(tr => ReadRow(tr, style).Cells);

    private static (IReadOnlyList<DocumentCell> Cells, bool AllHeaderCells) ReadRow(
        OwnedElement tr, InlineStyle style)
    {
        var cells = new List<DocumentCell>();
        bool allHeader = true;
        foreach (OwnedElement cellEl in tr.ElementChildren.Where(c => c.LocalName is "td" or "th"))
        {
            bool isHeader = cellEl.LocalName == "th";
            allHeader &= isHeader;
            var runs = CollectRuns(cellEl, isHeader ? style with { Bold = true } : style);
            cells.Add(new DocumentCell(
                runs,
                ColSpan: ParseSpan(cellEl.GetAttribute("colspan")),
                RowSpan: ParseSpan(cellEl.GetAttribute("rowspan")),
                Align: ReadAlign(cellEl),
                RowKind: tr.GetAttribute("data-mr-row") ?? cellEl.GetAttribute("data-mr-row")));
        }
        return (cells, allHeader && cells.Count > 0);
    }

    private static int ParseSpan(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int span)
            ? Math.Clamp(span, 1, 256)
            : 1;

    private static string? ReadAlign(OwnedElement el)
    {
        string? align = el.GetAttribute("align")?.Trim().ToLowerInvariant();
        if (align is "left" or "center" or "right" or "justify")
            return align;

        string? css = el.GetAttribute("style");
        if (css is not null)
        {
            foreach (string declaration in css.Split(';'))
            {
                string[] parts = declaration.Split(':', 2);
                if (parts.Length == 2 &&
                    parts[0].Trim().Equals("text-align", StringComparison.OrdinalIgnoreCase))
                {
                    string value = parts[1].Trim().ToLowerInvariant();
                    if (value is "left" or "center" or "right" or "justify")
                        return value;
                }
            }
        }
        return null;
    }

    private static List<DocumentRun> CollectRuns(
        OwnedElement el, InlineStyle style, bool stopAtNestedList = false)
    {
        var runs = new List<DocumentRun>();
        CollectRunsInto(el, runs, style, stopAtNestedList);
        return TrimRuns(runs);
    }

    private static void CollectRunsInto(
        OwnedElement el, List<DocumentRun> runs, InlineStyle style, bool stopAtNestedList = false)
    {
        foreach (OwnedNode child in el.ChildNodes)
        {
            switch (child)
            {
                case OwnedTextNode text:
                    AppendText(runs, text.TextContent, style);
                    break;
                case OwnedElement childEl:
                    string tag = childEl.LocalName;
                    if (Skipped.Contains(tag))
                        break;
                    if (stopAtNestedList && tag is "ul" or "ol")
                        break;
                    switch (tag)
                    {
                        case "br":
                            runs.Add(new DocumentRun("\n", style.Bold, style.Italic, style.Underline));
                            break;
                        case "b" or "strong":
                            CollectRunsInto(childEl, runs, style with { Bold = true }, stopAtNestedList);
                            break;
                        case "i" or "em":
                            CollectRunsInto(childEl, runs, style with { Italic = true }, stopAtNestedList);
                            break;
                        case "u":
                            CollectRunsInto(childEl, runs, style with { Underline = true }, stopAtNestedList);
                            break;
                        case "img":
                            string alt = Normalize(childEl.GetAttribute("alt"));
                            if (alt.Length > 0)
                                AppendText(runs, alt, style with { Italic = true });
                            break;
                        case "p" or "div":
                            // Block inside a cell/list item: separate with a line break.
                            if (runs.Count > 0 && !DocumentRuns.PlainText(runs).EndsWith('\n'))
                                runs.Add(new DocumentRun("\n", style.Bold, style.Italic, style.Underline));
                            CollectRunsInto(childEl, runs, style, stopAtNestedList);
                            break;
                        default:
                            CollectRunsInto(childEl, runs, style, stopAtNestedList);
                            break;
                    }
                    break;
            }
        }
    }

    private static void AppendText(List<DocumentRun> runs, string? text, InlineStyle style)
    {
        if (string.IsNullOrEmpty(text))
            return;
        // Collapse HTML whitespace (incl. NBSP runs from source formatting) to single spaces.
        string collapsed = CollapseWhitespace(text);
        if (collapsed.Length == 0)
            return;
        if (runs.Count > 0)
        {
            DocumentRun last = runs[^1];
            if (last.Bold == style.Bold && last.Italic == style.Italic && last.Underline == style.Underline)
            {
                runs[^1] = last with { Text = last.Text + collapsed };
                return;
            }
        }
        runs.Add(new DocumentRun(collapsed, style.Bold, style.Italic, style.Underline));
    }

    private static void FlushParagraph(DocumentModel model, List<DocumentRun> inlineBuffer)
    {
        if (inlineBuffer.Count == 0)
            return;
        List<DocumentRun> runs = TrimRuns(inlineBuffer);
        inlineBuffer.Clear();
        if (!DocumentRuns.IsBlank(runs))
            model.Blocks.Add(new ParagraphBlock(runs));
    }

    private static List<DocumentRun> TrimRuns(List<DocumentRun> runs)
    {
        var result = new List<DocumentRun>(runs);
        while (result.Count > 0)
        {
            string trimmed = result[0].Text.TrimStart(' ', '\n');
            if (trimmed.Length > 0)
            {
                result[0] = result[0] with { Text = trimmed };
                break;
            }
            result.RemoveAt(0);
        }
        while (result.Count > 0)
        {
            string trimmed = result[^1].Text.TrimEnd(' ', '\n');
            if (trimmed.Length > 0)
            {
                result[^1] = result[^1] with { Text = trimmed };
                break;
            }
            result.RemoveAt(result.Count - 1);
        }
        return result;
    }

    internal static string Normalize(string? text) =>
        text is null ? string.Empty : CollapseWhitespace(text).Trim();

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(c);
        }
        // Preserve a single trailing space so adjacent inline elements stay separated;
        // block-level TrimRuns removes it at the edges.
        if (pendingSpace)
            sb.Append(' ');
        return sb.ToString();
    }
}
