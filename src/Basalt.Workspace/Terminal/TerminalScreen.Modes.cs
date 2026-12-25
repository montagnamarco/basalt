using System.Diagnostics;

namespace Basalt.Workspace.Terminal;

// Modes, colours and the state a program saves and restores: everything a sequence sets that outlives the sequence.
public sealed partial class TerminalScreen
{
    /// <summary>Most hyperlinks remembered; a program that emits more gets plain text for the rest.</summary>
    private const int MaxLinks = 8192;

    /// <summary>Longest hyperlink address kept.</summary>
    private const int MaxLinkLength = 2048;

    private bool _applicationCursorKeys;
    private bool _bracketedPaste;
    private bool _focusReporting;
    private bool _sgrMouse;
    private bool _mousePress;
    private bool _mouseDrag;
    private bool _mouseMotion;
    private bool _cursorVisible = true;
    private TerminalCursorShape _cursorShape;

    private TerminalSnapshot? _heldSnapshot;
    private long _holdStartedAt;

    private readonly List<string> _links = [];
    private readonly Dictionary<string, int> _linkIndexes = new(StringComparer.Ordinal);
    private string[] _linkTable = [];

    // The cursor as the alternate screen found it, which leaving it with mode 1049 puts back.
    private SavedCursor _cursorBeforeAlternate;
    private readonly SavedCursor[] _savedCursors = new SavedCursor[2];

    private readonly record struct SavedCursor(
        int Row,
        int Column,
        bool PendingWrap,
        TerminalStyle Style,
        bool OriginMode,
        bool ShiftedOut,
        bool LineDrawingG0,
        bool LineDrawingG1);

    private TerminalMouseMode EffectiveMouseMode()
    {
        if (_mouseMotion) return TerminalMouseMode.Motion;
        if (_mouseDrag) return TerminalMouseMode.Drag;

        return _mousePress ? TerminalMouseMode.Press : TerminalMouseMode.None;
    }

    private SavedCursor CaptureCursor() => new(
        _cursorRow, _cursorColumn, _pendingWrap, _style, _originMode, _shiftedOut, _lineDrawing[0], _lineDrawing[1]);

    private void ApplyCursor(SavedCursor saved)
    {
        _cursorRow = Math.Clamp(saved.Row, 0, _rowCount - 1);
        _cursorColumn = Math.Clamp(saved.Column, 0, _columns - 1);
        _pendingWrap = saved.PendingWrap;
        _style = saved.Style;
        _originMode = saved.OriginMode;
        _shiftedOut = saved.ShiftedOut;
        _lineDrawing[0] = saved.LineDrawingG0;
        _lineDrawing[1] = saved.LineDrawingG1;
    }

    private void SaveCursor() => _savedCursors[_alternateActive ? 1 : 0] = CaptureCursor();

    private void RestoreCursor()
    {
        var saved = _savedCursors[_alternateActive ? 1 : 0];

        // Nothing saved yet reads as the cursor at home with the plain style, which is what the default value holds.
        ApplyCursor(saved);
    }

    private void SetPrivateMode(int mode, bool enable)
    {
        switch (mode)
        {
            case 1:
                _applicationCursorKeys = enable;
                break;

            case 6:
                _originMode = enable;
                MoveCursorTo(0, 0);
                break;

            case 7:
                _autoWrap = enable;
                break;

            case 25:
                _cursorVisible = enable;
                break;

            case 47 or 1047:
                SwitchScreen(enable, restoreCursor: false);
                break;

            case 1048:
                if (enable) SaveCursor();
                else RestoreCursor();
                break;

            case 1049:
                SwitchScreen(enable, restoreCursor: true);
                break;

            case 1000:
                _mousePress = enable;
                break;

            case 1002:
                _mouseDrag = enable;
                break;

            case 1003:
                _mouseMotion = enable;
                break;

            case 1004:
                _focusReporting = enable;
                break;

            case 1006:
                _sgrMouse = enable;
                break;

            case 2004:
                _bracketedPaste = enable;
                break;

            case 2026:
                SetSynchronizedUpdate(enable);
                break;
        }
    }

    private void ReportPrivateMode(int mode)
    {
        // 1 is set, 2 is reset, 0 is a mode this terminal does not know.
        var state = PrivateModeState(mode) switch
        {
            true => 1,
            false => 2,
            null => 0
        };

        _pendingReply.Append($"\u001b[?{mode};{state}$y");
    }

