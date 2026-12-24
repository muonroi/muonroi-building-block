using System.Xml;
using Muonroi.Pdf.Export;

namespace Muonroi.Pdf.Internal.Export;

/// <summary>
/// Writes the document model as an .xlsx workbook (SpreadsheetML) using BCL only.
/// Blocks flow top-to-bottom on one sheet; tables keep header/data/total rows,
/// merged cells, typed numbers and SUM total formulas.
/// </summary>
internal static class XlsxExporter
{
    private const string HeaderFill = "334155";
    private const string FooterFill = "E2E8F0";
    private const string BandedFill = "F1F5F9";

    private sealed record SheetCell(
        int Column, int Style, IReadOnlyList<DocumentRun>? Runs,
        CellNumber? Number, string? Formula);

    private sealed record SheetRow(int Number, double? Height, List<SheetCell> Cells);

    internal static void Write(DocumentModel model, DocumentExportOptions options, Stream destination)
    {
        string sheetName = SanitizeSheetName(options.SheetName ?? options.Title ?? model.Title);
        var styles = new XlsxStyleRegistry();
        var rows = new List<SheetRow>();
        var merges = new List<string>();

        int columnCount = Math.Max(1, model.Blocks.OfType<TableBlock>()
            .Select(t => TableGrid.Place(t.AllRows.ToList()).ColumnCount)
            .DefaultIfEmpty(1).Max());
        double[] widths = ComputeColumnWidths(model, columnCount);
        double totalWidth = widths.Sum();

        int cursor = 1;
        int? freezeRow = null;
        string? autoFilterRef = null;
        (int From, int To)? printTitles = null;
        int orderedIndex = 0;

        foreach (DocumentBlock block in model.Blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    orderedIndex = 0;
                    double size = heading.Level switch { 1 => 16, 2 => 14, 3 => 12, _ => 11 };
                    int headingStyle = styles.Xf(
                        font: styles.Font(size, bold: true, color: "1E293B"), wrap: true);
                    rows.Add(TextRow(cursor, heading.Runs, headingStyle, columnCount, totalWidth));
                    AddMerge(merges, cursor, columnCount);
                    cursor += 2; // blank row after heading
                    break;

                case ParagraphBlock paragraph:
                    IReadOnlyList<DocumentRun> runs = paragraph.Runs;
                    if (paragraph.IsListItem)
                    {
                        string prefix = paragraph.OrderedList ? $"{++orderedIndex}. " : "• ";
                        runs = new[] { new DocumentRun(prefix) }.Concat(runs).ToList();
                    }
                    else
                    {
                        orderedIndex = 0;
                    }
                    int paraStyle = styles.Xf(wrap: true);
                    rows.Add(TextRow(cursor, runs, paraStyle, columnCount, totalWidth));
                    AddMerge(merges, cursor, columnCount);
                    cursor++;
                    break;

                case TableBlock table:
                    orderedIndex = 0;
                    cursor = WriteTable(table, options, styles, rows, merges, widths,
                        cursor, ref freezeRow, ref autoFilterRef, ref printTitles);
                    cursor++; // blank row after table
                    break;
            }
        }

        if (rows.Count == 0)
            rows.Add(new SheetRow(1, null, new List<SheetCell>()));

