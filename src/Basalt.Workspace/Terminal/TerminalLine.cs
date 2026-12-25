namespace Basalt.Workspace.Terminal;

/// <summary>One row of the grid, with what is needed to join it to its neighbour when the window changes width.</summary>
internal sealed class TerminalLine
{
    public TerminalLine(int columns) => Cells = new TerminalCell[columns];

    public TerminalCell[] Cells { get; }

    /// <summary>
    /// True when the text went on to the next row because it reached the right edge, rather than because the
    /// program ended the line. Copying joins such rows, and a change of width reflows them.
    /// </summary>
    public bool Wrapped { get; set; }

    /// <summary>
    /// True when the last cell was left empty because a wide character did not fit in it, so that cell is not
    /// part of the text.
    /// </summary>
    public bool LeavesLastCellEmpty { get; set; }

    public TerminalLine Copy()
    {
        var copy = new TerminalLine(Cells.Length) { Wrapped = Wrapped, LeavesLastCellEmpty = LeavesLastCellEmpty };
        Array.Copy(Cells, copy.Cells, Cells.Length);

        return copy;
    }

    /// <summary>Empties a range of cells to the given background, as erasing does.</summary>
    public void Erase(int from, int to, TerminalStyle style)
    {
        var first = Math.Max(0, from);
        var last = Math.Min(Cells.Length - 1, to);
        var blank = TerminalCell.Blank(new TerminalStyle(TerminalColor.Default, style.Background, TerminalAttributes.None));

        for (var column = first; column <= last; column++) Cells[column] = blank;

        // Half of a wide character left behind would draw as a fragment.
        if (first > 0 && Cells[first - 1].Span == TerminalCellSpan.WideHead) Cells[first - 1] = blank;
        if (last + 1 < Cells.Length && Cells[last + 1].Span == TerminalCellSpan.WideTail) Cells[last + 1] = blank;

        if (last == Cells.Length - 1)
        {
            Wrapped = false;
            LeavesLastCellEmpty = false;
        }
    }

    /// <summary>Index one past the last cell that holds anything, drawn or coloured.</summary>
    public int UsedLength()
    {
        for (var column = Cells.Length - 1; column >= 0; column--)
        {
            if (!IsBlankCell(Cells[column])) return column + 1;
        }

        return 0;
    }

    /// <summary>True for a cell with no text and no background colour, which erasing it again would not change.</summary>
    public static bool IsBlankCell(in TerminalCell cell) =>
        cell.IsEmpty && cell.Style.Background == TerminalColor.Default;

    public bool IsBlank => UsedLength() == 0;
}

/// <summary>
/// The lines that have scrolled off the top, oldest first, in a ring so that dropping the oldest costs nothing
/// however long the history is.
/// </summary>
internal sealed class TerminalHistory
{
    private TerminalLine[] _lines = new TerminalLine[64];
    private int _first;

    public int Count { get; private set; }

    public TerminalLine this[int index] => _lines[(_first + index) % _lines.Length];

    public void Add(TerminalLine line)
    {
        if (Count == _lines.Length) Grow();

        _lines[(_first + Count) % _lines.Length] = line;
        Count++;
    }

    /// <summary>Drops the oldest lines until at most <paramref name="limit"/> remain, and returns how many went.</summary>
    public int TrimTo(int limit)
    {
        var excess = Count - Math.Max(0, limit);
        if (excess <= 0) return 0;

        for (var dropped = 0; dropped < excess; dropped++)
        {
            _lines[_first] = null!;
            _first = (_first + 1) % _lines.Length;
        }

        Count -= excess;

        return excess;
    }

    public void Clear()
    {
        Array.Clear(_lines);
        _first = 0;
        Count = 0;
    }

    private void Grow()
    {
        var larger = new TerminalLine[_lines.Length * 2];

        for (var index = 0; index < Count; index++) larger[index] = this[index];

        _lines = larger;
        _first = 0;
    }
}
