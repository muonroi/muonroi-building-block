// Typed Pdf* exceptions are the public error contract.
#pragma warning disable MSTD0001, MSTD0002
using System.Text.Json;

namespace Muonroi.Pdf.Ocr;

/// <summary>One line of OCR words (grouped by vertical overlap, left→right).</summary>
public sealed record PdfOcrLine(IReadOnlyList<PdfOcrWord> Words, PdfOcrBox Box)
{
    /// <summary>Line text, words joined with single spaces.</summary>
    public string Text => string.Join(" ", Words.Select(w => w.Text));
}

/// <summary>A block of consecutive lines (paragraph / region).</summary>
public sealed record PdfOcrBlock(IReadOnlyList<PdfOcrLine> Lines, PdfOcrBox Box)
{
    /// <summary>Block text, lines joined with newlines.</summary>
    public string Text => string.Join("\n", Lines.Select(l => l.Text));
}

/// <summary>
/// Layout analysis over OCR words: groups words into lines and blocks by
/// geometry (robust across engines, unlike block/line indexes alone).
/// </summary>
public static class PdfOcrLayoutAnalyzer
{
    /// <summary>Group words into lines by vertical overlap.</summary>
    public static IReadOnlyList<PdfOcrLine> GetLines(PdfOcrResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var lines = new List<List<PdfOcrWord>>();
        foreach (PdfOcrWord word in result.Words
                     .OrderBy(w => w.Box.Y + w.Box.Height / 2.0).ThenBy(w => w.Box.X))
        {
            List<PdfOcrWord>? line = lines.LastOrDefault(candidate =>
            {
                int top = candidate.Min(w => w.Box.Y);
                int bottom = candidate.Max(w => w.Box.Y + w.Box.Height);
                int overlap = Math.Min(bottom, word.Box.Y + word.Box.Height)
                    - Math.Max(top, word.Box.Y);
                return overlap > 0.4 * Math.Min(bottom - top, word.Box.Height);
            });
            if (line is null) lines.Add(line = []);
            line.Add(word);
        }
        return lines
            .Select(words => words.OrderBy(w => w.Box.X).ToArray())
            .OrderBy(words => words.Min(w => w.Box.Y))
            .Select(words => new PdfOcrLine(words, Union(words.Select(w => w.Box))))
            .ToArray();
    }

    /// <summary>Group lines into blocks split by large vertical gaps.</summary>
    public static IReadOnlyList<PdfOcrBlock> GetBlocks(PdfOcrResult result)
    {
        IReadOnlyList<PdfOcrLine> lines = GetLines(result);
        if (lines.Count == 0) return [];
        double medianHeight = Median(lines.Select(l => (double)l.Box.Height));
        var blocks = new List<List<PdfOcrLine>> { new() { lines[0] } };
        for (int i = 1; i < lines.Count; i++)
        {
            int gap = lines[i].Box.Y - (lines[i - 1].Box.Y + lines[i - 1].Box.Height);
            if (gap > 1.6 * medianHeight) blocks.Add([]);
            blocks[^1].Add(lines[i]);
        }
        return blocks.Select(block => new PdfOcrBlock(block,
            Union(block.Select(l => l.Box)))).ToArray();
    }

    internal static PdfOcrBox Union(IEnumerable<PdfOcrBox> boxes)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (PdfOcrBox box in boxes)
        {
            x0 = Math.Min(x0, box.X); y0 = Math.Min(y0, box.Y);
            x1 = Math.Max(x1, box.X + box.Width);
            y1 = Math.Max(y1, box.Y + box.Height);
        }
        return x0 == int.MaxValue
            ? new PdfOcrBox(0, 0, 0, 0)
            : new PdfOcrBox(x0, y0, x1 - x0, y1 - y0);
    }

    internal static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }
}

/// <summary>Options for <see cref="PdfOcrTableExtractor"/>.</summary>
public sealed record PdfOcrTableOptions
{
    /// <summary>Minimum rows for a detected table. Default 2.</summary>
    public int MinRows { get; init; } = 2;

    /// <summary>Minimum columns for a detected table. Default 2.</summary>
    public int MinColumns { get; init; } = 2;

    /// <summary>
    /// Use ruling-line detection when a page image is supplied. Default true.
    /// Whitespace inference is the fallback (and the only mode without image).
    /// </summary>
    public bool UseRulingLines { get; init; } = true;

    /// <summary>
    /// Horizontal gap (multiple of median word height) that separates table
    /// cells within a line in whitespace mode. Default 1.4.
    /// </summary>
    public double CellGapFactor { get; init; } = 1.4;
}

