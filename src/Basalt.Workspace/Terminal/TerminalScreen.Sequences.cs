namespace Basalt.Workspace.Terminal;

// What the escape sequences mean. The parser has already split them; this reads their numbers and calls the grid.
public sealed partial class TerminalScreen
{
    private const char Escape = '\u001b';
    private const string StringTerminator = "\u001b\\";

    /// <summary>Longest title kept; the rest is cut, so a program cannot grow it without bound.</summary>
    private const int MaxTitleLength = 256;

    internal void DispatchEscape(char final, char intermediate)
    {
        if (intermediate is '(' or ')')
        {
            // G0 and G1: only the DEC special graphics set differs from ASCII for the programs that matter.
            _lineDrawing[intermediate == '(' ? 0 : 1] = final == '0';
            return;
        }

        if (intermediate != '\0') return;

        switch (final)
        {
            case '7':
                SaveCursor();
                break;

            case '8':
                RestoreCursor();
                break;

            case 'D':
                LineFeed();
                break;

            case 'E':
                _cursorColumn = 0;
                LineFeed();
                break;

            case 'H':
                _tabStops[_cursorColumn] = true;
                break;

            case 'M':
                ReverseLineFeed();
                break;

            case 'c':
                FullReset();
                break;
        }
    }

    internal void DispatchCsi(
        char final,
        char marker,
        char intermediate,
        ReadOnlySpan<int> parameters,
        ReadOnlySpan<bool> afterColon)
    {
        if (marker == '?')
        {
            DispatchPrivateCsi(final, intermediate, parameters);
            return;
        }

        if (marker == '>' && final == 'c')
        {
            _pendingReply.Append("\u001b[>0;10;1c");
            return;
        }

        // Kitty keyboard queries and pushes (CSI ? u, CSI > u, CSI < u, CSI = u) and the other prefixed
        // sequences are not ours; only an unprefixed CSI u restores the cursor.
        if (marker is '>' or '<' or '=') return;

        if (intermediate == '!' && final == 'p')
        {
            SoftReset();
            return;
        }

        if (intermediate == '$' && final == 'p')
        {
            ReportAnsiMode(Parameter(parameters, 0, 0));
            return;
        }

        if (intermediate == ' ' && final == 'q')
        {
            SetCursorShape(Parameter(parameters, 0, 0));
            return;
        }

        if (intermediate != '\0') return;

        var count = Count(parameters, 0);

        switch (final)
        {
            case '@':
                InsertCharacters(count);
                break;

            case 'A':
                MoveCursorVertically(-count);
                break;

            case 'B' or 'e':
                MoveCursorVertically(count);
                break;

            case 'C' or 'a':
                MoveCursorHorizontally(count);
                break;

            case 'D':
                MoveCursorHorizontally(-count);
                break;

            case 'E':
                MoveCursorVertically(count);
                _cursorColumn = 0;
                break;

            case 'F':
                MoveCursorVertically(-count);
                _cursorColumn = 0;
                break;

            case 'G' or '`':
                _cursorColumn = Math.Clamp(count - 1, 0, _columns - 1);
                _pendingWrap = false;
                break;

            case 'H' or 'f':
                MoveCursorTo(Count(parameters, 0) - 1, Count(parameters, 1) - 1);
                break;

            case 'I':
                MoveToTabStop(count);
                break;

            case 'J':
                EraseInDisplay(Parameter(parameters, 0, 0));
                break;

            case 'K':
                EraseInLine(Parameter(parameters, 0, 0));
                break;

            case 'L':
                InsertLines(count);
                break;

            case 'M':
                DeleteLines(count);
                break;

            case 'P':
                DeleteCharacters(count);
                break;

            case 'S':
                ScrollUp(_regionTop, _regionBottom, count, keepInHistory: true);
                break;

            case 'T':
                ScrollDown(_regionTop, _regionBottom, count);
                break;

            case 'X':
                EraseCharacters(count);
                break;

            case 'Z':
                MoveToPreviousTabStop(count);
                break;

            case 'b':
                RepeatPreviousCharacter(count);
                break;

            case 'c':
                _pendingReply.Append("\u001b[?62;22c");
                break;

            case 'd':
                _cursorRow = Math.Clamp(count - 1 + (_originMode ? _regionTop : 0), 0, _rowCount - 1);
                _pendingWrap = false;
                break;

            case 'g':
                ClearTabStops(Parameter(parameters, 0, 0));
                break;

            case 'm':
                ApplyGraphicRendition(parameters, afterColon);
                break;

            case 'n':
                ReportStatus(Parameter(parameters, 0, 0));
                break;

            case 'r':
                SetScrollRegionFrom(parameters);
                break;

            case 's' when parameters.Length == 0:
                SaveCursor();
                break;

            case 'u':
                RestoreCursor();
                break;
        }
    }

