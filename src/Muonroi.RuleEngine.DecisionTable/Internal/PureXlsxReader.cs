using System.IO.Compression;

namespace Muonroi.RuleEngine.DecisionTable.Internal;

internal sealed record XlsxSheet(string Name, IReadOnlyList<IReadOnlyList<string>> Rows);

internal static class PureXlsxReader
{
    private const string SharedStringsPath = "xl/sharedStrings.xml";
    private const string WorkbookPath = "xl/workbook.xml";
    private const string WorkbookRelsPath = "xl/_rels/workbook.xml.rels";
    private const string FallbackSheetPath = "xl/worksheets/sheet1.xml";

    internal static IReadOnlyList<XlsxSheet> ReadWorkbook(Stream stream)
    {
        MGuard.NotNull(stream);

        using ZipArchive archive = new(stream, ZipArchiveMode.Read, leaveOpen: true);
        IReadOnlyList<string> sharedStrings = ReadSharedStrings(archive);
        IReadOnlyList<(string Name, string EntryPath)> sheetDescriptors = ResolveSheetDescriptors(archive);

        List<XlsxSheet> sheets = new(sheetDescriptors.Count);
        foreach ((string name, string entryPath) in sheetDescriptors)
        {
            ZipArchiveEntry? sheetEntry = FindEntry(archive, entryPath);
            if (sheetEntry is null)
            {
                continue;
            }

            XDocument worksheetDoc = LoadXmlDocument(sheetEntry);
            IReadOnlyList<IReadOnlyList<string>> rows = ReadWorksheetRows(worksheetDoc, sharedStrings);
            sheets.Add(new XlsxSheet(name, rows));
        }

        return sheets;
    }

    private static IReadOnlyList<string> ReadSharedStrings(ZipArchive archive)
    {
        ZipArchiveEntry? entry = FindEntry(archive, SharedStringsPath);
        if (entry is null)
        {
            return [];
        }

        XDocument doc = LoadXmlDocument(entry);
        if (doc.Root is null)
        {
            return [];
        }

        List<string> sharedStrings = [];
        foreach (XElement si in doc.Root.Elements().Where(e => e.Name.LocalName == "si"))
        {
            sharedStrings.Add(ExtractTextNodes(si));
        }

        return sharedStrings;
    }

    private static IReadOnlyList<(string Name, string EntryPath)> ResolveSheetDescriptors(ZipArchive archive)
    {
        Dictionary<string, string> relationships = ReadWorkbookRelationships(archive);
        List<(string Name, string EntryPath)> sheets = [];

        ZipArchiveEntry? workbookEntry = FindEntry(archive, WorkbookPath);
        if (workbookEntry is not null)
        {
            XDocument workbookDoc = LoadXmlDocument(workbookEntry);
            if (workbookDoc.Root is not null)
            {
                int index = 1;
                foreach (XElement sheetElement in workbookDoc.Root.Descendants().Where(e => e.Name.LocalName == "sheet"))
                {
                    string name = sheetElement.Attribute("name")?.Value ?? $"Sheet{index}";
                    string? relId = sheetElement.Attributes()
                        .FirstOrDefault(a => a.Name.LocalName == "id")
                        ?.Value;

                    string entryPath = relId is not null && relationships.TryGetValue(relId, out string? target)
                        ? NormalizeWorksheetPath(target)
                        : $"xl/worksheets/sheet{index}.xml";

                    sheets.Add((name, entryPath));
                    index++;
                }
            }
        }

        if (sheets.Count == 0 && FindEntry(archive, FallbackSheetPath) is not null)
        {
            sheets.Add(("Sheet1", FallbackSheetPath));
        }

        return sheets;
    }

    private static Dictionary<string, string> ReadWorkbookRelationships(ZipArchive archive)
    {
        Dictionary<string, string> relationships = new(StringComparer.Ordinal);
        ZipArchiveEntry? relsEntry = FindEntry(archive, WorkbookRelsPath);
        if (relsEntry is null)
        {
            return relationships;
        }

        XDocument relsDoc = LoadXmlDocument(relsEntry);
        if (relsDoc.Root is null)
        {
            return relationships;
        }

        foreach (XElement rel in relsDoc.Root.Elements().Where(e => e.Name.LocalName == "Relationship"))
        {
            string? id = rel.Attribute("Id")?.Value;
            string? target = rel.Attribute("Target")?.Value;
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
            {
                relationships[id] = target;
            }
        }

        return relationships;
    }

