using System.Text;

namespace Basalt.Workspace.Terminal;

// Reading text back out of the grid for the clipboard and for selecting a word or a line. Positions are line
// numbers (see TerminalPosition), so a selection survives scrolling and reaches into the history.
public sealed partial class TerminalScreen
{
    /// <summary>
    /// The text between two positions, both included. Rows that wrapped are joined without a break and the others
    /// are separated by a newline, so a long line copies as one line however wide the window was.
    /// </summary>
    public string ExtractText(TerminalPosition from, TerminalPosition to)
    {
        lock (_gate)
        {
            var start = from < to ? from : to;
            var end = from < to ? to : from;
            var builder = new StringBuilder();

            for (var lineNumber = start.Line; lineNumber <= end.Line; lineNumber++)
            {
                if (FindLine(lineNumber) is not { } line) continue;

                var firstColumn = lineNumber == start.Line ? WholeCharacterStart(line, start.Column) : 0;
                var lastColumn = lineNumber == end.Line ? WholeCharacterEnd(line, end.Column) : _columns - 1;
                var reachesLineEnd = lastColumn >= _columns - 1;

                AppendLineText(builder, line, firstColumn, lastColumn, trimEmptyCells: reachesLineEnd && !line.Wrapped);

                if (lineNumber < end.Line && !line.Wrapped) builder.Append('\n');
            }

            return builder.ToString();
        }
    }

    /// <summary>The first and last column of the word at a position; a run of blanks counts as a word.</summary>
    public (TerminalPosition Start, TerminalPosition End) WordAt(TerminalPosition position)
    {
        lock (_gate)
        {
            if (FindLine(position.Line) is not { } line) return (position, position);

            var column = Math.Clamp(position.Column, 0, _columns - 1);
            if (line.Cells[column].Span == TerminalCellSpan.WideTail && column > 0) column--;

            var kind = KindAt(line, column);
            var first = column;
            var last = column;

            while (first > 0 && KindAt(line, first - 1) == kind) first--;
            while (last < _columns - 1 && KindAt(line, last + 1) == kind) last++;

            return (new TerminalPosition(position.Line, first), new TerminalPosition(position.Line, last));
        }
    }

    /// <summary>The whole line at a position, with the rows it wrapped over, from its first character to its last.</summary>
    public (TerminalPosition Start, TerminalPosition End) LogicalLineAt(TerminalPosition position)
    {
        lock (_gate)
        {
            var first = position.Line;
            var last = position.Line;

            while (FindLine(first - 1) is { Wrapped: true }) first--;
            while (FindLine(last) is { Wrapped: true } && FindLine(last + 1) is not null) last++;

            var lastLength = FindLine(last)?.UsedLength() ?? 0;

            return (new TerminalPosition(first, 0), new TerminalPosition(last, Math.Max(0, lastLength - 1)));
        }
    }

    private TerminalLine? FindLine(long lineNumber)
    {
        var oldest = _alternateActive ? 0 : _scrolledOff;
        var index = lineNumber - oldest;
        var count = (_alternateActive ? 0 : _history.Count) + _rowCount;

        return index >= 0 && index < count ? LineAt((int)index) : null;
    }

    private int WholeCharacterStart(TerminalLine line, int column)
    {
        var clamped = Math.Clamp(column, 0, _columns - 1);

        return clamped > 0 && line.Cells[clamped].Span == TerminalCellSpan.WideTail ? clamped - 1 : clamped;
    }

    private int WholeCharacterEnd(TerminalLine line, int column)
    {
        var clamped = Math.Clamp(column, 0, _columns - 1);

        return clamped + 1 < _columns && line.Cells[clamped].Span == TerminalCellSpan.WideHead ? clamped + 1 : clamped;
    }

    /// <summary>The kind of the character at a column; the second half of a wide character is of its first half's kind.</summary>
    private static int KindAt(TerminalLine line, int column)
    {
        var owner = line.Cells[column].Span == TerminalCellSpan.WideTail && column > 0 ? column - 1 : column;

        return CharacterKind(line.Cells[owner]);
    }

    /// <summary>0 for blank, 1 for characters that belong to a word, 2 for the rest, so that a double click picks a run of one kind.</summary>
    private static int CharacterKind(in TerminalCell cell)
    {
        if (cell.IsEmpty || cell.CodePoint == ' ') return 0;
        if (cell.CodePoint < 0x80 && (char.IsLetterOrDigit((char)cell.CodePoint) || "_-./~:@%+=#?&\\".Contains((char)cell.CodePoint))) return 1;

        return cell.CodePoint >= 0x80 && char.IsLetterOrDigit(char.ConvertFromUtf32(cell.CodePoint), 0) ? 1 : 2;
    }
}
