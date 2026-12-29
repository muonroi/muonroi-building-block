// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>
/// PDF content-stream interpreter (ISO 32000-1 §8/§9): path construction and
/// painting, clipping, color spaces, ExtGState alpha/dash, form/image XObjects,
/// inline images, axial/radial shading, tiling/shading patterns, and text
/// rendered from TrueType glyph outlines. Blend modes other than Normal,
/// soft masks (SMask in ExtGState), transparency groups and optional content
/// are approximated (painted normally) - documented v1 limits.
/// </summary>
internal sealed class ContentInterpreter(PdfDoc doc, Canvas canvas, Matrix initialCtm)
{
    private sealed class GraphicsState
    {
        public Matrix Ctm;
        public ColorSpace FillSpace = null!;
        public ColorSpace StrokeSpace = null!;
        public double[] FillComponents = [0];
        public double[] StrokeComponents = [0];
        public string? FillPattern;
        public string? StrokePattern;
        public double FillAlpha = 1;
        public double StrokeAlpha = 1;
        public double LineWidth = 1;
        public int LineCap;
        public int LineJoin;
        public double MiterLimit = 10;
        public double[]? Dash;
        public double DashPhase;
        // Text state
        public PdfFont? Font;
        public double FontSize;
        public double CharSpace;
        public double WordSpace;
        public double HScale = 100;
        public double Leading;
        public int RenderMode;
        public double Rise;

        public GraphicsState Clone() => (GraphicsState)MemberwiseClone();
        public RgbaColor FillColor => FillSpace.ToRgb(FillComponents, FillAlpha);
        public RgbaColor StrokeColor => StrokeSpace.ToRgb(StrokeComponents, StrokeAlpha);
    }

    private readonly Dictionary<PdfDictVal, PdfFont> _fontCache = new(ReferenceEqualityComparer.Instance);
    private GraphicsState _state = new()
    {
        Ctm = initialCtm,
        FillSpace = ColorSpace.Parse(doc, new PdfNameVal("DeviceGray"), null),
        StrokeSpace = ColorSpace.Parse(doc, new PdfNameVal("DeviceGray"), null),
    };
    private readonly Stack<(GraphicsState State, byte[] ClipSnapshot)> _stack = new();
    // Reusable device-space scratch path for glyph/path fills. Contents are
    // consumed synchronously by Canvas.FillPath/IntersectClip before reuse;
    // paths that must survive nested Execute (tiling pattern) do not use it.
    private readonly PathBuilder _scratch = new();
    private ColorSpace? _deviceGray;
    private ColorSpace? _deviceRgb;
    private ColorSpace? _deviceCmyk;
    private PathBuilder _path = new();
    private (PathBuilder Path, bool EvenOdd)? _pendingClip;
    private Matrix _textMatrix = Matrix.Identity;
    private Matrix _lineMatrix = Matrix.Identity;
    private int _depth;

    public void Execute(byte[] content, PdfDictVal? resources)
    {
        PdfDictVal? previousResources = _currentResources;
        _currentResources = resources;
        try { ExecuteCore(content, resources); }
        finally { _currentResources = previousResources; }
    }

    private void ExecuteCore(byte[] content, PdfDictVal? resources)
    {
        var lexer = new PdfLexer(content, 0);
        var operands = new List<PdfVal>();
        while (true)
        {
            lexer.SkipWs();
            if (lexer.Eof) break;
            byte b = content[lexer.Pos];
            bool isValue = b is (byte)'(' or (byte)'<' or (byte)'[' or (byte)'/'
                || char.IsDigit((char)b) || b is (byte)'-' or (byte)'+' or (byte)'.';
            if (isValue)
            {
                try { operands.Add(lexer.ParseValue()); }
                catch (PdfFormatException) { break; }
                continue;
            }
            string op = lexer.ReadKeyword();
            if (op.Length == 0) { lexer.Pos++; continue; }
            if (op == "BI")
            {
                ExecuteInlineImage(content, lexer, resources);
                operands.Clear();
                continue;
            }
            try
            {
                ExecuteOperator(op, operands, resources);
            }
            catch (PdfFormatException) { throw; }
            catch (Exception ex) when (ex is IndexOutOfRangeException
                or ArgumentOutOfRangeException or InvalidOperationException
                or OverflowException)
            {
                // Malformed operator operands: skip the operator, keep painting.
            }
            operands.Clear();
        }
    }

    private static double N(List<PdfVal> ops, int index) =>
        index < ops.Count && ops[index] is PdfNum n ? n.Value : 0;

    private static string? Name(List<PdfVal> ops, int index) =>
        index < ops.Count && ops[index] is PdfNameVal n ? n.Value : null;