    private static string NormalizeWorksheetPath(string target)
    {
        string normalized = target.Trim().Replace('\\', '/');
        if (normalized.StartsWith('/'))
        {
            return normalized.TrimStart('/');
        }

        if (normalized.StartsWith("../", StringComparison.Ordinal))
        {
            return normalized[3..];
        }

        if (normalized.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        return $"xl/{normalized}";
    }

    private static IReadOnlyList<IReadOnlyList<string>> ReadWorksheetRows(
        XDocument worksheetDoc,
        IReadOnlyList<string> sharedStrings)
    {
        XElement? sheetData = worksheetDoc.Root?
            .Elements()
            .FirstOrDefault(e => e.Name.LocalName == "sheetData");

        if (sheetData is null)
        {
            return [];
        }

        List<List<string>> rawRows = [];
        int maxColumns = 0;

        foreach (XElement rowElement in sheetData.Elements().Where(e => e.Name.LocalName == "row"))
        {
            List<string> rowCells = [];
            int nextColIndex = 0;

            foreach (XElement cellElement in rowElement.Elements().Where(e => e.Name.LocalName == "c"))
            {
                string? cellRef = cellElement.Attribute("r")?.Value;
                int colIndex = TryParseColumnIndex(cellRef, out int parsedCol)
                    ? parsedCol
                    : nextColIndex;

                while (rowCells.Count < colIndex)
                {
                    rowCells.Add(string.Empty);
                }

                string cellValue = ReadCellValue(cellElement, sharedStrings);
                if (colIndex < rowCells.Count)
                {
                    rowCells[colIndex] = cellValue;
                }
                else
                {
                    rowCells.Add(cellValue);
                }

                nextColIndex = colIndex + 1;
            }

            if (rowCells.Count > maxColumns)
            {
                maxColumns = rowCells.Count;
            }

            rawRows.Add(rowCells);
        }

        List<IReadOnlyList<string>> paddedRows = new(rawRows.Count);
        foreach (List<string> row in rawRows)
        {
            while (row.Count < maxColumns)
            {
                row.Add(string.Empty);
            }

            paddedRows.Add(row);
        }

        return paddedRows;
    }

    private static string ReadCellValue(XElement cellElement, IReadOnlyList<string> sharedStrings)
    {
        string? cellType = cellElement.Attribute("t")?.Value;

        if (string.Equals(cellType, "s", StringComparison.OrdinalIgnoreCase))
        {
            string? rawIndex = cellElement.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "v")
                ?.Value;

            if (int.TryParse(rawIndex, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sharedIndex)
                && sharedIndex >= 0
                && sharedIndex < sharedStrings.Count)
            {
                return sharedStrings[sharedIndex];
            }

            return string.Empty;
        }

        if (string.Equals(cellType, "inlineStr", StringComparison.OrdinalIgnoreCase))
        {
            XElement? inlineElement = cellElement.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "is");

            return inlineElement is null ? string.Empty : ExtractTextNodes(inlineElement);
        }

        if (string.Equals(cellType, "str", StringComparison.OrdinalIgnoreCase))
        {
            return cellElement.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "v")
                ?.Value ?? string.Empty;
        }

        if (string.Equals(cellType, "b", StringComparison.OrdinalIgnoreCase))
        {
            string? rawBool = cellElement.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "v")
                ?.Value
                ?.Trim();

            if (string.Equals(rawBool, "1", StringComparison.Ordinal)
                || string.Equals(rawBool, "true", StringComparison.OrdinalIgnoreCase))
            {
                return "true";
            }

            if (string.Equals(rawBool, "0", StringComparison.Ordinal)
                || string.Equals(rawBool, "false", StringComparison.OrdinalIgnoreCase))
            {
                return "false";
            }

            return string.Empty;
        }

        return cellElement.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "v")
            ?.Value ?? string.Empty;
    }

    private static string ExtractTextNodes(XElement container)
    {
        return string.Concat(
            container.Descendants()
                .Where(d => d.Name.LocalName == "t" && d.Parent?.Name.LocalName != "rPh")
                .Select(t => t.Value));
    }

    private static bool TryParseColumnIndex(string? cellReference, out int columnIndex)
    {
        if (string.IsNullOrWhiteSpace(cellReference))
        {
            columnIndex = 0;
            return false;
        }

        int value = 0;
        bool hasLetter = false;

        foreach (char ch in cellReference)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                value = (value * 26) + (ch - 'A' + 1);
                hasLetter = true;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                value = (value * 26) + (ch - 'a' + 1);
                hasLetter = true;
            }
            else
            {
                break;
            }
        }

        if (!hasLetter || value <= 0)
        {
            columnIndex = 0;
            return false;
        }

        columnIndex = value - 1;
        return true;
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        string normalized = path.Replace('\\', '/').TrimStart('/');
        ZipArchiveEntry? exact = archive.GetEntry(normalized);
        if (exact is not null)
        {
            return exact;
        }

        return archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static XDocument LoadXmlDocument(ZipArchiveEntry entry)
    {
        using Stream entryStream = entry.Open();
        return XDocument.Load(entryStream);
    }
}
