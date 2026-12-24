namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-managed ISO 14289-1 (PDF/UA-1) and ISO 32000-1 §14.7 Tagged PDF structure tree builder.
/// Tracks marked-content items per page, generates <c>BDC</c>/<c>EMC</c>/<c>BMC</c> content stream
/// operators, and emits <c>/StructTreeRoot</c>, <c>/Document</c>, <c>/StructElem</c>, and
/// <c>/ParentTree</c> indirect objects with zero external dependencies.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal sealed class PdfStructureTreeBuilder
{
    private readonly record struct StructureEntry(
        int PageIndex,
        int Mcid,
        string StructureType,
        string? AltText,
        string? ActualText,
        int? ParentElementIndex);

    private readonly List<StructureEntry> _entries = [];
    private readonly Dictionary<int, int> _nextMcidByPage = [];

    /// <summary>
    /// Gets a value indicating whether at least one marked-content structure entry has been recorded.
    /// </summary>
    internal bool HasEntries => _entries.Count > 0;

    /// <summary>
    /// Gets the total number of recorded marked-content structure entries across all pages.
    /// </summary>
    internal int EntryCount => _entries.Count;

    /// <summary>
    /// Maps an HTML tag name to its corresponding PDF/UA-1 standard structure type.
    /// </summary>
    internal static string MapHtmlTagToStructureType(string? htmlTag)
    {
        if (string.IsNullOrWhiteSpace(htmlTag))
            return "P";

        return htmlTag.Trim().ToLowerInvariant() switch
        {
            "h1" => "H1",
            "h2" => "H2",
            "h3" => "H3",
            "h4" => "H4",
            "h5" => "H5",
            "h6" => "H6",
            "p" => "P",
            "div" or "header" or "footer" or "nav" => "Div",
            "section" or "article" or "main" or "aside" => "Sect",
            "table" => "Table",
            "thead" => "THead",
            "tbody" => "TBody",
            "tfoot" => "TFoot",
            "tr" => "TR",
            "th" => "TH",
            "td" => "TD",
            "ul" or "ol" => "L",
            "li" => "LI",
            "a" => "Link",
            "img" or "svg" => "Figure",
            "blockquote" => "BlockQuote",
            "code" or "pre" => "Code",
            "span" or "strong" or "b" or "em" or "i" or "u" or "small" or "label" => "Span",
            _ => "P"
        };
    }

    /// <summary>
    /// Formats the PDF marked-content begin operator (<c>BDC</c>) for a structure type and page-local MCID.
    /// </summary>
    internal static string BeginMarkedContent(string structureType, int mcid)
    {
        string normalized = NormalizeStructureType(structureType);
        return $"/{normalized} << /MCID {mcid.ToString(CultureInfo.InvariantCulture)} >> BDC\n";
    }

    /// <summary>
    /// Formats the PDF marked-content end operator (<c>EMC</c>).
    /// </summary>
    internal static string EndMarkedContent() => "EMC\n";

    /// <summary>
    /// Formats the PDF artifact begin operator (<c>/Artifact BMC</c>) for decorative content
    /// such as borders, backgrounds, running headers, and running footers.
    /// </summary>
    internal static string BeginArtifact() => "/Artifact BMC\n";

    /// <summary>
    /// Registers a marked-content sequence on <paramref name="pageIndex"/> and returns its
    /// sequential page-local <c>MCID</c> (0, 1, 2, ...).
    /// </summary>
    internal int RegisterMarkedContent(
        int pageIndex,
        string structureType,
        string? altText = null,
        string? actualText = null,
        int? parentElementIndex = null)
    {
        if (pageIndex < 0)
            throw new PdfFormatException("PDFUA-INVALID-PAGE", "Page index must be non-negative.");

        if (parentElementIndex is int parentIdx && (parentIdx < 0 || parentIdx >= _entries.Count))
        {
            throw new PdfFormatException(
                "PDFUA-INVALID-PARENT",
                $"Parent structure element index {parentIdx} is out of range (current count: {_entries.Count}).");
        }

        int mcid = _nextMcidByPage.TryGetValue(pageIndex, out int nextMcid) ? nextMcid : 0;
        _nextMcidByPage[pageIndex] = mcid + 1;

        string normalizedType = NormalizeStructureType(structureType);
        _entries.Add(new StructureEntry(pageIndex, mcid, normalizedType, altText, actualText, parentElementIndex));
        return mcid;
    }

    /// <summary>
    /// Returns the <c>/StructParents</c> integer key for the given page dictionary,
    /// corresponding to the page's entry in <c>/ParentTree /Nums</c>.
    /// </summary>
    internal int GetStructParentsKey(int pageIndex)
    {
        if (pageIndex < 0)
            throw new PdfFormatException("PDFUA-INVALID-PAGE", "Page index must be non-negative.");

        // Direct 1:1 key mapping with /ParentTree /Nums [ 0 [...] 1 [...] ... ].
        return pageIndex;
    }

    /// <summary>
    /// Emits all structure tree indirect objects (<c>/StructElem</c> nodes, <c>/Document</c> root,
    /// <c>/ParentTree</c> number tree, and <c>/StructTreeRoot</c>) and returns the indirect object ID
    /// of <c>/StructTreeRoot</c>.
    /// </summary>
    internal int EmitStructureTree(
        Func<int> reserveId,
        Action<int, string> writeDictObject,
        int[] pageObjIds,
        Func<string, int, string> formatPdfString)
    {
        if (reserveId is null || writeDictObject is null || pageObjIds is null || formatPdfString is null)
        {
            throw new PdfFormatException(
                "PDFUA-INVALID-ARG",
                "EmitStructureTree requires non-null callbacks and page object IDs.");
        }

        int pageCount = pageObjIds.Length;
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].PageIndex >= pageCount)
            {
                throw new PdfFormatException(
                    "PDFUA-PAGE-OUT-OF-RANGE",
                    $"Structure entry {i} references page index {_entries[i].PageIndex}, which exceeds page count {pageCount}.");
            }
        }

        int structTreeRootId = reserveId();
        int docElemId = reserveId();
        int parentTreeId = reserveId();

        int entryCount = _entries.Count;
        int[] elemObjIds = new int[entryCount];
        for (int i = 0; i < entryCount; i++)
            elemObjIds[i] = reserveId();

        Dictionary<int, List<int>>? childrenByParent = null;
        var topLevelElemIds = new List<int>(entryCount);
        var pageElemIds = new List<int>[pageCount];
        for (int p = 0; p < pageCount; p++)
            pageElemIds[p] = [];

        for (int i = 0; i < entryCount; i++)
        {
            StructureEntry entry = _entries[i];
            int elemId = elemObjIds[i];
            pageElemIds[entry.PageIndex].Add(elemId);

            if (entry.ParentElementIndex is int parentIdx)
            {
                childrenByParent ??= [];
                if (!childrenByParent.TryGetValue(parentIdx, out List<int>? childList))
                {
                    childList = [];
                    childrenByParent[parentIdx] = childList;
                }
                childList.Add(elemId);
            }
            else
            {
                topLevelElemIds.Add(elemId);
            }
        }

        var sb = new StringBuilder(160);

        // Emit each StructElem indirect object.
        for (int i = 0; i < entryCount; i++)
        {
            StructureEntry entry = _entries[i];
            int elemId = elemObjIds[i];
            int parentObjId = entry.ParentElementIndex is int parentIdx ? elemObjIds[parentIdx] : docElemId;
            int pageObjId = pageObjIds[entry.PageIndex];

            sb.Clear();
            sb.Append("<< /Type /StructElem /S /");
            sb.Append(entry.StructureType);
            sb.Append(" /P ");
            sb.Append(parentObjId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" 0 R /Pg ");
            sb.Append(pageObjId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" 0 R");

            if (childrenByParent is not null &&
                childrenByParent.TryGetValue(i, out List<int>? nestedChildren) &&
                nestedChildren.Count > 0)
            {
                sb.Append(" /K [ ");
                sb.Append(entry.Mcid.ToString(CultureInfo.InvariantCulture));
                foreach (int childObjId in nestedChildren)
                {
                    sb.Append(' ');
                    sb.Append(childObjId.ToString(CultureInfo.InvariantCulture));
                    sb.Append(" 0 R");
                }
                sb.Append(" ]");
            }
            else
            {
                sb.Append(" /K ");
                sb.Append(entry.Mcid.ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrEmpty(entry.AltText))
            {
                sb.Append(" /Alt ");
                sb.Append(formatPdfString(entry.AltText, elemId));
            }

            if (!string.IsNullOrEmpty(entry.ActualText))
            {
                sb.Append(" /ActualText ");
                sb.Append(formatPdfString(entry.ActualText, elemId));
            }

            sb.Append(" >>");
            writeDictObject(elemId, sb.ToString());
        }

        // Emit /Document root element.
        sb.Clear();
        sb.Append("<< /Type /StructElem /S /Document /P ");
        sb.Append(structTreeRootId.ToString(CultureInfo.InvariantCulture));
        sb.Append(" 0 R /K ");
        AppendObjectRefArray(sb, topLevelElemIds);
        sb.Append(" >>");
        writeDictObject(docElemId, sb.ToString());

        // Emit /ParentTree number tree (ISO 32000-1 §14.7.4.4).
        sb.Clear();
        sb.Append("<< /Nums ");
        if (pageCount == 0)
        {
            sb.Append("[]");
        }
        else
        {
            sb.Append('[');
            for (int p = 0; p < pageCount; p++)
            {
                sb.Append(' ');
                sb.Append(p.ToString(CultureInfo.InvariantCulture));
                sb.Append(' ');
                AppendObjectRefArray(sb, pageElemIds[p]);
            }
            sb.Append(" ]");
        }
        sb.Append(" >>");
        writeDictObject(parentTreeId, sb.ToString());

        // Emit /StructTreeRoot.
        sb.Clear();
        sb.Append("<< /Type /StructTreeRoot /K ");
        sb.Append(docElemId.ToString(CultureInfo.InvariantCulture));
        sb.Append(" 0 R /ParentTree ");
        sb.Append(parentTreeId.ToString(CultureInfo.InvariantCulture));
        sb.Append(" 0 R /ParentTreeNextKey ");
        sb.Append(pageCount.ToString(CultureInfo.InvariantCulture));
        sb.Append(" /RoleMap << /THead /THead /TBody /TBody /TFoot /TFoot >> >>");
        writeDictObject(structTreeRootId, sb.ToString());

        return structTreeRootId;
    }

    private static void AppendObjectRefArray(StringBuilder sb, List<int> objectIds)
    {
        if (objectIds.Count == 0)
        {
            sb.Append("[]");
            return;
        }

        sb.Append('[');
        for (int i = 0; i < objectIds.Count; i++)
        {
            sb.Append(' ');
            sb.Append(objectIds[i].ToString(CultureInfo.InvariantCulture));
            sb.Append(" 0 R");
        }
        sb.Append(" ]");
    }

    private static string NormalizeStructureType(string? structureType)
    {
        if (string.IsNullOrWhiteSpace(structureType))
            return "P";

        string trimmed = structureType.Trim();
        if (trimmed.StartsWith('/'))
            trimmed = trimmed[1..];

        return trimmed.Length == 0 ? "P" : trimmed;
    }
}
