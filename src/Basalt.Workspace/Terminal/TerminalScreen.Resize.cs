namespace Basalt.Workspace.Terminal;

// Changing the size of the grid. The main screen keeps its text: lines that wrapped are joined and split again at
// the new width, as the terminals people use every day do, and the cursor stays on the character it was on. The
// alternate screen belongs to a program that redraws it on the size signal, so it is cut or padded.
public sealed partial class TerminalScreen
{
    /// <summary>Changes the grid size, keeping the text. Sizes below one or above the limits are clamped.</summary>
    public void Resize(int columns, int rows)
    {
        columns = Math.Clamp(columns, 1, MaxColumns);
        rows = Math.Clamp(rows, 1, MaxRows);

        lock (_gate)
        {
            if (columns == _columns && rows == _rowCount) return;

            var mainCursor = _alternateActive ? _cursorBeforeAlternate : CaptureCursor();
            var reflowed = ReflowMainScreen(columns, rows, mainCursor);

            if (_alternateActive) ResizeAlternateScreen(columns, rows);
            else _alternateRows = NewRows(rows, columns);

            _columns = columns;
            _rowCount = rows;
            _tabStops = DefaultTabStops(columns);
            _heldSnapshot = null;
            _rows = _alternateActive ? _alternateRows : _mainRows;

            if (_alternateActive)
            {
                _cursorBeforeAlternate = mainCursor with { Row = reflowed.Row, Column = reflowed.Column };
                _cursorRow = Math.Clamp(_cursorRow, 0, rows - 1);
                _cursorColumn = Math.Clamp(_cursorColumn, 0, columns - 1);
            }
            else
            {
                _cursorRow = reflowed.Row;
                _cursorColumn = reflowed.Column;
            }

            _pendingWrap = false;
            ResetScrollRegion();
            TrimHistory();
            _version++;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ResizeAlternateScreen(int columns, int rows)
    {
        var resized = NewRows(rows, columns);

        for (var row = 0; row < Math.Min(rows, _rowCount); row++)
        {
            Array.Copy(_alternateRows[row].Cells, resized[row].Cells, Math.Min(columns, _columns));
            RepairWideCharacters(resized[row]);
        }

        _alternateRows = resized;
    }

    /// <summary>Where the cursor ended up after the main screen was laid out again.</summary>
    private readonly record struct ReflowedCursor(int Row, int Column);

    /// <summary>
    /// Lays the history and the main screen out again for the new size and leaves the result in the history and
    /// <see cref="_mainRows"/>. The lines up to the cursor, or the last one with text, are kept; the empty rows
    /// below them are dropped and come back as blank rows at the bottom of the new screen.
    /// </summary>
    private ReflowedCursor ReflowMainScreen(int columns, int rows, SavedCursor cursor)
    {
        var lines = new List<TerminalLine>(_history.Count + _rowCount);

        for (var index = 0; index < _history.Count; index++) lines.Add(_history[index]);

        var cursorLine = lines.Count + cursor.Row;
        lines.AddRange(_mainRows);

        var keepThrough = cursorLine;
        for (var index = lines.Count - 1; index > cursorLine; index--)
        {
            if (!lines[index].IsBlank)
            {
                keepThrough = index;
                break;
            }
        }

        var cursorOffset = cursor.Column + (cursor.PendingWrap ? 1 : 0);
        var laidOut = new List<TerminalLine>();
        var cursorRow = 0;
        var cursorColumn = 0;
        var start = 0;

        while (start <= keepThrough)
        {
            var end = start;
            while (end < keepThrough && lines[end].Wrapped) end++;

            var holdsCursor = cursorLine >= start && cursorLine <= end;
            var cursorCell = holdsCursor ? CellOffset(lines, start, cursorLine) + cursorOffset : -1;
            var firstNewRow = laidOut.Count;
            var cursorPlace = SplitLogicalLine(lines, start, end, columns, cursorCell, laidOut);

            if (holdsCursor)
            {
                cursorRow = firstNewRow + cursorPlace.Row;
                cursorColumn = cursorPlace.Column;
            }

            start = end + 1;
        }

        var firstScreenLine = Math.Max(0, laidOut.Count - rows);

        _history.Clear();

        for (var index = 0; index < firstScreenLine; index++) _history.Add(laidOut[index]);

        var screen = new TerminalLine[rows];

        for (var row = 0; row < rows; row++)
        {
            var source = firstScreenLine + row;
            screen[row] = source < laidOut.Count ? laidOut[source] : new TerminalLine(columns);
        }

        _mainRows = screen;

        return new ReflowedCursor(Math.Clamp(cursorRow - firstScreenLine, 0, rows - 1), Math.Min(cursorColumn, columns - 1));
    }

    /// <summary>The number of text cells in the lines of a wrapped chain before the given line.</summary>
    private static int CellOffset(List<TerminalLine> lines, int chainStart, int line)
    {
        var offset = 0;

        for (var index = chainStart; index < line; index++) offset += TextLength(lines[index]);

        return offset;
    }

    /// <summary>Cells that carry text: all of them, less the one a wide character that did not fit left empty.</summary>
    private static int TextLength(TerminalLine line) => line.Cells.Length - (line.LeavesLastCellEmpty ? 1 : 0);

    /// <summary>
    /// Cuts one logical line, the rows from <paramref name="first"/> to <paramref name="last"/> that wrapped into each
    /// other, into rows of the new width and appends them. Returns where the cell numbered
    /// <paramref name="cursorCell"/> landed.
    /// </summary>
    private static ReflowedCursor SplitLogicalLine(
        List<TerminalLine> lines,
        int first,
        int last,
        int columns,
        int cursorCell,
        List<TerminalLine> output)
    {
        var cells = new List<TerminalCell>();

        for (var index = first; index <= last; index++)
        {
            var line = lines[index];
            var length = index == last ? line.UsedLength() : TextLength(line);

            for (var column = 0; column < length; column++) cells.Add(line.Cells[column]);
        }

        // The cursor may be past the last character; it still needs a cell to stand on.
        while (cells.Count <= cursorCell) cells.Add(default);

        var row = new TerminalLine(columns);
        var rowIndex = 0;
        var column2 = 0;
        var cursor = new ReflowedCursor(0, 0);

        for (var index = 0; index < cells.Count; index++)
        {
            var cell = cells[index];
            if (cell.Span == TerminalCellSpan.WideTail) continue;

            var wide = cell.Span == TerminalCellSpan.WideHead && columns >= 2 && index + 1 < cells.Count;
            var width = wide ? 2 : 1;

            if (column2 + width > columns)
            {
                row.Wrapped = true;
                row.LeavesLastCellEmpty = column2 < columns;
                output.Add(row);
                row = new TerminalLine(columns);
                rowIndex++;
                column2 = 0;
            }

            if (index == cursorCell) cursor = new ReflowedCursor(rowIndex, column2);

            // A wide character squeezed into a one-column terminal is drawn narrow.
            if (!wide) cell.Span = TerminalCellSpan.Single;

            row.Cells[column2] = cell;
            if (wide) row.Cells[column2 + 1] = cells[index + 1];

            column2 += width;
        }

        output.Add(row);

        return cursor;
    }
}