    /// <summary>A numeric parameter, or <paramref name="fallback"/> when it is absent.</summary>
    private static int Parameter(ReadOnlySpan<int> parameters, int index, int fallback) =>
        index < parameters.Length && parameters[index] >= 0 ? parameters[index] : fallback;

    /// <summary>A count, where an absent or zero parameter means one.</summary>
    private static int Count(ReadOnlySpan<int> parameters, int index)
    {
        var value = Parameter(parameters, index, 1);

        return value == 0 ? 1 : value;
    }

    private void DispatchPrivateCsi(char final, char intermediate, ReadOnlySpan<int> parameters)
    {
        if (intermediate == '$' && final == 'p')
        {
            ReportPrivateMode(Parameter(parameters, 0, 0));
            return;
        }

        if (intermediate != '\0') return;

        switch (final)
        {
            case 'h' or 'l':
                foreach (var mode in parameters) SetPrivateMode(mode, final == 'h');
                break;

            case 'n' when Parameter(parameters, 0, 0) == 6:
                _pendingReply.Append($"\u001b[?{ReportedRow()};{ReportedColumn()}R");
                break;

            case 'J':
                EraseInDisplay(Parameter(parameters, 0, 0));
                break;

            case 'K':
                EraseInLine(Parameter(parameters, 0, 0));
                break;
        }
    }

    private int ReportedRow() => _cursorRow - (_originMode ? _regionTop : 0) + 1;

    private int ReportedColumn() => _cursorColumn + 1;

    private void ReportStatus(int request)
    {
        if (request == 5) _pendingReply.Append("\u001b[0n");
        else if (request == 6) _pendingReply.Append($"\u001b[{ReportedRow()};{ReportedColumn()}R");
    }

    private void ClearTabStops(int mode)
    {
        if (mode == 0) _tabStops[_cursorColumn] = false;
        else if (mode == 3) Array.Clear(_tabStops);
    }

    private void SetCursorShape(int style)
    {
        _cursorShape = style switch
        {
            3 or 4 => TerminalCursorShape.Underline,
            5 or 6 => TerminalCursorShape.Bar,
            _ => TerminalCursorShape.Block
        };
    }

    private void SetScrollRegionFrom(ReadOnlySpan<int> parameters)
    {
        var top = Count(parameters, 0) - 1;
        var bottomParameter = Parameter(parameters, 1, 0);
        var bottom = bottomParameter > 0 ? bottomParameter - 1 : _rowCount - 1;

        SetScrollRegion(top, bottom);
    }

    /// <summary>Answers a mode query for an ANSI mode: none is supported, so each is reported as not recognised.</summary>
    private void ReportAnsiMode(int mode) => _pendingReply.Append($"\u001b[{mode};0$y");

    internal void DispatchOsc(string payload)
    {
        var separator = payload.IndexOf(';');
        var command = separator < 0 ? payload : payload[..separator];
        var argument = separator < 0 ? "" : payload[(separator + 1)..];

        switch (command)
        {
            case "0" or "1" or "2":
                SetTitle(argument);
                break;

            case "8":
                SetLink(argument);
                break;

            case "10" when argument == "?":
                ReportColor(10, _defaultForeground);
                break;

            case "11" when argument == "?":
                ReportColor(11, _defaultBackground);
                break;
        }
    }

    private void SetTitle(string title)
    {
        var clean = new string([.. title.Where(character => !char.IsControl(character)).Take(MaxTitleLength)]);

        if (clean == _title) return;

        _title = clean;
        _titleChanged = true;
    }

    private void ReportColor(int command, int rgb)
    {
        var red = (rgb >> 16) & 0xFF;
        var green = (rgb >> 8) & 0xFF;
        var blue = rgb & 0xFF;

        _pendingReply.Append($"{Escape}]{command};rgb:{red:x2}{red:x2}/{green:x2}{green:x2}/{blue:x2}{blue:x2}{StringTerminator}");
    }
}
