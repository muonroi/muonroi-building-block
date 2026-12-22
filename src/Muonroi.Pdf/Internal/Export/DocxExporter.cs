using System.Xml;
using Muonroi.Pdf.Export;

namespace Muonroi.Pdf.Internal.Export;

/// <summary>
/// Writes the document model as a .docx file (WordprocessingML) using BCL only.
/// Headings map to Word heading styles, lists to real numbering, and tables keep
/// repeating header rows so long tables break across pages cleanly.
/// </summary>
internal static class DocxExporter
{
    private const string HeaderFill = "334155";
    private const string FooterFill = "E2E8F0";
    private const string BandedFill = "F1F5F9";
    private const string BorderColor = "B6C2CF";
    private const int PageWidthTwips = 11906;   // A4
    private const int PageHeightTwips = 16838;  // A4
    private const int MarginTwips = 1134;       // 2 cm

    internal static void Write(DocumentModel model, DocumentExportOptions options, Stream destination)
    {
        using var package = new OpenXmlPackage(destination);
        package.WriteContentTypes(new[]
        {
            ("/word/document.xml",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"),
            ("/word/styles.xml",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"),
            ("/word/numbering.xml",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml"),
            ("/docProps/core.xml", "application/vnd.openxmlformats-package.core-properties+xml"),
            ("/docProps/app.xml",
                "application/vnd.openxmlformats-officedocument.extended-properties+xml"),
        });
        package.WriteRelationships("_rels/.rels", new[]
        {
            ("rId1", OpenXmlPackage.OfficeRelsNs + "/officeDocument", "word/document.xml"),
            ("rId2", OpenXmlPackage.PackageRelsNs + "/metadata/core-properties", "docProps/core.xml"),
            ("rId3", OpenXmlPackage.OfficeRelsNs + "/extended-properties", "docProps/app.xml"),
        });
        package.WriteRelationships("word/_rels/document.xml.rels", new[]
        {
            ("rId1", OpenXmlPackage.OfficeRelsNs + "/styles", "styles.xml"),
            ("rId2", OpenXmlPackage.OfficeRelsNs + "/numbering", "numbering.xml"),
        });
        package.WritePart("word/document.xml", w => WriteDocument(w, model, options));
        package.WritePart("word/styles.xml", w => WriteStyles(w, options));
        package.WritePart("word/numbering.xml", WriteNumbering);
        package.WriteCoreProperties(options.Title ?? model.Title);
        package.WriteAppProperties("Muonroi");
    }

    private static void WriteDocument(XmlWriter w, DocumentModel model, DocumentExportOptions options)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "document", ns);
        w.WriteStartElement("w", "body", ns);

        foreach (DocumentBlock block in model.Blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    WriteParagraph(w, heading.Runs, $"Heading{heading.Level}", options);
                    break;
                case ParagraphBlock paragraph:
                    WriteParagraph(w, paragraph.Runs,
                        paragraph.IsListItem ? "ListParagraph" : null, options,
                        listNumId: paragraph.IsListItem ? (paragraph.OrderedList ? 2 : 1) : null);
                    break;
                case TableBlock table:
                    if (table.Caption is not null)
                        WriteParagraph(w, table.Caption, "Caption", options);
                    WriteTable(w, table, options);
                    // Word requires a paragraph after a table at document end / between tables.
                    WriteParagraph(w, Array.Empty<DocumentRun>(), null, options);
                    break;
            }
        }

        // Section properties: A4 portrait, 2 cm margins.
        w.WriteStartElement("w", "sectPr", ns);
        w.WriteStartElement("w", "pgSz", ns);
        w.WriteAttributeString("w", "w", ns, PageWidthTwips.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w", "h", ns, PageHeightTwips.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteStartElement("w", "pgMar", ns);
        foreach (string side in new[] { "top", "right", "bottom", "left" })
            w.WriteAttributeString("w", side, ns, MarginTwips.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w", "header", ns, "708");
        w.WriteAttributeString("w", "footer", ns, "708");
        w.WriteAttributeString("w", "gutter", ns, "0");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement(); // body
        w.WriteEndElement(); // document
    }

    private static void WriteTable(XmlWriter w, TableBlock table, DocumentExportOptions options)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        var allRows = table.AllRows.ToList();
        TableGrid grid = TableGrid.Place(allRows);
        int headerCount = table.HeaderRows.Count;
        int dataCount = table.DataRows.Count;
        int usableWidth = PageWidthTwips - 2 * MarginTwips;
        int columnWidth = usableWidth / grid.ColumnCount;

        // Slots covered by a rowspan anchor above (need vMerge-continue cells)
        // vs. covered by colspan (no cell element at all).
        var vMergeSlots = new HashSet<(int Row, int Column)>();
        var spanSlots = new HashSet<(int Row, int Column)>();
        foreach (IReadOnlyList<PlacedCell> row in grid.Rows)
        {
            foreach (PlacedCell placed in row)
            {
                for (int dr = 0; dr < placed.Cell.RowSpan; dr++)
                {
                    for (int dc = 0; dc < placed.Cell.ColSpan; dc++)
                    {
                        if (dr == 0 && dc == 0)
                            continue;
                        if (dr > 0 && dc == 0)
                            vMergeSlots.Add((placed.Row + dr, placed.Column));
                        else
                            spanSlots.Add((placed.Row + dr, placed.Column + dc));
                    }
                }
            }
        }

        w.WriteStartElement("w", "tbl", ns);
        w.WriteStartElement("w", "tblPr", ns);
        w.WriteStartElement("w", "tblW", ns);
        w.WriteAttributeString("w", "w", ns, "0");
        w.WriteAttributeString("w", "type", ns, "auto");
        w.WriteEndElement();
        w.WriteStartElement("w", "jc", ns);
        w.WriteAttributeString("w", "val", ns, "center");
        w.WriteEndElement();
        w.WriteStartElement("w", "tblBorders", ns);
        foreach (string edge in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
        {
            w.WriteStartElement("w", edge, ns);
            w.WriteAttributeString("w", "val", ns, "single");
            w.WriteAttributeString("w", "sz", ns, "4");
            w.WriteAttributeString("w", "space", ns, "0");
            w.WriteAttributeString("w", "color", ns, BorderColor);
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("w", "tblCellMar", ns);
        foreach ((string side, int value) in new[] { ("top", 40), ("left", 100), ("bottom", 40), ("right", 100) })
        {
            w.WriteStartElement("w", side, ns);
            w.WriteAttributeString("w", "w", ns, value.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("w", "type", ns, "dxa");
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("w", "tblLayout", ns);
        w.WriteAttributeString("w", "type", ns, "autofit");
        w.WriteEndElement();
        w.WriteEndElement(); // tblPr

        w.WriteStartElement("w", "tblGrid", ns);
        for (int c = 0; c < grid.ColumnCount; c++)
        {
            w.WriteStartElement("w", "gridCol", ns);
            w.WriteAttributeString("w", "w", ns, columnWidth.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement();

        for (int r = 0; r < allRows.Count; r++)
        {
            bool isHeader = r < headerCount;
            bool isFooter = r >= headerCount + dataCount;
            var anchors = grid.Rows[r].ToDictionary(p => p.Column);

            w.WriteStartElement("w", "tr", ns);
            if (isHeader && options.RepeatHeaderRows)
            {
                // Repeat header on every page; rows remain free to break across
                // pages (no cantSplit), so long cell text wraps and flows.
                w.WriteStartElement("w", "trPr", ns);
                w.WriteStartElement("w", "tblHeader", ns);
                w.WriteAttributeString("w", "val", ns, "true");
                w.WriteEndElement();
                w.WriteEndElement();
            }

            for (int c = 0; c < grid.ColumnCount; c++)
            {
                if (spanSlots.Contains((r, c)))
                    continue;
                if (vMergeSlots.Contains((r, c)))
                {
                    WriteCell(w, null, columnWidth, isHeader, isFooter, banded: false,
                        options, vMergeContinue: true);
                    continue;
                }
                DocumentCell cell = anchors.TryGetValue(c, out PlacedCell? placed)
                    ? placed.Cell
                    : new DocumentCell(Array.Empty<DocumentRun>());
                bool banded = !isHeader && !isFooter && (r - headerCount) % 2 == 1;
                WriteCell(w, cell, columnWidth * cell.ColSpan, isHeader, isFooter, banded, options);
            }
            w.WriteEndElement(); // tr
        }

        w.WriteEndElement(); // tbl
    }

    private static void WriteCell(
        XmlWriter w, DocumentCell? cell, int widthTwips, bool isHeader, bool isFooter,
        bool banded, DocumentExportOptions options, bool vMergeContinue = false)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "tc", ns);
        w.WriteStartElement("w", "tcPr", ns);
        w.WriteStartElement("w", "tcW", ns);
        w.WriteAttributeString("w", "w", ns, widthTwips.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w", "type", ns, "dxa");
        w.WriteEndElement();
        if (cell is { ColSpan: > 1 })
        {
            w.WriteStartElement("w", "gridSpan", ns);
            w.WriteAttributeString("w", "val", ns, cell.ColSpan.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        if (vMergeContinue)
        {
            w.WriteStartElement("w", "vMerge", ns); // no val = continue
            w.WriteEndElement();
        }
        else if (cell is { RowSpan: > 1 })
        {
            w.WriteStartElement("w", "vMerge", ns);
            w.WriteAttributeString("w", "val", ns, "restart");
            w.WriteEndElement();
        }
        string? fill = isHeader ? HeaderFill : isFooter ? FooterFill : banded ? BandedFill : null;
        if (fill is not null)
        {
            w.WriteStartElement("w", "shd", ns);
            w.WriteAttributeString("w", "val", ns, "clear");
            w.WriteAttributeString("w", "color", ns, "auto");
            w.WriteAttributeString("w", "fill", ns, fill);
            w.WriteEndElement();
        }
        w.WriteStartElement("w", "vAlign", ns);
        w.WriteAttributeString("w", "val", ns, "center");
        w.WriteEndElement();
        w.WriteEndElement(); // tcPr

        IReadOnlyList<DocumentRun> runs = cell?.Runs ?? Array.Empty<DocumentRun>();
        if (isHeader || isFooter)
            runs = runs.Select(run => run with { Bold = true }).ToList();
        WriteParagraph(w, runs, null, options,
            align: cell?.Align ?? (isHeader ? "center" : null),
            runColor: isHeader ? "FFFFFF" : null,
            inTableCell: true);
        w.WriteEndElement(); // tc
    }

    private static void WriteParagraph(
        XmlWriter w, IReadOnlyList<DocumentRun> runs, string? styleId,
        DocumentExportOptions options, int? listNumId = null, string? align = null,
        string? runColor = null, bool inTableCell = false)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "p", ns);
        if (styleId is not null || listNumId is not null || align is not null || inTableCell)
        {
            w.WriteStartElement("w", "pPr", ns);
            if (styleId is not null)
            {
                w.WriteStartElement("w", "pStyle", ns);
                w.WriteAttributeString("w", "val", ns, styleId);
                w.WriteEndElement();
            }
            if (listNumId is { } numId)
            {
                w.WriteStartElement("w", "numPr", ns);
                w.WriteStartElement("w", "ilvl", ns);
                w.WriteAttributeString("w", "val", ns, "0");
                w.WriteEndElement();
                w.WriteStartElement("w", "numId", ns);
                w.WriteAttributeString("w", "val", ns, numId.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
            }
            if (inTableCell)
            {
                // Tight cell paragraphs; widow control keeps wrapped text tidy
                // when a row flows over a page break.
                w.WriteStartElement("w", "widowControl", ns);
                w.WriteEndElement();
                w.WriteStartElement("w", "spacing", ns);
                w.WriteAttributeString("w", "after", ns, "0");
                w.WriteAttributeString("w", "line", ns, "276");
                w.WriteAttributeString("w", "lineRule", ns, "auto");
                w.WriteEndElement();
            }
            if (align is not null)
            {
                w.WriteStartElement("w", "jc", ns);
                w.WriteAttributeString("w", "val", ns, align == "justify" ? "both" : align);
                w.WriteEndElement();
            }
            w.WriteEndElement(); // pPr
        }

        foreach (DocumentRun run in runs)
            WriteRun(w, run, options, runColor);
        w.WriteEndElement(); // p
    }

    private static void WriteRun(
        XmlWriter w, DocumentRun run, DocumentExportOptions options, string? color)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        string[] segments = run.Text.Split('\n');
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0)
            {
                w.WriteStartElement("w", "r", ns);
                w.WriteStartElement("w", "br", ns);
                w.WriteEndElement();
                w.WriteEndElement();
            }
            if (segments[i].Length == 0)
                continue;
            w.WriteStartElement("w", "r", ns);
            w.WriteStartElement("w", "rPr", ns);
            if (run.Bold)
                w.WriteElementString("w", "b", ns, string.Empty);
            if (run.Italic)
                w.WriteElementString("w", "i", ns, string.Empty);
            if (color is not null)
            {
                w.WriteStartElement("w", "color", ns);
                w.WriteAttributeString("w", "val", ns, color);
                w.WriteEndElement();
            }
            if (run.Underline)
            {
                w.WriteStartElement("w", "u", ns);
                w.WriteAttributeString("w", "val", ns, "single");
                w.WriteEndElement();
            }
            w.WriteStartElement("w", "lang", ns);
            w.WriteAttributeString("w", "val", ns, options.Language);
            w.WriteEndElement();
            w.WriteEndElement(); // rPr
            w.WriteStartElement("w", "t", ns);
            w.WriteAttributeString("xml", "space", null, "preserve");
            w.WriteString(segments[i]);
            w.WriteEndElement();
            w.WriteEndElement(); // r
        }
    }

    private static void WriteStyles(XmlWriter w, DocumentExportOptions options)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "styles", ns);

        w.WriteStartElement("w", "docDefaults", ns);
        w.WriteStartElement("w", "rPrDefault", ns);
        w.WriteStartElement("w", "rPr", ns);
        w.WriteStartElement("w", "rFonts", ns);
        foreach (string attr in new[] { "ascii", "hAnsi", "eastAsia", "cs" })
            w.WriteAttributeString("w", attr, ns, "Calibri"); // full Vietnamese diacritics
        w.WriteEndElement();
        w.WriteStartElement("w", "sz", ns);
        w.WriteAttributeString("w", "val", ns, "22"); // 11 pt
        w.WriteEndElement();
        w.WriteStartElement("w", "lang", ns);
        w.WriteAttributeString("w", "val", ns, options.Language);
        w.WriteAttributeString("w", "eastAsia", ns, options.Language);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("w", "pPrDefault", ns);
        w.WriteStartElement("w", "pPr", ns);
        w.WriteStartElement("w", "spacing", ns);
        w.WriteAttributeString("w", "after", ns, "120");
        w.WriteAttributeString("w", "line", ns, "276");
        w.WriteAttributeString("w", "lineRule", ns, "auto");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // docDefaults

        WriteStyle(w, "Normal", "Normal", isDefault: true);
        (int Level, int HalfPoints)[] headings =
            { (1, 32), (2, 28), (3, 24), (4, 22), (5, 22), (6, 22) };
        foreach ((int level, int halfPoints) in headings)
        {
            WriteStyle(w, $"Heading{level}", $"heading {level}", basedOn: "Normal",
                configure: () =>
                {
                    w.WriteStartElement("w", "pPr", ns);
                    w.WriteStartElement("w", "keepNext", ns);
                    w.WriteEndElement();
                    w.WriteStartElement("w", "spacing", ns);
                    w.WriteAttributeString("w", "before", ns, level == 1 ? "360" : "240");
                    w.WriteAttributeString("w", "after", ns, "120");
                    w.WriteEndElement();
                    w.WriteStartElement("w", "outlineLvl", ns);
                    w.WriteAttributeString("w", "val", ns,
                        (level - 1).ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                    w.WriteEndElement();
                    w.WriteStartElement("w", "rPr", ns);
                    w.WriteElementString("w", "b", ns, string.Empty);
                    w.WriteStartElement("w", "color", ns);
                    w.WriteAttributeString("w", "val", ns, "1E293B");
                    w.WriteEndElement();
                    w.WriteStartElement("w", "sz", ns);
                    w.WriteAttributeString("w", "val", ns,
                        halfPoints.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                    w.WriteEndElement();
                });
        }
        WriteStyle(w, "Caption", "Caption", basedOn: "Normal", configure: () =>
        {
            w.WriteStartElement("w", "pPr", ns);
            w.WriteStartElement("w", "keepNext", ns);
            w.WriteEndElement();
            w.WriteStartElement("w", "spacing", ns);
            w.WriteAttributeString("w", "before", ns, "240");
            w.WriteAttributeString("w", "after", ns, "80");
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteStartElement("w", "rPr", ns);
            w.WriteElementString("w", "b", ns, string.Empty);
            w.WriteStartElement("w", "color", ns);
            w.WriteAttributeString("w", "val", ns, "1E293B");
            w.WriteEndElement();
            w.WriteStartElement("w", "sz", ns);
            w.WriteAttributeString("w", "val", ns, "24");
            w.WriteEndElement();
            w.WriteEndElement();
        });
        WriteStyle(w, "ListParagraph", "List Paragraph", basedOn: "Normal", configure: () =>
        {
            w.WriteStartElement("w", "pPr", ns);
            w.WriteStartElement("w", "ind", ns);
            w.WriteAttributeString("w", "left", ns, "720");
            w.WriteEndElement();
            w.WriteEndElement();
        });

        w.WriteEndElement(); // styles
    }

    private static void WriteStyle(
        XmlWriter w, string styleId, string name, bool isDefault = false,
        string? basedOn = null, Action? configure = null)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "style", ns);
        w.WriteAttributeString("w", "type", ns, "paragraph");
        if (isDefault)
            w.WriteAttributeString("w", "default", ns, "1");
        w.WriteAttributeString("w", "styleId", ns, styleId);
        w.WriteStartElement("w", "name", ns);
        w.WriteAttributeString("w", "val", ns, name);
        w.WriteEndElement();
        if (basedOn is not null)
        {
            w.WriteStartElement("w", "basedOn", ns);
            w.WriteAttributeString("w", "val", ns, basedOn);
            w.WriteEndElement();
        }
        configure?.Invoke();
        w.WriteEndElement();
    }

    private static void WriteNumbering(XmlWriter w)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "numbering", ns);
        WriteAbstractNum(w, 0, "bullet", "•");
        WriteAbstractNum(w, 1, "decimal", "%1.");
        WriteNum(w, 1, 0);
        WriteNum(w, 2, 1);
        w.WriteEndElement();
    }

