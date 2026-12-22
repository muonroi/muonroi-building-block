namespace Muonroi.Pdf.Internal.Export;

/// <summary>A cell placed on the table grid, honouring colspan/rowspan occupancy.</summary>
internal sealed record PlacedCell(DocumentCell Cell, int Row, int Column);

/// <summary>
/// Expands table rows onto a rectangular grid so Excel merges and Word
/// gridSpan/vMerge agree on column positions.
/// </summary>
internal sealed class TableGrid
{
    private TableGrid(int columnCount, IReadOnlyList<IReadOnlyList<PlacedCell>> rows)
    {
        ColumnCount = columnCount;
        Rows = rows;
    }

    internal int ColumnCount { get; }

    /// <summary>Placed cells per row (only anchor cells; covered slots are absent).</summary>
    internal IReadOnlyList<IReadOnlyList<PlacedCell>> Rows { get; }

    internal static TableGrid Place(IReadOnlyList<IReadOnlyList<DocumentCell>> rows)
    {
        var occupied = new HashSet<(int Row, int Column)>();
        var placedRows = new List<IReadOnlyList<PlacedCell>>(rows.Count);
        int columnCount = 0;

        for (int r = 0; r < rows.Count; r++)
        {
            var placed = new List<PlacedCell>();
            int column = 0;
            foreach (DocumentCell cell in rows[r])
            {
                while (occupied.Contains((r, column)))
                    column++;
                placed.Add(new PlacedCell(cell, r, column));
                for (int dr = 0; dr < cell.RowSpan; dr++)
                {
                    for (int dc = 0; dc < cell.ColSpan; dc++)
                    {
                        if (dr != 0 || dc != 0)
                            occupied.Add((r + dr, column + dc));
                    }
                }
                column += cell.ColSpan;
                columnCount = Math.Max(columnCount, column);
            }
            placedRows.Add(placed);
        }

        return new TableGrid(Math.Max(columnCount, 1), placedRows);
    }
}