    private void ExecuteOperator(string op, List<PdfVal> ops, PdfDictVal? resources)
    {
        switch (op)
        {
            // Graphics state
            case "q":
                _stack.Push((_state.Clone(), canvas.SnapshotClip()));
                break;
            case "Q":
                if (_stack.Count > 0)
                {
                    (_state, byte[] clip) = _stack.Pop();
                    canvas.RestoreClip(clip);
                }
                break;
            case "cm":
                _state.Ctm = _state.Ctm.Concat(
                    new Matrix(N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3), N(ops, 4), N(ops, 5)));
                break;
            case "w": _state.LineWidth = N(ops, 0); break;
            case "J": _state.LineCap = (int)N(ops, 0); break;
            case "j": _state.LineJoin = (int)N(ops, 0); break;
            case "M": _state.MiterLimit = N(ops, 0); break;
            case "d":
                _state.Dash = ops.Count > 0 && ops[0] is PdfArr dash
                    ? dash.Items.Select(v => doc.Num(v)).ToArray() : null;
                if (_state.Dash is { Length: 0 }) _state.Dash = null;
                _state.DashPhase = N(ops, 1);
                break;
            case "gs": ApplyExtGState(Name(ops, 0), resources); break;
            case "ri": case "i": break;

            // Path construction
            case "m": _path.MoveTo(N(ops, 0), N(ops, 1)); break;
            case "l": _path.LineTo(N(ops, 0), N(ops, 1)); break;
            case "c":
                _path.CurveTo(N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3), N(ops, 4), N(ops, 5));
                break;
            case "v":
            {
                PointD current = _path.CurrentPoint;
                _path.CurveTo(current.X, current.Y, N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3));
                break;
            }
            case "y":
                _path.CurveTo(N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3), N(ops, 2), N(ops, 3));
                break;
            case "h": _path.Close(); break;
            case "re": _path.Rect(N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3)); break;

            // Path painting
            case "S": StrokePath(); EndPath(); break;
            case "s": _path.Close(); StrokePath(); EndPath(); break;
            case "f": case "F": FillPath(evenOdd: false); EndPath(); break;
            case "f*": FillPath(evenOdd: true); EndPath(); break;
            case "B": FillPath(false); StrokePath(); EndPath(); break;
            case "B*": FillPath(true); StrokePath(); EndPath(); break;
            case "b": _path.Close(); FillPath(false); StrokePath(); EndPath(); break;
            case "b*": _path.Close(); FillPath(true); StrokePath(); EndPath(); break;
            case "n": EndPath(); break;
            case "W": _pendingClip = (_path, false); break;
            case "W*": _pendingClip = (_path, true); break;

            // Color
            case "g": SetColor(fill: true, "DeviceGray", N(ops, 0), 0, 0, 0, 1); break;
            case "G": SetColor(fill: false, "DeviceGray", N(ops, 0), 0, 0, 0, 1); break;
            case "rg": SetColor(fill: true, "DeviceRGB", N(ops, 0), N(ops, 1), N(ops, 2), 0, 3); break;
            case "RG": SetColor(fill: false, "DeviceRGB", N(ops, 0), N(ops, 1), N(ops, 2), 0, 3); break;
            case "k": SetColor(fill: true, "DeviceCMYK", N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3), 4); break;
            case "K": SetColor(fill: false, "DeviceCMYK", N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3), 4); break;
            case "cs": SetColorSpace(fill: true, ops, resources); break;
            case "CS": SetColorSpace(fill: false, ops, resources); break;
            case "sc": case "scn": SetColorComponents(fill: true, ops); break;
            case "SC": case "SCN": SetColorComponents(fill: false, ops); break;

            // XObjects and shading
            case "Do": DoXObject(Name(ops, 0), resources); break;
            case "sh": PaintShading(Name(ops, 0), resources, clipPath: null); break;

            // Text objects and state
            case "BT":
                _textMatrix = Matrix.Identity;
                _lineMatrix = Matrix.Identity;
                break;
            case "ET": break;
            case "Tf": SetFont(Name(ops, 0), N(ops, 1), resources); break;
            case "Tc": _state.CharSpace = N(ops, 0); break;
            case "Tw": _state.WordSpace = N(ops, 0); break;
            case "Tz": _state.HScale = N(ops, 0); break;
            case "TL": _state.Leading = N(ops, 0); break;
            case "Tr": _state.RenderMode = (int)N(ops, 0); break;
            case "Ts": _state.Rise = N(ops, 0); break;
            case "Td": MoveText(N(ops, 0), N(ops, 1), setLeading: false); break;
            case "TD": MoveText(N(ops, 0), N(ops, 1), setLeading: true); break;
            case "Tm":
                _textMatrix = _lineMatrix = new Matrix(
                    N(ops, 0), N(ops, 1), N(ops, 2), N(ops, 3), N(ops, 4), N(ops, 5));
                break;
            case "T*": MoveText(0, -_state.Leading, setLeading: false); break;
            case "Tj":
                if (ops.Count > 0 && ops[0] is PdfStr s) ShowText(s.Bytes, resources);
                break;
            case "TJ":
                if (ops.Count > 0 && ops[0] is PdfArr array) ShowTextArray(array, resources);
                break;
            case "'":
                MoveText(0, -_state.Leading, setLeading: false);
                if (ops.Count > 0 && ops[0] is PdfStr s1) ShowText(s1.Bytes, resources);
                break;
            case "\"":
                _state.WordSpace = N(ops, 0);
                _state.CharSpace = N(ops, 1);
                MoveText(0, -_state.Leading, setLeading: false);
                if (ops.Count > 2 && ops[2] is PdfStr s2) ShowText(s2.Bytes, resources);
                break;

            // Marked content / compatibility: paint through (v1).
            default: break;
        }
    }

    private void EndPath()
    {
        if (_pendingClip is { } clip)
        {
            clip.Path.TransformedInto(_scratch, _state.Ctm);
            canvas.IntersectClip(_scratch, clip.EvenOdd);
            _pendingClip = null;
        }
        _path = new PathBuilder();
    }

    private void FillPath(bool evenOdd)
    {
        if (_path.IsEmpty) return;
        if (_state.FillPattern is { } pattern)
        {
            FillWithPattern(_path, pattern, _currentResources, evenOdd);
            return;
        }
        _path.TransformedInto(_scratch, _state.Ctm);
        canvas.FillPath(_scratch, _state.FillColor, evenOdd);
    }

    private void StrokePath()
    {
        if (_path.IsEmpty) return;
        PathBuilder outline = StrokeBuilder.Build(_path, _state.LineWidth,
            _state.LineCap, _state.LineJoin, _state.MiterLimit, _state.Dash, _state.DashPhase);
        outline.TransformedInto(_scratch, _state.Ctm);
        canvas.FillPath(_scratch, _state.StrokeColor, evenOdd: false);
    }

    private PdfDictVal? _currentResources;

    private void SetColor(bool fill, string space,
        double c0, double c1, double c2, double c3, int count)
    {
        // Device color spaces are cached per interpreter and component
        // arrays reused in place: rg/g/k ops are per-element in generated
        // content and previously allocated a space + array each time.
        ColorSpace parsed = space switch
        {
            "DeviceGray" => _deviceGray ??=
                ColorSpace.Parse(doc, new PdfNameVal(space), null),
            "DeviceCMYK" => _deviceCmyk ??=
                ColorSpace.Parse(doc, new PdfNameVal(space), null),
            _ => _deviceRgb ??=
                ColorSpace.Parse(doc, new PdfNameVal(space), null),
        };
        double[] components = fill ? _state.FillComponents : _state.StrokeComponents;
        if (components.Length != count) components = new double[count];
        if (count > 0) components[0] = c0;
        if (count > 1) components[1] = c1;
        if (count > 2) components[2] = c2;
        if (count > 3) components[3] = c3;
        if (fill)
        {
            _state.FillSpace = parsed;
            _state.FillComponents = components;
            _state.FillPattern = null;
        }
        else
        {
            _state.StrokeSpace = parsed;
            _state.StrokeComponents = components;
            _state.StrokePattern = null;
        }
    }

    private void SetColorSpace(bool fill, List<PdfVal> ops, PdfDictVal? resources)
    {
        _currentResources = resources;
        if (ops.Count == 0) return;
        ColorSpace parsed = ColorSpace.Parse(doc, ops[0], resources);
        if (fill) { _state.FillSpace = parsed; _state.FillPattern = null; }
        else { _state.StrokeSpace = parsed; _state.StrokePattern = null; }
    }

    private void SetColorComponents(bool fill, List<PdfVal> ops)
    {
        string? pattern = null;
        int count = 0;
        foreach (PdfVal op in ops)
        {
            if (op is PdfNum) count++;
            else if (pattern is null && op is PdfNameVal name) pattern = name.Value;
        }
        if (count > 0)
        {
            double[] components = fill ? _state.FillComponents : _state.StrokeComponents;
            if (components.Length != count) components = new double[count];
            int i = 0;
            foreach (PdfVal op in ops)
                if (op is PdfNum num) components[i++] = num.Value;
            if (fill) _state.FillComponents = components;
            else _state.StrokeComponents = components;
        }
        if (fill) _state.FillPattern = pattern;
        else _state.StrokePattern = pattern;
    }

    private void ApplyExtGState(string? name, PdfDictVal? resources)
    {
        if (name is null || resources is null) return;
        PdfDictVal? states = doc.ResolveDict(resources.Get("ExtGState"));
        PdfDictVal? gs = states is null ? null : doc.ResolveDict(states.Get(name));
        if (gs is null) return;
        if (gs.Get("CA") is not null) _state.StrokeAlpha = Math.Clamp(doc.Num(gs.Get("CA"), 1), 0, 1);
        if (gs.Get("ca") is not null) _state.FillAlpha = Math.Clamp(doc.Num(gs.Get("ca"), 1), 0, 1);
        if (gs.Get("LW") is not null) _state.LineWidth = doc.Num(gs.Get("LW"), _state.LineWidth);
        if (gs.Get("LC") is not null) _state.LineCap = (int)doc.Num(gs.Get("LC"));
        if (gs.Get("LJ") is not null) _state.LineJoin = (int)doc.Num(gs.Get("LJ"));
        if (gs.Get("ML") is not null) _state.MiterLimit = doc.Num(gs.Get("ML"), _state.MiterLimit);
        if (doc.Resolve(gs.Get("D") ?? new PdfNull()) is PdfArr dashArray
            && dashArray.Items.Count >= 2
            && doc.Resolve(dashArray.Items[0]) is PdfArr dashValues)
        {
            _state.Dash = dashValues.Items.Select(v => doc.Num(v)).ToArray();
            if (_state.Dash.Length == 0) _state.Dash = null;
            _state.DashPhase = doc.Num(dashArray.Items[1]);
        }
        if (doc.Resolve(gs.Get("Font") ?? new PdfNull()) is PdfArr fontArray
            && fontArray.Items.Count >= 2
            && doc.ResolveDict(fontArray.Items[0]) is { } fontDict)
        {
            _state.Font = LoadFont(fontDict);
            _state.FontSize = doc.Num(fontArray.Items[1]);
        }
    }

    private PdfFont LoadFont(PdfDictVal dict)
    {
        if (!_fontCache.TryGetValue(dict, out PdfFont? font))
        {
            font = PdfFont.Load(doc, dict);
            _fontCache[dict] = font;
        }
        return font;
    }

    private void SetFont(string? name, double size, PdfDictVal? resources)
    {
        _currentResources = resources;
        _state.FontSize = size;
        if (name is null || resources is null) return;
        PdfDictVal? fonts = doc.ResolveDict(resources.Get("Font"));
        PdfDictVal? fontDict = fonts is null ? null : doc.ResolveDict(fonts.Get(name));
        if (fontDict is not null) _state.Font = LoadFont(fontDict);
    }

    private void MoveText(double tx, double ty, bool setLeading)
    {
        if (setLeading) _state.Leading = -ty;
        _lineMatrix = _lineMatrix.Concat(Matrix.Translate(tx, ty));
        _textMatrix = _lineMatrix;
    }

    private void ShowTextArray(PdfArr array, PdfDictVal? resources)
    {
        foreach (PdfVal item in array.Items)
        {
            switch (item)
            {
                case PdfStr s: ShowText(s.Bytes, resources); break;
                case PdfNum adjustment:
                    AdvanceText(-adjustment.Value / 1000.0 * _state.FontSize);
                    break;
            }
        }
    }

    private void AdvanceText(double dx)
    {
        _textMatrix = _textMatrix.Concat(
            Matrix.Translate(dx * _state.HScale / 100.0, 0));
    }

    private void ShowText(byte[] bytes, PdfDictVal? resources)
    {
        PdfFont? font = _state.Font;
        if (font is null) return;
        if (font.TwoByte)
        {
            for (int i = 0; i + 1 < bytes.Length; i += 2)
                ShowGlyph(font, (bytes[i] << 8) | bytes[i + 1], resources);
        }
        else
        {
            foreach (byte b in bytes) ShowGlyph(font, b, resources);
        }
    }

    private void ShowGlyph(PdfFont font, int code, PdfDictVal? resources)
    {
        GlyphInfo glyph = font.Glyph(code);
        if (_state.RenderMode != 3)
        {
            if (font.IsType3) PaintType3Glyph(font, code, resources);
            else PaintGlyph(glyph);
        }
        double advance = glyph.Width1000 / 1000.0 * _state.FontSize + _state.CharSpace;
        if (code == 32 && !font.TwoByte) advance += _state.WordSpace;
        AdvanceText(advance);
    }

    private void PaintGlyph(GlyphInfo glyph)
    {
        if (glyph.Font is null) return;
        PathBuilder? outline = glyph.Font.GlyphOutline(glyph.Gid);
        if (outline is null) return;
        double scale = _state.FontSize / glyph.Font.UnitsPerEm;
        var glyphMatrix = new Matrix(
            scale * _state.HScale / 100.0, 0,
            _state.Font is { Italic: true, UsesFallback: true } ? 0.2 * scale : 0,
            scale, 0, _state.Rise);
        Matrix device = _state.Ctm.Concat(_textMatrix).Concat(glyphMatrix);
        int mode = _state.RenderMode;
        if (mode is 0 or 2 or 4 or 6)
        {
            outline.TransformedInto(_scratch, device);
            canvas.FillPath(_scratch, _state.FillColor, evenOdd: false);
        }
        if (mode is 1 or 2 or 5 or 6)
        {
            // Stroke in user space: transform outline to user space first.
            Matrix user = _textMatrix.Concat(glyphMatrix);
            outline.TransformedInto(_scratch, user);
            double width = Math.Max(_state.LineWidth, _state.FontSize * 0.02);
            PathBuilder stroke = StrokeBuilder.Build(_scratch, width, 0, 0, 10, null, 0);
            stroke.TransformedInto(_scratch, _state.Ctm);
            canvas.FillPath(_scratch, _state.StrokeColor, evenOdd: false);
        }
    }

    private void PaintType3Glyph(PdfFont font, int code, PdfDictVal? resources)
    {
        if (_depth > 12) return;
        PdfDictVal dict = font.Dict;
        string glyphName = font.UnicodeFor(code).Length > 0
            ? GlyphNameFor(font, code) : "";
        PdfDictVal? charProcs = doc.ResolveDict(dict.Get("CharProcs"));
        if (charProcs is null || glyphName.Length == 0) return;
        if (doc.Resolve(charProcs.Get(glyphName) ?? new PdfNull()) is not PdfStreamVal proc)
            return;
        double[] fontMatrix = PdfFunction.Numbers(doc, dict.Get("FontMatrix"),
            [0.001, 0, 0, 0.001, 0, 0]);
        var glyphSpace = new Matrix(fontMatrix[0], fontMatrix[1], fontMatrix[2],
            fontMatrix[3], fontMatrix[4], fontMatrix[5]);
        var textSpace = new Matrix(
            _state.FontSize * _state.HScale / 100.0, 0, 0, _state.FontSize, 0, _state.Rise);
        Matrix savedCtm = _state.Ctm;
        _state.Ctm = savedCtm.Concat(_textMatrix).Concat(textSpace).Concat(glyphSpace);
        _depth++;
        try
        {
            Execute(doc.DecodeStream(proc),
                doc.ResolveDict(dict.Get("Resources")) ?? resources);
        }
        finally
        {
            _depth--;
            _state.Ctm = savedCtm;
        }
    }

    private string GlyphNameFor(PdfFont font, int code)
    {
        // Type3 Encoding Differences map code -> glyph name.
        if (doc.Resolve(font.Dict.Get("Encoding") ?? new PdfNull()) is PdfDictVal encoding
            && doc.Resolve(encoding.Get("Differences") ?? new PdfNull()) is PdfArr diffs)
        {
            int current = 0;
            foreach (PdfVal item in diffs.Items)
            {
                switch (doc.Resolve(item))
                {
                    case PdfNum n: current = (int)n.Value; break;
                    case PdfNameVal name:
                        if (current == code) return name.Value;
                        current++;
                        break;
                }
            }
        }
        return "";
    }

    private void DoXObject(string? name, PdfDictVal? resources)
    {
        _currentResources = resources;
        if (name is null || resources is null || _depth > 12) return;
        PdfDictVal? xobjects = doc.ResolveDict(resources.Get("XObject"));
        if (xobjects is null
            || doc.Resolve(xobjects.Get(name) ?? new PdfNull()) is not PdfStreamVal stream)
            return;
        string subtype = stream.Dict.GetName("Subtype") ?? "";
        if (subtype == "Image")
        {
            DecodedImage? image = ImageDecoder.Decode(doc, stream, resources, _state.FillColor);
            if (image is not null)
                canvas.DrawImage(image.Rgba, image.Width, image.Height,
                    _state.Ctm, _state.FillAlpha, image.Interpolate);
        }
        else if (subtype == "Form")
        {
            double[] matrixValues = PdfFunction.Numbers(doc, stream.Dict.Get("Matrix"),
                [1, 0, 0, 1, 0, 0]);
            var formMatrix = new Matrix(matrixValues[0], matrixValues[1], matrixValues[2],
                matrixValues[3], matrixValues[4], matrixValues[5]);
            _stack.Push((_state.Clone(), canvas.SnapshotClip()));
            _state.Ctm = _state.Ctm.Concat(formMatrix);
            if (doc.Box(stream.Dict.Get("BBox")) is { } bbox)
            {
                // Transform into scratch; consumed before nested Execute.
                var clip = new PathBuilder();
                clip.Rect(bbox[0], bbox[1], bbox[2] - bbox[0], bbox[3] - bbox[1]);
                clip.TransformedInto(_scratch, _state.Ctm);
                canvas.IntersectClip(_scratch, evenOdd: false);
            }
            PdfDictVal? formResources = doc.ResolveDict(stream.Dict.Get("Resources")) ?? resources;
            _depth++;
            try { Execute(doc.DecodeStream(stream), formResources); }
            finally
            {
                _depth--;
                (_state, byte[] clipSnapshot) = _stack.Pop();
                canvas.RestoreClip(clipSnapshot);
            }
        }
        // PostScript XObjects are ignored.
    }

    private void ExecuteInlineImage(byte[] content, PdfLexer lexer, PdfDictVal? resources)
    {
        _currentResources = resources;
        var dict = new Dictionary<string, PdfVal>();
        while (true)
        {
            lexer.SkipWs();
            if (lexer.Eof) return;
            string key = lexer.ReadKeyword();
            if (key == "ID")
            {
                // Single whitespace byte after ID is part of the delimiter.
                if (lexer.Pos < content.Length && content[lexer.Pos] is 32 or 10 or 13 or 9)
                    lexer.Pos++;
                break;
            }
            if (key.StartsWith('/'))
            {
                dict[key[1..]] = lexer.ParseValue();
            }
            else if (key.Length == 0)
            {
                lexer.Pos++;
            }
        }
        int dataStart = lexer.Pos;
        // EI is a whitespace-delimited token ("\nEI" is as common as
        // " EI"); unfiltered data is skipped by exact length so EI-like
        // bytes inside the image do not terminate it early, and a missing
        // " EI" no longer swallows the rest of the content stream.
        int dataEnd = InlineImageDataEnd(content, dataStart, dict);
        byte[] data = content.AsSpan(dataStart, dataEnd - dataStart).ToArray();
        lexer.Pos = SkipEiToken(content, dataEnd);
        // Normalize abbreviated keys.
        var normalized = new Dictionary<string, PdfVal>(dict);
        void Map(string abbrev, string full)
        {
            if (dict.TryGetValue(abbrev, out PdfVal? v)) normalized[full] = v;
        }
        Map("W", "Width"); Map("H", "Height"); Map("CS", "ColorSpace");
        Map("BPC", "BitsPerComponent"); Map("F", "Filter"); Map("DP", "DecodeParms");
        Map("D", "Decode"); Map("IM", "ImageMask"); Map("I", "Interpolate");
        // Abbreviated filter/color-space names.
        if (normalized.TryGetValue("Filter", out PdfVal? filterValue))
            normalized["Filter"] = ExpandAbbreviations(filterValue);
        if (normalized.TryGetValue("ColorSpace", out PdfVal? csValue))
            normalized["ColorSpace"] = ExpandAbbreviations(csValue);
        var stream = new PdfStreamVal(new PdfDictVal(normalized), data);
        DecodedImage? image = ImageDecoder.Decode(doc, stream, resources, _state.FillColor);
        if (image is not null)
            canvas.DrawImage(image.Rgba, image.Width, image.Height,
                _state.Ctm, _state.FillAlpha, image.Interpolate);
    }

    private static bool IsEiDelimiter(byte b) =>
        b is 0 or 9 or 10 or 12 or 13 or 32
            or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>'
            or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}'
            or (byte)'/' or (byte)'%';

    private static int FindEiToken(byte[] content, int from)
    {
        for (int i = Math.Max(0, from); i + 1 < content.Length; i++)
        {
            if (content[i] == (byte)'E' && content[i + 1] == (byte)'I'
                && i > 0 && IsEiDelimiter(content[i - 1])
                && (i + 2 >= content.Length || IsEiDelimiter(content[i + 2])))
                return i;
        }
        return content.Length;
    }

    private static int SkipEiToken(byte[] content, int dataEnd)
    {
        int ei = FindEiToken(content, dataEnd);
        return ei >= content.Length ? content.Length : ei + 2;
    }

    private static int InlineImageDataEnd(
        byte[] content, int dataStart, Dictionary<string, PdfVal> dict)
    {
        PdfVal? Get(params string[] keys)
        {
            foreach (string key in keys)
                if (dict.TryGetValue(key, out PdfVal? value)) return value;
            return null;
        }
        if (Get("F", "Filter") is null)
        {
            long Num(PdfVal? value, long fallback) =>
                value is PdfNum n ? (long)n.Value : fallback;
            long width = Num(Get("W", "Width"), -1);
            long height = Num(Get("H", "Height"), -1);
            bool mask = Get("IM", "ImageMask") is PdfBool { Value: true };
            long bpc = mask ? 1 : Num(Get("BPC", "BitsPerComponent"), 1);
            long components = mask ? 1 : (Get("CS", "ColorSpace") as PdfNameVal)?.Value switch
            {
                "G" or "DeviceGray" or "I" or "Indexed" => 1,
                "RGB" or "DeviceRGB" => 3,
                "CMYK" or "DeviceCMYK" => 4,
                _ => -1,
            };
            if (width > 0 && height > 0 && components > 0 && bpc > 0)
            {
                long length = (width * components * bpc + 7) / 8 * height;
                if (dataStart + length <= content.Length)
                    return (int)(dataStart + length);
            }
        }
        return FindEiToken(content, dataStart);
    }

    private static PdfVal ExpandAbbreviations(PdfVal value) => value switch
    {
        PdfNameVal n => new PdfNameVal(n.Value switch
        {
            "AHx" => "ASCIIHexDecode", "A85" => "ASCII85Decode",
            "LZW" => "LZWDecode", "Fl" => "FlateDecode", "RL" => "RunLengthDecode",
            "CCF" => "CCITTFaxDecode", "DCT" => "DCTDecode",
            "G" => "DeviceGray", "RGB" => "DeviceRGB", "CMYK" => "DeviceCMYK",
            "I" => "Indexed",
            _ => n.Value,
        }),
        PdfArr array => new PdfArr(array.Items.Select(ExpandAbbreviations).ToList()),
        _ => value,
    };

    private void FillWithPattern(PathBuilder path, string patternName,
        PdfDictVal? resources, bool evenOdd)
    {
        PdfDictVal? patterns = resources is null
            ? null : doc.ResolveDict(resources.Get("Pattern"));
        PdfVal? patternValue = patterns?.Get(patternName);
        if (patternValue is null) return;
        PdfVal resolved = doc.Resolve(patternValue);
        PdfDictVal? patternDict = resolved switch
        {
            PdfDictVal d => d,
            PdfStreamVal s => s.Dict,
            _ => null,
        };
        if (patternDict is null) return;
        int patternType = (int)doc.Num(patternDict.Get("PatternType"));
        if (patternType == 2)
        {
            PaintShadingDict(doc.ResolveDict(patternDict.Get("Shading")),
                patternDict, path, evenOdd);
            return;
        }
        if (patternType == 1 && resolved is PdfStreamVal tiling && _depth <= 12)
        {
            PaintTilingPattern(tiling, path, resources, evenOdd);
        }
    }

    private void PaintTilingPattern(PdfStreamVal tiling, PathBuilder path,
        PdfDictVal? resources, bool evenOdd)
    {
        PdfDictVal dict = tiling.Dict;
        double[] bbox = doc.Box(dict.Get("BBox")) ?? [0, 0, 10, 10];
        double xStep = doc.Num(dict.Get("XStep"), bbox[2] - bbox[0]);
        double yStep = doc.Num(dict.Get("YStep"), bbox[3] - bbox[1]);
        if (xStep == 0 || yStep == 0) return;
        double[] matrixValues = PdfFunction.Numbers(doc, dict.Get("Matrix"),
            [1, 0, 0, 1, 0, 0]);
        var patternMatrix = new Matrix(matrixValues[0], matrixValues[1], matrixValues[2],
            matrixValues[3], matrixValues[4], matrixValues[5]);
        // Path bounds in pattern space (approximate via inverse of CTM*pattern).
        Matrix patternToDevice = initialCtm.Concat(patternMatrix);
        if (!patternToDevice.TryInvert(out Matrix deviceToPattern)) return;
        PathBuilder devicePath = path.Transformed(_state.Ctm);
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (List<PointD> sub in devicePath.Subpaths)
            foreach (PointD p in sub)
            {
                (double px, double py) = deviceToPattern.Apply(p.X, p.Y);
                minX = Math.Min(minX, px); maxX = Math.Max(maxX, px);
                minY = Math.Min(minY, py); maxY = Math.Max(maxY, py);
            }
        if (minX == double.MaxValue) return;
        byte[] clipSnapshot = canvas.SnapshotClip();
        GraphicsState saved = _state.Clone();
        canvas.IntersectClip(devicePath, evenOdd);
        byte[] content = doc.DecodeStream(tiling);
        PdfDictVal? patternResources = doc.ResolveDict(dict.Get("Resources")) ?? resources;
        int tiles = 0;
        double startX = Math.Floor((minX - bbox[0]) / xStep) * xStep;
        double startY = Math.Floor((minY - bbox[1]) / yStep) * yStep;
        for (double ty = startY; ty < maxY && tiles < 10_000; ty += Math.Abs(yStep))
        {
            for (double tx = startX; tx < maxX && tiles < 10_000; tx += Math.Abs(xStep))
            {
                tiles++;
                _state = saved.Clone();
                _state.Ctm = patternToDevice.Concat(Matrix.Translate(tx, ty));
                // Clip each tile to its BBox.
                byte[] tileClip = canvas.SnapshotClip();
                var tileBox = new PathBuilder();
                tileBox.Rect(bbox[0], bbox[1], bbox[2] - bbox[0], bbox[3] - bbox[1]);
                canvas.IntersectClip(tileBox.Transformed(_state.Ctm), evenOdd: false);
                _depth++;
                try { Execute(content, patternResources); }
                finally { _depth--; }
                canvas.RestoreClip(tileClip);
            }
        }
        _state = saved;
        canvas.RestoreClip(clipSnapshot);
    }

    private void PaintShading(string? name, PdfDictVal? resources, PathBuilder? clipPath)
    {
        _currentResources = resources;
        if (name is null || resources is null) return;
        PdfDictVal? shadings = doc.ResolveDict(resources.Get("Shading"));
        PdfDictVal? shading = shadings is null ? null : doc.ResolveDict(shadings.Get(name));
        if (shading is null) return;
        PaintShadingDict(shading, null, clipPath, evenOdd: false);
    }

    private void PaintShadingDict(PdfDictVal? shading, PdfDictVal? patternDict,
        PathBuilder? clipPath, bool evenOdd)
    {
        if (shading is null) return;
        int type = (int)doc.Num(shading.Get("ShadingType"));
        if (type is not (2 or 3))
        {
            // Mesh shadings (types 1, 4-7): flat fallback with the first
            // function color so content stays visible (documented limit).
            RgbaColor flat = ShadingColor(shading, 0);
            if (clipPath is not null)
                canvas.FillPath(clipPath.Transformed(_state.Ctm),
                    flat.WithAlpha(_state.FillAlpha), evenOdd);
            return;
        }
        double[] coords = PdfFunction.Numbers(doc, shading.Get("Coords"), []);
        double[] domain = PdfFunction.Numbers(doc, shading.Get("Domain"), [0, 1]);
        bool[] extend = [false, false];
        if (doc.Resolve(shading.Get("Extend") ?? new PdfNull()) is PdfArr extendArray)
        {
            for (int i = 0; i < Math.Min(2, extendArray.Items.Count); i++)
                extend[i] = doc.Resolve(extendArray.Items[i]) is PdfBool { Value: true };
        }
        Matrix shadingToDevice;
        if (patternDict is not null)
        {
            double[] mv = PdfFunction.Numbers(doc, patternDict.Get("Matrix"),
                [1, 0, 0, 1, 0, 0]);
            shadingToDevice = initialCtm.Concat(
                new Matrix(mv[0], mv[1], mv[2], mv[3], mv[4], mv[5]));
        }
        else
        {
            shadingToDevice = _state.Ctm;
        }
        if (!shadingToDevice.TryInvert(out Matrix deviceToShading)) return;
        PathBuilder? deviceClip = clipPath?.Transformed(_state.Ctm);
        double alpha = _state.FillAlpha;
        canvas.FillShading(deviceClip, (dx, dy) =>
        {
            (double x, double y) = deviceToShading.Apply(dx, dy);
            double? t = type == 2
                ? AxialParameter(coords, x, y)
                : RadialParameter(coords, x, y);
            if (t is null) return null;
            double param = t.Value;
            if (param < domain[0])
            {
                if (!extend[0]) return BackgroundColor(shading, alpha);
                param = domain[0];
            }
            if (param > domain[1])
            {
                if (!extend[1]) return BackgroundColor(shading, alpha);
                param = domain[1];
            }
            return ShadingColor(shading, param).WithAlpha(alpha);
        });
        _ = evenOdd;
    }

    private RgbaColor? BackgroundColor(PdfDictVal shading, double alpha)
    {
        if (shading.Get("Background") is null) return null;
        ColorSpace space = ColorSpace.Parse(doc, shading.Get("ColorSpace"), _currentResources);
        double[] components = PdfFunction.Numbers(doc, shading.Get("Background"), []);
        return space.ToRgb(components, alpha);
    }

    private RgbaColor ShadingColor(PdfDictVal shading, double t)
    {
        ColorSpace space = ColorSpace.Parse(doc, shading.Get("ColorSpace"), _currentResources);
        PdfVal? function = shading.Get("Function");
        double[]? components;
        if (function is not null && doc.Resolve(function) is PdfArr functions)
        {
            components = functions.Items
                .Select(f => PdfFunction.Evaluate(doc, f, [t])?[0] ?? 0).ToArray();
        }
        else
        {
            components = PdfFunction.Evaluate(doc, function, [t]);
        }
        return space.ToRgb(components ?? [t], 1);
    }

    private static double? AxialParameter(double[] coords, double x, double y)
    {
        if (coords.Length < 4) return null;
        double dx = coords[2] - coords[0], dy = coords[3] - coords[1];
        double lengthSq = dx * dx + dy * dy;
        if (lengthSq < 1e-12) return 0;
        return ((x - coords[0]) * dx + (y - coords[1]) * dy) / lengthSq;
    }

    private static double? RadialParameter(double[] coords, double x, double y)
    {
        if (coords.Length < 6) return null;
        double x0 = coords[0], y0 = coords[1], r0 = coords[2];
        double x1 = coords[3], y1 = coords[4], r1 = coords[5];
        double dx = x1 - x0, dy = y1 - y0, dr = r1 - r0;
        double fx = x - x0, fy = y - y0;
        double a = dx * dx + dy * dy - dr * dr;
        double b = -2 * (fx * dx + fy * dy + r0 * dr);
        double c = fx * fx + fy * fy - r0 * r0;
        if (Math.Abs(a) < 1e-12)
        {
            if (Math.Abs(b) < 1e-12) return null;
            return -c / b;
        }
        double discriminant = b * b - 4 * a * c;
        if (discriminant < 0) return null;
        double sqrt = Math.Sqrt(discriminant);
        double t1 = (-b + sqrt) / (2 * a);
        double t2 = (-b - sqrt) / (2 * a);
        // Prefer the larger root whose radius is non-negative.
        foreach (double t in new[] { Math.Max(t1, t2), Math.Min(t1, t2) })
            if (r0 + t * dr >= 0) return t;
        return Math.Max(t1, t2);
    }
}
