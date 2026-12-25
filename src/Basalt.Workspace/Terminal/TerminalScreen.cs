using System.Diagnostics;
using System.Text;

namespace Basalt.Workspace.Terminal;

/// <summary>
/// A terminal screen: the grid of cells a program draws on with characters and escape sequences, the history
/// that scrolls off its top, and the modes the program has switched on.
/// </summary>
/// <remarks>
/// Output arrives on the reader thread and is drawn on the interface thread, so every public member takes the
/// lock and drawing works from a <see cref="TerminalSnapshot"/>. Events are raised after the lock is released,
/// so a handler may call back in. Rows count from the top of the screen at zero; the escape sequences' one-based
/// numbers are converted where they are read.
/// </remarks>
public sealed partial class TerminalScreen
{
    /// <summary>Widest grid accepted; a size beyond it is clamped.</summary>
    public const int MaxColumns = 1000;

    /// <summary>Tallest grid accepted; a size beyond it is clamped.</summary>
    public const int MaxRows = 500;

    private const int DefaultTabWidth = 8;

    private readonly Lock _gate = new();
    private readonly TerminalParser _parser;
    private readonly TerminalHistory _history = new();
    private readonly StringBuilder _pendingReply = new();

    private TerminalLine[] _mainRows;
    private TerminalLine[] _alternateRows;
    private TerminalLine[] _rows;
    private bool _alternateActive;
    private int _columns;
    private int _rowCount;
    private int _scrollback = 5000;
    private long _scrolledOff;
    private long _version = 1;
    private bool[] _tabStops;

    private TerminalSnapshot? _cachedSnapshot;
    private long _cachedVersion;
    private long? _cachedPinnedLine;

    private string _title = "";
    private bool _titleChanged;
    private int _defaultForeground = 0xD4D4D4;
    private int _defaultBackground = 0x1F1F1F;

    /// <summary>Creates a screen of the given size; the size is clamped to what a terminal can sensibly be.</summary>
    public TerminalScreen(int columns = 80, int rows = 24)
    {
        _columns = Math.Clamp(columns, 1, MaxColumns);
        _rowCount = Math.Clamp(rows, 1, MaxRows);
        _mainRows = NewRows(_rowCount, _columns);
        _alternateRows = NewRows(_rowCount, _columns);
        _rows = _mainRows;
        _tabStops = DefaultTabStops(_columns);
        _regionBottom = _rowCount - 1;
        _parser = new TerminalParser(this);
    }

    /// <summary>Raised after output, a clear or a resize changed what is shown. Raised on whichever thread caused it.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised with the bytes a program expects back from the terminal: cursor position, device attributes, colours.</summary>
    public event EventHandler<string>? Reply;

    /// <summary>Raised when the program set a new window title.</summary>
    public event EventHandler? TitleChanged;

    /// <summary>The title the program set with OSC 0 or OSC 2, empty until it does.</summary>
    public string Title
    {
        get
        {
            lock (_gate) return _title;
        }
    }

    public int Columns
    {
        get
        {
            lock (_gate) return _columns;
        }
    }

    public int Rows
    {
        get
        {
            lock (_gate) return _rowCount;
        }
    }

