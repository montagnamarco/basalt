using Avalonia.Input;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

/// <summary>What the mouse did, as far as a program that asked for mouse reports cares.</summary>
public enum TerminalMouseAction
{
    Press,
    Release,

    /// <summary>The pointer moved; with a button held it is a drag.</summary>
    Move,

    WheelUp,
    WheelDown
}

/// <summary>Writes the mouse reports that programs ask for with modes 1000, 1002, 1003 and 1006.</summary>
internal static class TerminalMouseEncoder
{
    /// <summary>The largest column or row the legacy encoding can carry: one byte, offset by 32.</summary>
    private const int LegacyLimit = 223;

    /// <summary>
    /// The report for a mouse event, or null when the program did not ask to hear of it. <paramref name="button"/>
    /// is 0 for left, 1 for middle and 2 for right, and is ignored for the wheel; <paramref name="column"/> and
    /// <paramref name="row"/> are zero-based cells.
    /// </summary>
    public static string? Encode(
        TerminalModes modes,
        TerminalMouseAction action,
        int button,
        bool buttonHeld,
        KeyModifiers modifiers,
        int column,
        int row)
    {
        if (modes.Mouse == TerminalMouseMode.None) return null;

        if (action == TerminalMouseAction.Move && !MovementWanted(modes.Mouse, buttonHeld)) return null;

        var code = action switch
        {
            TerminalMouseAction.WheelUp => 64,
            TerminalMouseAction.WheelDown => 65,
            TerminalMouseAction.Move => (buttonHeld ? button : 3) + 32,
            TerminalMouseAction.Release => modes.SgrMouse ? button : 3,
            _ => button
        };

        if (modifiers.HasFlag(KeyModifiers.Shift)) code += 4;
        if (modifiers.HasFlag(KeyModifiers.Alt)) code += 8;
        if (modifiers.HasFlag(KeyModifiers.Control)) code += 16;

        if (modes.SgrMouse)
        {
            var final = action == TerminalMouseAction.Release ? 'm' : 'M';

            return $"\u001b[<{code};{column + 1};{row + 1}{final}";
        }

        if (column + 1 > LegacyLimit || row + 1 > LegacyLimit) return null;

        return $"\u001b[M{(char)(32 + code)}{(char)(32 + column + 1)}{(char)(32 + row + 1)}";
    }

    private static bool MovementWanted(TerminalMouseMode mode, bool buttonHeld) =>
        mode == TerminalMouseMode.Motion || (mode == TerminalMouseMode.Drag && buttonHeld);
}