/// <summary>One table cell with its words and confidence.</summary>
public sealed record PdfOcrTableCell(
    int Row, int Column, string Text, PdfOcrBox Box,
    IReadOnlyList<PdfOcrWord> Words)
{
    /// <summary>Mean word confidence in the cell (0 when empty).</summary>
    public double MeanConfidence =>
        Words.Count == 0 ? 0 : Words.Average(w => w.Confidence);

    /// <summary>True when any word in the cell was flagged low-confidence.</summary>
    public bool HasLowConfidenceWord => Words.Any(w => w.IsLowConfidence);
}

/// <summary>A detected table: row-major cells plus JSON/CSV export.</summary>
public sealed record PdfOcrTable(
    PdfOcrBox Box, int RowCount, int ColumnCount,
    IReadOnlyList<PdfOcrTableCell> Cells, bool HasRulingLines)
{
    /// <summary>Cell text as a rectangular grid [row][column].</summary>
    public string[][] ToTextGrid()
    {
        var grid = new string[RowCount][];
        for (int r = 0; r < RowCount; r++)
        {
            grid[r] = new string[ColumnCount];
            Array.Fill(grid[r], "");
        }
        foreach (PdfOcrTableCell cell in Cells)
            grid[cell.Row][cell.Column] = cell.Text;
        return grid;
    }

    /// <summary>Structured JSON: dimensions, ruling flag, rows grid, cells
    /// with boxes/confidences.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream,
                   new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("rowCount", RowCount);
            writer.WriteNumber("columnCount", ColumnCount);
            writer.WriteBoolean("hasRulingLines", HasRulingLines);
            writer.WriteStartArray("rows");
            foreach (string[] row in ToTextGrid())
            {
                writer.WriteStartArray();
                foreach (string value in row) writer.WriteStringValue(value);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("cells");
            foreach (PdfOcrTableCell cell in Cells)
            {
                writer.WriteStartObject();
                writer.WriteNumber("row", cell.Row);
                writer.WriteNumber("column", cell.Column);
                writer.WriteString("text", cell.Text);
                writer.WriteNumber("meanConfidence",
                    Math.Round(cell.MeanConfidence, 1));
                writer.WriteBoolean("hasLowConfidenceWord", cell.HasLowConfidenceWord);
                writer.WriteStartObject("box");
                writer.WriteNumber("x", cell.Box.X);
                writer.WriteNumber("y", cell.Box.Y);
                writer.WriteNumber("width", cell.Box.Width);
                writer.WriteNumber("height", cell.Box.Height);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>RFC 4180 CSV of the text grid.</summary>
    public string ToCsv()
    {
        var builder = new StringBuilder();
        foreach (string[] row in ToTextGrid())
        {
            builder.AppendJoin(",", row.Select(EscapeCsv)).Append("\r\n");
        }
        return builder.ToString();

        static string EscapeCsv(string value) =>
            value.Contains(',') || value.Contains('"') || value.Contains('\n')
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
    }
}

/// <summary>A detected horizontal or vertical ruling line (pixel coords).</summary>
public sealed record PdfOcrRulingLine(bool Horizontal, int Position, int Start, int End);

/// <summary>
/// Table extraction from OCR words. Two strategies: (1) ruling-line grid
/// inference when the page image (same coordinate space as the words) has
/// drawn borders; (2) whitespace inference — lines split into cells by large
/// horizontal gaps, columns aligned across consecutive rows. Typical
/// invoices (border-bottom rows, aligned amount column) work via (2).
/// </summary>
public static class PdfOcrTableExtractor
{
    /// <summary>Extract tables from OCR words alone (whitespace inference).</summary>
    public static IReadOnlyList<PdfOcrTable> ExtractTables(PdfOcrResult result,
        PdfOcrTableOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        options ??= new PdfOcrTableOptions();
        return ExtractWhitespace(result, options);
    }

    /// <summary>
    /// Extract tables using the page image for ruling-line detection, with
    /// whitespace inference as fallback. The image must be in the same
    /// coordinate space as the word boxes (e.g. both original, or both
    /// preprocessed).
    /// </summary>
    public static IReadOnlyList<PdfOcrTable> ExtractTables(PdfOcrResult result,
        byte[] rgba, int width, int height, PdfOcrTableOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(rgba);
        options ??= new PdfOcrTableOptions();
        if (options.UseRulingLines)
        {
            IReadOnlyList<PdfOcrTable> ruled = ExtractRuled(result, rgba, width, height, options);
            if (ruled.Count > 0) return ruled;
        }
        return ExtractWhitespace(result, options);
    }

    /// <summary>Detect long horizontal/vertical dark runs (table borders).</summary>
    public static IReadOnlyList<PdfOcrRulingLine> DetectRulingLines(
        byte[] rgba, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        byte[] gray = PdfOcrPreprocessor.ToGrayscale(rgba, width, height);
        int threshold = Math.Min(PdfOcrPreprocessor.OtsuThreshold(gray), 220);
        int minHorizontal = Math.Max(40, width / 12);
        int minVertical = Math.Max(40, height / 16);
        var lines = new List<PdfOcrRulingLine>();

        // Horizontal: per row, longest dark run (tolerating small gaps where
        // noise/binarization fragmented the border); merge adjacent rows.
        var rowRuns = new (int Start, int End)?[height];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            rowRuns[y] = LongestRun(minHorizontal, width,
                x => gray[row + x] <= threshold);
        }
        MergeRuns(rowRuns, horizontal: true, lines);

        var colRuns = new (int Start, int End)?[width];
        for (int x = 0; x < width; x++)
            colRuns[x] = LongestRun(minVertical, height,
                y => gray[y * width + x] <= threshold);
        MergeRuns(colRuns, horizontal: false, lines);
        return lines;
    }

    private static (int Start, int End)? LongestRun(int minLength, int length,
        Func<int, bool> isDark)
    {
        const int maxGap = 4;
        (int, int)? best = null;
        int runStart = -1, lastDark = -1, darkCount = 0;
        for (int i = 0; i <= length; i++)
        {
            bool dark = i < length && isDark(i);
            if (dark)
            {
                if (runStart < 0) { runStart = i; darkCount = 0; }
                lastDark = i;
                darkCount++;
            }
            else if (runStart >= 0 && i - lastDark > maxGap)
            {
                int runLength = lastDark + 1 - runStart;
                // Mostly-dark run (not text strokes bridging a gap).
                if (runLength >= minLength && darkCount > runLength * 0.7
                    && (best is null || runLength > best.Value.Item2 - best.Value.Item1))
                    best = (runStart, lastDark + 1);
                runStart = -1;
            }
        }
        return best;
    }

    private static void MergeRuns((int Start, int End)?[] runs, bool horizontal,
        List<PdfOcrRulingLine> lines)
    {
        int i = 0;
        while (i < runs.Length)
        {
            if (runs[i] is not { } run) { i++; continue; }
            int j = i;
            // Adjacent rows/cols with overlapping extent = one thick line.
            while (j + 1 < runs.Length && runs[j + 1] is { } next
                   && next.Start < run.End && run.Start < next.End)
            {
                j++;
                run = (Math.Min(run.Start, runs[j]!.Value.Start),
                    Math.Max(run.End, runs[j]!.Value.End));
            }
            if (j - i + 1 <= 8) // thicker than 8px is a filled band, not a rule
                lines.Add(new PdfOcrRulingLine(horizontal, (i + j) / 2, run.Start, run.End));
            i = j + 1;
        }
    }

    private static IReadOnlyList<PdfOcrTable> ExtractRuled(PdfOcrResult result,
        byte[] rgba, int width, int height, PdfOcrTableOptions options)
    {
        IReadOnlyList<PdfOcrRulingLine> lines = DetectRulingLines(rgba, width, height);
        PdfOcrRulingLine[] horizontals = lines.Where(l => l.Horizontal)
            .OrderBy(l => l.Position).ToArray();
        PdfOcrRulingLine[] verticals = lines.Where(l => !l.Horizontal)
            .OrderBy(l => l.Position).ToArray();
        if (horizontals.Length < options.MinRows + 1
            || verticals.Length < options.MinColumns + 1)
            return [];

        // Grid extent: verticals must span most of the horizontal stack.
        int top = horizontals[0].Position, bottom = horizontals[^1].Position;
        PdfOcrRulingLine[] spanning = verticals
            .Where(v => v.Start <= top + 4 && v.End >= bottom - 4).ToArray();
        if (spanning.Length < options.MinColumns + 1) return [];
        int left = spanning[0].Position, right = spanning[^1].Position;
        PdfOcrRulingLine[] rows = horizontals
            .Where(h => h.Start <= left + 4 && h.End >= right - 4).ToArray();
        if (rows.Length < options.MinRows + 1) return [];

        int rowCount = rows.Length - 1, columnCount = spanning.Length - 1;
        var cells = new List<PdfOcrTableCell>();
        for (int r = 0; r < rowCount; r++)
        {
            for (int c = 0; c < columnCount; c++)
            {
                var box = new PdfOcrBox(spanning[c].Position, rows[r].Position,
                    spanning[c + 1].Position - spanning[c].Position,
                    rows[r + 1].Position - rows[r].Position);
                PdfOcrWord[] words = result.Words
                    .Where(w => w.Text.Any(char.IsLetterOrDigit))
                    .Where(w => CenterInside(w.Box, box))
                    .OrderBy(w => w.Box.Y).ThenBy(w => w.Box.X).ToArray();
                cells.Add(new PdfOcrTableCell(r, c,
                    string.Join(" ", words.Select(w => w.Text)), box, words));
            }
        }
        // A grid whose cells hold almost no words is probably page furniture.
        if (cells.Count(cell => cell.Words.Count > 0) < rowCount)
            return [];
        return [new PdfOcrTable(
            new PdfOcrBox(left, top, right - left, bottom - top),
            rowCount, columnCount, cells, HasRulingLines: true)];
    }

    private static bool CenterInside(PdfOcrBox word, PdfOcrBox cell)
    {
        int cx = word.X + word.Width / 2, cy = word.Y + word.Height / 2;
        return cx >= cell.X && cx < cell.X + cell.Width
            && cy >= cell.Y && cy < cell.Y + cell.Height;
    }

    private static IReadOnlyList<PdfOcrTable> ExtractWhitespace(PdfOcrResult result,
        PdfOcrTableOptions options)
    {
        // Drop border/rule artifacts recognized as words ("|", "_"): no
        // alphanumeric content, and they break segment alignment.
        result = new PdfOcrResult(result.Words
            .Where(w => w.Text.Any(char.IsLetterOrDigit)).ToArray());
        IReadOnlyList<PdfOcrLine> lines = PdfOcrLayoutAnalyzer.GetLines(result);
        if (lines.Count < options.MinRows) return [];
        double medianHeight = PdfOcrLayoutAnalyzer.Median(
            result.Words.Select(w => (double)w.Box.Height));
        double gapThreshold = Math.Max(18, options.CellGapFactor * medianHeight);

        // Split each line into cell segments by large horizontal gaps.
        var segmented = lines.Select(line =>
        {
            var segments = new List<List<PdfOcrWord>> { new() { line.Words[0] } };
            for (int i = 1; i < line.Words.Count; i++)
            {
                PdfOcrWord previous = line.Words[i - 1], word = line.Words[i];
                int gap = word.Box.X - (previous.Box.X + previous.Box.Width);
                if (gap > gapThreshold) segments.Add([]);
                segments[^1].Add(word);
            }
            return (Line: line, Segments: segments);
        }).ToArray();

        var tables = new List<PdfOcrTable>();
        int index = 0;
        while (index < segmented.Length)
        {
            if (segmented[index].Segments.Count < options.MinColumns)
            {
                index++;
                continue;
            }
            // Grow a run of consecutive multi-segment lines with the same
            // segment count and roughly aligned segment starts.
            int columns = segmented[index].Segments.Count;
            int end = index;
            while (end + 1 < segmented.Length
                   && segmented[end + 1].Segments.Count == columns
                   && ColumnsAlign(segmented[index].Segments,
                       segmented[end + 1].Segments, medianHeight))
                end++;
            int rowCount = end - index + 1;
            if (rowCount >= options.MinRows)
            {
                tables.Add(BuildWhitespaceTable(segmented, index, end, columns));
                index = end + 1;
            }
            else index++;
        }
        return tables;
    }

    private static bool ColumnsAlign(List<List<PdfOcrWord>> reference,
        List<List<PdfOcrWord>> candidate, double medianHeight)
    {
        double tolerance = Math.Max(30, 3 * medianHeight);
        for (int c = 1; c < reference.Count; c++)
        {
            int referenceStart = reference[c].Min(w => w.Box.X);
            int referenceEnd = reference[c].Max(w => w.Box.X + w.Box.Width);
            int candidateStart = candidate[c].Min(w => w.Box.X);
            int candidateEnd = candidate[c].Max(w => w.Box.X + w.Box.Width);
            // Aligned if starts or ends (right-aligned amounts) are close.
            if (Math.Abs(referenceStart - candidateStart) > tolerance
                && Math.Abs(referenceEnd - candidateEnd) > tolerance)
                return false;
        }
        return true;
    }

    private static PdfOcrTable BuildWhitespaceTable(
        (PdfOcrLine Line, List<List<PdfOcrWord>> Segments)[] segmented,
        int start, int end, int columns)
    {
        var cells = new List<PdfOcrTableCell>();
        for (int r = start; r <= end; r++)
        {
            for (int c = 0; c < columns; c++)
            {
                PdfOcrWord[] words = segmented[r].Segments[c].ToArray();
                cells.Add(new PdfOcrTableCell(r - start, c,
                    string.Join(" ", words.Select(w => w.Text)),
                    PdfOcrLayoutAnalyzer.Union(words.Select(w => w.Box)), words));
            }
        }
        PdfOcrBox box = PdfOcrLayoutAnalyzer.Union(
            segmented.Skip(start).Take(end - start + 1).Select(s => s.Line.Box));
        return new PdfOcrTable(box, end - start + 1, columns, cells,
            HasRulingLines: false);
    }
}
