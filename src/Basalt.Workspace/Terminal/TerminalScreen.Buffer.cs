namespace Basalt.Workspace.Terminal;

// The grid itself: writing characters, moving the cursor, scrolling, inserting and erasing. Nothing here knows
// escape sequences; TerminalScreen.Sequences.cs reads them and calls these.
public sealed partial class TerminalScreen
{
    /// <summary>The DEC special graphics set, which a program selects with ESC ( 0 to draw boxes with letters.</summary>
    private const string LineDrawingCharacters = "\u25c6\u2592\u2409\u240c\u240d\u240a\u00b0\u00b1\u2424\u240b\u2518\u2510\u250c\u2514\u253c\u23ba\u23bb\u2500\u23bc\u23bd\u251c\u2524\u2534\u252c\u2502\u2264\u2265\u03c0\u2260\u00a3\u00b7";

    /// <summary>Longest cluster a cell keeps; a program stacking combining marks forever gets no further.</summary>
    private const int MaxClusterLength = 32;

    private int _cursorRow;
    private int _cursorColumn;

    // True after a character was written in the last column: the cursor stays there until the next character
    // decides whether the line wraps, which is what lets a program fill the last column without scrolling.
    private bool _pendingWrap;

    private TerminalStyle _style;
    private int _link;
    private int _regionTop;
    private int _regionBottom;
    private bool _originMode;
    private bool _autoWrap = true;
    private readonly bool[] _lineDrawing = new bool[2];
    private bool _shiftedOut;

    private TerminalLine CursorLine => _rows[_cursorRow];

    /// <summary>The style erased cells take: the background in use, nothing else.</summary>
    private TerminalStyle EraseStyle => new(TerminalColor.Default, _style.Background, TerminalAttributes.None);

    internal void Print(int codePoint)
    {
        if (_lineDrawing[_shiftedOut ? 1 : 0] && codePoint is >= 0x60 and <= 0x7E)
            codePoint = LineDrawingCharacters[codePoint - 0x60];

        var width = TerminalCharacterWidth.Of(codePoint);

        if (width == 0 || FollowsJoiner())
        {
            AppendToPreviousCell(codePoint);
            return;
        }

        // A wide character in a one-column terminal has nowhere to go, so it is drawn narrow.
        if (_columns < 2) width = 1;

        if (_pendingWrap) WrapOrOverwrite();

        if (width == 2 && _cursorColumn == _columns - 1)
        {
            if (!_autoWrap) return;

            CursorLine.Cells[_cursorColumn] = TerminalCell.Blank(EraseStyle);
            CursorLine.LeavesLastCellEmpty = true;
            WrapToNextLine();
        }

        PlaceCharacter(codePoint, width);
    }

    private void WrapOrOverwrite()
    {
        _pendingWrap = false;

        if (_autoWrap) WrapToNextLine();
    }

    private void WrapToNextLine()
    {
        CursorLine.Wrapped = true;
        _cursorColumn = 0;
        _pendingWrap = false;
        LineFeed();
    }

    private void PlaceCharacter(int codePoint, int width)
    {
        var line = CursorLine;
        var column = _cursorColumn;

        DetachWideNeighbours(line, column, width);

        line.Cells[column] = new TerminalCell
        {
            CodePoint = codePoint,
            Span = width == 2 ? TerminalCellSpan.WideHead : TerminalCellSpan.Single,
            Style = _style,
            Link = _link
        };

        if (width == 2)
        {
            line.Cells[column + 1] = new TerminalCell { Span = TerminalCellSpan.WideTail, Style = _style, Link = _link };
        }

        _cursorColumn += width;

        if (_cursorColumn >= _columns)
        {
            _cursorColumn = _columns - 1;
            _pendingWrap = _autoWrap;
        }
    }

    /// <summary>Blanks the other half of a wide character that is about to be overwritten in part.</summary>
    private void DetachWideNeighbours(TerminalLine line, int column, int width)
    {
        var blank = TerminalCell.Blank(EraseStyle);
        var last = column + width - 1;

        if (column > 0 && line.Cells[column].Span == TerminalCellSpan.WideTail) line.Cells[column - 1] = blank;
        if (last + 1 < _columns && line.Cells[last].Span == TerminalCellSpan.WideHead) line.Cells[last + 1] = blank;
    }

    /// <summary>True when the cell before the cursor ends in a zero-width joiner, which glues the next emoji to it.</summary>
    private bool FollowsJoiner()
    {
        var column = PreviousCellColumn();
        if (column < 0) return false;

        var cluster = CursorLine.Cells[column].Cluster;

        return cluster is not null && cluster[^1] == (char)TerminalCharacterWidth.ZeroWidthJoiner;
    }

