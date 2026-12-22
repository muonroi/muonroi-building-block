using System.Xml;

namespace Muonroi.Pdf.Internal.Export;

/// <summary>
/// Collects fonts/fills/borders/number-formats/cell formats while the sheet is
/// laid out, then serialises xl/styles.xml. Indexes are assigned on demand.
/// </summary>
internal sealed class XlsxStyleRegistry
{
    private readonly List<(double Size, bool Bold, bool Italic, string? Color)> _fonts = new()
    {
        (11, false, false, null), // 0: default — required first
    };
    private readonly List<string?> _fills = new() { null, "gray125" }; // 0 none, 1 gray125 (required)
    private readonly Dictionary<string, int> _numFmtIds = new(StringComparer.Ordinal);
    private readonly List<(int Font, int Fill, bool Border, int NumFmt, string? HAlign, bool Wrap)> _xfs = new()
    {
        (0, 0, false, 0, null, false), // 0: default xf
    };
    private int _nextNumFmtId = 164; // first user-defined id

    internal int Font(double size = 11, bool bold = false, bool italic = false, string? color = null)
    {
        var key = (size, bold, italic, color);
        int index = _fonts.IndexOf(key);
        if (index < 0)
        {
            _fonts.Add(key);
            index = _fonts.Count - 1;
        }
        return index;
    }

    internal int Fill(string? rgb)
    {
        if (rgb is null)
            return 0;
        int index = _fills.IndexOf(rgb);
        if (index < 0)
        {
            _fills.Add(rgb);
            index = _fills.Count - 1;
        }
        return index;
    }

    internal int NumFmt(string format)
    {
        if (!_numFmtIds.TryGetValue(format, out int id))
        {
            id = _nextNumFmtId++;
            _numFmtIds[format] = id;
        }
        return id;
    }

    internal int Xf(int font = 0, int fill = 0, bool border = false, int numFmt = 0,
        string? hAlign = null, bool wrap = false)
    {
        var key = (font, fill, border, numFmt, hAlign, wrap);
        int index = _xfs.IndexOf(key);
        if (index < 0)
        {
            _xfs.Add(key);
            index = _xfs.Count - 1;
        }
        return index;
    }

    internal void WriteTo(XmlWriter w)
    {
        string ns = OpenXmlPackage.SpreadsheetNs;
        w.WriteStartElement("styleSheet", ns);

        if (_numFmtIds.Count > 0)
        {
            w.WriteStartElement("numFmts", ns);
            w.WriteAttributeString("count", _numFmtIds.Count.ToString(CultureInfo.InvariantCulture));
            foreach (KeyValuePair<string, int> pair in _numFmtIds.OrderBy(p => p.Value))
            {
                w.WriteStartElement("numFmt", ns);
                w.WriteAttributeString("numFmtId", pair.Value.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("formatCode", pair.Key);
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }

        w.WriteStartElement("fonts", ns);
        w.WriteAttributeString("count", _fonts.Count.ToString(CultureInfo.InvariantCulture));
        foreach ((double size, bool bold, bool italic, string? color) in _fonts)
        {
            w.WriteStartElement("font", ns);
            if (bold)
                w.WriteElementString("b", ns, string.Empty);
            if (italic)
                w.WriteElementString("i", ns, string.Empty);
            w.WriteStartElement("sz", ns);
            w.WriteAttributeString("val", size.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
            if (color is not null)
            {
                w.WriteStartElement("color", ns);
                w.WriteAttributeString("rgb", "FF" + color);
                w.WriteEndElement();
            }
            w.WriteStartElement("name", ns);
            w.WriteAttributeString("val", "Calibri"); // full Vietnamese diacritic coverage
            w.WriteEndElement();
            w.WriteStartElement("family", ns);
            w.WriteAttributeString("val", "2");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();

        w.WriteStartElement("fills", ns);
        w.WriteAttributeString("count", _fills.Count.ToString(CultureInfo.InvariantCulture));
        foreach (string? fill in _fills)
        {
            w.WriteStartElement("fill", ns);
            w.WriteStartElement("patternFill", ns);
            if (fill is null)
            {
                w.WriteAttributeString("patternType", "none");
            }
            else if (fill == "gray125")
            {
                w.WriteAttributeString("patternType", "gray125");
            }
            else
            {
                w.WriteAttributeString("patternType", "solid");
                w.WriteStartElement("fgColor", ns);
                w.WriteAttributeString("rgb", "FF" + fill);
                w.WriteEndElement();
                w.WriteStartElement("bgColor", ns);
                w.WriteAttributeString("rgb", "FF" + fill);
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();

        // Borders: 0 = none, 1 = thin on all sides.
        w.WriteStartElement("borders", ns);
        w.WriteAttributeString("count", "2");
        w.WriteStartElement("border", ns);
        foreach (string side in new[] { "left", "right", "top", "bottom", "diagonal" })
            w.WriteElementString(side, ns, string.Empty);
        w.WriteEndElement();
        w.WriteStartElement("border", ns);
        foreach (string side in new[] { "left", "right", "top", "bottom" })
        {
            w.WriteStartElement(side, ns);
            w.WriteAttributeString("style", "thin");
            w.WriteStartElement("color", ns);
            w.WriteAttributeString("rgb", "FFB6C2CF");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteElementString("diagonal", ns, string.Empty);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("cellStyleXfs", ns);
        w.WriteAttributeString("count", "1");
        WriteXf(w, ns, _xfs[0]);
        w.WriteEndElement();

        w.WriteStartElement("cellXfs", ns);
        w.WriteAttributeString("count", _xfs.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var xf in _xfs)
            WriteXf(w, ns, xf);
        w.WriteEndElement();

        w.WriteStartElement("cellStyles", ns);
        w.WriteAttributeString("count", "1");
        w.WriteStartElement("cellStyle", ns);
        w.WriteAttributeString("name", "Normal");
        w.WriteAttributeString("xfId", "0");
        w.WriteAttributeString("builtinId", "0");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteXf(
        XmlWriter w, string ns,
        (int Font, int Fill, bool Border, int NumFmt, string? HAlign, bool Wrap) xf)
    {
        w.WriteStartElement("xf", ns);
        w.WriteAttributeString("numFmtId", xf.NumFmt.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("fontId", xf.Font.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("fillId", xf.Fill.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("borderId", xf.Border ? "1" : "0");
        w.WriteAttributeString("xfId", "0");
        if (xf.NumFmt != 0)
            w.WriteAttributeString("applyNumberFormat", "1");
        if (xf.Font != 0)
            w.WriteAttributeString("applyFont", "1");
        if (xf.Fill != 0)
            w.WriteAttributeString("applyFill", "1");
        if (xf.Border)
            w.WriteAttributeString("applyBorder", "1");
        if (xf.HAlign is not null || xf.Wrap)
        {
            w.WriteAttributeString("applyAlignment", "1");
            w.WriteStartElement("alignment", ns);
            if (xf.HAlign is not null)
                w.WriteAttributeString("horizontal", xf.HAlign);
            w.WriteAttributeString("vertical", "center");
            if (xf.Wrap)
                w.WriteAttributeString("wrapText", "1");
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }
}