    private bool? PrivateModeState(int mode) => mode switch
    {
        1 => _applicationCursorKeys,
        6 => _originMode,
        7 => _autoWrap,
        25 => _cursorVisible,
        47 or 1047 or 1049 => _alternateActive,
        1000 => _mousePress,
        1002 => _mouseDrag,
        1003 => _mouseMotion,
        1004 => _focusReporting,
        1006 => _sgrMouse,
        2004 => _bracketedPaste,
        2026 => _heldSnapshot is not null,
        _ => null
    };

    private void SwitchScreen(bool alternate, bool restoreCursor)
    {
        if (alternate == _alternateActive) return;

        _pendingWrap = false;

        if (alternate)
        {
            _cursorBeforeAlternate = CaptureCursor();
            _alternateRows = NewRows(_rowCount, _columns);
            _rows = _alternateRows;
            _alternateActive = true;
        }
        else
        {
            _rows = _mainRows;
            _alternateActive = false;

            if (restoreCursor) ApplyCursor(_cursorBeforeAlternate);
        }

        ResetScrollRegion();
        _cursorRow = Math.Clamp(_cursorRow, 0, _rowCount - 1);
    }

    private void SetSynchronizedUpdate(bool enable)
    {
        if (!enable)
        {
            _heldSnapshot = null;
            return;
        }

        // The frame shown while the program redraws is the one from before it started.
        if (_heldSnapshot is not null) return;

        _heldSnapshot = BuildSnapshot(pinnedTopLine: null);
        _heldSnapshot.IsHeld = true;
        _holdStartedAt = Stopwatch.GetTimestamp();
    }

    /// <summary>The soft reset of DECSTR: modes and the saved state go back to their defaults, the text stays.</summary>
    private void SoftReset()
    {
        _style = default;
        _link = 0;
        _originMode = false;
        _autoWrap = true;
        _cursorVisible = true;
        _applicationCursorKeys = false;
        _cursorShape = TerminalCursorShape.Block;
        _shiftedOut = false;
        _lineDrawing[0] = false;
        _lineDrawing[1] = false;
        _savedCursors[0] = default;
        _savedCursors[1] = default;
        _pendingWrap = false;
        ResetScrollRegion();
    }

    /// <summary>The full reset of RIS: everything a terminal powers up with, the screen and the history included.</summary>
    private void FullReset()
    {
        SoftReset();

        _bracketedPaste = false;
        _focusReporting = false;
        _sgrMouse = false;
        _mousePress = false;
        _mouseDrag = false;
        _mouseMotion = false;
        _heldSnapshot = null;
        _alternateActive = false;
        _rows = _mainRows;
        _tabStops = DefaultTabStops(_columns);
        _title = "";
        _titleChanged = true;

        _scrolledOff += _history.Count;
        _history.Clear();

        for (var row = 0; row < _rowCount; row++) _mainRows[row] = new TerminalLine(_columns);

        _cursorRow = 0;
        _cursorColumn = 0;
    }

    private void SetLink(string argument)
    {
        // The parameters come first and are not used; the address follows the first semicolon.
        var separator = argument.IndexOf(';');
        var address = separator < 0 ? "" : argument[(separator + 1)..];

        _link = address.Length is > 0 and <= MaxLinkLength ? InternLink(address) : 0;
    }

    private int InternLink(string address)
    {
        if (_linkIndexes.TryGetValue(address, out var existing)) return existing;
        if (_links.Count >= MaxLinks) return 0;

        _links.Add(address);
        _linkIndexes[address] = _links.Count;

        return _links.Count;
    }

    private string[] LinkTable()
    {
        // The table only grows, so a copy made when it changed is good for every snapshot until then.
        if (_linkTable.Length != _links.Count) _linkTable = [.. _links];

        return _linkTable;
    }