    private int PreviousCellColumn()
    {
        var column = _pendingWrap ? _cursorColumn : _cursorColumn - 1;
        if (column < 0) return -1;

        if (CursorLine.Cells[column].Span == TerminalCellSpan.WideTail) column--;

        return column;
    }

    private void AppendToPreviousCell(int codePoint)
    {
        var column = PreviousCellColumn();
        if (column < 0) return;

        ref var cell = ref CursorLine.Cells[column];
        if (cell.IsEmpty) return;

        var current = cell.Cluster ?? char.ConvertFromUtf32(cell.CodePoint);
        if (current.Length >= MaxClusterLength) return;

        cell.Cluster = current + char.ConvertFromUtf32(codePoint);
    }

    internal void Execute(char control)
    {
        switch (control)
        {
            case '\b':
                _cursorColumn = Math.Max(0, _cursorColumn - 1);
                _pendingWrap = false;
                break;

            case '\t':
                MoveToTabStop(1);
                break;

            case '\n' or '\u000b' or '\u000c':
                LineFeed();
                break;

            case '\r':
                _cursorColumn = 0;
                _pendingWrap = false;
                break;

            case '\u000e':
                _shiftedOut = true;
                break;

            case '\u000f':
                _shiftedOut = false;
                break;
        }
    }

    private void LineFeed()
    {
        _pendingWrap = false;

        if (_cursorRow == _regionBottom) ScrollUp(_regionTop, _regionBottom, 1, keepInHistory: true);
        else if (_cursorRow < _rowCount - 1) _cursorRow++;
    }

    private void ReverseLineFeed()
    {
        _pendingWrap = false;

        if (_cursorRow == _regionTop) ScrollDown(_regionTop, _regionBottom, 1);
        else if (_cursorRow > 0) _cursorRow--;
    }

    /// <summary>
    /// Moves the rows of a region up, dropping the first and opening blank ones at the bottom. A line that leaves
    /// the top of a region that starts at the top of the screen goes to the history, which is how a program that
    /// prints above a fixed footer by scrolling a region still builds a scrollback.
    /// </summary>
    private void ScrollUp(int top, int bottom, int count, bool keepInHistory)
    {
        var height = bottom - top + 1;
        count = Math.Min(count, height);
        if (count <= 0) return;

        if (keepInHistory && top == 0 && !_alternateActive)
        {
            for (var row = 0; row < count; row++) _history.Add(_rows[row]);

            TrimHistory();
        }

        Array.Copy(_rows, top + count, _rows, top, height - count);

        for (var row = bottom - count + 1; row <= bottom; row++) _rows[row] = BlankLine();
    }

    private void ScrollDown(int top, int bottom, int count)
    {
        var height = bottom - top + 1;
        count = Math.Min(count, height);
        if (count <= 0) return;

        Array.Copy(_rows, top, _rows, top + count, height - count);

        for (var row = top; row < top + count; row++) _rows[row] = BlankLine();
    }

    private TerminalLine BlankLine()
    {
        var line = new TerminalLine(_columns);

        if (_style.Background != TerminalColor.Default) line.Erase(0, _columns - 1, EraseStyle);

        return line;
    }

    private void InsertLines(int count)
    {
        if (_cursorRow < _regionTop || _cursorRow > _regionBottom) return;

        ScrollDown(_cursorRow, _regionBottom, count);
        _cursorColumn = 0;
        _pendingWrap = false;
    }

    private void DeleteLines(int count)
    {
        if (_cursorRow < _regionTop || _cursorRow > _regionBottom) return;

        ScrollUp(_cursorRow, _regionBottom, count, keepInHistory: false);
        _cursorColumn = 0;
        _pendingWrap = false;
    }

    private void InsertCharacters(int count)
    {
        var line = CursorLine;
        count = Math.Min(count, _columns - _cursorColumn);

        Array.Copy(line.Cells, _cursorColumn, line.Cells, _cursorColumn + count, _columns - _cursorColumn - count);
        line.Erase(_cursorColumn, _cursorColumn + count - 1, EraseStyle);
        RepairWideCharacters(line);
        line.Wrapped = false;
        _pendingWrap = false;
    }

    private void DeleteCharacters(int count)
    {
        var line = CursorLine;
        count = Math.Min(count, _columns - _cursorColumn);

        Array.Copy(line.Cells, _cursorColumn + count, line.Cells, _cursorColumn, _columns - _cursorColumn - count);
        line.Erase(_columns - count, _columns - 1, EraseStyle);
        RepairWideCharacters(line);
        _pendingWrap = false;
    }

