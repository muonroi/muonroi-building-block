namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-managed ISO 14289-1/-2 (PDF/UA-1/-2) and ISO 32000-1/-2 §14.7 Tagged PDF structure tree builder.
/// PDF/UA-2 mode additionally declares the PDF 2.0 standard structure namespace
/// (<c>http://iso.org/pdf2/ssn</c>) on the <c>/StructTreeRoot</c> and every element,
/// gives header cells a table <c>/Scope</c>, regroups flat cell/list runs into
/// <c>Table/TR</c> and <c>L/LI</c> nesting, and rejects figures without alternative
/// text and data tables without header cells with typed exceptions.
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
        int? ParentElementIndex,
        int GroupId = -1,
        int RowId = -1);

    private readonly List<StructureEntry> _entries = [];
    private readonly Dictionary<int, int> _nextMcidByPage = [];
    private readonly bool _pdfUa2;
    private readonly bool _groupRuns;

    /// <summary>
    /// Creates a builder; <paramref name="pdfUa2"/> selects ISO 14289-2 (PDF/UA-2)
    /// emission and checks, <paramref name="groupRuns"/> regroups the flat
    /// reading-order entry stream into Table/TR/cell and L/LI nesting.
    /// </summary>
    internal PdfStructureTreeBuilder(bool pdfUa2 = false, bool groupRuns = false)
    {
        _pdfUa2 = pdfUa2;
        _groupRuns = groupRuns;
    }

    /// <summary>True when this builder emits PDF/UA-2 (PDF 2.0 namespace) structure.</summary>
    internal bool IsPdfUa2 => _pdfUa2;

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
        int? parentElementIndex = null,
        int groupId = -1,
        int rowId = -1)
    {
        if (pageIndex < 0)
            throw new PdfFormatException("PDFUA-INVALID-PAGE", "Page index must be non-negative.");

        if (parentElementIndex is int parentIdx && (parentIdx < 0 || parentIdx >= _entries.Count))
        {
            throw new PdfFormatException(
                "PDFUA-INVALID-PARENT",
                $"Parent structure element index {parentIdx} is out of range (current count: {_entries.Count}).");
        }

        string normalized = NormalizeStructureType(structureType);
        if (_pdfUa2 && normalized == "Figure" && string.IsNullOrWhiteSpace(altText)
            && string.IsNullOrWhiteSpace(actualText))
        {
            throw new PdfFormatException(
                "PDFUA2-FIGURE-ALT",
                "PDF/UA-2 (ISO 14289-2 §8.2.5.28) requires alternative text (/Alt) or /ActualText on every Figure; " +
                "add an alt attribute to the image instead of relying on a fabricated default.");
        }

        int mcid = _nextMcidByPage.TryGetValue(pageIndex, out int nextMcid) ? nextMcid : 0;
        _nextMcidByPage[pageIndex] = mcid + 1;

        _entries.Add(new StructureEntry(pageIndex, mcid, normalized, altText, actualText, parentElementIndex, groupId, rowId));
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

    /// <summary>One node of the emitted structure tree; synthetic nodes (UA-2 Table/TR/L wrappers) have no MCID.</summary>
    private sealed class StructNode
    {
        public required string Type { get; init; }
        public int PageIndex { get; init; } = -1;
        public List<int> Mcids { get; } = [];
        public string? AltText { get; init; }
        public string? ActualText { get; init; }
        public List<StructNode> Children { get; } = [];
        public StructNode? Parent { get; set; }
        public int ObjectId { get; set; }
        public int EntryIndex { get; init; } = -1;
    }

    /// <summary>
    /// Emits all structure tree indirect objects (<c>/StructElem</c> nodes, <c>/Document</c> root,
    /// <c>/ParentTree</c> number tree, and <c>/StructTreeRoot</c>) and returns the indirect object ID
    /// of <c>/StructTreeRoot</c>. In PDF/UA-2 mode a <c>/Namespace</c> object for the PDF 2.0 standard
    /// structure namespace is emitted as well and referenced from the root and every element.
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

        if (_pdfUa2
            && _entries.Any(e => e.StructureType == "TD")
            && !_entries.Any(e => e.StructureType == "TH"))
        {
            throw new PdfFormatException(
                "PDFUA2-TABLE-HEADER",
                "PDF/UA-2 (ISO 14289-2 §8.2.5.26) requires header cells (<th>) so data cells can be " +
                "associated with their headers; this document tags table data cells but no header cell.");
        }

        List<StructNode> topLevel = _groupRuns ? BuildGroupedTree() : BuildLegacyTree();

        int structTreeRootId = reserveId();
        int docElemId = reserveId();
        int parentTreeId = reserveId();
        int namespaceId = _pdfUa2 ? reserveId() : -1;

        // Assign object ids in document order (legacy mode: entry order, byte-identical to before).
        var allNodes = new List<StructNode>();
        void Collect(StructNode node)
        {
            allNodes.Add(node);
            foreach (StructNode child in node.Children)
                Collect(child);
        }
        foreach (StructNode node in topLevel)
            Collect(node);
        if (!_groupRuns)
        {
            // Legacy object-id assignment followed registration order exactly.
            allNodes.Sort(static (a, b) => a.EntryIndex.CompareTo(b.EntryIndex));
        }
        foreach (StructNode node in allNodes)
            node.ObjectId = reserveId();

        var pageElemIds = new List<int>[pageCount];
        for (int p = 0; p < pageCount; p++)
            pageElemIds[p] = [];
        foreach ((int page, int mcid, int objectId) in allNodes
                     .SelectMany(n => n.Mcids.Select(m => (n.PageIndex, m, n.ObjectId)))
                     .OrderBy(t => t.PageIndex).ThenBy(t => t.m))
        {
            pageElemIds[page].Add(objectId);
        }

        var sb = new StringBuilder(192);
        string nsFragment = _pdfUa2
            ? $" /NS {namespaceId.ToString(CultureInfo.InvariantCulture)} 0 R"
            : string.Empty;

        foreach (StructNode node in allNodes)
        {
            int parentObjId = node.Parent?.ObjectId ?? docElemId;
            sb.Clear();
            sb.Append("<< /Type /StructElem /S /");
            sb.Append(node.Type);
            sb.Append(nsFragment);
            sb.Append(" /P ");
            sb.Append(parentObjId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" 0 R");
            if (node.PageIndex >= 0)
            {
                sb.Append(" /Pg ");
                sb.Append(pageObjIds[node.PageIndex].ToString(CultureInfo.InvariantCulture));
                sb.Append(" 0 R");
            }

            if (node.Mcids.Count > 0 && (node.Children.Count > 0 || node.Mcids.Count > 1))
            {
                sb.Append(" /K [");
                foreach (int mcid in node.Mcids)
                {
                    sb.Append(' ');
                    sb.Append(mcid.ToString(CultureInfo.InvariantCulture));
                }
                foreach (StructNode child in node.Children)
                {
                    sb.Append(' ');
                    sb.Append(child.ObjectId.ToString(CultureInfo.InvariantCulture));
                    sb.Append(" 0 R");
                }
                sb.Append(" ]");
            }
            else if (node.Mcids.Count == 1)
            {
                sb.Append(" /K ");
                sb.Append(node.Mcids[0].ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(" /K ");
                AppendObjectRefArray(sb, node.Children.Select(c => c.ObjectId).ToList());
            }

            if ((_pdfUa2 || _groupRuns) && node.Type == "TH")
                sb.Append(" /A << /O /Table /Scope /Column >>");

            if (!string.IsNullOrEmpty(node.AltText))
            {
                sb.Append(" /Alt ");
                sb.Append(formatPdfString(node.AltText, node.ObjectId));
            }

            if (!string.IsNullOrEmpty(node.ActualText))
            {
                sb.Append(" /ActualText ");
                sb.Append(formatPdfString(node.ActualText, node.ObjectId));
            }

            sb.Append(" >>");
            writeDictObject(node.ObjectId, sb.ToString());
        }

        if (_pdfUa2)
        {
            // ISO 32000-2 §14.7.4.3 namespace dictionary: PDF 2.0 standard structure namespace.
            writeDictObject(namespaceId,
                $"<< /Type /Namespace /NS {formatPdfString("http://iso.org/pdf2/ssn", namespaceId)} >>");
        }

        // Emit /Document root element.
        sb.Clear();
        sb.Append("<< /Type /StructElem /S /Document");
        sb.Append(nsFragment);
        sb.Append(" /P ");
        sb.Append(structTreeRootId.ToString(CultureInfo.InvariantCulture));
        sb.Append(" 0 R /K ");
        AppendObjectRefArray(sb, topLevel.Select(n => n.ObjectId).ToList());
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
        if (_pdfUa2)
        {
            sb.Append(" /Namespaces [ ");
            sb.Append(namespaceId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" 0 R ]");
        }
        else
        {
            sb.Append(" /RoleMap << /THead /THead /TBody /TBody /TFoot /TFoot >>");
        }
        sb.Append(" >>");
        writeDictObject(structTreeRootId, sb.ToString());

        return structTreeRootId;
    }

    /// <summary>Legacy (PDF/UA-1) tree: entries in registration order, explicit parents honoured.</summary>
    private List<StructNode> BuildLegacyTree()
    {
        var nodes = new List<StructNode>(_entries.Count);
        for (int i = 0; i < _entries.Count; i++)
        {
            StructureEntry entry = _entries[i];
            var node = new StructNode
            {
                Type = entry.StructureType,
                PageIndex = entry.PageIndex,
                AltText = entry.AltText,
                ActualText = entry.ActualText,
                EntryIndex = i
            };
            node.Mcids.Add(entry.Mcid);
            nodes.Add(node);
        }

        var topLevel = new List<StructNode>();
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].ParentElementIndex is int parentIdx)
            {
                nodes[i].Parent = nodes[parentIdx];
                nodes[parentIdx].Children.Add(nodes[i]);
            }
            else
            {
                topLevel.Add(nodes[i]);
            }
        }
        return topLevel;
    }

    /// <summary>
    /// Grouped tree: the writer registers a flat, reading-order entry stream, so
    /// consecutive table-cell runs are regrouped under synthetic <c>Table</c>/<c>TR</c>
    /// wrappers — words sharing a cell <c>GroupId</c> merge into one cell element
    /// (multiple MCIDs), a new row starts when the cell row id changes — and
    /// consecutive <c>LI</c> runs under an <c>L</c> wrapper. In PDF/UA-2 mode
    /// <c>Span</c>/<c>Link</c> runs are additionally wrapped in <c>P</c>, since
    /// ISO/TS 32005 Table 5 does not allow them directly under <c>Document</c>.
    /// Explicit parents, when present, are honoured and not regrouped.
    /// </summary>
    private List<StructNode> BuildGroupedTree()
    {
        var nodes = new List<StructNode>(_entries.Count);
        for (int i = 0; i < _entries.Count; i++)
        {
            StructureEntry entry = _entries[i];
            var node = new StructNode
            {
                Type = entry.StructureType,
                PageIndex = entry.PageIndex,
                AltText = entry.AltText,
                ActualText = entry.ActualText,
                EntryIndex = i
            };
            node.Mcids.Add(entry.Mcid);
            nodes.Add(node);
        }
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].ParentElementIndex is int parentIdx)
            {
                nodes[i].Parent = nodes[parentIdx];
                nodes[parentIdx].Children.Add(nodes[i]);
            }
        }

        var topLevel = new List<StructNode>();
        StructNode? openTable = null;
        StructNode? openRow = null;
        StructNode? openCell = null;
        int openCellGroup = -2;
        int openRowId = int.MinValue;
        string? openRowCellType = null;
        StructNode? openList = null;
        StructNode? openPara = null;

        void CloseTable() { openTable = null; openRow = null; openCell = null; openCellGroup = -2; openRowId = int.MinValue; openRowCellType = null; }
        void CloseList() => openList = null;
        void ClosePara() => openPara = null;

        for (int i = 0; i < nodes.Count; i++)
        {
            StructNode node = nodes[i];
            StructureEntry entry = _entries[i];
            if (node.Parent is not null)
            {
                CloseTable(); CloseList(); ClosePara();
                continue;
            }

            if (node.Type is "TH" or "TD")
            {
                CloseList(); ClosePara();
                if (openTable is null)
                {
                    openTable = new StructNode { Type = "Table" };
                    topLevel.Add(openTable);
                    openRow = null;
                }
                bool newRow = openRow is null
                    || (entry.RowId >= 0 ? entry.RowId != openRowId : openRowCellType != node.Type);
                if (newRow)
                {
                    openRow = new StructNode { Type = "TR", Parent = openTable };
                    openTable.Children.Add(openRow);
                    openRowId = entry.RowId;
                    openRowCellType = node.Type;
                    openCell = null;
                    openCellGroup = -2;
                }
                if (entry.GroupId >= 0 && openCell is not null && openCellGroup == entry.GroupId
                    && openCell.Type == node.Type)
                {
                    // Another word of the same cell: fold its MCID into the cell element.
                    openCell.Mcids.AddRange(node.Mcids);
                }
                else if (openRow is not null)
                {
                    node.Parent = openRow;
                    openRow.Children.Add(node);
                    openCell = node;
                    openCellGroup = entry.GroupId;
                }
            }
            else if (node.Type == "LI")
            {
                CloseTable(); ClosePara();
                if (openList is null)
                {
                    openList = new StructNode { Type = "L" };
                    topLevel.Add(openList);
                }
                node.Parent = openList;
                openList.Children.Add(node);
            }
            else if (_pdfUa2 && node.Type is "Span" or "Link")
            {
                CloseTable(); CloseList();
                if (openPara is null)
                {
                    openPara = new StructNode { Type = "P" };
                    topLevel.Add(openPara);
                }
                node.Parent = openPara;
                openPara.Children.Add(node);
            }
            else
            {
                CloseTable(); CloseList(); ClosePara();
                topLevel.Add(node);
            }
        }
        return topLevel;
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