    private static void WriteAbstractNum(XmlWriter w, int id, string format, string levelText)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "abstractNum", ns);
        w.WriteAttributeString("w", "abstractNumId", ns, id.ToString(CultureInfo.InvariantCulture));
        w.WriteStartElement("w", "lvl", ns);
        w.WriteAttributeString("w", "ilvl", ns, "0");
        w.WriteStartElement("w", "start", ns);
        w.WriteAttributeString("w", "val", ns, "1");
        w.WriteEndElement();
        w.WriteStartElement("w", "numFmt", ns);
        w.WriteAttributeString("w", "val", ns, format);
        w.WriteEndElement();
        w.WriteStartElement("w", "lvlText", ns);
        w.WriteAttributeString("w", "val", ns, levelText);
        w.WriteEndElement();
        w.WriteStartElement("w", "lvlJc", ns);
        w.WriteAttributeString("w", "val", ns, "left");
        w.WriteEndElement();
        w.WriteStartElement("w", "pPr", ns);
        w.WriteStartElement("w", "ind", ns);
        w.WriteAttributeString("w", "left", ns, "720");
        w.WriteAttributeString("w", "hanging", ns, "360");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // lvl
        w.WriteEndElement(); // abstractNum
    }

    private static void WriteNum(XmlWriter w, int numId, int abstractNumId)
    {
        string ns = OpenXmlPackage.WordprocessingNs;
        w.WriteStartElement("w", "num", ns);
        w.WriteAttributeString("w", "numId", ns, numId.ToString(CultureInfo.InvariantCulture));
        w.WriteStartElement("w", "abstractNumId", ns);
        w.WriteAttributeString("w", "val", ns, abstractNumId.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteEndElement();
    }
}