    private void ApplyGraphicRendition(ReadOnlySpan<int> parameters, ReadOnlySpan<bool> afterColon)
    {
        if (parameters.Length == 0)
        {
            _style = default;
            return;
        }

        for (var index = 0; index < parameters.Length; index++)
        {
            var code = parameters[index] < 0 ? 0 : parameters[index];

            switch (code)
            {
                case 0:
                    _style = default;
                    break;

                case 1:
                    SetAttribute(TerminalAttributes.Bold, true);
                    break;

                case 2:
                    SetAttribute(TerminalAttributes.Dim, true);
                    break;

                case 3:
                    SetAttribute(TerminalAttributes.Italic, true);
                    break;

                case 4 or 21:
                    // 4:0 switches the underline off; any other sub-parameter is a style of underline.
                    var underlineOff = index + 1 < parameters.Length && afterColon[index + 1] && parameters[index + 1] == 0;
                    SetAttribute(TerminalAttributes.Underline, !underlineOff);
                    index = SkipSubParameters(afterColon, index);
                    break;

                case 7:
                    SetAttribute(TerminalAttributes.Inverse, true);
                    break;

                case 8:
                    SetAttribute(TerminalAttributes.Hidden, true);
                    break;

                case 9:
                    SetAttribute(TerminalAttributes.Strikethrough, true);
                    break;

                case 22:
                    SetAttribute(TerminalAttributes.Bold | TerminalAttributes.Dim, false);
                    break;

                case 23:
                    SetAttribute(TerminalAttributes.Italic, false);
                    break;

                case 24:
                    SetAttribute(TerminalAttributes.Underline, false);
                    break;

                case 27:
                    SetAttribute(TerminalAttributes.Inverse, false);
                    break;

                case 28:
                    SetAttribute(TerminalAttributes.Hidden, false);
                    break;

                case 29:
                    SetAttribute(TerminalAttributes.Strikethrough, false);
                    break;

                case >= 30 and <= 37:
                    _style = _style with { Foreground = TerminalColor.FromIndex(code - 30) };
                    break;

                case 38 or 48 or 58:
                    index = ApplyExtendedColor(code, parameters, afterColon, index);
                    break;

                case 39:
                    _style = _style with { Foreground = TerminalColor.Default };
                    break;

                case >= 40 and <= 47:
                    _style = _style with { Background = TerminalColor.FromIndex(code - 40) };
                    break;

                case 49:
                    _style = _style with { Background = TerminalColor.Default };
                    break;

                case >= 90 and <= 97:
                    _style = _style with { Foreground = TerminalColor.FromIndex(code - 90 + 8) };
                    break;

                case >= 100 and <= 107:
                    _style = _style with { Background = TerminalColor.FromIndex(code - 100 + 8) };
                    break;
            }
        }
    }

    private void SetAttribute(TerminalAttributes attribute, bool enable)
    {
        var attributes = enable ? _style.Attributes | attribute : _style.Attributes & ~attribute;

        _style = _style with { Attributes = attributes };
    }

    /// <summary>Returns the index of the last parameter joined to <paramref name="index"/> by colons.</summary>
    private static int SkipSubParameters(ReadOnlySpan<bool> afterColon, int index)
    {
        while (index + 1 < afterColon.Length && afterColon[index + 1]) index++;

        return index;
    }

    /// <summary>
    /// Reads the colour after 38, 48 or 58, in either of its forms: <c>38;5;n</c> and <c>38;2;r;g;b</c> with
    /// semicolons, or the same joined by colons, where the RGB form may carry a colour-space id before the
    /// components. Returns the index of the last parameter used. Only 38 and 48 change the style: 58 (underline
    /// colour) is read so its parameters are not taken for something else.
    /// </summary>
    private int ApplyExtendedColor(int code, ReadOnlySpan<int> parameters, ReadOnlySpan<bool> afterColon, int index)
    {
        if (index + 1 >= parameters.Length) return index;

        var colonForm = afterColon[index + 1];
        var mode = parameters[index + 1];
        var last = colonForm ? SkipSubParameters(afterColon, index) : index + 1;
        TerminalColor? color = null;

        if (mode == 5 && index + 2 < parameters.Length)
        {
            color = TerminalColor.FromIndex(Math.Max(0, parameters[index + 2]));
            last = Math.Max(last, index + 2);
        }
        else if (mode == 2)
        {
            // With colons, five numbers after the 2 mean the first is a colour-space id.
            var first = colonForm && last - index >= 5 ? index + 3 : index + 2;

            if (first + 2 < parameters.Length)
            {
                color = TerminalColor.FromRgb(
                    Math.Max(0, parameters[first]),
                    Math.Max(0, parameters[first + 1]),
                    Math.Max(0, parameters[first + 2]));
                last = Math.Max(last, first + 2);
            }
        }

        if (color is { } chosen && code == 38) _style = _style with { Foreground = chosen };
        else if (color is { } background && code == 48) _style = _style with { Background = background };

        return last;
    }
}
