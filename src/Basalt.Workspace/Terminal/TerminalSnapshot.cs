namespace Basalt.Workspace.Terminal;

/// <summary>What a program has asked the terminal to do beyond drawing, which decides what the keyboard and mouse send.</summary>
public enum TerminalMouseMode
{
    /// <summary>The program does not want the mouse; the terminal keeps it for selecting and scrolling.</summary>
    None,

    /// <summary>Button presses and releases (mode 1000).</summary>
    Press,

    /// <summary>Presses, releases and movement while a button is down (mode 1002).</summary>
    Drag,

    /// <summary>Every movement of the pointer (mode 1003).</summary>
    Motion
}

/// <summary>The shape a program asked the cursor to have.</summary>
public enum TerminalCursorShape
{
    Block,
    Underline,
    Bar
}

/// <summary>The terminal modes the keyboard, the mouse and the cursor depend on, read together so they agree.</summary>
public readonly record struct TerminalModes
{
    /// <summary>Arrow keys send ESC O A rather than ESC [ A (DECCKM).</summary>
    public bool ApplicationCursorKeys { get; init; }

    /// <summary>Pasted text is wrapped in ESC [ 200 ~ and ESC [ 201 ~ (mode 2004).</summary>
    public bool BracketedPaste { get; init; }

    /// <summary>The terminal reports when it gains and loses the keyboard focus (mode 1004).</summary>
    public bool FocusReporting { get; init; }

    public TerminalMouseMode Mouse { get; init; }

    /// <summary>Mouse reports use the SGR encoding, which has no limit on columns (mode 1006).</summary>
    public bool SgrMouse { get; init; }

    public bool AlternateScreen { get; init; }

    public bool CursorVisible { get; init; }

    public TerminalCursorShape CursorShape { get; init; }
}

/// <summary>A place in the text, counted from the oldest line the screen has ever kept so it survives scrolling.</summary>
public readonly record struct TerminalPosition(long Line, int Column) : IComparable<TerminalPosition>
{
    public int CompareTo(TerminalPosition other)
    {
        var byLine = Line.CompareTo(other.Line);

        return byLine != 0 ? byLine : Column.CompareTo(other.Column);
    }

    public static bool operator <(TerminalPosition left, TerminalPosition right) => left.CompareTo(right) < 0;

    public static bool operator >(TerminalPosition left, TerminalPosition right) => left.CompareTo(right) > 0;

    public static bool operator <=(TerminalPosition left, TerminalPosition right) => left.CompareTo(right) <= 0;

    public static bool operator >=(TerminalPosition left, TerminalPosition right) => left.CompareTo(right) >= 0;
}

/// <summary>
/// A copy of the rows that are on view, taken under the screen's lock. The reader thread keeps writing to the
/// screen while this is drawn, so drawing never reads the screen itself.
/// </summary>
public sealed class TerminalSnapshot
{
    private readonly TerminalCell[] _cells;
    private readonly bool[] _rowWraps;
    private readonly string[] _links;

    internal TerminalSnapshot(
        int columns,
        int rows,
        TerminalCell[] cells,
        bool[] rowWraps,
        string[] links)
    {
        Columns = columns;
        Rows = rows;
        _cells = cells;
        _rowWraps = rowWraps;
        _links = links;
    }

    public int Columns { get; }

    public int Rows { get; }

    /// <summary>Changes whenever the screen does, so a drawing can tell it has already drawn this.</summary>
    public long Version { get; internal init; }

    /// <summary>The line number of the first row on view.</summary>
    public long TopLine { get; internal init; }

    /// <summary>The line number of the first row when the view follows the program.</summary>
    public long LiveTopLine { get; internal init; }

    /// <summary>The oldest line number still kept.</summary>
    public long OldestLine { get; internal init; }

    /// <summary>True when the rows on view are the newest ones, so new output scrolls them.</summary>
    public bool IsLive => TopLine == LiveTopLine;

    /// <summary>Row of the cursor in the rows on view, or -1 when it is not among them.</summary>
    public int CursorRow { get; internal init; } = -1;

    public int CursorColumn { get; internal init; }

    public TerminalModes Modes { get; internal init; }

    /// <summary>True when a program has asked for its output to be held back, and this is the last complete frame.</summary>
    public bool IsHeld { get; internal set; }

    public ref readonly TerminalCell this[int row, int column] => ref _cells[row * Columns + column];

    /// <summary>True when the row ran on into the next one because the text reached the right edge.</summary>
    public bool RowWraps(int row) => _rowWraps[row];

    /// <summary>The address behind a hyperlink cell, or null when the cell has none.</summary>
    public string? LinkOf(in TerminalCell cell) =>
        cell.Link is > 0 && cell.Link <= _links.Length ? _links[cell.Link - 1] : null;

    /// <summary>The text of a row, trailing blanks removed.</summary>
    public string RowText(int row)
    {
        var builder = new System.Text.StringBuilder(Columns);

        for (var column = 0; column < Columns; column++) this[row, column].AppendTo(builder);

        return builder.ToString().TrimEnd();
    }
}