        using var package = new OpenXmlPackage(destination);
        package.WriteContentTypes(new[]
        {
            ("/xl/workbook.xml",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"),
            ("/xl/worksheets/sheet1.xml",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"),
            ("/xl/styles.xml",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"),
            ("/docProps/core.xml", "application/vnd.openxmlformats-package.core-properties+xml"),
            ("/docProps/app.xml",
                "application/vnd.openxmlformats-officedocument.extended-properties+xml"),
        });
        package.WriteRelationships("_rels/.rels", new[]
        {
            ("rId1", OpenXmlPackage.OfficeRelsNs + "/officeDocument", "xl/workbook.xml"),
            ("rId2", OpenXmlPackage.PackageRelsNs + "/metadata/core-properties", "docProps/core.xml"),
            ("rId3", OpenXmlPackage.OfficeRelsNs + "/extended-properties", "docProps/app.xml"),
        });
        package.WriteRelationships("xl/_rels/workbook.xml.rels", new[]
        {
            ("rId1", OpenXmlPackage.OfficeRelsNs + "/worksheet", "worksheets/sheet1.xml"),
            ("rId2", OpenXmlPackage.OfficeRelsNs + "/styles", "styles.xml"),
        });
        package.WritePart("xl/workbook.xml", w => WriteWorkbook(w, sheetName, printTitles));
        package.WritePart("xl/styles.xml", styles.WriteTo);
        package.WritePart("xl/worksheets/sheet1.xml",
            w => WriteSheet(w, rows, merges, widths, freezeRow, autoFilterRef));
        package.WriteCoreProperties(options.Title ?? model.Title);
        package.WriteAppProperties("Muonroi");
    }

    private static int WriteTable(
        TableBlock table, DocumentExportOptions options, XlsxStyleRegistry styles,
        List<SheetRow> rows, List<string> merges, double[] widths, int cursor,
        ref int? freezeRow, ref string? autoFilterRef, ref (int From, int To)? printTitles)
    {
        int columnCount = widths.Length;
        if (table.Caption is not null)
        {
            int captionStyle = styles.Xf(font: styles.Font(12, bold: true, color: "1E293B"), wrap: true);
            rows.Add(TextRow(cursor, table.Caption, captionStyle, columnCount, widths.Sum()));
            AddMerge(merges, cursor, columnCount);
            cursor++;
        }

        var allRows = table.AllRows.ToList();
        TableGrid grid = TableGrid.Place(allRows);
        int headerCount = table.HeaderRows.Count;
        int dataCount = table.DataRows.Count;
        int firstRow = cursor;

        // Report tables mark row kinds (data-mr-row): group/subtotal rows are
        // already aggregates, so the grand-total SUM must cover detail rows
        // only — summing the whole body would double-count every subtotal
        // (and triple-count nested ones). Ordinary tables keep the legacy
        // whole-body SUM.
        bool hasRowKinds = table.DataRows.Any(row => row.Any(c => c.RowKind is not null));
        bool IsDetailRow(int dataIndex) =>
            !hasRowKinds || table.DataRows[dataIndex].Any(c => c.RowKind == "detail");

        // Numeric columns among (detail) data rows, for SUM total formulas.
        var numericColumns = new HashSet<int>();
        if (options.DetectNumbers)
        {
            for (int r = headerCount; r < headerCount + dataCount; r++)
            {
                if (!IsDetailRow(r - headerCount)) continue;
                foreach (PlacedCell placed in grid.Rows[r])
                {
                    if (CellValueParser.TryParse(placed.Cell.Text, out _))
                        numericColumns.Add(placed.Column);
                }
            }
        }

        // SUM over the contiguous detail-row ranges of one column.
        string DetailSumFormula(int column)
        {
            string letter = ColumnLetter(column);
            var ranges = new List<string>();
            int runStart = -1;
            for (int d = 0; d <= dataCount; d++)
            {
                bool detail = d < dataCount && IsDetailRow(d);
                if (detail && runStart < 0) runStart = d;
                if (!detail && runStart >= 0)
                {
                    int from = firstRow + headerCount + runStart;
                    int to = firstRow + headerCount + d - 1;
                    ranges.Add(from == to ? $"{letter}{from}" : $"{letter}{from}:{letter}{to}");
                    runStart = -1;
                }
            }
            return ranges.Count == 0
                ? $"SUM({letter}{firstRow + headerCount}:{letter}{firstRow + headerCount + dataCount - 1})"
                : $"SUM({string.Join(",", ranges)})";
        }

        for (int r = 0; r < allRows.Count; r++)
        {
            int excelRow = firstRow + r;
            bool isHeader = r < headerCount;
            bool isFooter = r >= headerCount + dataCount;
            var cells = new List<SheetCell>();
            double height = 15;

            foreach (PlacedCell placed in grid.Rows[r])
            {
                DocumentCell cell = placed.Cell;
                if (cell.ColSpan > 1 || cell.RowSpan > 1)
                {
                    merges.Add(
                        $"{ColumnLetter(placed.Column)}{excelRow}:" +
                        $"{ColumnLetter(placed.Column + cell.ColSpan - 1)}{excelRow + cell.RowSpan - 1}");
                }

                CellNumber? number = null;
                string? formula = null;
                if (!isHeader && options.DetectNumbers &&
                    CellValueParser.TryParse(cell.Text, out CellNumber parsed))
                {
                    number = parsed;
                    if (isFooter && options.TotalsAsFormulas && dataCount > 0 &&
                        cell.ColSpan == 1 && numericColumns.Contains(placed.Column))
                    {
                        formula = DetailSumFormula(placed.Column);
                    }
                }

                int style = CellStyle(styles, cell, isHeader, isFooter,
                    banded: !isHeader && !isFooter && (r - headerCount) % 2 == 1, number);
                cells.Add(new SheetCell(placed.Column, style,
                    number is null ? cell.Runs : null, number, formula));

                double cellWidth = widths.Skip(placed.Column).Take(cell.ColSpan).Sum();
                height = Math.Max(height, EstimateHeight(cell.Text, cellWidth));
            }

            // Styled empty cells for grid slots not covered by an anchor cell,
            // so borders/fills render across the full table width.
            var covered = new HashSet<int>();
            foreach (PlacedCell placed in grid.Rows[r])
                for (int c = placed.Column; c < placed.Column + placed.Cell.ColSpan; c++)
                    covered.Add(c);
            for (int c = 0; c < grid.ColumnCount; c++)
            {
                if (!covered.Contains(c))
                {
                    int emptyStyle = CellStyle(styles, new DocumentCell(Array.Empty<DocumentRun>()),
                        isHeader, isFooter,
                        banded: !isHeader && !isFooter && (r - headerCount) % 2 == 1, null);
                    cells.Add(new SheetCell(c, emptyStyle, null, null, null));
                }
            }

            rows.Add(new SheetRow(excelRow, height > 15 ? height : null,
                cells.OrderBy(c => c.Column).ToList()));
        }

        if (headerCount > 0 && freezeRow is null)
        {
            if (options.RepeatHeaderRows)
            {
                freezeRow = firstRow + headerCount;
                printTitles = (firstRow, firstRow + headerCount - 1);
            }
            if (dataCount > 0)
            {
                autoFilterRef =
                    $"A{firstRow + headerCount - 1}:{ColumnLetter(grid.ColumnCount - 1)}{firstRow + headerCount + dataCount - 1}";
            }
        }

        return firstRow + allRows.Count;
    }

    private static int CellStyle(
        XlsxStyleRegistry styles, DocumentCell cell, bool isHeader, bool isFooter,
        bool banded, CellNumber? number)
    {
        int font = isHeader
            ? styles.Font(bold: true, color: "FFFFFF")
            : styles.Font(bold: isFooter);
        int fill = isHeader ? styles.Fill(HeaderFill)
            : isFooter ? styles.Fill(FooterFill)
            : banded ? styles.Fill(BandedFill)
            : 0;
        int numFmt = number is null ? 0 : styles.NumFmt(NumberFormat(number));
        string? hAlign = cell.Align ?? (isHeader ? "center" : null);
        if (hAlign == "justify")
            hAlign = "justify";
        return styles.Xf(font, fill, border: true, numFmt, hAlign, wrap: number is null);
    }

    private static string NumberFormat(CellNumber number) => number.Kind switch
    {
        CellNumberKind.Percent => "#,##0.00%",
        CellNumberKind.Currency when number.CurrencySymbol is "₫" or "đ" or "VND" or "VNĐ" =>
            "#,##0\" ₫\";-#,##0\" ₫\"",
        CellNumberKind.Currency => $"#,##0.00\" {number.CurrencySymbol}\";-#,##0.00\" {number.CurrencySymbol}\"",
        _ => "#,##0.##;-#,##0.##",
    };

    private static SheetRow TextRow(
        int rowNumber, IReadOnlyList<DocumentRun> runs, int style, int columnCount, double totalWidth)
    {
        double height = EstimateHeight(DocumentRuns.PlainText(runs), totalWidth);
        return new SheetRow(rowNumber, height > 15 ? height : null,
            new List<SheetCell> { new(0, style, runs, null, null) });
    }

    private static void AddMerge(List<string> merges, int row, int columnCount)
    {
        if (columnCount > 1)
            merges.Add($"A{row}:{ColumnLetter(columnCount - 1)}{row}");
    }

    private static double EstimateHeight(string text, double widthChars)
    {
        if (text.Length == 0 || widthChars <= 0)
            return 15;
        int lines = 0;
        foreach (string segment in text.Split('\n'))
            lines += Math.Max(1, (int)Math.Ceiling(segment.Length / Math.Max(4, widthChars - 1)));
        return Math.Min(409, lines * 15.0);
    }

    private static double[] ComputeColumnWidths(DocumentModel model, int columnCount)
    {
        var widths = new double[columnCount];
        Array.Fill(widths, 12.0);
        bool hasTable = false;
        foreach (TableBlock table in model.Blocks.OfType<TableBlock>())
        {
            hasTable = true;
            TableGrid grid = TableGrid.Place(table.AllRows.ToList());
            foreach (IReadOnlyList<PlacedCell> row in grid.Rows)
            {
                foreach (PlacedCell placed in row)
                {
                    int longestLine = placed.Cell.Text.Split('\n').Max(l => l.Length);
                    double perColumn = (double)longestLine / placed.Cell.ColSpan + 2;
                    for (int c = placed.Column; c < placed.Column + placed.Cell.ColSpan && c < columnCount; c++)
                        widths[c] = Math.Max(widths[c], Math.Min(48, perColumn));
                }
            }
        }
        if (!hasTable)
            widths[0] = 110;
        return widths;
    }

    private static void WriteWorkbook(XmlWriter w, string sheetName, (int From, int To)? printTitles)
    {
        string ns = OpenXmlPackage.SpreadsheetNs;
        w.WriteStartElement("workbook", ns);
        w.WriteAttributeString("xmlns", "r", null, OpenXmlPackage.OfficeRelsNs);
        w.WriteStartElement("sheets", ns);
        w.WriteStartElement("sheet", ns);
        w.WriteAttributeString("name", sheetName);
        w.WriteAttributeString("sheetId", "1");
        w.WriteAttributeString("r", "id", OpenXmlPackage.OfficeRelsNs, "rId1");
        w.WriteEndElement();
        w.WriteEndElement();
        if (printTitles is { } titles)
        {
            w.WriteStartElement("definedNames", ns);
            w.WriteStartElement("definedName", ns);
            w.WriteAttributeString("name", "_xlnm.Print_Titles");
            w.WriteAttributeString("localSheetId", "0");
            string escaped = sheetName.Replace("'", "''");
            w.WriteString($"'{escaped}'!${titles.From}:${titles.To}");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteStartElement("calcPr", ns);
        w.WriteAttributeString("fullCalcOnLoad", "1");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteSheet(
        XmlWriter w, List<SheetRow> rows, List<string> merges, double[] widths,
        int? freezeRow, string? autoFilterRef)
    {
        string ns = OpenXmlPackage.SpreadsheetNs;
        int lastRow = rows.Max(r => r.Number);
        w.WriteStartElement("worksheet", ns);

        w.WriteStartElement("sheetPr", ns);
        w.WriteStartElement("pageSetUpPr", ns);
        w.WriteAttributeString("fitToPage", "1");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("dimension", ns);
        w.WriteAttributeString("ref", $"A1:{ColumnLetter(widths.Length - 1)}{lastRow}");
        w.WriteEndElement();

        w.WriteStartElement("sheetViews", ns);
        w.WriteStartElement("sheetView", ns);
        w.WriteAttributeString("workbookViewId", "0");
        if (freezeRow is { } freeze && freeze > 1)
        {
            w.WriteStartElement("pane", ns);
            w.WriteAttributeString("ySplit", (freeze - 1).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("topLeftCell", $"A{freeze}");
            w.WriteAttributeString("activePane", "bottomLeft");
            w.WriteAttributeString("state", "frozen");
            w.WriteEndElement();
            w.WriteStartElement("selection", ns);
            w.WriteAttributeString("pane", "bottomLeft");
            w.WriteAttributeString("activeCell", $"A{freeze}");
            w.WriteAttributeString("sqref", $"A{freeze}");
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("sheetFormatPr", ns);
        w.WriteAttributeString("defaultRowHeight", "15");
        w.WriteEndElement();

        w.WriteStartElement("cols", ns);
        for (int i = 0; i < widths.Length; i++)
        {
            w.WriteStartElement("col", ns);
            w.WriteAttributeString("min", (i + 1).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("max", (i + 1).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("width", widths[i].ToString("0.##", CultureInfo.InvariantCulture));
            w.WriteAttributeString("customWidth", "1");
            w.WriteEndElement();
        }
        w.WriteEndElement();

        w.WriteStartElement("sheetData", ns);
        foreach (SheetRow row in rows)
        {
            w.WriteStartElement("row", ns);
            w.WriteAttributeString("r", row.Number.ToString(CultureInfo.InvariantCulture));
            if (row.Height is { } height)
            {
                w.WriteAttributeString("ht", height.ToString("0.##", CultureInfo.InvariantCulture));
                w.WriteAttributeString("customHeight", "1");
            }
            foreach (SheetCell cell in row.Cells)
                WriteCell(w, ns, row.Number, cell);
            w.WriteEndElement();
        }
        w.WriteEndElement();

        if (autoFilterRef is not null)
        {
            w.WriteStartElement("autoFilter", ns);
            w.WriteAttributeString("ref", autoFilterRef);
            w.WriteEndElement();
        }

        if (merges.Count > 0)
        {
            w.WriteStartElement("mergeCells", ns);
            w.WriteAttributeString("count", merges.Count.ToString(CultureInfo.InvariantCulture));
            foreach (string merge in merges)
            {
                w.WriteStartElement("mergeCell", ns);
                w.WriteAttributeString("ref", merge);
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }

        w.WriteStartElement("printOptions", ns);
        w.WriteAttributeString("horizontalCentered", "1");
        w.WriteEndElement();

        w.WriteStartElement("pageMargins", ns);
        w.WriteAttributeString("left", "0.4");
        w.WriteAttributeString("right", "0.4");
        w.WriteAttributeString("top", "0.5");
        w.WriteAttributeString("bottom", "0.5");
        w.WriteAttributeString("header", "0.3");
        w.WriteAttributeString("footer", "0.3");
        w.WriteEndElement();

        w.WriteStartElement("pageSetup", ns);
        w.WriteAttributeString("paperSize", "9"); // A4
        w.WriteAttributeString("orientation", widths.Length > 6 ? "landscape" : "portrait");
        w.WriteAttributeString("fitToWidth", "1");
        w.WriteAttributeString("fitToHeight", "0"); // as many pages tall as needed
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteCell(XmlWriter w, string ns, int rowNumber, SheetCell cell)
    {
        w.WriteStartElement("c", ns);
        w.WriteAttributeString("r", $"{ColumnLetter(cell.Column)}{rowNumber}");
        if (cell.Style != 0)
            w.WriteAttributeString("s", cell.Style.ToString(CultureInfo.InvariantCulture));

        if (cell.Number is { } number)
        {
            if (cell.Formula is not null)
                w.WriteElementString("f", ns, cell.Formula);
            w.WriteElementString("v", ns,
                number.Value.ToString(CultureInfo.InvariantCulture));
        }
        else if (cell.Runs is { Count: > 0 } runs && !DocumentRuns.IsBlank(runs))
        {
            w.WriteAttributeString("t", "inlineStr");
            w.WriteStartElement("is", ns);
            foreach (DocumentRun run in runs)
            {
                if (run.Text.Length == 0)
                    continue;
                w.WriteStartElement("r", ns);
                if (run.Bold || run.Italic || run.Underline)
                {
                    w.WriteStartElement("rPr", ns);
                    if (run.Bold)
                        w.WriteElementString("b", ns, string.Empty);
                    if (run.Italic)
                        w.WriteElementString("i", ns, string.Empty);
                    if (run.Underline)
                        w.WriteElementString("u", ns, string.Empty);
                    w.WriteEndElement();
                }
                w.WriteStartElement("t", ns);
                w.WriteAttributeString("xml", "space", null, "preserve");
                w.WriteString(run.Text);
                w.WriteEndElement();
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    internal static string ColumnLetter(int column)
    {
        var sb = new StringBuilder();
        int value = column + 1;
        while (value > 0)
        {
            int remainder = (value - 1) % 26;
            sb.Insert(0, (char)('A' + remainder));
            value = (value - 1) / 26;
        }
        return sb.ToString();
    }

    internal static string SanitizeSheetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Sheet1";
        var sb = new StringBuilder();
        foreach (char c in name.Trim())
            sb.Append(c is '[' or ']' or ':' or '*' or '?' or '/' or '\\' ? ' ' : c);
        string cleaned = sb.ToString().Trim(' ', '\'');
        if (cleaned.Length == 0)
            return "Sheet1";
        return cleaned.Length <= 31 ? cleaned : cleaned[..31].TrimEnd();
    }
}