    private void EraseCharacters(int count)
    {
        CursorLine.Erase(_cursorColumn, _cursorColumn + count - 1, EraseStyle);
        _pendingWrap = false;
    }

    /// <summary>Blanks the half of a wide character that shifting cells left without its other half.</summary>
    private void RepairWideCharacters(TerminalLine line)
    {
        var blank = TerminalCell.Blank(EraseStyle);
        var columns = line.Cells.Length;

        for (var column = 0; column < columns; column++)
        {
            var span = line.Cells[column].Span;
            var startsWide = span == TerminalCellSpan.WideHead;

            if (startsWide && (column + 1 >= columns || line.Cells[column + 1].Span != TerminalCellSpan.WideTail))
                line.Cells[column] = blank;
            else if (span == TerminalCellSpan.WideTail && (column == 0 || line.Cells[column - 1].Span != TerminalCellSpan.WideHead))
                line.Cells[column] = blank;
        }
    }

    private void EraseInDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                CursorLine.Erase(_cursorColumn, _columns - 1, EraseStyle);
                for (var row = _cursorRow + 1; row < _rowCount; row++) _rows[row] = BlankLine();
                break;

            case 1:
                for (var row = 0; row < _cursorRow; row++) _rows[row] = BlankLine();
                CursorLine.Erase(0, _cursorColumn, EraseStyle);
                break;

            case 2:
                for (var row = 0; row < _rowCount; row++) _rows[row] = BlankLine();
                break;

            case 3:
                // Erase saved lines. Their numbers are not reused, so a selection made in them cannot land on new text.
                _scrolledOff += _history.Count;
                _history.Clear();
                break;
        }
    }

    private void EraseInLine(int mode)
    {
        switch (mode)
        {
            case 0:
                CursorLine.Erase(_cursorColumn, _columns - 1, EraseStyle);
                break;

            case 1:
                CursorLine.Erase(0, _cursorColumn, EraseStyle);
                break;

            case 2:
                CursorLine.Erase(0, _columns - 1, EraseStyle);
                break;
        }
    }

    /// <summary>Moves the cursor to a zero-based row and column, inside the scroll region when origin mode is on.</summary>
    private void MoveCursorTo(int row, int column)
    {
        var top = _originMode ? _regionTop : 0;
        var bottom = _originMode ? _regionBottom : _rowCount - 1;

        _cursorRow = Math.Clamp(row + top, top, bottom);
        _cursorColumn = Math.Clamp(column, 0, _columns - 1);
        _pendingWrap = false;
    }

    private void MoveCursorVertically(int delta)
    {
        // The margins stop a cursor that is inside them; one outside moves up to the edge of the screen.
        var insideRegion = _cursorRow >= _regionTop && _cursorRow <= _regionBottom;
        var top = insideRegion ? _regionTop : 0;
        var bottom = insideRegion ? _regionBottom : _rowCount - 1;

        _cursorRow = Math.Clamp(_cursorRow + delta, top, bottom);
        _pendingWrap = false;
    }

    private void MoveCursorHorizontally(int delta)
    {
        _cursorColumn = Math.Clamp(_cursorColumn + delta, 0, _columns - 1);
        _pendingWrap = false;
    }

    private void MoveToTabStop(int count)
    {
        for (var step = 0; step < count; step++)
        {
            var column = _cursorColumn + 1;

            while (column < _columns - 1 && !_tabStops[column]) column++;

            _cursorColumn = Math.Min(column, _columns - 1);
        }

        _pendingWrap = false;
    }

    private void MoveToPreviousTabStop(int count)
    {
        for (var step = 0; step < count; step++)
        {
            var column = _cursorColumn - 1;

            while (column > 0 && !_tabStops[column]) column--;

            _cursorColumn = Math.Max(column, 0);
        }

        _pendingWrap = false;
    }

    private void SetScrollRegion(int top, int bottom)
    {
        if (top >= bottom || top < 0 || bottom >= _rowCount) return;

        _regionTop = top;
        _regionBottom = bottom;
        MoveCursorTo(0, 0);
    }

    private void ResetScrollRegion()
    {
        _regionTop = 0;
        _regionBottom = _rowCount - 1;
    }

    /// <summary>Repeats the last printed character, as REP asks, without more than a screenful of work.</summary>
    private void RepeatPreviousCharacter(int count)
    {
        var column = PreviousCellColumn();
        if (column < 0) return;

        var cell = CursorLine.Cells[column];
        if (cell.IsEmpty || cell.Cluster is not null) return;

        // One row at most: programs use it to fill a line, and a stream asking for whole screens at five bytes each
        // would keep the lock from whoever draws.
        for (var repeat = 0; repeat < Math.Min(count, _columns); repeat++) Print(cell.CodePoint);
    }
}
