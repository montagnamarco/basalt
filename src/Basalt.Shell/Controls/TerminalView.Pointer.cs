using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

// What the mouse does: selecting, scrolling back, opening links, and the reports a program asks for.
public sealed partial class TerminalView
{
    private void OnScrollBarChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingScrollBar || _drawn is not { } snapshot) return;

        ScrollTo(snapshot.OldestLine + (long)Math.Round(e.NewValue));
    }

    /// <summary>Puts the first row on view at a line, or back to following the program when that is the newest.</summary>
    private void ScrollTo(long topLine)
    {
        if (_drawn is not { } snapshot) return;

        var clamped = Math.Clamp(topLine, snapshot.OldestLine, snapshot.LiveTopLine);
        _pinnedTopLine = clamped >= snapshot.LiveTopLine ? null : clamped;
        RequestFrame();
    }

    private void ScrollBy(int linesUp)
    {
        if (_drawn is not { } snapshot) return;

        ScrollTo(snapshot.TopLine - linesUp);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        Focus();

        var (row, column) = _surface.CellAt(e.GetPosition(_surface), out _);
        var modes = _screen.Modes;
        var bypass = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var properties = e.GetCurrentPoint(_surface).Properties;

        if (modes.Mouse != TerminalMouseMode.None && !bypass)
        {
            ReportMouse(TerminalMouseAction.Press, ButtonOf(properties), buttonHeld: true, e.KeyModifiers, row, column);
            _reportingMouse = true;
            _heldButton = ButtonOf(properties);
            e.Pointer.Capture(_surface);
            e.Handled = true;
            return;
        }

        if (!properties.IsLeftButtonPressed || _drawn is not { } snapshot) return;

        var linkModifier = IsMacOs ? KeyModifiers.Meta : KeyModifiers.Control;

        if (e.KeyModifiers.HasFlag(linkModifier) && TerminalLinks.AddressAt(snapshot, row, column) is { } address)
        {
            Guarded.Run(
                () =>
                {
                    OpenLink(new Uri(address));
                    return Task.CompletedTask;
                },
                ReportFailure,
                "terminal link");
            e.Handled = true;
            return;
        }

        var position = new TerminalPosition(snapshot.TopLine + row, column);
        BeginSelection(position, e.ClickCount);
        e.Pointer.Capture(_surface);
        e.Handled = true;
    }

    /// <summary>A click starts a drag, a double click selects the word and a triple click the line.</summary>
    private void BeginSelection(TerminalPosition position, int clickCount)
    {
        ClearSelection();
        _pressedAt = position;
        _selecting = true;

        if (clickCount < 2) return;

        var (start, end) = clickCount == 2 ? _screen.WordAt(position) : _screen.LogicalLineAt(position);
        SetSelection(start, end);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var (row, column) = _surface.CellAt(e.GetPosition(_surface), out var overflow);

        if (_reportingMouse || _screen.Modes.Mouse == TerminalMouseMode.Motion)
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _lastReportedCell != (row, column))
            {
                _lastReportedCell = (row, column);
                ReportMouse(TerminalMouseAction.Move, _heldButton, _reportingMouse, e.KeyModifiers, row, column);
            }

            return;
        }

        if (!_selecting || _pressedAt is not { } pressed || _drawn is not { } snapshot) return;

        // A drag that leaves the control scrolls, so a selection can reach lines that are not on view.
        if (overflow != 0) ScrollBy(-overflow);

        var position = new TerminalPosition(snapshot.TopLine + row, column);
        if (position != pressed || _selectionStart is not null) SetSelection(pressed, position);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_reportingMouse)
        {
            var (row, column) = _surface.CellAt(e.GetPosition(_surface), out _);
            ReportMouse(TerminalMouseAction.Release, _heldButton, buttonHeld: false, e.KeyModifiers, row, column);
            _reportingMouse = false;
        }

        _selecting = false;
        e.Pointer.Capture(null);
    }

    private static int ButtonOf(PointerPointProperties properties)
    {
        if (properties.IsMiddleButtonPressed) return 1;

        return properties.IsRightButtonPressed ? 2 : 0;
    }

    private void ReportMouse(TerminalMouseAction action, int button, bool buttonHeld, KeyModifiers modifiers, int row, int column)
    {
        var report = TerminalMouseEncoder.Encode(_screen.Modes, action, button, buttonHeld, modifiers, column, row);

        if (report is not null) _pty.Write(report);
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var modes = _screen.Modes;
        var bypass = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        // Fractions from a touchpad add up, so slow scrolling still moves.
        _wheelRemainder += e.Delta.Y * WheelLinesPerNotch;
        var lines = (int)Math.Truncate(_wheelRemainder);
        _wheelRemainder -= lines;

        if (lines == 0) return;

        e.Handled = true;

        if (modes.Mouse != TerminalMouseMode.None && !bypass)
        {
            var (row, column) = _surface.CellAt(e.GetPosition(_surface), out _);
            var action = lines > 0 ? TerminalMouseAction.WheelUp : TerminalMouseAction.WheelDown;

            for (var step = 0; step < Math.Abs(lines); step++)
                ReportMouse(action, 0, buttonHeld: false, e.KeyModifiers, row, column);

            return;
        }

        if (modes.AlternateScreen)
        {
            // A full-screen program with no mouse use has no history to scroll: the wheel moves its cursor, as other terminals do.
            var key = lines > 0 ? Key.Up : Key.Down;
            var arrow = TerminalKeyEncoder.Encode(key, KeyModifiers.None, modes, optionComposesText: false)!;

            for (var step = 0; step < Math.Abs(lines); step++) _pty.Write(arrow);

            return;
        }

        ScrollBy(lines);
    }

    private void SetSelection(TerminalPosition start, TerminalPosition end)
    {
        _selectionStart = start;
        _selectionEnd = end;
        _selectionInAlternateScreen = _screen.Modes.AlternateScreen;
        RequestFrame();
    }

    private void ClearSelection()
    {
        if (_selectionStart is null && _selectionEnd is null) return;

        _selectionStart = null;
        _selectionEnd = null;
        RequestFrame();
    }
}