    /// <summary>
    /// Maximum lines kept in all, the rows of the screen included, so a limit of 100 on a 24-row screen keeps 76 lines
    /// of history. Lowering it drops the oldest lines at once; raising it keeps every line from then on.
    /// </summary>
    public int Scrollback
    {
        get
        {
            lock (_gate) return _scrollback;
        }
        set
        {
            lock (_gate)
            {
                // A setting read from a hand-edited file may be zero or negative; the screen itself always stays.
                _scrollback = Math.Max(1, value);
                TrimHistory();
                _version++;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// How long a program may hold the display back with mode 2026 before it is shown anyway. A program that dies
    /// between the start and the end of an update must not leave the panel frozen.
    /// </summary>
    public TimeSpan SynchronizedUpdateTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The modes the keyboard and mouse depend on, read together.</summary>
    public TerminalModes Modes
    {
        get
        {
            lock (_gate) return CurrentModes();
        }
    }

    /// <summary>
    /// The colours answered to a program that asks for them (OSC 10 and OSC 11), as 0xRRGGBB. The theme decides
    /// them, so the host sets them.
    /// </summary>
    public void SetDefaultColors(int foreground, int background)
    {
        lock (_gate)
        {
            _defaultForeground = foreground & 0xFFFFFF;
            _defaultBackground = background & 0xFFFFFF;
        }
    }

    /// <summary>Interprets output from the program. Sequences cut in two by the read are completed by the next call.</summary>
    public void Write(string text)
    {
        string? reply;
        bool titleChanged;

        lock (_gate)
        {
            _parser.Feed(text);
            _version++;

            reply = TakeReply();
            titleChanged = _titleChanged;
            _titleChanged = false;
        }

        if (reply is not null) Reply?.Invoke(this, reply);
        if (titleChanged) TitleChanged?.Invoke(this, EventArgs.Empty);

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Empties the screen and the history; the line the cursor is on is kept, at the top.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            var cursorLine = _rows[_cursorRow];

            _scrolledOff += _history.Count;
            _history.Clear();

            for (var row = 0; row < _rowCount; row++) _rows[row] = new TerminalLine(_columns);

            _rows[0] = cursorLine;
            _cursorRow = 0;
            _regionTop = 0;
            _regionBottom = _rowCount - 1;
            _version++;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Every line kept, the history and the screen, as text: rows that wrapped are joined, trailing blanks are
    /// removed, and so are the empty rows below the last one with text or the cursor.
    /// </summary>
    public string Text
    {
        get
        {
            lock (_gate) return BuildText();
        }
    }

    /// <summary>
    /// Copies the rows to show. When <paramref name="pinnedTopLine"/> is given, the view stays on that line however
    /// much new output scrolls past; otherwise it follows the newest rows.
    /// </summary>
    public TerminalSnapshot Snapshot(long? pinnedTopLine = null)
    {
        lock (_gate)
        {
            ReleaseExpiredHold();

            if (_heldSnapshot is not null && pinnedTopLine is null) return _heldSnapshot;

            if (_cachedSnapshot is not null && _cachedVersion == _version && _cachedPinnedLine == pinnedTopLine)
                return _cachedSnapshot;

            _cachedSnapshot = BuildSnapshot(pinnedTopLine);
            _cachedVersion = _version;
            _cachedPinnedLine = pinnedTopLine;

            return _cachedSnapshot;
        }
    }

    private TerminalModes CurrentModes() => new()
    {
        ApplicationCursorKeys = _applicationCursorKeys,
        BracketedPaste = _bracketedPaste,
        FocusReporting = _focusReporting,
        Mouse = EffectiveMouseMode(),
        SgrMouse = _sgrMouse,
        AlternateScreen = _alternateActive,
        CursorVisible = _cursorVisible,
        CursorShape = _cursorShape
    };

    private TerminalSnapshot BuildSnapshot(long? pinnedTopLine)
    {
        var historyCount = _alternateActive ? 0 : _history.Count;
        var oldestLine = _alternateActive ? 0 : _scrolledOff;
        var liveTopLine = oldestLine + historyCount;
        var linesBack = 0;

        if (pinnedTopLine is { } pinned) linesBack = (int)Math.Clamp(liveTopLine - pinned, 0, historyCount);

        var cells = new TerminalCell[_columns * _rowCount];
        var rowWraps = new bool[_rowCount];

        for (var row = 0; row < _rowCount; row++)
        {
            var source = LineAt(historyCount - linesBack + row);
            Array.Copy(source.Cells, 0, cells, row * _columns, _columns);
            rowWraps[row] = source.Wrapped;
        }

        var cursorRow = _cursorRow + linesBack;

        return new TerminalSnapshot(_columns, _rowCount, cells, rowWraps, LinkTable())
        {
            Version = _version,
            TopLine = liveTopLine - linesBack,
            LiveTopLine = liveTopLine,
            OldestLine = oldestLine,
            CursorRow = cursorRow < _rowCount ? cursorRow : -1,
            CursorColumn = _cursorColumn,
            Modes = CurrentModes()
        };
    }

    /// <summary>The line at an index counted from the oldest history line, which is followed by the rows of the screen.</summary>
    private TerminalLine LineAt(int index)
    {
        var historyCount = _alternateActive ? 0 : _history.Count;

        return index < historyCount ? _history[index] : _rows[index - historyCount];
    }

    private static TerminalLine[] NewRows(int count, int columns)
    {
        var rows = new TerminalLine[count];

        for (var row = 0; row < count; row++) rows[row] = new TerminalLine(columns);

        return rows;
    }

    private static bool[] DefaultTabStops(int columns)
    {
        var stops = new bool[columns];

        for (var column = DefaultTabWidth; column < columns; column += DefaultTabWidth) stops[column] = true;

        return stops;
    }

    /// <summary>Lines of history that may be kept: the limit minus the rows the screen itself takes.</summary>
    private int HistoryLimit => Math.Max(0, _scrollback - _rowCount);

    private void TrimHistory() => _scrolledOff += _history.TrimTo(HistoryLimit);

    private string? TakeReply()
    {
        if (_pendingReply.Length == 0) return null;

        var reply = _pendingReply.ToString();
        _pendingReply.Clear();

        return reply;
    }

    private string BuildText()
    {
        var historyCount = _alternateActive ? 0 : _history.Count;
        var lastIndex = historyCount + _rowCount - 1;

        // Rows below the cursor that hold nothing are the unused part of the screen, not output.
        var keepThrough = historyCount + _cursorRow;
        for (var index = lastIndex; index > keepThrough; index--)
        {
            if (!LineAt(index).IsBlank)
            {
                keepThrough = index;
                break;
            }
        }

        var builder = new StringBuilder();

        for (var index = 0; index <= keepThrough; index++)
        {
            var line = LineAt(index);
            AppendLineText(builder, line, 0, _columns - 1, trimEmptyCells: !line.Wrapped);

            if (index < keepThrough && !line.Wrapped) builder.Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Appends the text of a range of a line. Empty cells at the end are dropped when asked, since they were never
    /// written; a space the program did write is kept.
    /// </summary>
    private void AppendLineText(StringBuilder builder, TerminalLine line, int from, int to, bool trimEmptyCells)
    {
        var last = Math.Min(to, line.LeavesLastCellEmpty ? _columns - 2 : _columns - 1);

        if (trimEmptyCells)
        {
            while (last >= from && line.Cells[last].IsEmpty) last--;
        }

        for (var column = from; column <= last; column++) line.Cells[column].AppendTo(builder);
    }

    /// <summary>Ends a hold the program never released, once it has lasted longer than the timeout.</summary>
    private void ReleaseExpiredHold()
    {
        if (_heldSnapshot is null) return;
        if (Stopwatch.GetElapsedTime(_holdStartedAt) < SynchronizedUpdateTimeout) return;

        _heldSnapshot = null;
        _version++;
    }
}
